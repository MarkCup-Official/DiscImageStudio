using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using DiscImageStudio.Dvd.PostProcessing;

internal static class DvdOptimizationTests
{
    internal static void Reads()
    {
        var policy = new ReadPolicy(true);
        SectorLocation[] map = [new(10, 1), new(12, 0), new(23, 3), new(24, 2), new(600, 4)];
        if (policy.End(map, 0, 1) != 4)
            throw new Exception("Read planner did not bridge small gaps and seek past the large gap.");
        for (int i = 0; i < 40; i++)
        {
            policy.Observe(128, 0.032, false);
            policy.Observe(1, 0.05025, true);
        }
        if (Math.Abs(policy.BreakEvenGap - 200) > 1)
            throw new Exception("Unexpected read-ahead threshold for 4000 sectors/s and 50 ms seeks.");
        for (int i = 0; i < 40; i++) policy.Observe(1, 0.00035, true);
        if (policy.End(map, 0, 1) != 1) throw new Exception("Fast seeks did not shrink the prefetch window.");
        var eta = new SetupTimeEstimate();
        if (eta.Remaining(0, 0) != null || eta.Remaining(5, 25) != "预计剩余 00:15" || eta.Remaining(20, 100) != null)
            throw new Exception("Invalid Setup remaining time.");

        var g = new GameIndex { Length = map.Length * 2048 - 37 };
        var data = new byte[601 * 2048];
        new Random(338).NextBytes(data);
        int calls = 0, bad = -1;
        void Read(uint lba, byte[] buffer, int offset, int count, CancellationToken token)
        {
            calls++;
            token.ThrowIfCancellationRequested();
            if (lba <= bad && bad < lba + count / 2048)
                throw new IOException("Uncorrectable sector");
            Buffer.BlockCopy(data, (int)lba * 2048, buffer, offset, count);
        }

        using var output = new MemoryStream();
        AdaptiveRead.Recover(g, map, Read, true, output, _ => { }, default);
        if (calls != 2) throw new Exception("Expected two drive reads for five addresses.");
        byte[] result = output.ToArray();
        foreach (var x in map)
        {
            int count = Math.Min(2048, result.Length - x.Ordinal * 2048);
            if (!result.AsSpan(x.Ordinal * 2048, count).SequenceEqual(data.AsSpan((int)x.Lba * 2048, count)))
                throw new Exception("Wrong data in reconstructed archive.");
        }
        bad = 11;
        using var restored = new MemoryStream();
        AdaptiveRead.Recover(g, map, Read, true, restored, _ => { }, default);
        if (!restored.ToArray().SequenceEqual(result)) throw new Exception("An unreadable gap corrupted the output.");
        bad = 12;
        try
        {
            AdaptiveRead.Recover(g, map, Read, true, output, _ => { }, default);
            throw new Exception("Skipped an unreadable required sector.");
        }
        catch (IOException ex) when (ex.Message == "Uncorrectable sector") { }

        // A full queue must not deadlock when cancellation or disk failure
        // arrives while the producer and decoder are both waiting.
        var many = Enumerable.Range(0, 500).Select(i => new SectorLocation((uint)(i * 1500), i)).ToArray();
        g.Length = many.Length * 2048;
        using var cts = new CancellationTokenSource();
        try
        {
            AdaptiveRead.Recover(g, many, (_, _, _, _, _) => { }, true, output, _ => cts.Cancel(), cts.Token);
            throw new Exception("Pipeline ignored cancellation.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        try
        {
            AdaptiveRead.Recover(g, many, (_, _, _, _, _) => { }, true, output, _ => throw new IOException("disk full"), default);
            throw new Exception("Pipeline lost a writer error.");
        }
        catch (IOException ex) when (ex.Message == "disk full") { }
        Console.WriteLine("dvd-adaptive-read: gap recovery, failed sectors, seek learning, ETA and queue shutdown passed");
    }

    internal static void VerifyRead(FileStream iso, GameIndex info, int grouping)
    {
        var map = info.ReadMap((lba, bytes, count) =>
        {
            iso.Position = lba * 2048L;
            iso.ReadExactly(bytes, 0, count);
        });
        int runs = 1;
        for (int i = 1; i < map.Length; i++)
            if (map[i].Lba > map[i - 1].Lba + info.SectorsPerUnit) runs++;
        using var package = new MemoryStream();
        int reads = 0;
        double last = 0;
        long lastEnd = 0;
        AdaptiveRead.Recover(info, map, (lba, bytes, offset, count, _) =>
        {
            if (lba * 2048L < lastEnd) throw new InvalidOperationException("Read a physical sector twice.");
            lastEnd = lba * 2048L + count;
            reads++;
            iso.Position = lba * 2048L;
            iso.ReadExactly(bytes, offset, count);
        }, true, package, value =>
        {
            if (value < last) throw new Exception("Progress moved backwards.");
            last = value;
        }, default);
        package.Position = 0;
        if (!SHA256.HashData(package).SequenceEqual(info.Hash) || last != 80)
            throw new Exception("Pipelined read-back did not recover the archive.");
        if (grouping == 100 && runs >= map.Length / 2)
            throw new Exception("Physical grouping did not preserve contiguous runs.");
        Console.WriteLine($"dvd-grouping: {grouping}% / {map.Length} units / {runs} physical runs / {reads} read calls");
    }

    internal static void CompareWorkers(string path, int count)
    {
        using var input = File.OpenRead(path);
        var info = DiscPack.Geometry(path, input.Length);
        info.UsesSectors = info.CrossSector = info.Sliding = true;
        info.FragmentBytes = 128;
        info.Carrier = 64;
        info.Length = count * (long)info.SectorDataBytes - 17;
        int available = Math.Min(((int)info.Sectors - 64) / 2, count * 2);
        var eligible = new bool[info.Sectors];
        for (int i = 0; i < available; i++) eligible[64 + i * 2] = eligible[65 + i * 2] = true;
        var drawing = new byte[(64 + available * 2) * 2048];
        input.ReadExactly(drawing);
        var payload = new byte[info.Length];
        new Random(862).NextBytes(payload);

        var timings = new List<(int Workers, double Elapsed)>();
        SlidingCodec.Row[] Run(int parallelism)
        {
            var locations = new uint[count];
            var watch = Stopwatch.StartNew();
            using var source = new MemoryStream(drawing);
            using var archive = new MemoryStream(payload);
            SectorPlacement.MatchTextures(source, archive, info, locations, eligible, available * 2, null, 0,
                _ => { }, default, new PostProcessProgress(null), parallelism);
            var map = locations.Select((lba, ordinal) => new SlidingCodec.Row(lba, ordinal * 2048L,
                ordinal == count - 1 ? 2031 : 2048, 0, 0, 0)).OrderBy(x => x.Lba).ToArray();
            var space = new SectorPlacement.WindowSpace(info, eligible, map);
            space.Initialize(false);
            var matched = watch.Elapsed;
            var result = SectorPlacement.RefineWindows(source, archive, space, new(path, "", ""), parallelism,
                _ => { }, default, new PostProcessProgress(null));
            space.Validate();
            watch.Stop();
            timings.Add((parallelism, watch.Elapsed.TotalMilliseconds));
            if (result.Before < result.After || !double.IsFinite(result.After) || result.Passes is < 1 or > 12)
                throw new Exception("Texture refinement increased the macro error.");
            Console.WriteLine($"dvd-rgbk: {count} units, {parallelism} worker(s), match={matched.TotalMilliseconds:F0} ms, " +
                $"total={watch.Elapsed.TotalMilliseconds:F0} ms, score {result.Before:F3} -> {result.After:F3}, " +
                $"{result.Passes} passes, {result.Changes} changes");
            return map;
        }
        int workers = Math.Max(2, Environment.ProcessorCount);
        var serial = Run(1);
        void Check(int threads)
        {
            if (!serial.SequenceEqual(Run(threads)))
                throw new Exception("Thread count changed the texture layout.");
        }
        Check(workers);
        if (count >= 4096)
        {
            // Exclude cold JIT/initialization costs. Alternate run order and
            // report medians only, never fail on a busy machine's timing.
            timings.Clear();
            for (int i = 0; i < 3; i++)
            {
                Check(i % 2 == 0 ? workers : 1);
                Check(i % 2 == 0 ? 1 : workers);
            }
            double Median(int threads) => timings.Where(t => t.Workers == threads).Select(t => t.Elapsed).Order().ElementAt(1);
            Console.WriteLine($"Warmed in-memory matching + refinement median: 1 worker {Median(1):F1} ms, " +
                $"{workers} workers {Median(workers):F1} ms.");
        }
    }
}
