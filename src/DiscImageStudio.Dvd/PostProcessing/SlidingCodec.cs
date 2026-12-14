using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace DiscImageStudio.Dvd.PostProcessing;

// The outer index stores format flags and the exact length. No dictionary,
// runtime-specific serializer or ZIP library is needed on the disc.
internal static class SlidingCodec
{
    private const int Sector = 2048;
    internal const int Limit = 256 * 1024 * 1024;

    private static int Width(int max)
    {
        int width = 0;
        while (max > 0) { width++; max >>= 1; }
        return width;
    }

#if !SETUP
    internal readonly record struct Row(uint Lba, long Logical, int Length, int First, int Split, int Second)
    {
        internal int Offset(int i, int step) => i < Split ? First + i * step : Second + (i - Split) * step;
    }

    internal static long RawSize(int count, int bits)
    {
        int tail = count % 255;
        return count / 255 * (5L + (255 * bits + 7) / 8)
            + (tail == 0 ? 0 : 5 + (tail * bits + 7) / 8);
    }

    internal static byte[] Encode(GameIndex info, Row[] rows, DvdTableCompression compression,
        System.Threading.CancellationToken cancel, out long packedSize)
    {
        int bits = 11 - info.AlignmentShift, step = info.Step;
        long raw = 0, adjacent = 0, records = 0;
        var histogram = new int[256];
        uint last = 0, max = 0;
        foreach (var row in rows)
        {
            int n = (row.Length + info.FragmentBytes - 1) / info.FragmentBytes;
            raw += RawSize(n, bits);
            histogram[255] += n / 255;
            if (n % 255 != 0) histogram[n % 255]++;
            records += (n + 254) / 255;
            adjacent += (n - 1) / 255 + (row.Lba - last <= 1 ? 1 : 0);
            last = row.Lba;
            max = Math.Max(max, last);
        }
        packedSize = raw;
        bool adaptive = compression != DvdTableCompression.Packed;
        if (!adaptive && raw > Limit)
            throw new IOException("逐项地址表超过 256 MiB，请使用自适应压缩或增加匹配粒度。");
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
        int addressBits = Width((int)max);
        int common = Array.IndexOf(histogram, histogram.Max());
        bool predict = adjacent * (addressBits - 1) > records;
        if (adaptive)
        {
            w.Write((byte)(addressBits | (predict ? 128 : 0)));
            w.Write((byte)common);
        }
        uint pending = 0;
        int used = 0;
        void Put(int value, int width)
        {
            pending |= (uint)value << used;
            used += width;
            while (used >= 8)
            {
                w.Write((byte)pending);
                pending >>= 8;
                used -= 8;
            }
        }
        void FlushBits()
        {
            if (used != 0) w.Write((byte)pending);
            pending = 0;
            used = 0;
        }

        last = 0;
        foreach (var row in rows)
        {
            cancel.ThrowIfCancellationRequested();
            int n = (row.Length + info.FragmentBytes - 1) / info.FragmentBytes;
            for (int begin = 0; begin < n; begin += 255)
            {
                int count = Math.Min(255, n - begin);
                int first = row.Offset(begin, step), pivot = row.Split - begin;
                bool two = pivot > 0 && pivot < count && row.Second != first + pivot * step;
                // Raw records are byte-aligned. The hybrid stream packs fields
                // across records, with a modal count and optional LBA prediction.
                int kind = !adaptive ? 3 : two ? (Width(count - 1) + 2 * bits < count * bits ? 2 : 3) : first == 0 ? 0 : 1;
                if (adaptive)
                {
                    bool nearby = predict && row.Lba - last <= 1;
                    if (predict) Put(nearby ? 0 : 1, 1);
                    if (nearby) Put((int)(row.Lba - last), 1);
                    else Put((int)row.Lba, addressBits);
                    int code = count == common ? 0 : count == common - 1 ? 1 : count == common + 1 ? 2 : 3;
                    Put(code, 2);
                    if (code == 3) Put(count, 8);
                    Put(kind, 2);
                }
                else
                {
                    w.Write(row.Lba);
                    w.Write((byte)count);
                }
                last = row.Lba;
                if (kind == 2) Put(pivot, Width(count - 1));
                int fields = kind == 3 ? count : kind;
                for (int i = 0; i < fields; i++)
                {
                    int value = kind == 2 && i == 1 ? row.Second : row.Offset(begin + i, step);
                    if (value < 0 || value >= Sector || (value & ((1 << info.AlignmentShift) - 1)) != 0)
                        throw new InvalidDataException("Misaligned sliding address.");
                    Put(value >> info.AlignmentShift, bits);
                }
                if (!adaptive) FlushBits();
            }
            if (stream.Length > Limit) throw new IOException("地址表过大，请调整匹配粒度。");
        }
        FlushBits();
        if (adaptive && stream.Length > raw)
            return Encode(info, rows, DvdTableCompression.Packed, cancel, out packedSize);
        info.EncodingMode = (byte)(adaptive ? 1 : 0);
        if (adaptive && stream.Length >= 16)
        {
            using var zipped = new MemoryStream();
            var level = compression == DvdTableCompression.Optimal ? CompressionLevel.SmallestSize : CompressionLevel.Fastest;
            using (var deflate = new DeflateStream(zipped, level, leaveOpen: true))
            {
                for (int offset = 0; offset < stream.Length; offset += 65536)
                {
                    cancel.ThrowIfCancellationRequested();
                    deflate.Write(stream.GetBuffer(), offset, Math.Min(65536, (int)stream.Length - offset));
                }
            }
            if (zipped.Length < stream.Length)
            {
                info.EncodingMode |= 2;
                return zipped.ToArray();
            }
        }
        return stream.ToArray();
    }
#endif

    internal static SectorLocation[] Decode(GameIndex info, byte[] table)
    {
        using var stored = new MemoryStream(table, 0, info.EncodedBytes, false);
        using Stream decoded = (info.EncodingMode & 2) != 0
            ? new BufferedStream(new DeflateStream(stored, CompressionMode.Decompress), 32768)
            : stored;
        using var r = new BinaryReader(decoded);
        bool adaptive = (info.EncodingMode & 1) != 0;
        int bits = 11 - info.AlignmentShift, step = info.Step, fragment = info.FragmentBytes;
        uint last = 0, end = info.Table.OuterStart;
        long logical = 0;
        var map = new List<SectorLocation>();
        void Add(uint sector, int at, int length)
        {
            if (sector < info.Carrier || sector >= end || length <= 0 || at < 0 || at >= Sector)
                throw new InvalidDataException("地址表指向保留区或超出光盘。");
            if (map.Count > 0)
            {
                var previous = map[map.Count - 1];
                if (previous.Lba == sector && previous.LogicalOffset + previous.ByteCount == logical &&
                    previous.ByteCount % fragment == 0 && previous.ByteOffset + previous.ByteCount / fragment * step == at)
                {
                    map[map.Count - 1] = new SectorLocation(sector, previous.LogicalOffset, previous.ByteOffset, previous.ByteCount + length);
                    logical += length;
                    return;
                }
            }
            if (map.Count >= 8L * info.Sectors)
                throw new InvalidDataException("地址表分段过多。");
            map.Add(new SectorLocation(sector, logical, at, length));
            logical += length;
        }

        int format = adaptive ? r.ReadByte() : 0;
        int addressBits = format & 127, common = adaptive ? r.ReadByte() : 0;
        if (adaptive && (addressBits < 1 || addressBits > 24 || common == 0))
            throw new InvalidDataException("Invalid address width.");
        uint pending = 0;
        int used = 0;
        int Take(int width)
        {
            while (used < width) { pending |= (uint)r.ReadByte() << used; used += 8; }
            int value = (int)(pending & ((1u << width) - 1));
            pending >>= width;
            used -= width;
            return value;
        }

        // Decode arithmetic runs in one operation, even at 1-byte granularity.
        // Only the last block can reach the next sector.
        void Run(uint lba, int at, int count)
        {
            int final = at + (count - 1) * step;
            long remaining = info.Length - logical - (count - 1L) * fragment;
            int bytes = (int)Math.Min(fragment, remaining);
            if (final >= Sector || bytes <= 0 || (!info.CrossSector && final + bytes > Sector))
                throw new InvalidDataException("Invalid sliding fragment.");
            int here = Math.Min(bytes, Sector - final);
            Add(lba, at, (count - 1) * fragment + here);
            if (here < bytes) Add(lba + 1, 0, bytes - here);
        }

        while (logical < info.Length)
        {
            uint lba;
            int kind, count;
            if (adaptive)
            {
                lba = (format & 128) != 0 && Take(1) == 0 ? last + (uint)Take(1) : (uint)Take(addressBits);
                count = Take(2) switch { 0 => common, 1 => common - 1, 2 => common + 1, _ => Take(8) };
                kind = Take(2);
            }
            else
            {
                lba = r.ReadUInt32();
                count = r.ReadByte();
                kind = 3;
            }
            last = lba;
            if (count < 1 || count > 255 || lba < info.Carrier || lba >= end)
                throw new InvalidDataException("Invalid sector address or block count.");
            if (kind == 3)
            {
                for (int i = 0; i < count; i++)
                    Run(lba, Take(bits) << info.AlignmentShift, 1);
            }
            else if (kind == 2)
            {
                int split = Take(Width(count - 1));
                if (split < 1 || split >= count) throw new InvalidDataException("Invalid run boundary.");
                Run(lba, Take(bits) << info.AlignmentShift, split);
                Run(lba, Take(bits) << info.AlignmentShift, count - split);
            }
            else Run(lba, kind == 0 ? 0 : Take(bits) << info.AlignmentShift, count);
            if (!adaptive) { pending = 0; used = 0; }
        }
        if (decoded.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing addresses.");
        var result = map.ToArray();
        Array.Sort(result, (a,b) => a.Lba != b.Lba ? a.Lba.CompareTo(b.Lba) : a.ByteOffset.CompareTo(b.ByteOffset));
        long previousEnd = 0;
        foreach (var part in result)
        {
            long begin = (long)part.Lba * Sector + part.ByteOffset;
            if (begin < previousEnd) throw new InvalidDataException("地址表中的写入区间重叠。");
            int gaps = (part.ByteCount - 1) / fragment;
            previousEnd = begin + part.ByteCount + gaps * (step - fragment);
            if (previousEnd > ((long)part.Lba + 1) * Sector)
                throw new InvalidDataException("Invalid extent.");
        }
        return result;
    }
}
