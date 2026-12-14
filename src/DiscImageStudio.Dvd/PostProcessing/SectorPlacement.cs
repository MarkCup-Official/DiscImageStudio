using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static partial class SectorPlacement
{
    const int Sector = 2048, Block = 16, Grid = 48, Candidates = 24;
    private static uint[] SelectStarts(Stream source, Stream package, GameIndex info, bool[] eligible,
        int available, int[] sizes, DvdDataReplacementRequest request, int workers, Action<string> status,
        CancellationToken cancel, PostProcessProgress progress)
    {
        bool matchTexture = request.Placement == DvdDataPlacement.Texture;
        int grouping = request.GroupingPercent;
        var locations = new uint[sizes.Length];
        int required = (int)Math.Round(locations.Length * grouping / 100.0);
        var grouped = required == 0 ? null : ChooseGroups(eligible, (int)info.Carrier, (int)info.Table.OuterStart,
            info.SectorsPerUnit, required, grouping, matchTexture ? new Random(14273) : Random.Shared, cancel);
        if (matchTexture)
            MatchTextures(source, package, info, locations, eligible, available, grouped, required, status, cancel, progress,
                workers, sizes, request.UseTrackGeometry);
        else
        {
            status("Selecting random drawing sectors...");
            progress.Report("random", "Selecting random drawing sectors…", 0.12, 0.2);
            var pool = new uint[available - required];
            int count = 0, fixedCount = 0;
            for (uint lba = info.Carrier; lba < eligible.Length; lba++)
                if (eligible[lba])
                {
                    if (grouped?[lba] == true) locations[fixedCount++] = lba;
                    else pool[count++] = lba;
                }

            // A partial Fisher–Yates shuffle samples uniformly without replacement.
            for (int i = 0; i < locations.Length - required; i++)
            {
                cancel.ThrowIfCancellationRequested();
                int choice = Random.Shared.Next(i, pool.Length);
                locations[required + i] = pool[choice];
                pool[choice] = pool[i];
                progress.Report("random", "Selecting random drawing sectors…", 0.12, 0.2, required + i + 1, locations.Length);
            }
            if (required != 0) Random.Shared.Shuffle(locations);
        }
        return locations;
    }

    // Select a quota of *physical* units, never bridging a hole in the eligibility
    // map. Shuffle equally sized runs so groups remain distributed over the artwork.
    internal static bool[] ChooseGroups(bool[] eligible, int first, int end, int stride,
        int required, int percent, Random random, CancellationToken cancel)
    {
        int width = Math.Min(required, 2 + 254 * percent * percent / 10000);
        var runs = new List<(int Start, int Count)>();
        for (int at = first; at < end;)
        {
            cancel.ThrowIfCancellationRequested();
            if (!eligible[at]) { at += stride; continue; }
            int start = at;
            while (at < end && eligible[at] && at - start < width * stride) at += stride;
            runs.Add((start, (at - start) / stride));
        }
        var chunks = runs.ToArray();
        random.Shuffle(chunks);
        var grouped = new bool[eligible.Length];
        foreach (var run in chunks.OrderByDescending(x => x.Count))
        {
            cancel.ThrowIfCancellationRequested();
            int count = Math.Min(required, run.Count);
            int start = run.Start + random.Next(run.Count - count + 1) * stride;
            for (int i = 0; i < count; i++)
                grouped[start + i * stride] = true;
            if ((required -= count) == 0) break;
        }
        if (required != 0) throw new InvalidDataException("Insufficient eligible units for grouping.");
        return grouped;
    }

    internal static void MatchTextures(Stream source, Stream package, GameIndex info,
        uint[] locations, bool[] eligible, int available, bool[]? grouped, int required, Action<string> status,
        CancellationToken cancel, PostProcessProgress progress, int workers = -1, int[]? sizes = null, bool useGeometry = true)
    {
        const int unitsPerBlock = Block;
        const int cellCount = Grid * Grid;
        var cells = new List<uint>?[grouped == null ? cellCount : 2 * cellCount];
        int dispersed = locations.Length - required;
        var descriptions = new ulong[info.Sectors];
        var spiral = new SpiralMap(info);
        var poolRandom = new Random(9137);
        var block = new byte[Block * Sector];
        var order = new int[unitsPerBlock];
        double sectorLength = 38688.0 * info.BitNm * 1e-6;
        int poolSize = 0;
        status("Scanning drawing textures...");
        progress.Report("scan", "Scanning drawing sectors…", 0.12, 0.42);
        source.Position = info.Carrier * 2048L;
        for (uint start = info.Carrier / Block * Block; start < info.Sectors; start += Block)
        {
            cancel.ThrowIfCancellationRequested();
            int count = 0, selected = 0;
            for (int i = 0; i < unitsPerBlock; i++)
            {
                int at = (int)start + i;
                if (grouped?[at] == true) selected |= 1 << i;
                else if (dispersed != 0 && eligible[at]) order[count++] = i;
            }
            if (count == 0 && selected == 0)
                continue;
            if (source.Position != start * (long)Sector)
                source.Position = start * (long)Sector;
            WhiteCodec.ReadFully(source, block, block.Length);
            // Round up each block's proportional share, even when zones leave only one slot.
            int remaining = available - required;
            int perBlock = count == 0 ? 0 : Math.Min(count, Math.Max(4,
                (int)(((long)dispersed * count + remaining - 1) / remaining) + 2));
            for (int i = 0; i < perBlock; i++)
            {
                int j = poolRandom.Next(i, count);
                int position = order[j];
                order[j] = order[i];
                order[i] = position;
                selected |= 1 << position;
            }

            for (int i = 0; i < unitsPerBlock; i++)
            {
                if ((selected & (1 << i)) == 0)
                    continue;
                int sector = i;
                uint lba = start + (uint)sector;
                int cell = useGeometry ? spiral.Pixel((lba + 0.5) * sectorLength, Grid)
                    : (int)(lba * (long)cellCount / info.Sectors);
                if (grouped?[lba] == true) cell += cellCount;
                (cells[cell] ??= []).Add(lba);
                byte[] mask = WhiteCodec.Mask(lba + info.Psn);
                DrawingTexture.Protect(block, sector * Sector, mask, info.Protection);
                descriptions[lba] = Describe(block, sector * Sector, mask, info.Rgbk);
                poolSize++;
            }
            progress.Report("scan", "Scanning drawing sectors…", 0.12, 0.42,
                start + Block - info.Carrier, info.Sectors - info.Carrier);
        }

        if (poolSize < locations.Length)
            throw new IOException("Too few eligible drawing sectors.");
        // Keep texture-matched fragments spread across the drawing.
        var schedule = new int[locations.Length];
        long slots = 0;
        int scheduled = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i] is not { } cell)
                continue;
            // A separate schedule for reserved groups ensures every selected
            // address is used, still matching textures within those groups.
            slots += cell.Count;
            int limit = i >= cellCount ? scheduled + cell.Count
                : (int)(slots * dispersed / (poolSize - required));
            while (scheduled < limit)
                schedule[scheduled++] = i;
        }

        var chooser = new Random(5731);
        for (int i = schedule.Length - 1; i > 0; i--)
        {
            int j = chooser.Next(i + 1), v = schedule[i];
            schedule[i] = schedule[j];
            schedule[j] = v;
        }

        status("Matching file fragments to drawing sectors...");
        progress.Report("match", "Matching file fragments to drawing sectors…", 0.42, 0.7);
        // Draw candidates in the original order. Only the size of a cell
        // affects the random sequence, so separate cells can then be scored
        // concurrently, preserving the serial pick order within each cell.
        const int batch = 2048;
        var payload = new byte[Math.Min(batch, schedule.Length) * Sector];
        var picks = new int[batch * Candidates];
        var jobs = new List<int>?[cells.Length];
        var active = new List<int>();
        var masks = new byte[16][];
        for (int phase = 0; phase < masks.Length; phase++)
            masks[phase] = WhiteCodec.Mask((uint)phase * 16);
        var parallel = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = workers };
        long totalScore = 0;
        package.Position = 0;
        int first = 0;
        void ScoreCell(int id)
        {
            Span<ulong> byPhase = stackalloc ulong[16];
            List<uint> cell = cells[id]!;
            long subtotal = 0;
            foreach (int j in jobs[id]!)
            {
                cancel.ThrowIfCancellationRequested();
                int choice = 0, best = int.MaxValue, ready = 0;
                int samples = Math.Min(Candidates, cell.Count);
                for (int sample = 0; sample < samples; sample++)
                {
                    int slot = picks[j * Candidates + sample];
                    uint lba = cell[slot];
                    int phase = (int)(((lba + info.Psn) >> 4) & 15);
                    if ((ready & (1 << phase)) == 0)
                    {
                        byPhase[phase] = Describe(payload, j * Sector, masks[phase], info.Rgbk, samplePayload: true);
                        ready |= 1 << phase;
                    }

                    int score;
                    if (info.Rgbk)
                    {
                        score = RgbkTextureResponse.Distance(descriptions[lba], byPhase[phase]);
                    }
                    else
                        score = DrawingTexture.Distance(byPhase[phase], descriptions[lba]);
                    if (score < best)
                    {
                        best = score;
                        choice = slot;
                    }
                }

                uint selected = cell[choice];
                cell[choice] = cell[cell.Count - 1];
                cell.RemoveAt(cell.Count - 1);
                locations[first + j] = selected;
                subtotal += best;
            }
            Interlocked.Add(ref totalScore, subtotal);
            jobs[id]!.Clear();
        }

        for (; first < schedule.Length; first += batch)
        {
            int size = Math.Min(batch, schedule.Length - first);
            active.Clear();
            for (int j = 0; j < size; j++)
            {
                cancel.ThrowIfCancellationRequested();
                int offset = j * Sector;
                int bytes = Math.Min(Sector, sizes?[first + j] ?? (int)Math.Min(Sector, info.Length - package.Position));
                package.ReadExactly(payload, offset, bytes);
                if (sizes != null) package.Position += sizes[first + j] - bytes;
                if (info.UsesSubsectors)
                {
                    for (int p = bytes; p < Sector; p++)
                        payload[offset + p] = payload[offset + p % bytes];
                }
                else
                    Array.Clear(payload, offset + bytes, Sector - bytes);
                int id = schedule[first + j];
                var queue = jobs[id] ??= [];
                if (queue.Count == 0) active.Add(id);
                int count = cells[id]!.Count - queue.Count;
                queue.Add(j);
                for (int k = 0; k < Math.Min(count, Candidates); k++)
                    picks[j * Candidates + k] = chooser.Next(count);
            }
            if (workers == 1 || size < 24)
                foreach (int id in active) ScoreCell(id);
            else
                Parallel.ForEach(active, parallel, ScoreCell);
            progress.Report("match", "Matching file fragments to drawing sectors…", 0.42, 0.7, first + size, schedule.Length);
        }

        string metric = info.Rgbk ? "RGBK area-response distance" : "texture distance";
        status($"Mean {metric}: {(double)totalScore / locations.Length:F2}.");
    }

    private static ulong Describe(byte[] data, int offset, byte[] mask, bool rgbk, bool samplePayload = false)
        => rgbk ? RgbkTextureResponse.Describe(data, offset, mask, samplePayload)
            : DrawingTexture.Describe(data, offset, mask);

}
