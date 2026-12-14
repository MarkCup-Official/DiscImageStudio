using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Text.Json;
using DiscImageStudio.Core;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static class DiscPack
{
    static void AddFile(ZipArchive zip, string path, string name, CompressionLevel compression, CancellationToken cancel)
    {
        var entry = zip.CreateEntry(name, compression);
        DateTime modified = File.GetLastWriteTime(path);
        if (modified.Year >= 1980 && modified.Year <= 2107)
            entry.LastWriteTime = modified;
        using (var input = File.OpenRead(path))
        using (var output = entry.Open())
        {
            var buffer = new byte[128 * 1024];
            for (int count; (count = input.Read(buffer, 0, buffer.Length)) > 0;)
            {
                cancel.ThrowIfCancellationRequested();
                output.Write(buffer, 0, count);
            }
        }
    }

    private static void VisitDirectory(string directory, string prefix, CancellationToken cancel,
        Action<string, string, CompressionLevel> visit, HashSet<string>? rootNames = null)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(directory).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            var attr = File.GetAttributes(path);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Input directory contains a link: " + path);
            string name = prefix + Path.GetFileName(path);
            if (rootNames != null)
                rootNames.Add(name);
            if ((attr & FileAttributes.Directory) != 0)
            {
                visit(path, name + "/", CompressionLevel.NoCompression);
                VisitDirectory(path, name + "/", cancel, visit);
            }
            else
                visit(path, name, CompressionLevel.Optimal);
        }
    }

    internal static void VisitInputs(string payload, IReadOnlyList<string>? extras, CancellationToken cancel,
        Action<string, string, CompressionLevel> visit)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(payload))
            VisitDirectory(payload, "", cancel, visit, names);
        else
        {
            string name = Path.GetFileName(payload);
            names.Add(name);
            visit(payload, name, CompressionLevel.Optimal);
        }
        foreach (string path in extras ?? [])
        {
            cancel.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (!names.Add(name))
                throw new IOException("Duplicate file in package: " + name);
            visit(path, name, CompressionLevel.NoCompression);
        }
    }

    internal static void CreateArchive(Stream package, string payload, IReadOnlyList<string>? extras, CancellationToken cancel)
    {
        using var zip = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true);
        VisitInputs(payload, extras, cancel, (path, name, compression) =>
        {
            if (name.EndsWith('/'))
                zip.CreateEntry(name);
            else
                AddFile(zip, path, name, compression, cancel);
        });
    }

    internal static Stream OpenReader(string? reader) => reader is null
        ? typeof(DiscPack).Assembly.GetManifestResourceStream("DiscImageStudio.Dvd.Setup.exe")
            ?? throw new InvalidOperationException("The built-in DVD reader is missing.")
        : File.OpenRead(reader);

    internal static GameIndex Geometry(string path, long length)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path + ".json"));
        JsonElement json = document.RootElement;
        JsonElement map = json.GetProperty("imageMapping");
        JsonElement iso = json.GetProperty("iso");
        string? format = json.GetProperty("format").GetString();
        bool rgbk = format == "dvd-rgbk-payload-v1";
        uint sectors = checked((uint)(length / WhiteCodec.Sector));
        uint totalSectors = map.GetProperty("totalSectors").GetUInt32();
        uint usableSectors = map.TryGetProperty("usableSectors", out JsonElement usable)
            && usable.ValueKind != JsonValueKind.Null ? usable.GetUInt32() : totalSectors;
        if (length % 32768 != 0 || sectors < 256 || totalSectors > 0x300000
            || sectors != usableSectors || usableSectors > totalSectors
            || json.GetProperty("startLba").GetUInt32() != 0 || json.GetProperty("fillSectors").GetUInt32() != sectors
            || json.GetProperty("totalSectors").GetUInt32() != totalSectors)
            throw new InvalidDataException("Requires a full-area DVD drawing image and its matching sidecar.");
        if (rgbk
            ? iso.ValueKind != JsonValueKind.Null || json.GetProperty("sectorBytes").GetInt32() != WhiteCodec.Sector
            : iso.ValueKind != JsonValueKind.Object || iso.GetProperty("mode").GetString() != "raw-sector-image"
                || json.GetProperty("algorithm").GetString() != "dispersion"
                || json.GetProperty("readCompatibility").GetString() != "off")
            throw new InvalidDataException("Requires a raw RGBK or binary dispersion ISO with compatibility off.");
        var g = new GameIndex
        {
            Sectors = sectors,
            Rgbk = rgbk,
            Psn = rgbk ? 0x30000u : Convert.ToUInt32(json.GetProperty("psnOffset").GetString(), 16),
            Inner = map.GetProperty("innerRadiusMm").GetDouble(),
            Outer = map.GetProperty("outerRadiusMm").GetDouble(),
            BitNm = map.GetProperty("channelBitLengthNm").GetDouble(),
            Linear = GetPitch(map, "pitchLinear"),
            Quadratic = GetPitch(map, "pitchQuadratic"),
            Cubic = GetPitch(map, "pitchCubic"),
            Clockwise = !rgbk && map.GetProperty("clockwise").GetBoolean(),
        };
        if (!rgbk && map.GetProperty("startAngleDegrees").GetDouble() != 0)
            throw new InvalidDataException("Only the DiscImageStudio zero start angle is supported.");
        if (!(g.Inner > 0 && g.Outer > g.Inner && g.Outer <= 65 && g.BitNm > 0 && g.BitNm < 1000))
            throw new InvalidDataException("Invalid DVD geometry.");
        DvdTrackGeometry.ValidatePitchCoefficients(g.Linear, g.Quadratic, g.Cubic);
        RebaseGeometry(g, totalSectors);
        return g;
    }

    internal static void RebaseGeometry(GameIndex g, uint totalSectors)
    {
        uint sectors = g.Sectors;
        if (sectors < totalSectors)
        {
            // Store the recorded prefix as its own spiral. Rebase the
            // normalized pitch polynomial to the prefix's radial range.
            double sectorLengthMm = 38688 * g.BitNm * 1e-6;
            DvdTrackGeometry geometry = DvdTrackGeometry.Create(g.Inner, g.Outer, totalSectors * sectorLengthMm,
                g.Linear, g.Quadratic, g.Cubic);
            double outer = geometry.RadiusAtArcLength(sectors * sectorLengthMm);
            double scale = (outer - g.Inner) / (g.Outer - g.Inner);
            g.Outer = outer;
            g.Linear *= scale;
            g.Quadratic *= scale * scale;
            g.Cubic *= scale * scale * scale;
        }
    }

    static double GetPitch(JsonElement map, string name)
        => map.TryGetProperty(name, out JsonElement value) ? value.GetDouble() : 0;

    static void CheckDrawing(Stream source, GameIndex info)
    {
        var sector = new byte[2048];
        for (uint i = 0; i < 64; i++)
        {
            uint lba = (info.Sectors - 1) * i / 63;
            source.Position = lba * 2048L;
            WhiteCodec.ReadFully(source, sector, sector.Length);
            if (info.Rgbk)
            {
                var mask = WhiteCodec.Mask(lba + info.Psn);
                for (int frame = 0; frame < DrawingTexture.Frames; frame++)
                    if (DrawingTexture.RgbkFrame(sector, 0, mask, frame) < 0)
                        throw new InvalidDataException("RGBK texture does not match the sidecar at LBA " + lba + ".");
            }
            else
                WhiteCodec.Scan(sector, sector.Length, lba, info.Psn, null, false);
        }
    }

    private static DvdReaderProfile ResolveReader(DvdDataReplacementRequest request, Stream package, string payload)
    {
        if (request.OnComplete is DvdReaderAction.Recover or DvdReaderAction.Folder)
            return new DvdReaderProfile(request.ReaderName, request.OnComplete, request.MediaPath ?? "", request.DirectOpen);
        string? media = request.MediaPath;
        if (!string.IsNullOrWhiteSpace(media) && Path.IsPathRooted(media))
        {
            string file = Path.GetFullPath(media);
            if (string.Equals(file, payload, StringComparison.OrdinalIgnoreCase) ||
                (request.AdditionalFiles ?? []).Any(path => string.Equals(Path.GetFullPath(path), file, StringComparison.OrdinalIgnoreCase)))
                media = Path.GetFileName(file);
            else
                media = Path.GetRelativePath(payload, file);
        }

        media = media?.Replace('\\', '/');
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        var member = zip.Entries.FirstOrDefault(entry => DvdReaderProfile.Matches(request.OnComplete, entry.FullName)
            && (string.IsNullOrWhiteSpace(media) || entry.FullName.Equals(media, StringComparison.OrdinalIgnoreCase)));
        if (member == null)
            throw new InvalidDataException("文件包中没有匹配的媒体，请检查读取器类型、文件路径和扩展名。");
        return new DvdReaderProfile(request.ReaderName, request.OnComplete, member.FullName, request.DirectOpen);
    }

    internal static long Pack(DvdDataReplacementRequest request,
        Action<string> status, CancellationToken cancel, IProgress<DiscJobProgress>? progress = null)
    {
        var tracker = new PostProcessProgress(progress);
        string input = Path.GetFullPath(request.SourceIso);
        string payload = Path.GetFullPath(request.Payload);
        string output = Path.GetFullPath(request.OutputIso);
        string? reader = request.ReaderPath;
        byte protection = request.ReadProtection;
        if (!Enum.IsDefined(request.Placement) || !Enum.IsDefined(request.TableLocation) || protection > 2)
            throw new ArgumentException("Invalid placement or protection.");
        if (reader != null && (request.DirectOpen || request.OnComplete != DvdReaderAction.Recover))
            throw new ArgumentException("Completion actions require the built-in reader.");
        if (request.DirectOpen && request.OnComplete == DvdReaderAction.Recover)
            throw new ArgumentException("Direct open requires --on-complete folder, video, image or audio.");
        if (request.Placement == DvdDataPlacement.WhiteSlots && request.TableLocation != DvdAddressTableLocation.Inner)
            throw new ArgumentException("白区编码使用块链，没有独立地址表。");
        if (request.GroupingPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(request), "Grouping must be between 0 and 100 percent.");
        if (request.OffsetAlignment is < 1 or > 2048 || !System.Numerics.BitOperations.IsPow2(request.OffsetAlignment)
            || !Enum.IsDefined(request.TableCompression) || request.WorkerCount is < 0 or > 256
            || request.DenseThreshold is < 0 or > 100 || request.LocalIterations is < 1 or > 32 || request.MacroIterations is < 0 or > 64)
            throw new ArgumentException("地址精度、压缩或优化参数超出允许范围。");
        WriteRegion.Validate(request);
        if (request.OutputConflictsWithInput())
            throw new IOException("Choose an output separate from all input files and folders.");
        if (Directory.Exists(output) || (!request.Overwrite && File.Exists(output)))
            throw new IOException("Output already exists: " + output);
        bool folder = Directory.Exists(payload);
        string folderPrefix = Path.EndsInDirectorySeparator(payload) ? payload : payload + Path.DirectorySeparatorChar;
        using Stream setup = OpenReader(reader);
        if (setup.Length < 2 || setup.ReadByte() != 'M' || setup.ReadByte() != 'Z')
            throw new InvalidDataException("The disc reader must be a standalone Windows executable.");
        setup.Position = 0;
        string temp = output + "." + Guid.NewGuid().ToString("N") + ".partial";
        string archive = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
        if (folder && archive.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Input folder contains the temporary directory.");
        long archiveBytes;
        try
        {
            using (var src = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
            using (var package = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                var g = Geometry(input, src.Length);
                bool sectorPlacement = request.Placement != DvdDataPlacement.WhiteSlots;
                if (request.FragmentBytes is < 1 or > WhiteCodec.Sector)
                    throw new ArgumentOutOfRangeException(nameof(request), "Fragment size must be 1–2048 bytes.");
                // White slots use their own block layout regardless of the matching defaults.
                g.FragmentBytes = sectorPlacement ? request.FragmentBytes : WhiteCodec.Sector;
                g.CrossSector = sectorPlacement && request.CrossSector;
                if (g.Rgbk && protection != 0)
                    throw new ArgumentException("Read protection is for binary drawing images.");
                if (!sectorPlacement && (g.Rgbk || protection != 0))
                    throw new ArgumentException("White-slot placement requires a binary drawing image with read protection off.");
                g.Protection = protection;
                if (sectorPlacement)
                    CheckDrawing(src, g);
                tracker.Report("archive", "Creating file archive…", 0, 0.12);
                g.Title = folder ? new DirectoryInfo(payload).Name : Path.GetFileNameWithoutExtension(payload);
                if (g.Title.Length == 0)
                    g.Title = Path.GetFileName(payload);
                if (!DvdReaderProfile.ValidPart(g.Title))
                    throw new InvalidDataException("Invalid recovery folder name.");
                CreateArchive(package, payload, request.AdditionalFiles, cancel);
                g.Reader = ResolveReader(request, package, payload);
                archiveBytes = g.Length = package.Length;
                if (g.Length >= src.Length)
                    throw new IOException("The archive is too large for this image.");
                package.Position = 0;
                using (var sha = SHA256.Create())
                    g.Hash = sha.ComputeHash(package);
                package.Position = 0;
                if (setup.Length >= src.Length || setup.Length > uint.MaxValue)
                    throw new IOException("The disc reader is too large for this image.");
                g.FilesEnd = DiscLayout.ReaderStartLba + DiscLayout.Sectors(setup.Length);
                g.UsesSectors = sectorPlacement;
                g.HasWhiteMask = !sectorPlacement && WriteRegion.Restricted(request);
                g.TableChecksums = sectorPlacement;
                g.TableLocation = request.TableLocation;
                g.Sliding = sectorPlacement;
                g.AlignmentShift = (byte)System.Numerics.BitOperations.Log2((uint)request.OffsetAlignment);
                g.EncodedBytes = 2;
                g.First = sectorPlacement ? g.Table.First : g.FilesEnd;
                if (g.MetadataEnd >= g.Sectors || g.Bytes().Length > WhiteCodec.Sector)
                    throw new IOException("The reader or file index exceeds its reserved area.");
                byte[]? allowed = WriteRegion.Create(g, request, cancel);
                if (sectorPlacement)
                {
                    SectorPlacement.Write(src, package, g, setup, temp, allowed, request, status, cancel, tracker);
                }
                else
                {
                    WriteWhiteSlots(src, package, g, setup, temp, allowed, request.GroupingPercent, status, cancel, tracker);
                }
            }

            tracker.Report("publish", "Publishing processed ISO…", 0.99, 1);
            cancel.ThrowIfCancellationRequested();
            // Publish the completed sibling file in one move. Never remove the old ISO up front.
            File.Move(temp, output, overwrite: request.Overwrite);
            tracker.Report("publish", "Publishing processed ISO…", 0.99, 1, completed: 1);
            status(output);
            return archiveBytes;
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    static void WriteWhiteSlots(FileStream src, Stream package, GameIndex g, Stream setup, string temp, byte[]? allowed,
        int grouping, Action<string> status, CancellationToken cancel, PostProcessProgress progress)
    {
        g.Carrier = (g.MetadataEnd + 15) / 16 * 16;
        if (!g.HasWhiteMask)
            g.Carrier = Math.Max(g.Carrier, Math.Min(32768u, g.Sectors / 16 / 16 * 16));
        if (g.Carrier >= g.Sectors)
            throw new IOException("Disc is too small for this installer.");
        var counts = new List<int>();
        byte[] buf = new byte[WhiteCodec.Block * 2048];
        status("Scanning white positions in the source ISO...");
        progress.Report("scan", "Scanning drawing sectors…", 0.12, 0.5);
        src.Position = (long)g.Carrier * 2048;
        for (uint lba = g.Carrier; lba < g.Sectors; lba += WhiteCodec.Block)
        {
            cancel.ThrowIfCancellationRequested();
            int n = (int)g.BlockSize(lba) * 2048;
            WhiteCodec.ReadFully(src, buf, n);
            counts.Add(WhiteCodec.Scan(buf, n, lba, g.Psn, null, false, allowed));
            progress.Report("scan", "Scanning drawing sectors…", 0.12, 0.5, lba - g.Carrier + n / WhiteCodec.Sector,
                g.Sectors - g.Carrier);
        }

        int[] caps = [];
        long capacity = 0;
        foreach (int mode in new[]
        {
            256,
            128,
            64,
            32,
            16,
            0
        }

        )
        {
            caps = counts.Select(c => WhiteCodec.Capacity(c, mode)).ToArray();
            capacity = caps.Sum(i => (long)i);
            if (capacity >= g.Length)
            {
                g.Mode = mode;
                break;
            }
        }

        if (capacity < g.Length)
            throw new IOException("Game package needs " + g.Length + " bytes. Available: " + capacity);
        // White-slot discs use a linked block chain. Reduce the number of
        // traversed blocks while keeping the original eligibility mask intact.
        if (grouping > 0)
        {
            long target = g.Length + (capacity - g.Length) * (100 - grouping) / 100;
            capacity = 0;
            for (int i = 0; i < caps.Length; i++)
            {
                if (capacity >= target) caps[i] = 0;
                capacity += caps[i];
            }
        }
        var lengths = new int[caps.Length];
        long cumulative = 0, assigned = 0;
        var next = new uint[caps.Length];
        uint following = WhiteCodec.End;
        for (int i = 0; i < caps.Length; i++)
        {
            cumulative += caps[i];
            long limit = g.Length * cumulative / capacity;
            lengths[i] = (int)(limit - assigned);
            assigned = limit;
        }

        for (int i = caps.Length - 1; i >= 0; i--)
            if (lengths[i] != 0)
            {
                next[i] = following;
                following = g.Carrier + (uint)i * WhiteCodec.Block;
            }

        g.First = following;
        status(String.Format("Package {0:N0} bytes. Mode {1}. Capacity {2:N0}. Blocks {3}.", g.Length, g.Mode == 0 ? "dense" : "sparse/" + g.Mode, capacity, lengths.Count(n => n > 0)));
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        progress.Report("write", "Writing processed ISO…", 0.5, 0.98);
        using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
        {
            src.Position = 0;
            long left = (long)g.Carrier * 2048;
            while (left > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(left, buf.Length);
                WhiteCodec.ReadFully(src, buf, n);
                dst.Write(buf, 0, n);
                left -= n;
                progress.Report("write", "Writing processed ISO…", 0.5, 0.98, dst.Position, (long)g.Sectors * 2048);
            }

            int[] slots = new int[buf.Length];
            byte[] payload = new byte[lengths.Max()];
            for (int i = 0; i < counts.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                uint lba = g.Carrier + (uint)i * WhiteCodec.Block;
                int n = (int)g.BlockSize(lba) * 2048;
                WhiteCodec.ReadFully(src, buf, n);
                if (lengths[i] > 0)
                {
                    int found = WhiteCodec.Scan(buf, n, lba, g.Psn, slots, false, allowed);
                    WhiteCodec.ReadFully(package, payload, lengths[i]);
                    WhiteCodec.WriteBlock(buf, slots, found, g.Mode, payload, lengths[i], next[i]);
                }

                dst.Write(buf, 0, n);
                progress.Report("write", "Writing processed ISO…", 0.5, 0.98, dst.Position, (long)g.Sectors * 2048);
            }

            DiscLayout.Write(dst, g, setup);
            if (allowed != null)
            {
                dst.Position = g.FilesEnd * (long)WhiteCodec.Sector;
                dst.Write(allowed);
            }
            dst.Flush(true);
        }
    }

    internal const string Usage = "dvd-pack <source.iso> <file-or-folder> <new.iso> [--placement texture|random|white] " +
        "[--grouping 0–100] [--refine-texture true|false] [--alignment 1|2|4|...|2048] [--compression packed|adaptive|optimal] " +
        "[--local-iterations 1–32] [--macro-iterations 0–64] [--parallel true|false] [--workers 0–256] [--geometry true|false] [--dense-reorder true|false] [--dense-threshold 0–100] " +
        "[--address-table inner|outer|mirror|split] [--start-percent 0] [--end-percent 100] [--safe-zone left,top,right,bottom] " +
        "[--fragment-bytes 1–2048] [--cross-sector true|false] [--protection off|periodic|bridge] " +
        "[--reader reader.exe] [--reader-name Setup] [--reader-mode extract|open] [--on-complete recover|folder|video|image|audio] [--media path] [--add file]";

    internal static void RunCommand(IReadOnlyList<string> args, Action<string> status, CancellationToken cancellationToken)
    {
        var additional = new List<string>();
        var zones = new List<DvdSafeZone>();
        var request = new DvdDataReplacementRequest(args[0], args[1], args[2], AdditionalFiles: additional, SafeZones: zones);
        for (int i = 3; i < args.Count; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--placement":
                    request = request with { Placement = value switch
                    {
                        "texture" => DvdDataPlacement.Texture,
                        "random" => DvdDataPlacement.Random,
                        "white" => DvdDataPlacement.WhiteSlots,
                        _ => throw new ArgumentException("Unknown placement: " + value),
                    }};
                    break;
                case "--grouping": request = request with { GroupingPercent = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--alignment": request = request with { OffsetAlignment = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--local-iterations": request = request with { LocalIterations = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--macro-iterations": request = request with { MacroIterations = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--parallel": request = request with { ParallelMatching = bool.Parse(value) }; break;
                case "--workers": request = request with { WorkerCount = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--dense-reorder": request = request with { DenseReorder = bool.Parse(value) }; break;
                case "--dense-threshold": request = request with { DenseThreshold = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--geometry": request = request with { UseTrackGeometry = bool.Parse(value) }; break;
                case "--compression": request = request with { TableCompression = Enum.Parse<DvdTableCompression>(value, true) }; break;
                case "--refine-texture": request = request with { RefineTexture = bool.Parse(value) }; break;
                case "--address-table":
                    request = request with { TableLocation = value switch
                    {
                        "inner" => DvdAddressTableLocation.Inner,
                        "outer" => DvdAddressTableLocation.Outer,
                        "mirror" => DvdAddressTableLocation.Mirrored,
                        "split" => DvdAddressTableLocation.Split,
                        _ => throw new ArgumentException("Unknown address table location: " + value),
                    }};
                    break;
                case "--protection": request = request with { ReadProtection = ParseProtection(value) }; break;
                case "--add": additional.Add(value); break;
                case "--reader": request = request with { ReaderPath = value }; break;
                case "--reader-name": request = request with { ReaderName = value }; break;
                case "--media": request = request with { MediaPath = value }; break;
                case "--reader-mode":
                    request = request with { DirectOpen = value switch
                    {
                        "extract" => false,
                        "open" => true,
                        _ => throw new ArgumentException("Unknown reader mode: " + value),
                    }};
                    break;
                case "--on-complete":
                    if (!Enum.TryParse(value, true, out DvdReaderAction action) || !Enum.IsDefined(action))
                        throw new ArgumentException("Unknown completion action: " + value);
                    request = request with { OnComplete = action };
                    break;
                case "--fragment-bytes": request = request with { FragmentBytes = int.Parse(value, CultureInfo.InvariantCulture) }; break;
                case "--cross-sector": request = request with { CrossSector = bool.Parse(value) }; break;
                case "--start-percent": request = request with { StartPercent = Percent(value) }; break;
                case "--end-percent": request = request with { EndPercent = Percent(value) }; break;
                case "--safe-zone":
                    string[] coords = value.Split(',');
                    if (coords.Length != 4)
                        throw new ArgumentException("Use --safe-zone left,top,right,bottom");
                    zones.Add(new(Percent(coords[0]), Percent(coords[1]), Percent(coords[2]), Percent(coords[3])));
                    break;
                default: throw new ArgumentException("Unknown option: " + args[i]);
            }
        }
        Pack(request, status, cancellationToken);

        static double Percent(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    internal static byte ParseProtection(string name)
    {
        if (name == "off")
            return 0;
        if (name == "periodic")
            return 1;
        if (name == "bridge")
            return 2;
        throw new ArgumentException("Unknown read protection.");
    }
}
