using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiscImageStudio.Dvd;
using DiscImageStudio.Localization;

namespace DiscImageStudio.ViewModels;

public partial class DvdDataReplacementViewModel
{
    public sealed record UsageRow(string Name, string Lba, string Content, string Allocated, string Width);
    public sealed record TableUsageDisplay(string Total, string Inner, string Outer, string Note,
        IReadOnlyList<UsageRow> Rows);

    [ObservableProperty] private bool _showTableDetails;
    [ObservableProperty] private bool _showOptimization;
    [ObservableProperty] private int _alignmentIndex;
    [ObservableProperty] private int _compressionIndex = 1;
    [ObservableProperty] private int _localIterations = 4;
    [ObservableProperty] private int _macroIterations = 12;
    [ObservableProperty] private bool _parallelMatching = true;
    [ObservableProperty] private int _workerCount;
    [ObservableProperty] private bool _denseReorder = true;
    [ObservableProperty] private int _denseThreshold = 60;
    [ObservableProperty] private bool _useTrackGeometry = true;
    public int MaxWorkers => Math.Min(256, Environment.ProcessorCount);
    private int OffsetAlignment => 1 << Math.Clamp(AlignmentIndex, 0, 11);
    private DvdTableCompression Compression => (DvdTableCompression)Math.Clamp(CompressionIndex, 0, 2);
    partial void OnGroupingPercentChanged(int value) => RefreshTableUsage();
    partial void OnAlignmentIndexChanged(int value) => RefreshTableUsage();
    partial void OnCompressionIndexChanged(int value) => RefreshTableUsage();
    public bool ShowMirrorNote => TableLocationIndex == (int)DvdAddressTableLocation.Mirrored;
    public bool ShowSplitNote => TableLocationIndex == (int)DvdAddressTableLocation.Split;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMirrorNote), nameof(ShowSplitNote))]
    private int _tableLocationIndex;
    [ObservableProperty] private TableUsageDisplay _tableUsage = new("—", "—", "—", "", []);
    private long _archiveBytes;
    private int _measurementVersion;
    private bool _archiveMeasured, _hadZone, _measuring;
    private string? _archiveError;
    private DvdAddressTableLocation SelectedTableLocation => UsesCustomGranularity && TableLocationIndex is >= 0 and <= 3
        ? (DvdAddressTableLocation)TableLocationIndex : DvdAddressTableLocation.Inner;

    partial void OnPayloadChanged(string value) => MeasureArchiveCommand.Execute(null);
    partial void OnTableLocationIndexChanged(int value) => RefreshTableUsage();
    partial void OnFragmentSizeChanged(string value) => RefreshTableUsage();
    partial void OnCrossSectorChanged(bool value) => RefreshTableUsage();
    partial void OnReaderPathChanged(string value) => RefreshTableUsage();
    partial void OnStartPercentChanged(string value) => RefreshTableUsage();
    partial void OnEndPercentChanged(string value) => RefreshTableUsage();

    [RelayCommand(AllowConcurrentExecutions = true, IncludeCancelCommand = true)]
    private async Task MeasureArchiveAsync(string? mode, CancellationToken token)
    {
        int version = ++_measurementVersion;
        string payload = Payload.Trim();
        string[] extras = AdditionalFiles;
        if (mode != "exact")
            _archiveBytes = 0;
        _archiveError = null;
        _measuring = payload.Length > 0 && UsesCustomGranularity;
        RefreshTableUsage();
        if (!_measuring)
            return;
        try
        {
            if (mode != "exact")
                await Task.Delay(220, token);
            var result = await Task.Run(() =>
                DvdAddressTableEstimate.MeasureArchive(payload, extras, mode == "exact", token), token);
            token.ThrowIfCancellationRequested();
            (_archiveBytes, _archiveMeasured) = result;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                _archiveError = L.Error(ex);
        }
        finally
        {
            if (version == _measurementVersion)
            {
                _measuring = false;
                RefreshTableUsage();
            }
        }
    }

    internal void RefreshTableUsage()
    {
        _hadZone = HasZones;
        if (string.IsNullOrWhiteSpace(SourceIso) || !File.Exists(SourceIso.Trim()))
        {
            TableUsage = new("—", "—", "—", L.T("DvdReplace.TableSource"), []);
            return;
        }
        int bytes = 2048;
        if (UsesCustomGranularity && (!int.TryParse(FragmentSize, out bytes) || bytes is < 1 or > 2048))
        {
            TableUsage = new("—", "—", "—", L.T("DvdReplace.FragmentRange"), []);
            return;
        }
        try
        {
            ParseRadius(StartPercent, out double start);
            ParseRadius(EndPercent, out double end);
            var request = new DvdDataReplacementRequest(SourceIso.Trim(), Payload.Trim(), OutputIso,
                (DvdDataPlacement)PlacementIndex, bytes, BuiltInReader ? null : ReaderPath.Trim(),
                CrossSector: CrossSector, StartPercent: start, EndPercent: end,
                ProtectionMask: UsesCustomGranularity ? null : _paint.Snapshot(), TableLocation: SelectedTableLocation,
                GroupingPercent: GroupingPercent, OffsetAlignment: OffsetAlignment, TableCompression: Compression);
            var estimate = DvdAddressTableEstimate.Estimate(request, _archiveBytes);
            TableUsage = DescribeTable(estimate);
        }
        catch (Exception ex)
        {
            TableUsage = new("—", "—", "—", L.Error(ex), []);
        }
    }

    private TableUsageDisplay DescribeTable(DvdAddressTableEstimate usage, bool actual = false)
    {
        static string Size(long bytes) => bytes switch
        {
            < 1024 => $"{bytes:N0} B",
            < 1048576 => $"{bytes / 1024.0:N2} KiB",
            _ => $"{bytes / 1048576.0:N2} MiB",
        };
        static string Width(double mm) => mm == 0 ? "0 mm" : $"{mm:0.0000000} mm";
        var rows = new List<UsageRow>();
        void Add(string key, DvdRingUsage area)
        {
            if (area.Sectors == 0) return;
            rows.Add(new(L.T("DvdReplace." + key), $"{area.StartLba:N0}–{area.StartLba + area.Sectors - 1:N0}",
                area.ContentBytes == 0 ? "—" : $"{area.ContentBytes:N0} B", Size(area.AllocatedBytes), Width(area.WidthMm)));
        }
        Add("TableReserved", usage.Reserved);
        Add("TableSystem", usage.FileSystem);
        Add(BuiltInReader ? "TableSetup" : "TableReader", usage.Reader);
        Add("TableWhiteMask", usage.WhiteMask);
        var location = SelectedTableLocation;
        Add(location switch
        {
            DvdAddressTableLocation.Mirrored => "TableA",
            DvdAddressTableLocation.Split => "TableFirst",
            _ => "TableInner",
        }, usage.InnerTable);
        Add(location switch
        {
            DvdAddressTableLocation.Mirrored => "TableB",
            DvdAddressTableLocation.Split => "TableSecond",
            _ => "TableOuter",
        }, usage.OuterTable);

        string note = !UsesCustomGranularity ? L.T("DvdReplace.TableWhite")
            : actual ? L.Format("DvdReplace.TableActual", usage.TableBytes, Size(usage.TableAllocatedBytes))
            : _measuring ? L.T("DvdReplace.TableMeasuring")
            : _archiveError ?? (_archiveBytes == 0 ? L.T("DvdReplace.TablePayload")
            : L.Format(_archiveMeasured ? "DvdReplace.TableMeasured" : "DvdReplace.TableApprox",
                usage.TableBytes, Size(usage.TableAllocatedBytes)));
        return new(usage.TableBytes == 0 ? "—" : Size(usage.TableBytes),
            Width(usage.InnerWidthMm), Width(usage.OuterWidthMm), note, rows);
    }
}
