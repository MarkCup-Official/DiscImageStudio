using DiscImageStudio.Core;
using DiscImageStudio.Dvd.PostProcessing;

namespace DiscImageStudio.Dvd;

public enum DvdDataPlacement
{
    Texture,
    Random,
    WhiteSlots,
}

public enum DvdTableCompression { Packed, Adaptive, Optimal }

/// <summary>Percent coordinates on the square read-back image, measured from the top left.</summary>
public readonly record struct DvdSafeZone(double Left, double Top, double Right, double Bottom);

public sealed record DvdDataReplacementRequest(string SourceIso, string Payload, string OutputIso,
    DvdDataPlacement Placement = DvdDataPlacement.Texture, int FragmentBytes = 128,
    string? ReaderPath = null, IReadOnlyList<string>? AdditionalFiles = null, byte ReadProtection = 0,
    bool CrossSector = true, string ReaderName = "Setup", DvdReaderAction OnComplete = DvdReaderAction.Recover,
    string? MediaPath = null, double StartPercent = 0, double EndPercent = 100,
    IReadOnlyList<DvdSafeZone>? SafeZones = null, bool DirectOpen = false,
    DvdProtectionMask? ProtectionMask = null, bool Overwrite = false,
    DvdAddressTableLocation TableLocation = DvdAddressTableLocation.Inner,
    int GroupingPercent = 0, bool RefineTexture = true,
    int OffsetAlignment = 1, DvdTableCompression TableCompression = DvdTableCompression.Adaptive,
    int LocalIterations = 4, int MacroIterations = 12, bool ParallelMatching = true, int WorkerCount = 0,
    bool UseTrackGeometry = true, bool DenseReorder = true, int DenseThreshold = 60)
{
    public bool OutputConflictsWithInput()
    {
        string output = Path.GetFullPath(OutputIso);
        bool SamePath(string path) => string.Equals(output, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        string payload = Path.GetFullPath(Payload);
        if (SamePath(SourceIso) || SamePath(SourceIso + ".json") || SamePath(payload)
            || (ReaderPath != null && SamePath(ReaderPath)) || AdditionalFiles?.Any(SamePath) == true)
            return true;

        if (!Directory.Exists(payload))
            return false;
        string prefix = Path.EndsInDirectorySeparator(payload) ? payload : payload + Path.DirectorySeparatorChar;
        return output.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record DvdArtworkPreview(ImageIO.BgraRaster Image, double InnerRadiusRatio);

public sealed record DvdDataReadback(string AfterPath, string? BeforePath, string? DifferencePath);

public static class DvdDataReplacement
{
    public static DvdReaderAction SuggestOpenAction(string path)
    {
        foreach (var action in new[] { DvdReaderAction.Video, DvdReaderAction.Image, DvdReaderAction.Audio })
            if (DvdReaderProfile.Matches(action, path))
                return action;
        return DvdReaderAction.Folder;
    }

    public static DiscImageResult Pack(DvdDataReplacementRequest request, Action<string>? status = null,
        CancellationToken cancellationToken = default, IProgress<DiscJobProgress>? progress = null,
        Action<long>? reportArchiveSize = null)
    {
        long bytes = DiscPack.Pack(request, status ?? (_ => { }), cancellationToken, progress);
        reportArchiveSize?.Invoke(bytes);
        return new DiscImageResult(Path.GetFullPath(request.OutputIso));
    }

    public static DvdArtworkPreview PreviewArtwork(string iso, CancellationToken cancellationToken = default)
        => SectorPreview.Artwork(iso, cancellationToken);

    public static DvdDataReadback Readback(string iso, string output, string? original,
        CancellationToken cancellationToken = default, IProgress<DiscJobProgress>? progress = null)
        => DiscPreview.Render(iso, output, original, cancellationToken, new PostProcessProgress(progress));
}
