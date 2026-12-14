using System.IO;
using DiscImageStudio.Core;
using DiscImageStudio.Dvd;
using DiscImageStudio.Dvd.PostProcessing;
using DiscImageStudio.ImageIO;

internal static class DvdSlidingTests
{
    internal static void FullSize(string source, string payload)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sliding-default-{Guid.NewGuid():N}.iso");
        try
        {
            var request = new DvdDataReplacementRequest(source, payload, path);
            DvdDataReplacement.Pack(request, Console.WriteLine);
            using var iso = File.OpenRead(path);
            var g = DiscLayout.FromImage(iso);
            Console.WriteLine($"ZIP={g.Length} old={g.FragmentCount * 8L + 32} packed={g.PackedBytes + 32} encoded={g.EncodedBytes + 32} per copy");
            DvdOptimizationTests.VerifyRead(iso, g, 0);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    internal static void CheckIntervals()
    {
        var g = new GameIndex { Sectors = 1024, Carrier = 64, FilesEnd = 63, Sliding = true, TableChecksums = true,
            UsesSectors = true, FragmentBytes = 128, CrossSector = true, Length = 384, EncodedBytes = 2 };
        var allowed = new bool[1024];
        allowed[511] = allowed[512] = allowed[513] = true;
        SlidingCodec.Row[] rows = [new(511, 0, 128, 1984, 1, 0), new(512, 128, 256, 64, 1, 2020)];
        var space = new SectorPlacement.WindowSpace(g, allowed, rows);
        space.Validate();
        if (space.CanPlace(1, rows[1] with { First = 63 })) throw new Exception("Overlapping tail accepted.");
        allowed[513] = false;
        if (space.CanPlace(1, rows[1])) throw new Exception("Crossed into a protected sector.");
        allowed[513] = true;
        foreach (var compression in Enum.GetValues<DvdTableCompression>())
        {
            var encoded = SlidingCodec.Encode(g, rows, compression, default, out _);
            g.EncodedBytes = encoded.Length;
            var map = SlidingCodec.Decode(g, encoded);
            if (map.Length != 5 || new ReadPolicy(true).End(map, 0, 1) != map.Length)
                throw new Exception("Adjacent windows were not merged.");
            var overlap = SlidingCodec.Encode(g, [rows[0], rows[1] with { First = 63 }], compression, default, out _);
            g.EncodedBytes = overlap.Length;
            try
            {
                SlidingCodec.Decode(g, overlap);
                throw new Exception("Decoded overlapping windows.");
            }
            catch (InvalidDataException) { }
        }
    }

    internal static void Run()
    {
        CheckIntervals();
        var dir = Directory.CreateTempSubdirectory("dvd-sliding-");
        try
        {
            string drawing = Path.Combine(dir.FullName, "drawing.png");
            string source = Path.Combine(dir.FullName, "base.iso");
            string payload = Path.Combine(dir.FullName, "payload.bin");
            string output = Path.Combine(dir.FullName, "out.iso");
            byte[] pixels = Enumerable.Range(0, 128 * 128).Select(i => (byte)((i + i / 128) % 128 * 2)).ToArray();
            RasterCodec.SavePng(drawing, 128, 128, pixels, grayscale: true);
            DvdImageGenerator.Generate(new DvdImageRequest(drawing, source, new DvdStreamingOptions(2048, 24, 58)));
            var request = new DvdDataReplacementRequest(source, payload, output, Overwrite: true);
            void Data(int kib)
            {
                var bytes = new byte[kib * 1024];
                new Random(1777 + kib).NextBytes(bytes);
                File.WriteAllBytes(payload, bytes);
                File.SetLastWriteTime(payload, new DateTime(2025, 11, 15, 10, 30, 0));
            }
            (GameIndex Info, SectorLocation[] Map) Verify(DvdDataReplacementRequest options, bool dense = false)
            {
                var log = new List<string>();
                DvdDataReplacement.Pack(options, log.Add);
                using var iso = File.OpenRead(output);
                var g = DiscLayout.FromImage(iso);
                var map = g.ReadMap((lba, buffer, size) =>
                {
                    iso.Position = lba * 2048L;
                    iso.ReadExactly(buffer, 0, size);
                });
                if (!g.Sliding || (1 << g.AlignmentShift) != options.OffsetAlignment ||
                    map.Any(x => x.ByteOffset % options.OffsetAlignment != 0 || x.Lba < g.Table.InnerEnd ||
                        x.Lba >= g.Table.OuterStart || (!options.CrossSector && x.LogicalOffset % g.FragmentBytes != 0)) ||
                    g.EncodedBytes > g.PackedBytes || g.PackedBytes < 5)
                    throw new Exception("Bad alignment, placement or compression.");
                if (dense)
                {
                    var crosses = map.Where(x => x.LogicalOffset % g.FragmentBytes != 0).Select(x => x.Lba).ToHashSet();
                    if (g.Length * 2 < iso.Length || !crosses.Any(lba => crosses.Contains(lba + 1)))
                        throw new Exception("Missing overlapping windows above 50% fill.");
                    string permutation = log.Last(x => x.StartsWith("Dense permutation:"));
                    Console.WriteLine($"DENSE {options.FragmentBytes} {g.Length} bytes, {crosses.Count} crossings. {permutation}");
                }
                DvdOptimizationTests.VerifyRead(iso, g, options.GroupingPercent);
                return (g, map);
            }

            // Compare identical ZIP lengths against WGD5, including a SHA-256
            // trailer per copy. Whole-sector allocation is reported separately.
            var samples = new List<(long Old, long Raw, long Encoded)>();
            foreach (int kib in new[] { 512, 1536 })
            {
                Data(kib);
                foreach (var mode in new[] { DvdDataPlacement.Texture, DvdDataPlacement.Random })
                foreach (int group in new[] { 0, 50, 100 })
                {
                    var (g, _) = Verify(request with { Placement = mode, GroupingPercent = group });
                    long old = g.FragmentCount * 8L + 32, raw = g.PackedBytes + 32, actual = g.EncodedBytes + 32;
                    samples.Add((old, raw, actual));
                    Console.WriteLine($"SAMPLE,{kib},{mode},{group},{g.Length},{old},{raw},{actual}");
                }
            }
            Console.WriteLine($"MEAN old={samples.Average(x=>x.Old):F1} packed={samples.Average(x=>x.Raw):F1} encoded={samples.Average(x=>x.Encoded):F1}");
            foreach (int q in new[] { 1, 2, 4, 8, 16, 32, 64, 128 })
            {
                var (g, _) = Verify(request with { OffsetAlignment = q });
                Console.WriteLine($"PRECISION,{q},{g.PackedBytes + 32},{g.EncodedBytes + 32}");
            }
            Data(3456);
            var heavy = request with { TableLocation = DvdAddressTableLocation.Mirrored, WorkerCount = 4 };
            var multi = Verify(heavy, true);
            var serial = Verify(heavy with { ParallelMatching = false }, true);
            if (!multi.Map.SequenceEqual(serial.Map)) throw new Exception("Parallel dense layout changed.");
            Verify(heavy with { FragmentBytes = 1500, UseTrackGeometry = false, TableCompression = DvdTableCompression.Optimal }, true);
            Data(128);
            Verify(request with { FragmentBytes = 1, TableCompression = DvdTableCompression.Packed });
            Verify(request with { FragmentBytes = 97, OffsetAlignment = 64, TableCompression = DvdTableCompression.Optimal });
            Verify(request with { FragmentBytes = 1, OffsetAlignment = 2, CrossSector = false });
            Verify(request with { FragmentBytes = 2048, OffsetAlignment = 2048, CrossSector = false });
            Verify(request with { FragmentBytes = 97, OffsetAlignment = 64, Placement = DvdDataPlacement.Random,
                TableCompression = DvdTableCompression.Packed, TableLocation = DvdAddressTableLocation.Split, CrossSector = false });
            Console.WriteLine("dvd-sliding: passed");
        }
        finally { dir.Delete(true); }
    }
}
