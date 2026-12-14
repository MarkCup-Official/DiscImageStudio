using Row = DiscImageStudio.Dvd.PostProcessing.SlidingCodec.Row;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static partial class SectorPlacement
{
    internal static int PreferredCount(GameIndex g, int grouping)
    {
        int cap = Sector / g.Step;
        return Math.Max(1, (cap * (75 + grouping / 4) + 50) / 100);
    }

    internal static int EstimateBytes(GameIndex g, int grouping, DvdTableCompression compression)
    {
        long blocks = (g.Length + g.FragmentBytes - 1) / g.FragmentBytes;
        int count = PreferredCount(g, grouping);
        long rows = (blocks + count - 1) / count;
        long length = (rows - 1) * SlidingCodec.RawSize(count, 11 - g.AlignmentShift) +
            SlidingCodec.RawSize((int)(blocks - (rows - 1) * count), 11 - g.AlignmentShift);
        if (compression != DvdTableCompression.Packed)
        {
            // Budget for two offset runs and the modal count code. Real LBA
            // range, split frequency and Deflate ratio are known only after placement.
            int offsetBits = 11 - g.AlignmentShift;
            int addressBits = System.Numerics.BitOperations.Log2(g.Sectors - 1) + 1;
            int splitBits = count < 2 ? 0 : System.Numerics.BitOperations.Log2((uint)Math.Min(254, count - 1)) + 1;
            int positions = Math.Min(count * offsetBits, 2 * offsetBits + splitBits);
            int rowBits = addressBits + 4 + positions + (count - 1) / 255 * (14 + offsetBits);
            length = Math.Min(length, 2 + (rows * rowBits + 7) / 8);
        }
        return (int)Math.Min(SlidingCodec.Limit, Math.Max(2, length));
    }

    // One owner per starting LBA. The only other possible writer is its
    // predecessor, whose last fragment can occupy a prefix of this sector.
    // Keep intervals as two arithmetic runs rather than a bitmap per byte.
    internal sealed class WindowSpace
    {
        internal readonly bool[] Eligible;
        internal readonly Row[] Rows;
        internal readonly GameIndex Info;
        internal WindowSpace(GameIndex info, bool[] eligible, Row[] rows)
        {
            Info = info;
            Eligible = eligible;
            Rows = rows;
        }

        internal int Blocks(Row row) => (row.Length + Info.FragmentBytes - 1) / Info.FragmentBytes;
        internal int LastSize(Row row) => (row.Length - 1) % Info.FragmentBytes + 1;
        internal int End(Row row) => row.Offset(Blocks(row) - 1, Info.Step) + LastSize(row);
        internal int Align(int x) => (x + (1 << Info.AlignmentShift) - 1) >> Info.AlignmentShift << Info.AlignmentShift;
        internal int Upper(int i, int? incoming = null)
        {
            Row row = Rows[i];
            int next = (int)row.Lba + 1;
            int free = !Info.CrossSector || next >= Eligible.Length || !Eligible[next] ? 0 :
                i + 1 < Rows.Length && Rows[i + 1].Lba == next ? incoming ?? Rows[i + 1].First : Sector;
            int max = Math.Min(Sector - 1, Sector + free - LastSize(row)) - (Blocks(row) - 1) * Info.Step;
            return max >> Info.AlignmentShift << Info.AlignmentShift;
        }
        internal int Lower(int i) => i > 0 && Rows[i - 1].Lba + 1 == Rows[i].Lba
            ? Align(Math.Max(0, End(Rows[i - 1]) - Sector)) : 0;

        internal bool CanPlace(int i, Row row)
        {
            int count = Blocks(row);
            return Eligible[row.Lba] && row.First >= Lower(i) && row.Split > 0 && row.Split <= count
                && row.First == Align(row.First) && row.Second == Align(row.Second)
                && (row.Split == count || row.Second >= row.First + Info.Step * row.Split)
                && row.Offset(count - 1, Info.Step) <= Upper(i) + (count - 1) * Info.Step;
        }

        internal void Initialize(bool random)
        {
            int[] upper = new int[Rows.Length];
            for (int i = Rows.Length - 1; i >= 0; i--)
                upper[i] = Upper(i, i + 1 < Rows.Length ? upper[i + 1] : 0);
            var rng = random ? Random.Shared : new Random(85491);
            int q = 1 << Info.AlignmentShift;
            for (int i = 0; i < Rows.Length; i++)
            {
                int lo = Lower(i), hi = upper[i];
                if (lo > hi) throw new IOException("Not enough non-overlapping window space.");
                int count = Blocks(Rows[i]);
                int pivot = count == 1 ? 1 : rng.Next(1, count);
                int first = rng.Next(lo / q, hi / q + 1) * q;
                int second = rng.Next(first / q, hi / q + 1) * q;
                Rows[i] = Rows[i] with { First = first, Split = pivot, Second = second + pivot * Info.Step };
            }
        }

        internal void Validate()
        {
            for (int i = 0; i < Rows.Length; i++)
                if ((i != 0 && Rows[i - 1].Lba >= Rows[i].Lba) || !CanPlace(i, Rows[i]))
                    throw new InvalidDataException("窗口重叠或进入保留区，未写入镜像。");
        }
    }

    internal static void Write(Stream source, Stream package, GameIndex info, Stream setup, string output,
        byte[]? allowed, DvdDataReplacementRequest request, Action<string> status,
        CancellationToken cancel, PostProcessProgress progress)
    {
        int workers = !request.ParallelMatching ? 1 : request.WorkerCount == 0 ? -1 : request.WorkerCount;
        int reserve = EstimateBytes(info, request.GroupingPercent, request.TableCompression);
        int maxReservation = (int)Math.Min(SlidingCodec.Limit, Math.Max(2,
            ((long)info.Sectors - info.FilesEnd - 1) * Sector / 3));
        reserve = Math.Min(reserve, maxReservation);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            info.EncodedBytes = reserve;
            var reserved = info.Table;
            info.Carrier = reserved.InnerEnd;
            var eligible = new bool[info.Sectors];
            int available = 0;
            for (uint lba = info.Carrier; lba < reserved.OuterStart; lba++)
                if (WhiteCodec.Allowed(allowed, lba)) { eligible[lba] = true; available++; }

            long blocks = (info.Length + info.FragmentBytes - 1) / info.FragmentBytes;
            int cap = Sector / info.Step;
            bool dense = blocks > (long)available * cap;
            Row[] rows;
            if (dense)
            {
                try { rows = DenseRuns(info, eligible, request, cancel); }
                catch (IOException) when (attempt == 0 && reserve > Sector - AddressTable.ChecksumBytes)
                {
                    // Fragmentation by protected sectors may leave enough space
                    // only when the true compressed table is smaller than budgeted.
                    reserve = 2;
                    continue;
                }
            }
            else
            {
                int target = Math.Max(PreferredCount(info, request.GroupingPercent),
                    (int)((blocks + available - 1) / available));
                int count = (int)((blocks + target - 1) / target);
                var sizes = new int[count];
                long previous = 0;
                var random = request.Placement == DvdDataPlacement.Texture ? new Random(7321) : Random.Shared;
                for (int j = 0; j < count; j++)
                {
                    long next = (j + 1L) * blocks / count;
                    if ((j & 1) == 0 && j + 1 < count && target > 2 && target < cap && random.Next(2) == 0)
                        next--;
                    sizes[j] = (int)(Math.Min(next * info.FragmentBytes, info.Length) - previous);
                    previous += sizes[j];
                }
                uint[] starts = SelectStarts(source, package, info, eligible, available, sizes, request, workers, status, cancel, progress);
                rows = new Row[count];
                long offset = 0;
                for (int i = 0; i < count; i++)
                {
                    rows[i] = new Row(starts[i], offset, sizes[i], 0, 0, 0);
                    offset += sizes[i];
                }
                Array.Sort(rows, (a, b) => a.Lba.CompareTo(b.Lba));
            }
            var space = new WindowSpace(info, eligible, rows);
            bool texture = request.Placement == DvdDataPlacement.Texture;
            if (!dense) space.Initialize(!texture);
            space.Validate();
            if (texture)
            {
                if (request.DenseReorder && blocks * info.Step * 100 >= available * (long)Sector * request.DenseThreshold)
                    ReorderDense(source, package, space, workers, cancel, status);
                RefineWindows(source, package, space, request, workers, status, cancel, progress);
            }
            space.Validate();

            var logical = (Row[])rows.Clone();
            Array.Sort(logical, (a, b) => a.Logical.CompareTo(b.Logical));
            var table = SlidingCodec.Encode(info, logical, request.TableCompression, cancel, out long raw);
            info.PackedBytes = raw;
            info.EncodedBytes = table.Length;
            var actual = info.Table;
            if (actual.InnerEnd > reserved.InnerEnd || actual.OuterStart < reserved.OuterStart)
            {
                reserve = (int)Math.Min(SlidingCodec.Limit, table.Length + (attempt >= 2 ? Sector : 0));
                continue;
            }
            info.First = actual.First;
            info.Carrier = actual.InnerEnd;
            status($"Sliding windows: {rows.Length:N0}. Shared table: {raw:N0} bytes, encoded: {table.Length:N0} bytes.");
            WriteSliding(source, package, info, setup, output, allowed, rows, table, cancel, progress);
            return;
        }
        throw new IOException("地址表空间不足，请缩小载入文件或调整地址精度。");
    }

    // At high density an indivisible block size can require a different number
    // of starts in successive sectors. Carry the byte cursor across boundaries.
    private static Row[] DenseRuns(GameIndex g, bool[] eligible, DvdDataReplacementRequest request, CancellationToken token)
    {
        var rows = new List<Row>();
        long done = 0;
        for (int at = (int)g.Carrier; at < eligible.Length && done < g.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (!eligible[at]) { at++; continue; }
            long cursor = at * (long)Sector;
            at++;
            if (g.CrossSector) while (at < eligible.Length && eligible[at]) at++;
            long end = at * (long)Sector;
            while (cursor < end && done < g.Length)
            {
                int start = (int)(cursor % Sector);
                long left = g.Length - done;
                int n = (int)Math.Min((Sector - start + g.Step - 1) / g.Step,
                    (left + g.FragmentBytes - 1) / g.FragmentBytes);
                while (n > 0 && cursor + (n - 1L) * g.Step + Math.Min(g.FragmentBytes, left - (n - 1L) * g.FragmentBytes) > end) n--;
                if (n == 0) break;
                int length = (int)Math.Min(left, n * g.FragmentBytes);
                rows.Add(new Row((uint)(cursor / Sector), done, length, start, n, 0));
                done += length;
                cursor += n * g.Step;
            }
        }
        if (done != g.Length) throw new IOException($"所选范围容量不足。文件包需要 {g.Length:N0} 字节，可用 {done:N0} 字节。");
        var result = rows.ToArray();
        if (request.Placement == DvdDataPlacement.Random)
        {
            foreach (var group in Enumerable.Range(0, result.Length).GroupBy(i => result[i].Length))
            {
                var ids = group.ToArray();
                var offsets = ids.Select(i => result[i].Logical).ToArray();
                Random.Shared.Shuffle(offsets);
                for (int i = 0; i < ids.Length; i++) result[ids[i]] = result[ids[i]] with { Logical = offsets[i] };
            }
        }
        return result;
    }

    private static void WriteSliding(Stream source, Stream package, GameIndex g, Stream setup, string output,
        byte[]? allowed, Row[] rows, byte[] table, CancellationToken cancel, PostProcessProgress progress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var dest = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        var slab = new byte[513 * Sector];
        byte[] data = new byte[2 * Sector];
        long at = 0;
        int next = 0;
        var layout = g.Table;
        source.Position = 0;
        for (int start = 0; start < g.Sectors; start += 512)
        {
            cancel.ThrowIfCancellationRequested();
            int n = Math.Min(512, (int)g.Sectors - start);
            int loaded = Math.Min(513, (int)g.Sectors - start);
            int carry = start == 0 ? 0 : 1;
            source.ReadExactly(slab, carry * Sector, (loaded - carry) * Sector);
            if (g.Protection != 0)
                for (int s = carry; s < loaded; s++)
                {
                    uint lba = (uint)(start + s);
                    if ((lba < 16 || lba >= layout.InnerEnd && lba < layout.OuterStart) && WhiteCodec.Allowed(allowed, lba))
                        DrawingTexture.Protect(slab, s * Sector, WhiteCodec.Mask(lba + g.Psn), g.Protection);
                }
            while (next < rows.Length && rows[next].Lba < start + n)
            {
                var row = rows[next++];
                package.Position = row.Logical;
                package.ReadExactly(data, 0, row.Length);
                int offset = ((int)row.Lba - start) * Sector;
                for (int p = 0; p < row.Length; p += g.FragmentBytes)
                    Buffer.BlockCopy(data, p, slab, offset + row.Offset(p / g.FragmentBytes, g.Step),
                        Math.Min(g.FragmentBytes, row.Length - p));
                at += row.Length;
            }
            dest.Write(slab, 0, n * Sector);
            if (loaded > n) Buffer.BlockCopy(slab, n * Sector, slab, 0, Sector);
            progress.Report("write", "Writing processed ISO…", 0.90, 0.98, start + n, g.Sectors);
        }
        if (at != g.Length) throw new InvalidDataException("Incomplete sliding layout.");
        DiscLayout.Write(dest, g, setup);
        layout.Write(dest, table);
        dest.Flush(true);
    }
}
