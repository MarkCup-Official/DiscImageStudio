using System.Text;
using DiscImageStudio.Dvd.PostProcessing;

namespace DiscImageStudio.Dvd;

public sealed record DvdRingUsage(uint StartLba, uint Sectors, long ContentBytes, double WidthMm)
{
    public long AllocatedBytes => (long)Sectors * WhiteCodec.Sector;
}

/// <summary>Widths are differences of spiral radii at the actual sector boundaries.
/// The inner span includes the system area and reader but excludes the unmodified
/// gap before the first eligible 16-sector payload block.</summary>
public sealed record DvdAddressTableEstimate(DvdRingUsage Reserved, DvdRingUsage FileSystem,
    DvdRingUsage Reader, DvdRingUsage InnerTable, DvdRingUsage OuterTable, DvdRingUsage WhiteMask,
    int EntryBytes, int ChecksumBytes)
{
    public double InnerWidthMm => Reserved.WidthMm + FileSystem.WidthMm + Reader.WidthMm + InnerTable.WidthMm + WhiteMask.WidthMm;
    public double OuterWidthMm => OuterTable.WidthMm;
    public long TableBytes => InnerTable.ContentBytes + OuterTable.ContentBytes;
    public long TableAllocatedBytes => InnerTable.AllocatedBytes + OuterTable.AllocatedBytes;

    internal static DvdAddressTableEstimate FromIndex(GameIndex index, long readerBytes)
    {
        var track = new SpiralMap(index).Geometry;
        double Radius(uint lba) => track.RadiusAtArcLength(track.TrackLengthMm * ((double)lba / index.Sectors));
        DvdRingUsage Region(uint start, uint count, long bytes) =>
            new(start, count, bytes, count == 0 ? 0 : Radius(start + count) - Radius(start));
        var layout = index.UsesSectors ? index.Table : default;
        int checksum = index.TableChecksums ? AddressTable.ChecksumBytes : 0;
        DvdRingUsage Table(uint start, uint count, int bytes) => Region(start, count, bytes == 0 ? 0 : bytes + checksum);
        const uint systemCount = DiscLayout.ReaderStartLba - 16;
        return new(Region(0, 16, 0), Region(16, systemCount, systemCount * WhiteCodec.Sector),
            Region(DiscLayout.ReaderStartLba, index.FilesEnd - DiscLayout.ReaderStartLba, readerBytes),
            Table(index.FilesEnd, layout.InnerSectors, layout.InnerBytes),
            Table(layout.OuterStart, layout.OuterSectors, layout.OuterBytes),
            Region(index.FilesEnd, index.WhiteMaskSectors, index.WhiteMaskSectors * WhiteCodec.Sector),
            layout.Bytes, checksum);
    }

    public static DvdAddressTableEstimate Read(string path)
    {
        using var file = File.OpenRead(path);
        var index = DiscLayout.FromImage(file);
        var reader = DiscLayout.ReadRoot(file).Values.Single(x => x.Item1 == DiscLayout.ReaderStartLba);
        return FromIndex(index, reader.Item2);
    }

    public static DvdAddressTableEstimate Estimate(DvdDataReplacementRequest request, long archiveBytes)
    {
        var index = DiscPack.Geometry(request.SourceIso, new FileInfo(request.SourceIso).Length);
        using var setup = DiscPack.OpenReader(request.ReaderPath);
        if (setup.Length > uint.MaxValue || setup.Length < 2 ||
            DiscLayout.ReaderStartLba + DiscLayout.Sectors(setup.Length) >= index.Sectors)
            throw new InvalidDataException("读取程序大小不适用于当前镜像。");
        index.FilesEnd = DiscLayout.ReaderStartLba + DiscLayout.Sectors(setup.Length);
        index.Length = archiveBytes;
        index.HasWhiteMask = request.Placement == DvdDataPlacement.WhiteSlots && WriteRegion.Restricted(request);
        if (index.FilesEnd + index.WhiteMaskSectors >= index.Sectors)
            throw new InvalidDataException("白区位图超出镜像容量。");
        if (request.Placement != DvdDataPlacement.WhiteSlots && archiveBytes > 0)
        {
            if (request.FragmentBytes is < 1 or > WhiteCodec.Sector || !Enum.IsDefined(request.TableLocation))
                throw new ArgumentException("Invalid table parameters.");
            index.UsesSectors = index.TableChecksums = true;
            index.FragmentBytes = request.FragmentBytes;
            index.CrossSector = request.CrossSector;
            index.TableLocation = request.TableLocation;
            if (request.OffsetAlignment is < 1 or > 2048 || !System.Numerics.BitOperations.IsPow2(request.OffsetAlignment))
                throw new ArgumentException("Invalid alignment.");
            index.Sliding = true;
            index.AlignmentShift = (byte)System.Numerics.BitOperations.Log2((uint)request.OffsetAlignment);
            index.EncodedBytes = SectorPlacement.EstimateBytes(index, request.GroupingPercent, request.TableCompression);
        }
        return FromIndex(index, setup.Length);
    }

    // Large videos should not be read or compressed just to populate the UI.
    // Count ZIP headers, names and original sizes first. Small packages and
    // explicit recalculations use the very same compression pass as authoring.
    public static (long Bytes, bool Measured) MeasureArchive(string payload, IReadOnlyList<string> extras,
        bool exact, CancellationToken cancel)
    {
        if (!exact)
        {
            long estimate = 22; // end of central directory
            DiscPack.VisitInputs(payload, extras, cancel, (path, name, _) =>
            {
                estimate = checked(estimate + 30 + 46 + 2 * Encoding.UTF8.GetByteCount(name)
                    + (name.EndsWith('/') ? 0 : new FileInfo(path).Length));
            });
            if (estimate > 32L * 1024 * 1024)
                return (estimate, false);
        }
        using var counter = new ArchiveSizeStream();
        DiscPack.CreateArchive(counter, payload, extras, cancel);
        return (counter.Length, true);
    }

    // A seekable sink keeps ZIP header patching identical to a FileStream,
    // without retaining the compressed bytes in memory or on disk.
    private sealed class ArchiveSizeStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get; set; }
        public override void SetLength(long value) => _length = value;
        public override long Seek(long offset, SeekOrigin origin) =>
            Position = (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? Position : Length) + offset;
        public override void Write(byte[] buffer, int offset, int count) => _length = Math.Max(_length, Position += count);
        public override void Write(ReadOnlySpan<byte> buffer) => _length = Math.Max(_length, Position += buffer.Length);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }
}
