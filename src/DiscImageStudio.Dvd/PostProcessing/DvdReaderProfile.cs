using System;
using System.IO;
using System.Linq;

namespace DiscImageStudio.Dvd;

public enum DvdReaderAction : byte
{
    Recover,
    Folder,
    Video,
    Image,
    Audio,
}

// Shared by the .NET author and the standalone .NET Framework reader.
internal sealed class DvdReaderProfile
{
    internal string Name { get; }
    internal DvdReaderAction Action { get; }
    internal string Media { get; }
    internal bool DirectOpen { get; }
    internal bool HasMedia => Action is DvdReaderAction.Video or DvdReaderAction.Image or DvdReaderAction.Audio;

    internal DvdReaderProfile(string name = "Setup", DvdReaderAction action = DvdReaderAction.Recover, string media = "", bool directOpen = false)
    {
        name = name.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name.Substring(0, name.Length - 4);
        if (name.Length is < 1 or > 58 || !ValidPart(name) || name.IndexOf(';') >= 0 ||
            name.Any(char.IsSurrogate) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid reader name. Use 1–58 valid filename characters without the .exe extension.");
        if (!Enum.IsDefined(typeof(DvdReaderAction), action))
            throw new InvalidDataException("Unknown reader action.");
        if (directOpen && action == DvdReaderAction.Recover)
            throw new InvalidDataException("直接打开模式需要指定要打开的文件夹或媒体。");
        DirectOpen = directOpen;
        Name = name;
        Action = action;
        Media = media;
        if (HasMedia ? !Matches(action, media) || media.Split('/').Any(part => !ValidPart(part)) : media.Length != 0)
            throw new InvalidDataException("Invalid media path or file type for the selected reader.");
    }

    // The primary directory also needs an ISO 9660 alias for non-Joliet clients.
    internal string IsoName
    {
        get
        {
            string stem = new string(Name.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z'
                or >= '0' and <= '9' or '_').Take(8).ToArray());
            return (ValidPart(stem) ? stem : "SETUP") + ".EXE";
        }
    }

    internal static bool ValidPart(string part)
    {
        if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
            || part.Any(c => char.IsControl(c) || "<>:\"/\\|?*".IndexOf(c) >= 0))
            return false;
        string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]));
    }

    internal static bool Matches(DvdReaderAction action, string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return action switch
        {
            DvdReaderAction.Video => extension is ".mp4" or ".m4v" or ".mkv" or ".webm" or ".avi" or ".mov" or ".wmv" or ".mpg" or ".mpeg",
            DvdReaderAction.Image => extension is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" or ".avif" or ".heic",
            DvdReaderAction.Audio => extension is ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wma",
            _ => false,
        };
    }
}
