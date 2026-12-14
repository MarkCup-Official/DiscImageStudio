using System.Security.Cryptography;
using DiscImageStudio.Core;
using DiscImageStudio.Dvd.PostProcessing;

namespace DiscImageStudio.Dvd;

/// <summary>Identifies a finished DVD from its own on-disc index, independent of
/// the open project, the original artwork or a sidecar file.</summary>
public sealed record DvdProcessedImage(string Path, long Length, DateTime LastWriteTimeUtc,
    string IndexHash, DvdRgbkMediaKind? ColorMedia, uint PhysicalSectors)
{
    public long Sectors => Length / WhiteCodec.Sector;

    public static DvdProcessedImage Inspect(FileStream file)
    {
        GameIndex index = DiscLayout.FromImage(file);
        if (file.Length != index.Sectors * (long)WhiteCodec.Sector ||
            !DiscLayout.ReadRoot(file).Values.Any(entry => entry.Item1 == DiscLayout.ReaderStartLba &&
                entry.Item2 > 0 && entry.Item1 + DiscLayout.Sectors(entry.Item2) == index.FilesEnd))
            throw new InvalidDataException("Invalid processed DVD size or reader directory.");

        if (index.TableChecksums)
        {
            var table = index.Table.Read((lba, buffer, count) =>
            {
                file.Position = lba * (long)WhiteCodec.Sector;
                file.ReadExactly(buffer, 0, count);
            }, verifyBoth: true);
            if (index.Sliding) SlidingCodec.Decode(index, table);
        }

        var (kind, total) = index.Rgbk ? IdentifyColorMedia(index) : (null, index.Sectors);
        file.Position = 0;
        return new DvdProcessedImage(file.Name, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle),
            Convert.ToHexString(SHA256.HashData(index.Bytes())), kind, total);
    }

    private static (DvdRgbkMediaKind? Kind, uint Total) IdentifyColorMedia(GameIndex index)
    {
        foreach (var preset in DiscPresetJsonStore.LoadBuiltIn().DvdPresets)
        {
            if ((preset.UsableSectors ?? preset.TotalSectors) != index.Sectors ||
                preset.InnerRadiusMm != index.Inner || preset.ChannelBitLengthNm != index.BitNm)
                continue;
            var options = new DvdStreamingOptions(preset.TotalSectors, preset.InnerRadiusMm, preset.OuterRadiusMm,
                preset.ChannelBitLengthNm, PitchLinear: preset.PitchLinear, PitchQuadratic: preset.PitchQuadratic,
                PitchCubic: preset.PitchCubic, UsableSectors: preset.UsableSectors);
            if (DvdRgbkStreamingGenerator.GetMediaKind(options) is not { } kind)
                continue;

            // On some DVD-Rs the recorded prefix is shorter than the physical disc.
            // Match the same normalized spiral stored by the post-processor.
            var candidate = new GameIndex
            {
                Sectors = index.Sectors, Inner = preset.InnerRadiusMm, Outer = preset.OuterRadiusMm,
                BitNm = preset.ChannelBitLengthNm, Linear = preset.PitchLinear,
                Quadratic = preset.PitchQuadratic, Cubic = preset.PitchCubic,
            };
            DiscPack.RebaseGeometry(candidate, preset.TotalSectors);
            if (candidate.Outer == index.Outer && candidate.Linear == index.Linear &&
                candidate.Quadratic == index.Quadratic && candidate.Cubic == index.Cubic)
                return (kind, preset.TotalSectors);
        }
        throw new InvalidDataException("Unrecognized RGBK DVD media geometry.");
    }
}
