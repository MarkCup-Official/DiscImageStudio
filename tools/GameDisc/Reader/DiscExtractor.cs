using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static class DiscExtractor
{
    internal static void ValidateMember(string name)
    {
        foreach (string part in name.TrimEnd('/').Split('/'))
        {
            if (!DvdReaderProfile.ValidPart(part))
                throw new InvalidDataException("Invalid game file name: " + name);
        }
    }

    internal static string Extract(DiscReader reader, string target, Action<double> progress, CancellationToken cancel,
        bool mediaOnly = false)
    {
        target = Path.GetFullPath(target);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("目标已存在，请选择一个新的解压目录。");
        target = target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(target);
        Directory.CreateDirectory(parent);
        string stage = Path.Combine(parent, ".game-install-" + Guid.NewGuid().ToString("N"));
        string tmp = stage + ".zip";
        Directory.CreateDirectory(stage);
        try
        {
            using (var package = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.DeleteOnClose))
            {
                reader.Recover(package, progress, cancel);
                using (var zip = new ZipArchive(package, ZipArchiveMode.Read, true))
                {
                    var selected = reader.Info.Reader.HasMedia ? zip.GetEntry(reader.Info.Reader.Media) : null;
                    if ((reader.Info.Reader.HasMedia || mediaOnly) && selected == null)
                        throw new InvalidDataException("指定的媒体不在文件包中。");
                    var buffer = new byte[128 * 1024];
                    int count = mediaOnly ? 1 : zip.Entries.Count;
                    long total = mediaOnly ? selected!.Length : zip.Entries.Sum(entry => entry.Length);
                    long written = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var entry = mediaOnly ? selected! : zip.Entries[i];
                        cancel.ThrowIfCancellationRequested();
                        string name = entry.FullName;
                        ValidateMember(name);
                        string dest = Path.GetFullPath(Path.Combine(stage, name));
                        if (!dest.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Invalid archive path.");
                        if (name.EndsWith("/"))
                            Directory.CreateDirectory(dest);
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            using var source = entry.Open();
                            using var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            for (int n; (n = source.Read(buffer, 0, buffer.Length)) > 0;)
                            {
                                cancel.ThrowIfCancellationRequested();
                                file.Write(buffer, 0, n);
                                written += n;
                                if (total > 0) progress(85 + 14.0 * written / total);
                            }
                        }

                        if (total == 0) progress(85 + (i + 1) * 14.0 / count);
                    }
                }
            }

            cancel.ThrowIfCancellationRequested();
            Directory.Move(stage, target);
            progress(100);
            return target;
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
        }
    }
}
