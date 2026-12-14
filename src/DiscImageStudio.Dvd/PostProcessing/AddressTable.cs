using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DiscImageStudio.Dvd.PostProcessing;

namespace DiscImageStudio.Dvd;

public enum DvdAddressTableLocation : byte
{
    Inner,
    Outer,
    Mirrored,
    Split,
}

/// <summary>Shared by the packer, preview and standalone reader. All LBAs refer to
/// the full recorded image, independent of the allowed payload region.</summary>
internal readonly struct AddressTable
{
    internal const int ChecksumBytes = 32;
    internal readonly DvdAddressTableLocation Location;
    internal readonly int Bytes, InnerBytes, OuterBytes;
    internal readonly uint InnerStart, OuterStart, InnerSectors, OuterSectors;
    internal readonly bool Checksummed;
    internal uint First => InnerSectors == 0 ? OuterStart : InnerStart;
    internal uint InnerEnd => InnerStart + InnerSectors;

    internal AddressTable(GameIndex index)
    {
        Location = index.TableLocation;
        Checksummed = index.TableChecksums;
#if SETUP
        Bytes = index.EncodedBytes;
#else
        Bytes = index.Sliding ? index.EncodedBytes : checked(index.FragmentCount * index.TableEntryBytes);
#endif
        // Split at the byte midpoint so even a one-entry table has two nonempty parts.
        InnerBytes = Location == DvdAddressTableLocation.Outer ? 0 :
            Location == DvdAddressTableLocation.Split ? Bytes / 2 : Bytes;
        OuterBytes = Location == DvdAddressTableLocation.Inner ? 0 :
            Location == DvdAddressTableLocation.Split ? Bytes - InnerBytes : Bytes;
        int trailer = Checksummed ? ChecksumBytes : 0;
        InnerSectors = InnerBytes == 0 ? 0 : DiscLayout.Sectors(InnerBytes + trailer);
        OuterSectors = OuterBytes == 0 ? 0 : DiscLayout.Sectors(OuterBytes + trailer);
        InnerStart = index.FilesEnd;
        if (InnerStart + (long)InnerSectors + OuterSectors >= index.Sectors)
            throw new InvalidDataException("光盘空间不足，无法容纳读取程序、地址表和文件数据。");
        OuterStart = index.Sectors - OuterSectors;
    }

    // Each physical extent is padded to whole sectors. Its final 32 bytes
    // contain SHA-256 of the preceding bytes including any zero padding.
#if !SETUP
    internal void Write(Stream output, byte[] entries)
    {
        if (!Checksummed || entries.Length != Bytes)
            throw new InvalidDataException("Invalid address table length.");
        if (InnerBytes > 0)
            WritePart(output, InnerStart, InnerSectors, entries, 0, InnerBytes);
        if (OuterBytes > 0)
            WritePart(output, OuterStart, OuterSectors, entries, Bytes - OuterBytes, OuterBytes);
    }

    private static void WritePart(Stream output, uint start, uint sectors, byte[] entries, int offset, int count)
    {
        var part = new byte[sectors * WhiteCodec.Sector];
        Buffer.BlockCopy(entries, offset, part, 0, count);
        int end = part.Length - ChecksumBytes;
        using (var sha = SHA256.Create())
            sha.ComputeHash(part, 0, end).CopyTo(part, end);
        output.Position = start * (long)WhiteCodec.Sector;
        output.Write(part, 0, part.Length);
    }

#endif
    private byte[] ReadPart(Action<uint, byte[], int> read, uint start, uint sectors, string name)
    {
        var part = new byte[sectors * WhiteCodec.Sector];
        read(start, part, part.Length);
        if (Checksummed)
        {
            int end = part.Length - ChecksumBytes;
            using var sha = SHA256.Create();
            byte[] digest = sha.ComputeHash(part, 0, end);
            for (int i = 0; i < digest.Length; i++)
                if (part[end + i] != digest[i])
                    throw new InvalidDataException(name + " SHA-256 校验失败。");
        }
        return part;
    }

    internal byte[] Read(Action<uint, byte[], int> read, bool verifyBoth = false)
    {
        if (Location == DvdAddressTableLocation.Outer)
            return ReadPart(read, OuterStart, OuterSectors, "外圈地址表");
        if (Location == DvdAddressTableLocation.Mirrored)
        {
            byte[] a;
            try
            {
                a = ReadPart(read, InnerStart, InnerSectors, "内圈地址表 A");
            }
            catch (Exception ex) when (!verifyBoth && IsReadFailure(ex))
            {
                try
                {
                    return ReadPart(read, OuterStart, OuterSectors, "外圈地址表 B");
                }
                catch (Exception second) when (IsReadFailure(second))
                {
                    throw new InvalidDataException("地址表 A、B 均无法读取或校验失败。", new AggregateException(ex, second));
                }
            }
            // Before burning a new disc require two valid, identical copies.
            // Recovery only needs one, so avoid seeking to the rim on the normal path.
            if (verifyBoth && !a.SequenceEqual(ReadPart(read, OuterStart, OuterSectors, "外圈地址表 B")))
                throw new InvalidDataException("地址表 A、B 内容不一致。");
            return a;
        }

        byte[] first = ReadPart(read, InnerStart, InnerSectors, "内圈地址表");
        if (Location == DvdAddressTableLocation.Inner)
            return first;
        byte[] secondHalf = ReadPart(read, OuterStart, OuterSectors, "外圈地址表");
        var entries = new byte[Bytes];
        Buffer.BlockCopy(first, 0, entries, 0, InnerBytes);
        Buffer.BlockCopy(secondHalf, 0, entries, InnerBytes, OuterBytes);
        return entries;
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or InvalidDataException or Win32Exception;
}
