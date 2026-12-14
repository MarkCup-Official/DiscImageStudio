using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiscImageStudio.Dvd.PostProcessing;

/// <summary>One model per recovery. Timing samples are taken around physical I/O only,
/// excluding backpressure, reconstruction, progress callbacks and disk writes.</summary>
internal sealed class ReadPolicy
{
    internal const int MaxSectors = 1024;
    internal double SectorsPerSecond { get; private set; }
    internal double SeekSeconds { get; private set; }
    internal int BreakEvenGap => (int)Math.Min(MaxSectors - 1, SectorsPerSecond * SeekSeconds);
    private bool measuredSpeed, measuredSeek;

    internal ReadPolicy(bool optical)
    {
        SectorsPerSecond = optical ? 3072 : 50000;
        SeekSeconds = optical ? 0.035 : 0.00025;
    }

    internal void Observe(int sectors, double seconds, bool jumped)
    {
        if (seconds <= 0 || sectors <= 0) return;
        if (jumped)
        {
            double additional = Math.Min(1, Math.Max(0, seconds - sectors / SectorsPerSecond));
            SeekSeconds += (additional - SeekSeconds) * (measuredSeek ? 0.2 : 0.6);
            measuredSeek = true;
        }
        else if (sectors >= 4)
        {
            double speed = Math.Max(32, Math.Min(2000000, sectors / seconds));
            SectorsPerSecond += (speed - SectorsPerSecond) * (measuredSpeed ? 0.18 : 0.8);
            measuredSpeed = true;
        }
    }

    internal int End(SectorLocation[] map, int first, int unit)
    {
        int last = Math.Min(first + 63, map.Length - 1);
        int distinct = 1;
        for (int i = first + 1; i <= last; i++)
            if (map[i].Lba != map[i - 1].Lba) distinct++;
        double density = distinct * (double)unit / (map[last].Lba - map[first].Lba + unit);
        int gap = BreakEvenGap;
        // Dense regions amortize larger buffers. Sparse regions resample the drive
        // sooner, but always leave room to bridge one economical gap.
        int window = (int)Math.Min(MaxSectors, Math.Max(64 + gap, SectorsPerSecond * (0.08 + 0.24 * density)));
        int end = first + 1;
        while (end < map.Length && (long)map[end].Lba - map[end - 1].Lba - unit <= gap
            && map[end].Lba + unit - map[first].Lba <= window)
            end++;
        return end;
    }
}

internal static class AdaptiveRead
{
    private const int Sector = WhiteCodec.Sector;
    internal delegate void ReadAt(uint lba, byte[] buffer, int offset, int bytes, CancellationToken cancel);

    private sealed class Batch
    {
        internal readonly byte[] Raw = new byte[ReadPolicy.MaxSectors * Sector];
        internal readonly byte[] Recovered = new byte[ReadPolicy.MaxSectors * Sector];
        internal int First, End;
    }

    /// <summary>One producer owns the drive, one decoder owns the filled buffer,
    /// and one writer owns the output stream. No per-sector tasks or concurrent seeks.</summary>
    internal static void Recover(GameIndex info, SectorLocation[] map, ReadAt read, bool optical,
        Stream package, Action<double> progress, CancellationToken cancel)
    {
        package.SetLength(info.Length);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        CancellationToken token = stop.Token;
        using var free = new BlockingCollection<Batch>(4);
        using var filled = new BlockingCollection<Batch>(4);
        using var decoded = new BlockingCollection<Batch>(4);
        for (int i = 0; i < 4; i++) free.Add(new Batch());
        ExceptionDispatchInfo? failure = null;

        void Stage(Action action)
        {
            try { action(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                stop.Cancel();
            }
        }

        void Produce()
        {
            var policy = new ReadPolicy(optical);
            uint? previousEnd = null;
            int unit = info.SectorsPerUnit;
            for (int first = 0; first < map.Length;)
            {
                Batch batch = free.Take(token);
                batch.First = first;
                batch.End = policy.End(map, first, unit);
                uint start = map[first].Lba;
                int sectors = (int)(map[batch.End - 1].Lba - start) + unit;
                bool jumped = previousEnd.HasValue && previousEnd != start;
                try
                {
                    // Isolate the initial seek from the sustained part of a long read.
                    int prefix = previousEnd != start && sectors > 64 ? 64 : sectors;
                    long begin = Stopwatch.GetTimestamp();
                    read(start, batch.Raw, 0, prefix * Sector, token);
                    double elapsed = SecondsSince(begin);
                    if (prefix < sectors)
                    {
                        begin = Stopwatch.GetTimestamp();
                        read(start + (uint)prefix, batch.Raw, prefix * Sector, (sectors - prefix) * Sector, token);
                        policy.Observe(sectors - prefix, SecondsSince(begin), false);
                    }
                    if (previousEnd.HasValue)
                        policy.Observe(prefix, elapsed, jumped);
                    previousEnd = start + (uint)sectors;
                }
                catch (Exception ex) when (ReadFailure(ex))
                {
                    token.ThrowIfCancellationRequested();
                    Retry(map, first, batch.End, start, unit, batch.Raw, read, token);
                    previousEnd = null; // failed spans are not speed samples
                }
                first = batch.End;
                filled.Add(batch, token);
            }
            filled.CompleteAdding();
        }

#if !SETUP
        int stride = info.SectorDataBytes;
#endif
        void Decode()
        {
            foreach (Batch batch in filled.GetConsumingEnumerable(token))
            {
                int cursor = 0;
                for (int i = batch.First; i < batch.End; i++)
                {
                    token.ThrowIfCancellationRequested();
                    SectorLocation item = map[i];
                    int from = (int)(item.Lba - map[batch.First].Lba) * Sector;
#if !SETUP
                    if (info.Sliding)
#endif
                    {
                        int src = from + item.ByteOffset;
                        if (info.Step == info.FragmentBytes)
                            Buffer.BlockCopy(batch.Raw, src, batch.Recovered, cursor, item.ByteCount);
                        else
                            for (int p = 0; p < item.ByteCount; p += info.FragmentBytes, src += info.Step)
                                Buffer.BlockCopy(batch.Raw, src, batch.Recovered, cursor + p,
                                    Math.Min(info.FragmentBytes, item.ByteCount - p));
                        cursor += item.ByteCount;
#if !SETUP
                        continue;
#endif
                    }
#if !SETUP
                    int to = (i - batch.First) * stride;
                    int count = (int)Math.Min(stride, info.Length - (long)item.Ordinal * stride);
                    if (info.UsesSubsectors)
                    {
                        var layout = new SectorFragmentLayout(info.FragmentBytes, item.LayoutSeed, info.CrossSector);
                        for (int pos = 0; pos < count; pos += info.FragmentBytes)
                            Buffer.BlockCopy(batch.Raw, from + layout.Offset(pos / info.FragmentBytes),
                                batch.Recovered, to + pos, Math.Min(info.FragmentBytes, count - pos));
                    }
                    else
                        Buffer.BlockCopy(batch.Raw, from, batch.Recovered, to, count);
#endif
                }
                decoded.Add(batch, token);
            }
            decoded.CompleteAdding();
        }

        void Write()
        {
            long done = 0;
            foreach (Batch batch in decoded.GetConsumingEnumerable(token))
            {
                int cursor = 0;
                for (int i = batch.First; i < batch.End;)
                {
                    token.ThrowIfCancellationRequested();
                    int end = i + 1;
                    long offset;
                    int count;
#if !SETUP
                    if (!info.Sliding)
                    {
                        while (end < batch.End && map[end].Ordinal == map[end - 1].Ordinal + 1) end++;
                        offset = (long)map[i].Ordinal * stride;
                        count = (int)Math.Min((end - i) * stride, info.Length - offset);
                    }
                    else
#endif
                    {
                        offset = map[i].LogicalOffset;
                        count = map[i].ByteCount;
                        while (end < batch.End && map[end].LogicalOffset == offset + count)
                            count += map[end++].ByteCount;
                    }
                    if (package.Position != offset) package.Position = offset;
                    package.Write(batch.Recovered, cursor, count);
                    cursor += count;
                    done += count;
                    i = end;
                }
                progress(80.0 * done / info.Length);
                free.Add(batch, token);
            }
        }

        Task Start(Action action) => Task.Factory.StartNew(() => Stage(action), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task producer = Start(Produce);
        Task decoder = Start(Decode);
        Stage(Write);
        Task.WaitAll(producer, decoder);
        cancel.ThrowIfCancellationRequested();
        failure?.Throw();
    }

    private static double SecondsSince(long start) => (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
    private static bool ReadFailure(Exception ex) => ex is IOException or Win32Exception;

    // Bisect the address entries, not the raw span. A bad sector in a gap
    // disappears from both children. A required sector may never be skipped.
    private static void Retry(SectorLocation[] map, int first, int end, uint origin, int unit,
        byte[] buffer, ReadAt read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (map[first].Lba == map[end - 1].Lba)
        {
            for (uint lba = map[first].Lba; lba < map[first].Lba + unit; lba++)
                read(lba, buffer, (int)(lba - origin) * Sector, Sector, token);
            return;
        }
        int mid = first + (end - first) / 2;
        while (mid > first && map[mid - 1].Lba == map[mid].Lba) mid--;
        if (mid == first)
            while (map[mid].Lba == map[first].Lba) mid++;
        ReadHalf(first, mid);
        ReadHalf(mid, end);

        void ReadHalf(int a, int b)
        {
            token.ThrowIfCancellationRequested();
            uint start = map[a].Lba;
            int sectors = (int)(map[b - 1].Lba - start) + unit;
            try { read(start, buffer, (int)(start - origin) * Sector, sectors * Sector, token); }
            catch (Exception ex) when (ReadFailure(ex))
            {
                Retry(map, a, b, origin, unit, buffer, read, token);
            }
        }
    }
}
