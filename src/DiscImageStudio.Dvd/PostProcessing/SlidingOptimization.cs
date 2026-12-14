using System.Numerics;
using Row = DiscImageStudio.Dvd.PostProcessing.SlidingCodec.Row;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static partial class SectorPlacement
{
    private const int WindowBatch = 512;

    // Read physically ordered windows in bounded batches. Share the same
    // source bytes between adjacent windows, including the last sector of a slab.
    private static void ScoreBatches(Stream source, Stream package, WindowSpace space, int workers,
        CancellationToken token, Action<int, byte[], byte[], int> score, Action<int>? report = null)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
        byte[] data = new byte[WindowBatch * 2 * Sector], drawing = new byte[data.Length];
        byte[] slab = new byte[513 * Sector];
        int slabStart = -512;
        for (int first = 0; first < space.Rows.Length; first += WindowBatch)
        {
            int size = Math.Min(WindowBatch, space.Rows.Length - first);
            for (int j = 0; j < size; j++)
            {
                token.ThrowIfCancellationRequested();
                Row row = space.Rows[first + j];
                int lba = (int)row.Lba, offset = j * 2 * Sector;
                if (lba >= slabStart + 512)
                {
                    slabStart = lba / 512 * 512;
                    source.Position = slabStart * (long)Sector;
                    source.ReadExactly(slab, 0, (int)Math.Min(slab.Length, source.Length - source.Position));
                }
                Buffer.BlockCopy(slab, (lba - slabStart) * Sector, drawing, offset, Sector * 2);
                package.Position = row.Logical;
                package.ReadExactly(data, offset, row.Length);
                if (row.Length < Sector)
                    for (int p = row.Length; p < Sector; p++)
                        data[offset + p] = data[offset + p % row.Length];
            }
            void Evaluate(int j) => score(first + j, drawing, data, j * 2 * Sector);
            if (workers == 1 || size < 16)
                for (int j = 0; j < size; j++) { token.ThrowIfCancellationRequested(); Evaluate(j); }
            else
                Parallel.For(0, size, options, Evaluate);
            report?.Invoke(first + size);
        }
    }

    // High fill: treat the payload groups as a fixed palette. Equal byte counts
    // and scrambling phases can be permuted without changing the occupied space
    // or invalidating the measured response of a group.
    private static void ReorderDense(Stream source, Stream package, WindowSpace space, int workers,
        CancellationToken token, Action<string> status)
    {
        Row[] rows = space.Rows;
        var g = space.Info;
        var target = new ulong[rows.Length];
        var actual = new ulong[rows.Length];
        ScoreBatches(source, package, space, workers, token, (i, drawing, data, offset) =>
        {
            byte[] mask = WhiteCodec.Mask(rows[i].Lba + g.Psn);
            target[i] = Describe(drawing, offset, mask, g.Rgbk);
            actual[i] = Describe(data, offset, mask, g.Rgbk, samplePayload: true);
        });
        int Key(ulong description)
        {
            int light = 0, a = 0, b = 0;
            for (int i = 0; i < 4; i++)
            {
                if (g.Rgbk)
                {
                    int r = (int)(description & 31), green = (int)(description >> 5 & 31), blue = (int)(description >> 10 & 31);
                    light += 3 * r + 6 * green + blue;
                    a += r - green;
                    b += blue - green;
                    description >>= 15;
                }
                else
                {
                    light += (int)(description & 255);
                    a += (int)(description >> 8 & 255);
                    description >>= 16;
                }
            }
            return ((light * 2048 + a) * 256) + b;
        }
        int Distance(int pos, int item) => g.Rgbk
            ? RgbkTextureResponse.Distance(target[pos], actual[item])
            : DrawingTexture.Distance(target[pos], actual[item]);
        long before = 0, after = 0;
        foreach (var set in Enumerable.Range(0, rows.Length).GroupBy(i => (rows[i].Length, Phase: ((rows[i].Lba + g.Psn) >> 4) & 15)))
        {
            token.ThrowIfCancellationRequested();
            var positions = set.OrderBy(i => Key(target[i])).ToArray();
            var items = set.OrderBy(i => Key(actual[i])).ToArray();
            long initial = 0, sorted = 0;
            for (int i = 0; i < items.Length; i++)
            {
                initial += Distance(positions[i], positions[i]);
                sorted += Distance(positions[i], items[i]);
            }
            if (initial < sorted) Array.Copy(positions, items, items.Length);
            for (int step = 8; step > 0; step /= 2)
                for (int i = 0; i + step < items.Length; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    int j = i + step, p = positions[i], q = positions[j], x = items[i], y = items[j];
                    if (Distance(p, y) + Distance(q, x) < Distance(p, x) + Distance(q, y))
                        (items[i], items[j]) = (y, x);
                }
            long[] offsets = items.Select(i => rows[i].Logical).ToArray();
            before += initial;
            for (int i = 0; i < items.Length; i++)
            {
                after += Distance(positions[i], items[i]);
                rows[positions[i]] = rows[positions[i]] with { Logical = offsets[i] };
            }
        }
        status($"Dense permutation: {before:N0} -> {after:N0}.");
    }

    private readonly record struct Variant(Row Row, Vector3 Here, Vector3 Next, float Cost);
    private sealed class WindowScratch
    {
        internal readonly byte[] Edited = new byte[2 * Sector];
        internal readonly float[] Prefix = new float[2 * Sector + 1];
        internal readonly Vector3[] Before = new Vector3[DrawingTexture.Frames * 2];
    }

    // For a split after k fragments, all legal start offsets are evaluated
    // by a running prefix minimum. This avoids a quadratic Cartesian product
    // of offsets. The two runs may be separated by arbitrary free bytes.
    private static Row SearchOffsets(Row row, int count, int step, int quantum, int low, int high,
        int split, float[] costs, float continuity)
    {
        int span = count * step, cut = split * step;
        float bestLeft = float.PositiveInfinity, best = float.PositiveInfinity;
        int first = low, left = low, right = low;
        for (int pos = low; pos <= high; pos += quantum)
        {
            float value = costs[pos + cut] - costs[pos] - continuity * pos;
            if (value < bestLeft) { bestLeft = value; left = pos; }
            float total = bestLeft + (costs[pos + span] - costs[pos + cut]) + continuity * pos;
            if (total < best) { best = total; first = left; right = pos; }
        }
        return row with { First = first, Split = split, Second = right + cut };
    }

    internal static Refinement RefineWindows(Stream source, Stream package, WindowSpace space,
        DvdDataReplacementRequest request, int workers, Action<string> status,
        CancellationToken cancel, PostProcessProgress progress)
    {
        var g = space.Info;
        Row[] rows = space.Rows;
        int frames = DrawingTexture.Frames, quantum = 1 << g.AlignmentShift;
        bool macro = request.RefineTexture && request.MacroIterations > 0;
        var originalCosts = new (Vector3 Here, Vector3 Next, float Cost)[rows.Length];
        var local = new Variant[rows.Length];
        var alternate = new Variant[rows.Length];
        using var temp = new ThreadLocal<WindowScratch>(() => new());
        void Evaluate(int index, byte[] drawing, byte[] data, int offset)
        {
            Row row = rows[index];
            int n = space.Blocks(row), low = space.Lower(index), high = space.Upper(index);
            var work = temp.Value!;
            int sectors = high + (n - 1) * g.Step + space.LastSize(row) > Sector ? 2 : 1;
            var prefix = work.Prefix;
            Vector3 target = Vector3.Zero;
            var mask = WhiteCodec.Mask(row.Lba + g.Psn);
            for (int frame = 0; frame < frames; frame += 2)
                target += SectorPreview.Sample(data, offset, mask, frame, g.Rgbk);
            target /= (frames + 1) / 2;
            for (int sector = 0; sector < sectors; sector++)
            {
                int at = sector * Sector;
                byte[] key = WhiteCodec.Mask(row.Lba + (uint)sector + g.Psn);
                for (int frame = 0; frame < frames; frame++)
                {
                    Vector3 original = SectorPreview.Sample(drawing, offset + at, key, frame, g.Rgbk);
                    work.Before[sector * frames + frame] = original;
                    Vector3 difference = target - original;
                    float light = Vector3.Dot(difference, new Vector3(0.2126f, 0.7152f, 0.0722f));
                    float price = difference.LengthSquared() + 2 * light * light;
                    int start = at + DrawingTexture.FrameStart[frame], end = at + DrawingTexture.FrameStart[frame + 1];
                    for (int i = start; i < end; i++) prefix[i + 1] = prefix[i] + price;
                }
            }
            // Padding after the last fragment is not payload.
            if (sectors == 1) Array.Fill(prefix, prefix[Sector], Sector + 1, Sector);
            float continuity = request.GroupingPercent / 100f * prefix[Sector] / Sector * 0.15f;
            Variant Measure(Row proposed)
            {
                byte[] edit = work.Edited;
                Buffer.BlockCopy(drawing, offset, edit, 0, sectors * Sector);
                for (int sector = 0; sector < sectors; sector++)
                    DrawingTexture.Protect(edit, sector * Sector, WhiteCodec.Mask(row.Lba + (uint)sector + g.Psn), g.Protection);
                for (int p = 0; p < row.Length; p += g.FragmentBytes)
                    Buffer.BlockCopy(data, offset + p, edit, proposed.Offset(p / g.FragmentBytes, g.Step),
                        Math.Min(g.FragmentBytes, row.Length - p));
                Vector3 here = default, next = default;
                float cost = 0;
                for (int sector = 0; sector < sectors; sector++)
                {
                    byte[] key = WhiteCodec.Mask(row.Lba + (uint)sector + g.Psn);
                    for (int f = 0; f < frames; f++)
                    {
                        int start = sector * Sector + DrawingTexture.FrameStart[f];
                        int len = DrawingTexture.FrameStart[f + 1] - DrawingTexture.FrameStart[f];
                        if (edit.AsSpan(start, len).SequenceEqual(drawing.AsSpan(offset + start, len))) continue;
                        Vector3 diff = SectorPreview.Sample(edit, sector * Sector, key, f, g.Rgbk) - work.Before[sector * frames + f];
                        if (sector == 0) here += diff; else next += diff;
                        float light = 0.2126f * diff.X + 0.7152f * diff.Y + 0.0722f * diff.Z;
                        cost += diff.LengthSquared() + 2 * light * light;
                    }
                }
                return new(proposed, here / frames, next / frames, cost);
            }

            var best = Measure(row);
            originalCosts[index] = (best.Here, best.Next, best.Cost);
            var second = best;
            for (int pass = 0; pass < request.LocalIterations && low < high; pass++)
            {
                int split = pass == 0 ? n : 1 + (int)((pass * 0.61803398875 % 1) * Math.Max(1, n - 1));
                Row proposed = SearchOffsets(row, n, g.Step, quantum, low, high, split, prefix, continuity);
                if (proposed == best.Row || proposed == second.Row || n == 1 && pass > 0)
                {
                    int at = low + (int)((pass + 1) * 0.38196601125 % 1 * ((high - low) / quantum + 1)) * quantum;
                    proposed = row with { First = at, Second = 0, Split = n };
                }
                var variant = Measure(proposed);
                if (variant.Cost < best.Cost) { second = best; best = variant; }
                else if (second.Row == best.Row || variant.Cost < second.Cost) second = variant;
            }
            local[index] = best;
            alternate[index] = second;
        }

        progress.Report("refine", "Optimizing sliding windows…", 0.70, 0.86);
        ScoreBatches(source, package, space, workers, cancel, Evaluate,
            count => progress.Report("refine", "Optimizing sliding windows…", 0.70, 0.86, count, rows.Length));
        // Scoring only reads the immutable snapshot. This single ordered commit
        // is the only operation allowed to transfer space between neighbours.
        for (int i = 0; i < rows.Length; i++)
        {
            if (!space.CanPlace(i, local[i].Row))
            {
                if (space.CanPlace(i, alternate[i].Row))
                    (local[i], alternate[i]) = (alternate[i], local[i]);
                else
                {
                    // Neighbours claimed the same slack. Keep the original reserved assignment.
                    var initialCost = originalCosts[i];
                    local[i] = new Variant(rows[i], initialCost.Here, initialCost.Next, initialCost.Cost);
                    alternate[i] = local[i];
                }
            }
            rows[i] = local[i].Row;
        }

        if (!macro) return default;
        var spiral = new SpiralMap(g);
        var fine = new Cell[Grid * Grid];
        var coarse = new Cell[Grid / 4 * (Grid / 4)];
        int Pixel(uint lba) => request.UseTrackGeometry ? spiral.Pixel((lba + 0.5) * spiral.Geometry.TrackLengthMm / g.Sectors, Grid)
            : (int)(lba * (long)Grid * Grid / g.Sectors);
        int[] pixels = new int[rows.Length * 2];
        double Add(int pixel, Vector3 delta)
        {
            int broad = pixel / Grid / 4 * (Grid / 4) + pixel % Grid / 4;
            return fine[pixel].Add(delta) + 0.25 * coarse[broad].Add(delta);
        }
        double Apply(int i, Variant v, int sign) => Add(pixels[2 * i], sign * v.Here)
            + Add(pixels[2 * i + 1], sign * v.Next);
        double initial = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 4095) == 0) cancel.ThrowIfCancellationRequested();
            pixels[i * 2] = Pixel(rows[i].Lba);
            pixels[i * 2 + 1] = Pixel(Math.Min(g.Sectors - 1, rows[i].Lba + 1));
            initial += Apply(i, local[i], 1);
        }
        double score = initial;
        int passes = 0, changes = 0;
        while (passes < request.MacroIterations)
        {
            double previous = score;
            for (int j = 0; j < rows.Length; j++)
            {
                if ((j & 1023) == 0) cancel.ThrowIfCancellationRequested();
                int i = passes % 2 == 0 ? j : rows.Length - 1 - j;
                if (alternate[i].Row == local[i].Row || !space.CanPlace(i, alternate[i].Row)) continue;
                double delta = Apply(i, local[i], -1) + Apply(i, alternate[i], 1);
                if (delta < -1e-9)
                {
                    score += delta;
                    changes++;
                    (local[i], alternate[i]) = (alternate[i], local[i]);
                    rows[i] = local[i].Row;
                }
                else { Apply(i, alternate[i], -1); Apply(i, local[i], 1); }
            }
            passes++;
            progress.Report("refine", "Refining disc color and brightness…", 0.86, 0.90, passes, request.MacroIterations);
            if (previous - score <= previous * 0.00001) break;
        }
        status($"Macro error {initial:G7} -> {score:G7}, {passes} passes, {changes} adjustments.");
        return new(initial, score, passes, changes);
    }
}
