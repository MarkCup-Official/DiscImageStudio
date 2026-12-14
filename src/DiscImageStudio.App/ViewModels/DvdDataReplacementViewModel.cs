using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiscImageStudio.Core;
using DiscImageStudio.Dvd;
using DiscImageStudio.Localization;
using DiscImageStudio.Services;

namespace DiscImageStudio.ViewModels;

public partial class DvdDataReplacementViewModel : ObservableObject
{
    internal const int MapSize = DvdProtectionMask.Size;
    private const string IsoFilter = "ISO 镜像|*.iso|所有文件|*.*";
    private readonly ShellViewModel _shell;
    private bool _isRgbkSource;
    private string _lastExportPath = string.Empty;

    internal DvdDataReplacementViewModel(ShellViewModel shell)
    {
        _shell = shell;
        _shell.BusyChanged += () => OnPropertyChanged(nameof(CanEdit));
    }

    public bool CanEdit => !_shell.IsBusy;
    public bool BuiltInReader => string.IsNullOrWhiteSpace(ReaderPath);
    public bool CanSkipOpening => !DirectOpen;
    public bool UsesMedia => BuiltInReader && ReaderActionIndex is >= 2 and <= 4;
    public bool UsesCustomGranularity => PlacementIndex != (int)DvdDataPlacement.WhiteSlots;
    public bool CanUseWhiteSlots => !_isRgbkSource;
    public bool CanUseReadProtection => CanUseWhiteSlots && UsesCustomGranularity;
    public bool HasComparison => AfterImage is not null;
    public bool HasDifference => DifferenceImage is not null;
    public BitmapSource? ComparedImage => ShowDifference && HasDifference ? DifferenceImage : AfterImage;
    public IEnumerable<string> AdditionalFileNames => AdditionalFiles.Select(Path.GetFileName).OfType<string>();

    [ObservableProperty] private string _sourceIso = string.Empty;
    [ObservableProperty] private string _outputIso = string.Empty;
    [ObservableProperty] private string _payload = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BuiltInReader), nameof(UsesMedia))]
    private string _readerPath = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSkipOpening))] private bool _directOpen;
    [ObservableProperty] private string _readerName = "Setup";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesMedia))] private int _readerActionIndex;
    [ObservableProperty] private string _mediaPath = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WriteRing))] private string _startPercent = "0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WriteRing))] private string _endPercent = "100";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WriteRing))] private double _innerRatio = 24.0 / 58;
    [ObservableProperty] private BitmapSource? _artwork;
    private readonly DvdZonePainter _paint = new();
    [ObservableProperty] private int _brushSize = 24;
    [ObservableProperty] private bool _isEraser;
    [ObservableProperty] private string _fragmentSize = "128";
    [ObservableProperty] private int _placementIndex;
    [ObservableProperty] private int _groupingPercent;
    [ObservableProperty] private bool _refineTexture = true;
    public bool IsTextureMatching => PlacementIndex == (int)DvdDataPlacement.Texture;
    [ObservableProperty] private int _readProtectionIndex;
    [ObservableProperty] private bool _crossSector = true;
    [ObservableProperty] private bool _showDifference;
    [ObservableProperty] private double _comparisonSize = 300;
    [ObservableProperty] private string[] _additionalFiles = [];
    [ObservableProperty] private BitmapSource? _beforeImage;
    [ObservableProperty] private BitmapSource? _afterImage;
    [ObservableProperty] private BitmapSource? _differenceImage;

    partial void OnDirectOpenChanged(bool value)
    {
        if (value && ReaderActionIndex == (int)DvdReaderAction.Recover)
            ReaderActionIndex = (int)DvdDataReplacement.SuggestOpenAction(Payload.Trim());
    }

    partial void OnPlacementIndexChanged(int value)
    {
        OnPropertyChanged(nameof(UsesCustomGranularity));
        OnPropertyChanged(nameof(IsTextureMatching));
        OnPropertyChanged(nameof(CanUseReadProtection));
        if (!UsesCustomGranularity)
            MeasureArchiveCommand.Cancel();
        else if (_archiveBytes == 0 && !string.IsNullOrWhiteSpace(Payload))
            MeasureArchiveCommand.Execute(null);
        RefreshTableUsage();
    }

    private static string SuggestedOutput(string source)
    {
        string path = source.Trim();
        return path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
            ? path[..^4] + "_with-data.iso" : string.Empty;
    }

    // Keep manual selections on navigation. A new project or the explicit
    // "Use DVD export" button restores both defaults.
    internal void ApplyExportPath(string path, bool reset = false, bool regenerated = false)
    {
        path = path.Trim();
        bool followsExport = string.IsNullOrWhiteSpace(SourceIso) ||
            string.Equals(SourceIso, _lastExportPath, StringComparison.OrdinalIgnoreCase);
        _lastExportPath = path;
        if (!reset && !followsExport)
            return;

        if (path != SourceIso)
            SourceIso = path;
        else if (regenerated || reset)
            RefreshSource();
        if (reset || string.IsNullOrWhiteSpace(OutputIso))
            OutputIso = SuggestedOutput(path);
    }

    partial void OnSourceIsoChanged(string? oldValue, string newValue)
    {
        if (string.IsNullOrWhiteSpace(OutputIso) ||
            string.Equals(OutputIso, SuggestedOutput(oldValue ?? string.Empty), StringComparison.OrdinalIgnoreCase))
            OutputIso = SuggestedOutput(newValue);
        RefreshSource();
    }

    private void RefreshSource()
    {
        LoadMapCommand.Cancel();
        Artwork = null;
        RefreshSourceOptions();
        RefreshTableUsage();
        ClearComparison();
    }
    partial void OnOutputIsoChanged(string value) => ClearComparison();
    partial void OnShowDifferenceChanged(bool value) => OnPropertyChanged(nameof(ComparedImage));
    partial void OnAfterImageChanged(BitmapSource? value)
    {
        OnPropertyChanged(nameof(HasComparison));
        OnPropertyChanged(nameof(ComparedImage));
    }
    partial void OnDifferenceImageChanged(BitmapSource? value)
    {
        OnPropertyChanged(nameof(HasDifference));
        OnPropertyChanged(nameof(ComparedImage));
    }
    partial void OnAdditionalFilesChanged(string[] value)
    {
        OnPropertyChanged(nameof(AdditionalFileNames));
        MeasureArchiveCommand.Execute(null);
    }

    [RelayCommand]
    private void BrowseSource()
    {
        if (_shell.Dialogs?.PickOpen(L.T("DvdReplace.Source"), L.T(IsoFilter)) is string path)
            SourceIso = path;
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        string suggested = string.IsNullOrWhiteSpace(OutputIso) ? SuggestedOutput(SourceIso) : OutputIso.Trim();
        if (_shell.Dialogs?.PickSave(L.T(IsoFilter), ".iso", suggested.Length > 0 ? suggested : "dvd-data.iso",
                overwritePrompt: false) is string path)
            OutputIso = path;
    }

    [RelayCommand]
    private void BrowseCompleted()
    {
        if (_shell.Dialogs?.PickOpen(L.T("DvdReplace.Output"), L.T(IsoFilter)) is string path)
            OutputIso = path;
    }

    [RelayCommand]
    private void UseLastExport()
    {
        string path = _shell.State.DvdOutputPath.Trim();
        if (_shell.CurrentProject?.IsDvd != false && File.Exists(path))
            ApplyExportPath(path, reset: true);
        else
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.NoExport"), ToastKind.Info);
    }

    [RelayCommand]
    private void BrowsePayload()
    {
        if (_shell.Dialogs?.PickOpen(L.T("DvdReplace.Payload"), L.T("DvdReplace.AllFiles")) is string path)
            Payload = path;
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        if (_shell.Dialogs?.PickFolder(L.T("DvdReplace.Payload")) is string path)
            Payload = path;
    }

    [RelayCommand]
    private void AddFiles()
    {
        if (_shell.Dialogs?.PickFiles(L.T("DvdReplace.AddFiles"), L.T("DvdReplace.AllFiles")) is { } paths)
            AdditionalFiles = AdditionalFiles.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    [RelayCommand]
    private void ClearFiles() => AdditionalFiles = [];

    [RelayCommand]
    private void BrowseReader()
    {
        if (_shell.Dialogs?.PickOpen(L.T("DvdReplace.Reader"), L.T("DvdReplace.ExecutableFilter")) is string path)
            ReaderPath = path;
    }

    [RelayCommand]
    private void BrowseMedia()
    {
        if (_shell.Dialogs?.PickOpen(L.T("DvdReplace.Media"), L.T("DvdReplace.AllFiles")) is string path)
            MediaPath = path;
    }

    private static bool ParseRadius(string text, out double value)
        => double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) && value is >= 0 and <= 100;

    public Geometry WriteRing
    {
        get
        {
            if (!ParseRadius(StartPercent, out double start) || !ParseRadius(EndPercent, out double end) || start >= end)
                return Geometry.Empty;
            Point center = new(MapSize / 2, MapSize / 2);
            double Radius(double percent) => MapSize / 2 * (InnerRatio + (1 - InnerRatio) * percent / 100);
            GeometryGroup group = new() { FillRule = FillRule.EvenOdd };
            group.Children.Add(new EllipseGeometry(center, Radius(end), Radius(end)));
            group.Children.Add(new EllipseGeometry(center, Radius(start), Radius(start)));
            return group;
        }
    }

    internal BitmapSource? ZoneOverlay => _paint.HasPaint ? _paint.Overlay : null;

    internal void PaintZone(Point from, Point to, bool newStroke, bool erase)
    {
        if (CanEdit && _paint.Paint(from, to, BrushSize / 2.0, InnerRatio, erase, newStroke))
            RefreshZones();
    }

    private void RefreshZones()
    {
        if (!UsesCustomGranularity && _hadZone != HasZones)
            RefreshTableUsage();
        OnPropertyChanged(nameof(ZoneOverlay));
        UndoZoneCommand.NotifyCanExecuteChanged();
        ClearZonesCommand.NotifyCanExecuteChanged();
    }

    private bool CanUndoZone => _paint.CanUndo;
    private bool HasZones => _paint.HasPaint;

    [RelayCommand(CanExecute = nameof(CanUndoZone))]
    private void UndoZone()
    {
        _paint.Undo();
        RefreshZones();
    }

    [RelayCommand(CanExecute = nameof(HasZones))]
    private void ClearZones()
    {
        _paint.Clear();
        RefreshZones();
    }

    [RelayCommand]
    private async Task LoadMapAsync(CancellationToken token)
    {
        string path = SourceIso.Trim();
        if (!File.Exists(path))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.NoExport"), ToastKind.Info);
            return;
        }
        try
        {
            var preview = await Task.Run(() => DvdDataReplacement.PreviewArtwork(path, token), token);
            token.ThrowIfCancellationRequested();
            InnerRatio = preview.InnerRadiusRatio;
            Artwork = BitmapSource.Create(preview.Image.Width, preview.Image.Height, 96, 96, PixelFormats.Bgra32, null,
                preview.Image.Pixels, preview.Image.Width * 4);
            Artwork.Freeze();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _shell.ShowToast(L.T("操作未执行"), L.Error(ex), ToastKind.Info);
        }
    }

    [RelayCommand]
    private async Task PackAsync()
    {
        if (!File.Exists(SourceIso.Trim()) || !(File.Exists(Payload.Trim()) || Directory.Exists(Payload.Trim()))
            || string.IsNullOrWhiteSpace(OutputIso))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.PackInputs"), ToastKind.Info);
            return;
        }
        RefreshSourceOptions();
        int fragmentBytes = 2048;
        if (UsesCustomGranularity && (!int.TryParse(FragmentSize, out fragmentBytes) || fragmentBytes is < 1 or > 2048))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.FragmentRange"), ToastKind.Info);
            return;
        }

        if (!ParseRadius(StartPercent, out double start) || !ParseRadius(EndPercent, out double end) || start >= end)
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.InvalidRadius"), ToastKind.Info);
            return;
        }
        DvdDataReplacementRequest request = new(SourceIso.Trim(), Payload.Trim(), OutputIso.Trim(),
            (DvdDataPlacement)PlacementIndex, fragmentBytes,
            BuiltInReader ? null : ReaderPath.Trim(), AdditionalFiles,
            CanUseReadProtection ? (byte)ReadProtectionIndex : (byte)0, UsesCustomGranularity && CrossSector,
            string.IsNullOrWhiteSpace(ReaderName) ? "Setup" : ReaderName.Trim(),
            BuiltInReader ? (DvdReaderAction)ReaderActionIndex : DvdReaderAction.Recover,
            UsesMedia ? MediaPath.Trim() : null, start, end, DirectOpen: BuiltInReader && DirectOpen,
            ProtectionMask: _paint.Snapshot(), TableLocation: SelectedTableLocation,
            GroupingPercent: GroupingPercent, RefineTexture: RefineTexture,
            OffsetAlignment: OffsetAlignment, TableCompression: Compression, LocalIterations: LocalIterations,
            MacroIterations: MacroIterations, ParallelMatching: ParallelMatching, WorkerCount: WorkerCount,
            UseTrackGeometry: UseTrackGeometry, DenseReorder: DenseReorder, DenseThreshold: DenseThreshold);
        if (request.OutputConflictsWithInput() || Directory.Exists(request.OutputIso))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.OutputConflict"), ToastKind.Info);
            return;
        }
        if (File.Exists(request.OutputIso))
        {
            string output = Path.GetFullPath(request.OutputIso);
            if (!await _shell.ConfirmAsync(L.T("DvdReplace.OverwriteTitle"),
                    L.Format("DvdReplace.OverwriteMessage", output), L.T("DvdReplace.Overwrite")))
                return;
            request = request with { OutputIso = output, Overwrite = true };
        }

        MeasureArchiveCommand.Cancel();
        _measurementVersion++;
        _measuring = false;
        long archiveBytes = 0;
        if (await _shell.RunImageJobAsync(L.T("DvdReplace.Packing"), request.OutputIso,
                (progress, token) => DvdDataReplacement.Pack(request, cancellationToken: token, progress: progress,
                    reportArchiveSize: length => archiveBytes = length),
                formatLoggedProgress: FormatProgress))
        {
            _archiveBytes = archiveBytes;
            _archiveMeasured = true;
            _archiveError = null;
            ClearComparison();
            try
            {
                TableUsage = DescribeTable(DvdAddressTableEstimate.Read(request.OutputIso), true);
                return;
            }
            catch (IOException) { /* Output moved after authoring. Fall back to the estimate. */ }
            catch (UnauthorizedAccessException) { }
        }
        RefreshTableUsage();
    }

    [RelayCommand]
    private void SendToBurn()
    {
        if (!CanEdit || !_shell.Burn.IsSetupEnabled)
            return;
        string path = OutputIso.Trim();
        if (!File.Exists(path))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.BurnMissing"), ToastKind.Info);
            return;
        }
        DvdProcessedImage image;
        try
        {
            using var input = File.OpenRead(path);
            image = DvdProcessedImage.Inspect(input);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or FormatException or OverflowException)
        {
            _shell.ShowToast(L.T("DvdReplace.BurnInvalid"), L.Error(ex), ToastKind.Warning);
            return;
        }

        _shell.Burn.SetProcessedIso(image);
        _shell.NavigateTo(Workspace.Burn);
    }

    [RelayCommand]
    private async Task ReadbackAsync()
    {
        string original = SourceIso.Trim(), output = OutputIso.Trim();
        if (!File.Exists(original) || !File.Exists(output))
        {
            _shell.ShowToast(L.T("操作未执行"), L.T("DvdReplace.CompareInputs"), ToastKind.Info);
            return;
        }

        string previewPath = TempFiles.GetCacheFilePath($"dvd-live-postprocess-{Guid.NewGuid():N}.png");
        BitmapSource? originalImage = null, resultImage = null, difference = null;
        if (await _shell.RunImageJobAsync(L.T("DvdReplace.Reading"), previewPath, (progress, token) =>
            {
                try
                {
                    DvdDataReadback result = DvdDataReplacement.Readback(output, previewPath, original, token, progress);
                    originalImage = LoadBitmap(result.BeforePath!);
                    resultImage = LoadBitmap(result.AfterPath);
                    difference = result.DifferencePath is string path ? LoadBitmap(path) : null;
                    return new DiscImageResult(previewPath);
                }
                finally
                {
                    string report = Path.ChangeExtension(previewPath, ".json");
                    JobDiagnostics.TryCleanup(() => File.Delete(report), _shell.AppendLog, report);
                }
            }, formatLoggedProgress: FormatProgress))
        {
            BeforeImage = originalImage;
            AfterImage = resultImage;
            DifferenceImage = difference;
            ShowDifference = false;
        }
    }

    private static BitmapSource LoadBitmap(string path)
    {
        using FileStream stream = File.OpenRead(path);
        BitmapFrame frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    private static string FormatProgress(DiscJobProgress progress) => progress.Stage switch
    {
        "archive" => L.T("DvdReplace.Progress.Archive"),
        "scan" => L.T("DvdReplace.Progress.Scan"),
        "match" => L.T("DvdReplace.Progress.Match"),
        "random" => L.T("DvdReplace.Progress.Random"),
        "refine" => L.T("DvdReplace.Progress.Refine"),
        "write" => L.T("DvdReplace.Progress.Write"),
        "publish" => L.T("DvdReplace.Progress.Publish"),
        "read" => L.T("DvdReplace.Progress.Read"),
        "preview" => L.T("DvdReplace.Progress.Preview"),
        _ => progress.Message,
    };

    private void RefreshSourceOptions()
    {
        string path = SourceIso.Trim();
        var metadata = path.Length != 0 ? DvdImageMetadata.TryLoad(path) : null;
        bool isRgbk = metadata?.IsRgbk == true;
        if (Artwork is null)
            InnerRatio = metadata is null ? 24.0 / 58 : metadata.InnerRadiusMm / metadata.OuterRadiusMm;
        bool changed = _isRgbkSource != isRgbk;
        _isRgbkSource = isRgbk;
        if (isRgbk)
        {
            ReadProtectionIndex = 0;
            if (!UsesCustomGranularity)
                PlacementIndex = (int)DvdDataPlacement.Texture;
        }
        if (changed)
        {
            OnPropertyChanged(nameof(CanUseWhiteSlots));
            OnPropertyChanged(nameof(CanUseReadProtection));
        }
    }

    private void ClearComparison()
    {
        ShowDifference = false;
        BeforeImage = null;
        AfterImage = null;
        DifferenceImage = null;
    }
}
