using System.Numerics;
using System.Text.Json;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static class SectorPreview
{
    private const int Size = 1536;
    private const int Sector = WhiteCodec.Sector;

    private static void Paint(string path, int[] counts, Vector3[] after, bool rgbk, Vector3[]? before = null)
    {
        byte[] pixels = new byte[Size * Size * 4];
        Vector3 background = new(rgbk ? 1 : 255);
        for (int pixel = 0; pixel < counts.Length; pixel++)
        {
            int count = counts[pixel];
            Vector3 color = count == 0 ? background : before is null
                ? after[pixel] / count : Vector3.Abs(after[pixel] - before[pixel]) / count;
            int offset = pixel * 4;
            pixels[offset] = rgbk ? DvdRgbkColorMap.SrgbByte(color.Z) : (byte)color.Z;
            pixels[offset + 1] = rgbk ? DvdRgbkColorMap.SrgbByte(color.Y) : (byte)color.Y;
            pixels[offset + 2] = rgbk ? DvdRgbkColorMap.SrgbByte(color.X) : (byte)color.X;
            pixels[offset + 3] = 255;
        }
        DiscPreview.SavePng(path, Size, pixels, grayscale: false);
    }

    private static Vector3 Sample(byte[] data, int offset, byte[] mask, int frame, bool rgbk)
    {
        if (rgbk)
            return RgbkTextureResponse.Frame(data, offset, mask, frame);

        int start = DrawingTexture.FrameStart[frame], end = DrawingTexture.FrameStart[frame + 1];
        int q1 = start + (end - start) / 4, q2 = (start + end) / 2, q3 = end - (end - start) / 4;
        int level = (DrawingTexture.Levels[data[offset + q1] ^ mask[q1]]
            + DrawingTexture.Levels[data[offset + q2] ^ mask[q2]] + DrawingTexture.Levels[data[offset + q3] ^ mask[q3]]) / 3;
        return new Vector3(level);
    }

    internal static string? Render(Stream source, Stream? reference, GameIndex info, string output, string before,
        string report, CancellationToken cancel, PostProcessProgress progress)
    {
        string directory = Path.GetDirectoryName(output)!;
        string difference = Path.Combine(directory, Path.GetFileNameWithoutExtension(output) + ".difference.png");
        if (reference != null && File.Exists(difference))
            throw new IOException("Choose a new difference filename.");
        SectorLocation[] map = info.ReadMap((lba, table, count) =>
        {
            source.Position = lba * (long)Sector;
            WhiteCodec.ReadFully(source, table, count);
        });
        source.Position = 0;
        var spiral = new SpiralMap(info);
        var counts = new int[Size * Size];
        var colors = new Vector3[counts.Length];
        var referenceColors = reference is null ? null : new Vector3[counts.Length];
        var written = new byte[512 * Sector];
        var original = new byte[written.Length];
        int placed = 0;
        long unexpected = 0, textureDistance = 0, estimated = 0;
        long rgbComparedFrames = 0;
        double redDifference = 0, greenDifference = 0, blueDifference = 0, squaredRgbDifference = 0;
        double bitMm = info.BitNm * 1e-6;
        progress.Report("read", "Reading DVD sectors…", 0, 0.94);
        for (uint start = 0; start < info.Sectors; start += 512)
        {
            cancel.ThrowIfCancellationRequested();
            int size = (int)Math.Min(512u, info.Sectors - start);
            WhiteCodec.ReadFully(source, written, size * Sector);
            if (reference != null)
                WhiteCodec.ReadFully(reference, original, size * Sector);
            for (int i = 0; i < size; i++)
            {
                uint lba = start + (uint)i;
                int offset = i * Sector;
                bool payload = placed < map.Length && lba >= map[placed].Lba;
                if (payload && lba == map[placed].Lba + info.SectorsPerUnit - 1)
                    placed++;
                bool system = lba >= 16 && lba < info.First + info.TableSectors;
                byte[] mask = WhiteCodec.Mask(lba + info.Psn);
                bool identical = reference != null && written.AsSpan(offset, Sector).SequenceEqual(original.AsSpan(offset, Sector));
                if (payload || system)
                    estimated += DrawingTexture.Frames;
                if (reference != null && !system && !identical && info.Protection == 0)
                {
                    if (payload && !info.Rgbk)
                        textureDistance += DrawingTexture.Distance(DrawingTexture.Describe(written, offset, mask),
                            DrawingTexture.Describe(original, offset, mask));
                    if (!payload)
                        for (int j = offset; j < offset + Sector; j++)
                            if (written[j] != original[j])
                                unexpected++;
                }

                for (int frame = 0; frame < DrawingTexture.Frames; frame++)
                {
                    double bit = lba * 38688L + frame * 1488 + 32 + 728;
                    int pixel = spiral.Pixel(bit * bitMm, Size);
                    counts[pixel]++;
                    Vector3 after = Sample(written, offset, mask, frame, info.Rgbk);
                    colors[pixel] += after;
                    if (referenceColors != null)
                    {
                        Vector3 prior = identical ? after : Sample(original, offset, mask, frame, info.Rgbk);
                        referenceColors[pixel] += prior;
                        if (info.Rgbk && payload)
                        {
                            Vector3 delta = Vector3.Abs(after - prior);
                            redDifference += delta.X;
                            greenDifference += delta.Y;
                            blueDifference += delta.Z;
                            squaredRgbDifference += delta.LengthSquared();
                            rgbComparedFrames++;
                        }
                    }
                }
            }
            progress.Report("read", "Reading DVD sectors…", 0, 0.94, start + size, info.Sectors);
        }

        cancel.ThrowIfCancellationRequested();
        progress.Report("preview", "Rendering comparison images…", 0.94, 1);
        Directory.CreateDirectory(directory);
        Paint(output, counts, colors, info.Rgbk);
        if (referenceColors != null)
        {
            Paint(before, counts, referenceColors, info.Rgbk);
            Paint(difference, counts, colors, info.Rgbk, referenceColors);
        }

        int dataSectors = map.Length * info.SectorsPerUnit;
        var summary = new
        {
            format = info.Rgbk ? "rgbk" : "binary",
            textureModel = info.Rgbk
                ? "DVD RGBK reference area mix with EFMPlus payload-band estimates"
                : "Nominal EFMPlus transition density",
            size = Size,
            dataSectors,
            fragmentBytes = info.FragmentBytes,
            crossSector = info.CrossSector,
            estimatedFrames = estimated,
            protection = info.Protection,
            meanTextureDistance = reference == null || info.Protection != 0 ? (double?)null
                : info.Rgbk ? Math.Sqrt(squaredRgbDifference / rgbComparedFrames) : (double)textureDistance / dataSectors,
            meanAbsoluteLinearRgbDifference = rgbComparedFrames == 0 ? null : new
            {
                red = redDifference / rgbComparedFrames,
                green = greenDifference / rgbComparedFrames,
                blue = blueDifference / rgbComparedFrames,
            },
            changedBytesOutsideDataAndMetadata = reference != null && info.Protection == 0 ? (long?)unexpected : null
        };
        using (var file = new StreamWriter(new FileStream(report, FileMode.CreateNew, FileAccess.Write)))
            file.WriteLine(JsonSerializer.Serialize(summary));
        if (unexpected != 0)
            throw new InvalidDataException("Bytes changed outside data and metadata sectors.");
        progress.Report("preview", "Rendering comparison images…", 0.94, 1, completed: 1);
        return reference is null ? null : difference;
    }
}
