using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DiscImageStudio.Dvd.PostProcessing;

internal sealed class GameIndex
{
    const ulong ReaderTag = 0x3152445244534944; // DISDRDR1, older index tails contain drawing bytes.
    const ulong DirectReaderTag = 0x3252445244534944;
    const int SlidingTable = 0x36444757; // WGD6
    const int CheckedTable = 0x35444757; // WGD5. WGD2/3 use the original unchecked inner table.
    const int MaskedWhite = 0x34444757;
    public DvdReaderProfile Reader = new();
    public bool HasWhiteMask;
    public uint WhiteMaskSectors => HasWhiteMask ? DiscLayout.Sectors((Sectors + 7) / 8) : 0;
    public bool Sliding;
    public int EncodedBytes;
    public long PackedBytes;
    public byte AlignmentShift, EncodingMode;
    public int Step => ((FragmentBytes + (1 << AlignmentShift) - 1) >> AlignmentShift) << AlignmentShift;
    public bool TableChecksums;
    public DvdAddressTableLocation TableLocation;
    public AddressTable Table => new(this);
    public uint MetadataEnd => UsesSectors ? Table.InnerEnd : FilesEnd + WhiteMaskSectors;
    public uint Sectors, Carrier, First, Psn, FilesEnd;
    public int Mode;
    public long Length;
    public string Title = string.Empty;
    public byte[] Hash = Array.Empty<byte>();
    public double Inner, Outer, BitNm, Linear, Quadratic, Cubic;
    public bool Clockwise;
    public bool UsesSectors;
    public bool Rgbk;
    public byte Protection;
    public int FragmentBytes = WhiteCodec.Sector;
    public bool CrossSector;
#if SETUP
    public int SectorsPerUnit => 1;
#else
    public int SectorsPerUnit => CrossSector && !Sliding ? 2 : 1;
    public int UnitBytes => WhiteCodec.Sector * SectorsPerUnit;
    public bool UsesSubsectors => FragmentBytes < WhiteCodec.Sector || CrossSector;
    public int SectorDataBytes => UsesSubsectors
        ? ((SectorFragmentLayout.SlotCount(FragmentBytes, CrossSector) + 1) / 2) * FragmentBytes : WhiteCodec.Sector;
    public int TableEntryBytes => UsesSubsectors ? 8 : 4;
#endif
    public uint BlockSize(uint lba)
    {
        return Math.Min((uint)WhiteCodec.Block, Sectors - lba);
    }

#if !SETUP
    public byte[] Bytes()
    {
        using (var s = new MemoryStream())
        using (var w = new BinaryWriter(s))
        {
            w.Write(Sliding ? SlidingTable : HasWhiteMask ? MaskedWhite : TableChecksums ? CheckedTable : UsesSubsectors ? 0x33444757 : UsesSectors ? 0x32444757 : 0x31444757);
            w.Write(Sectors);
            w.Write(Carrier);
            w.Write(First);
            w.Write(Psn);
            w.Write(FilesEnd);
            w.Write(Mode);
            w.Write(Length);
            w.Write(Title);
            w.Write(Hash);
            foreach (double d in new[]
            {
                Inner,
                Outer,
                BitNm,
                Linear,
                Quadratic,
                Cubic
            }

            )
                w.Write(d);
            w.Write(Clockwise);
            if (UsesSectors)
            {
                w.Write(Rgbk);
                w.Write(Protection);
                if (UsesSubsectors || TableChecksums)
                {
                    w.Write((ushort)FragmentBytes);
                    w.Write(CrossSector);
                    if (TableChecksums)
                        w.Write((byte)TableLocation);
                    if (Sliding)
                    {
                        w.Write(EncodedBytes);
                        w.Write(PackedBytes);
                        w.Write(AlignmentShift);
                        w.Write(EncodingMode);
                    }
                }
            }

            w.Write(Reader.DirectOpen ? DirectReaderTag : ReaderTag);
            w.Write(Reader.Name);
            w.Write((byte)Reader.Action);
            w.Write(Reader.Media);
            w.Flush();
            return s.ToArray();
        }
    }

#endif

    public static GameIndex Parse(byte[] data)
    {
        using (var r = new BinaryReader(new MemoryStream(data)))
        {
            int magic = r.ReadInt32();
#if SETUP
            if (magic is not (0x31444757 or MaskedWhite or SlidingTable))
#else
            if (magic is not (0x31444757 or 0x32444757 or 0x33444757 or MaskedWhite or CheckedTable or SlidingTable))
#endif
                throw new InvalidDataException("Unknown game disc format.");
            var g = new GameIndex();
            g.Sliding = magic == SlidingTable;
#if SETUP
            g.UsesSectors = g.TableChecksums = g.Sliding;
#else
            g.TableChecksums = g.Sliding || magic == CheckedTable;
            g.UsesSectors = g.TableChecksums || magic is 0x32444757 or 0x33444757;
#endif
            g.HasWhiteMask = magic == MaskedWhite;
            g.Sectors = r.ReadUInt32();
            g.Carrier = r.ReadUInt32();
            g.First = r.ReadUInt32();
            g.Psn = r.ReadUInt32();
            g.FilesEnd = r.ReadUInt32();
            g.Mode = r.ReadInt32();
            g.Length = r.ReadInt64();
            g.Title = r.ReadString();
            g.Hash = r.ReadBytes(32);
            g.Inner = r.ReadDouble();
            g.Outer = r.ReadDouble();
            g.BitNm = r.ReadDouble();
            g.Linear = r.ReadDouble();
            g.Quadratic = r.ReadDouble();
            g.Cubic = r.ReadDouble();
            g.Clockwise = r.ReadBoolean();
            if (g.UsesSectors)
            {
                g.Rgbk = r.ReadBoolean();
                g.Protection = r.ReadByte();
                if (magic == 0x33444757 || g.TableChecksums)
                {
                    g.FragmentBytes = r.ReadUInt16();
                    g.CrossSector = r.ReadBoolean();
                    if (g.FragmentBytes is < 1 or > WhiteCodec.Sector
#if !SETUP
                        || (magic == 0x33444757 && !g.UsesSubsectors)
#endif
                        )
                        throw new InvalidDataException("Invalid fragment size.");
                    if (g.TableChecksums)
                    {
                        g.TableLocation = (DvdAddressTableLocation)r.ReadByte();
                        if (g.TableLocation > DvdAddressTableLocation.Split)
                            throw new InvalidDataException("Invalid address table location.");
                        if (g.Sliding)
                        {
                            g.EncodedBytes = r.ReadInt32();
                            g.PackedBytes = r.ReadInt64();
                            g.AlignmentShift = r.ReadByte();
                            g.EncodingMode = r.ReadByte();
                            if (g.EncodedBytes < 2 || g.EncodedBytes > SlidingCodec.Limit ||
                                g.AlignmentShift > 11 || g.EncodingMode is not (0 or 1 or 3))
                                throw new InvalidDataException("Invalid sliding address table.");
                        }
                    }
                }
            }

            ulong readerTag = r.BaseStream.Length - r.BaseStream.Position >= sizeof(ulong) ? r.ReadUInt64() : 0;
            if (readerTag is ReaderTag or DirectReaderTag)
                g.Reader = new DvdReaderProfile(r.ReadString(), (DvdReaderAction)r.ReadByte(), r.ReadString(),
                    directOpen: readerTag == DirectReaderTag);
            if (g.Carrier < g.FilesEnd || g.FilesEnd < 26 || g.Carrier >= g.Sectors || g.Sectors > 0x1000000 || g.Length <= 0 || g.Length > (long)g.Sectors * 2048 || g.Hash.Length != 32 || !DvdReaderProfile.ValidPart(g.Title))
                throw new InvalidDataException("Invalid game disc index.");
            if (g.UsesSectors)
            {
                var table = g.Table;
                if (g.Protection > 2 || (g.Rgbk && g.Protection != 0) || g.First != table.First
                    || table.InnerEnd > g.Carrier || g.Carrier >= table.OuterStart
#if SETUP
                    || g.Length > (table.OuterStart - g.Carrier) * 2048L)
#else
                    || (g.Sliding ? g.Length > (table.OuterStart - g.Carrier) * 2048L
                        : (long)g.FragmentCount * g.SectorsPerUnit > table.OuterStart - g.Carrier))
#endif
                    throw new InvalidDataException("Invalid game sector table.");
            }
            else if (!WhiteCodec.ValidMode(g.Mode) || g.First < g.Carrier || g.First >= g.Sectors || g.MetadataEnd > g.Carrier)
            {
                throw new InvalidDataException("Invalid game block index.");
            }

            return g;
        }
    }

#if !SETUP
    public int FragmentCount
    {
        get
        {
            return checked((int)((Length + SectorDataBytes - 1) / SectorDataBytes));
        }
    }

#endif
    internal SectorLocation[] ReadMap(Action<uint, byte[], int> read)
    {
        AddressTable layout = Table;
        byte[] table = layout.Read(read);
#if !SETUP
        if (Sliding)
#endif
            return SlidingCodec.Decode(this, table);
#if !SETUP
        var map = new SectorLocation[FragmentCount];
        for (int i = 0; i < map.Length; i++)
        {
            int offset = i * TableEntryBytes;
            uint lba = WhiteCodec.Get32(table, offset);
            if (lba < Carrier || lba > layout.OuterStart - SectorsPerUnit || (lba - Carrier) % SectorsPerUnit != 0)
                throw new InvalidDataException("Game sector outside the data area.");
            map[i] = new SectorLocation(lba, i, UsesSubsectors ? WhiteCodec.Get32(table, offset + 4) : 0);
        }

        Array.Sort(map, (a, b) => a.Lba.CompareTo(b.Lba));
        for (int i = 1; i < map.Length; i++)
            if (map[i - 1].Lba == map[i].Lba)
                throw new InvalidDataException("Duplicate game sector.");
        return map;
#endif
    }
}

// Both directory trees expose the same reader. Sector 25 contains the file index.
internal static class DiscLayout
{
    const int S = 2048;
    internal const uint IndexLba = 25;
    internal const uint ReaderStartLba = 26;
#if !SETUP
    static readonly Encoding Ascii = Encoding.ASCII, Joliet = Encoding.BigEndianUnicode;
    static void Le32(byte[] b, int p, uint n)
    {
        WhiteCodec.Put32(b, p, n);
    }

    static void Be32(byte[] b, int p, uint n)
    {
        for (int i = 0; i < 4; i++)
            b[p + 3 - i] = (byte)(n >> (8 * i));
    }

    static void Both32(byte[] b, int p, uint n)
    {
        Le32(b, p, n);
        Be32(b, p + 4, n);
    }

    static void Both16(byte[] b, int p, int n)
    {
        b[p] = (byte)n;
        b[p + 1] = (byte)(n >> 8);
        b[p + 2] = b[p + 1];
        b[p + 3] = b[p];
    }

    static void At(Stream s, uint lba, byte[] b)
    {
        s.Position = (long)lba * S;
        s.Write(b, 0, b.Length);
    }

#endif
    internal static uint Sectors(long length)
    {
        return (uint)((length + S - 1) / S);
    }

#if !SETUP
    static byte[] Record(byte[] name, uint lba, uint length, byte flags, DateTime now)
    {
        byte[] r = new byte[(33 + name.Length + 1) & ~1];
        r[0] = (byte)r.Length;
        Both32(r, 2, lba);
        Both32(r, 10, length);
        r[18] = (byte)(now.Year - 1900);
        r[19] = (byte)now.Month;
        r[20] = (byte)now.Day;
        r[21] = (byte)now.Hour;
        r[22] = (byte)now.Minute;
        r[23] = (byte)now.Second;
        r[25] = flags;
        Both16(r, 28, 1);
        r[32] = (byte)name.Length;
        name.CopyTo(r, 33);
        return r;
    }

    static void PadText(byte[] b, int p, int length, string text, Encoding enc)
    {
        byte[] str = enc.GetBytes(text.PadRight(length / (enc == Joliet ? 2 : 1)));
        Array.Copy(str, 0, b, p, length);
    }

    static byte[] Descriptor(int type)
    {
        byte[] d = new byte[S];
        d[0] = (byte)type;
        Ascii.GetBytes("CD001").CopyTo(d, 1);
        d[6] = 1;
        return d;
    }

    internal static void Write(Stream output, GameIndex index, Stream setup)
    {
        byte[] info = index.Bytes();
        if (info.Length > S || ReaderStartLba + Sectors(setup.Length) != index.FilesEnd || index.FilesEnd > index.Carrier)
            throw new InvalidDataException("The reader or file index exceeds its reserved area.");
        DateTime now = DateTime.UtcNow;
        for (int fs = 0; fs < 2; fs++)
        {
            Encoding enc = fs == 0 ? Ascii : Joliet;
            uint root = (uint)(23 + fs), paths = (uint)(19 + fs * 2);
            byte[] d = Descriptor(1 + fs);
            PadText(d, 8, 32, "WINDOWS", enc);
            PadText(d, 40, 32, "GAME_DISC", enc);
            if (fs != 0)
                Ascii.GetBytes("%/E").CopyTo(d, 88);
            Both32(d, 80, index.Sectors);
            Both16(d, 120, 1);
            Both16(d, 124, 1);
            Both16(d, 128, S);
            Both32(d, 132, 10);
            Le32(d, 140, paths);
            Be32(d, 148, paths + 1);
            byte[] rootRecord = Record(new byte[] { 0 }, root, S, 2, now);
            rootRecord.CopyTo(d, 156);
            foreach (int time in new[]
            {
                813,
                830,
                847,
                864
            }

            )
                Ascii.GetBytes(time < 847 ? now.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture) : "0000000000000000").CopyTo(d, time);
            d[881] = 1;
            At(output, (uint)(16 + fs), d);
            byte[] little = new byte[S], big = new byte[S];
            little[0] = big[0] = 1;
            Le32(little, 2, root);
            Be32(big, 2, root);
            little[6] = big[7] = 1;
            At(output, paths, little);
            At(output, paths + 1, big);
            var records = new List<byte[]>
            {
                rootRecord,
                Record(new byte[] { 1 }, root, S, 2, now)
            };
            string name = fs == 0 ? index.Reader.IsoName : index.Reader.Name + ".exe";
            records.Add(Record(enc.GetBytes(name + ";1"), ReaderStartLba, (uint)setup.Length, 0, now));
            byte[] directory = new byte[S];
            int pos = 0;
            foreach (byte[] r in records)
            {
                r.CopyTo(directory, pos);
                pos += r.Length;
            }

            At(output, root, directory);
        }

        At(output, 18, Descriptor(255));
        At(output, IndexLba, info);
        output.Position = ReaderStartLba * (long)S;
        setup.CopyTo(output);
    }

    // Used by the image-mode verifier and preview. Mounted installs use Windows file I/O.
    internal static Dictionary<string, Tuple<uint, uint>> ReadRoot(Stream iso)
    {
        var files = new Dictionary<string, Tuple<uint, uint>>(StringComparer.OrdinalIgnoreCase);
        var b = new byte[S];
        iso.Position = 16 * S;
        WhiteCodec.ReadFully(iso, b, S);
        if (b[0] != 1 || Ascii.GetString(b, 1, 5) != "CD001")
            throw new InvalidDataException("Missing ISO9660 volume.");
        iso.Position = (long)WhiteCodec.Get32(b, 158) * S;
        WhiteCodec.ReadFully(iso, b, S);
        for (int i = 0; i < S && b[i] != 0; i += b[i])
        {
            if (b[i] < 34 || i + b[i] > S || 33 + b[i + 32] > b[i])
                throw new InvalidDataException("Invalid ISO directory.");
            if ((b[i + 25] & 2) != 0)
                continue;
            string name = Ascii.GetString(b, i + 33, b[i + 32]).Split(';')[0];
            files.Add(name, Tuple.Create(WhiteCodec.Get32(b, i + 2), WhiteCodec.Get32(b, i + 10)));
        }

        return files;
    }

#endif
    internal static GameIndex FromImage(Stream iso)
    {
        iso.Position = IndexLba * (long)S;
        byte[] data = new byte[S];
        WhiteCodec.ReadFully(iso, data, data.Length);
        return GameIndex.Parse(data);
    }
}
