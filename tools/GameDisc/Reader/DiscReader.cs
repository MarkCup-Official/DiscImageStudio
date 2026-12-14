using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace DiscImageStudio.Dvd.PostProcessing;

internal sealed class DiscReader : IDisposable
{
    readonly FileStream? image;
    readonly RawVolume? volume;
    internal readonly GameIndex Info;
    internal DiscReader(string? iso, string? drive = null)
    {
        if (iso == null)
        {
            volume = new RawVolume(drive ?? AppDomain.CurrentDomain.BaseDirectory);
            try
            {
                byte[] sector = new byte[2048];
                volume.Read(DiscLayout.IndexLba, sector, 2048);
                Info = GameIndex.Parse(sector);
            }
            catch
            {
                volume.Dispose();
                throw;
            }
        }
        else
        {
            image = File.OpenRead(iso);
            try
            {
                Info = DiscLayout.FromImage(image);
                if (image.Length != Info.Sectors * 2048L)
                    throw new InvalidDataException("Image size does not match the index.");
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }
    }

    void Read(uint lba, byte[] buffer, int bytes, CancellationToken cancel) => Read(lba, buffer, 0, bytes, cancel);

    void Read(uint lba, byte[] buffer, int offset, int bytes, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (image == null)
            volume!.Read(lba, buffer, bytes, cancel, offset);
        else
        {
            long position = lba * 2048L;
            if (image.Position != position) image.Position = position;
            while (bytes > 0)
            {
                int n = image.Read(buffer, offset, bytes);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
                bytes -= n;
            }
        }
    }

    void RecoverSectors(Stream package, Action<double> progress, CancellationToken cancel)
    {
        var map = Info.ReadMap((lba, table, count) => Read(lba, table, count, cancel));
        AdaptiveRead.Recover(Info, map, Read, volume != null, package, progress, cancel);
    }

    void RecoverWhiteSlots(Stream package, Action<double> progress, CancellationToken cancel)
    {
        byte[]? allowed = null;
        if (Info.HasWhiteMask)
        {
            allowed = new byte[Info.WhiteMaskSectors * WhiteCodec.Sector];
            Read(Info.FilesEnd, allowed, allowed.Length, cancel);
        }
        byte[] buf = new byte[WhiteCodec.Block * 2048];
        int[] slots = new int[buf.Length];
        long done = 0;
        uint lba = Info.First;
        while (lba != WhiteCodec.End)
        {
            cancel.ThrowIfCancellationRequested();
            if (lba < Info.Carrier || lba >= Info.Sectors || (lba - Info.Carrier) % WhiteCodec.Block != 0)
                throw new InvalidDataException("Invalid block address.");
            int bytes = (int)Info.BlockSize(lba) * 2048;
            Read(lba, buf, bytes, cancel);
            int count = WhiteCodec.Scan(buf, bytes, lba, Info.Psn, slots, true, allowed);
            uint next;
            byte[] data = WhiteCodec.ReadBlock(buf, slots, count, Info.Mode, Info.Length - done, out next);
            if (next != WhiteCodec.End && next <= lba)
                throw new InvalidDataException("Invalid game block chain.");
            package.Write(data, 0, data.Length);
            done += data.Length;
            lba = next;
            progress(done * 80.0 / Info.Length);
        }

        if (done != Info.Length)
            throw new InvalidDataException("Incomplete game package.");
    }

    internal void Recover(Stream package, Action<double> progress, CancellationToken cancel)
    {
        if (Info.UsesSectors)
            RecoverSectors(package, progress, cancel);
        else
            RecoverWhiteSlots(package, progress, cancel);
        package.Position = 0;
        using (var hash = SHA256.Create())
        {
            var buffer = new byte[1024 * 1024];
            for (int n; (n = package.Read(buffer, 0, buffer.Length)) != 0;)
            {
                cancel.ThrowIfCancellationRequested();
                hash.TransformBlock(buffer, 0, n, buffer, 0);
                progress(80 + 5.0 * package.Position / Info.Length);
            }
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (!hash.Hash!.SequenceEqual(Info.Hash))
                throw new InvalidDataException("文件校验失败，请检查光盘。");
        }
        package.Position = 0;
    }

    public void Dispose()
    {
        if (volume != null)
            volume.Dispose();
        if (image != null)
            image.Dispose();
    }
}
