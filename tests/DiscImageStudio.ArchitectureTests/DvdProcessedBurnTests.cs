using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using DiscImageStudio.Burning;
using DiscImageStudio.Dvd;
using DiscImageStudio.Localization;
using DiscImageStudio.ViewModels;
using DiscImageStudio.Views;

internal static class DvdProcessedBurnTests
{
    internal static void Run(string original, string processed)
    {
        var recorder = new MemoryRecorder();
        ShellViewModel shell = new(Dispatcher.CurrentDispatcher, recorder, recorder);
        var model = shell.DataReplacement;
        var burn = shell.Burn;
        shell.State.DvdOutputPath = original;
        shell.NavigateTo(Workspace.DataReplacement);
        model.OutputIso = original;
        model.SendToBurnCommand.Execute(null);
        if (shell.CurrentWorkspace != Workspace.DataReplacement || burn.UsesProcessedIso)
            throw new InvalidOperationException("An unprocessed artwork ISO was accepted.");

        model.OutputIso = processed;
        burn.ConfirmChecked = true;
        burn.AllowRewritableOverwrite = true;
        model.SendToBurnCommand.Execute(null);
        if (shell.CurrentWorkspace != Workspace.Burn || !burn.UsesProcessedIso || !burn.IsDvdBurn ||
            burn.DvdReadCompatibility || burn.ShowDvdCompatibility || burn.ShowDvdRgbkMode ||
            burn.ConfirmChecked || burn.AllowRewritableOverwrite || !burn.SourceDetails.Contains(processed) ||
            recorder.Writes != 0 || shell.CalibrationBurn.UsesProcessedIso)
            throw new InvalidOperationException("Sending the ISO did not select a fresh DVD burn source.");

        BurnView view = new(burn);
        view.Measure(new Size(1050, 940));
        view.Arrange(new Rect(0, 0, 1050, 940));
        view.UpdateLayout();
        UiLayoutSnapshot.Save(view, "dvd-processed-burn");

        int prompts = 0;
        bool approve = false;
        shell.ConfirmHandler = (_, message, _) =>
        {
            prompts++;
            if (!message.Contains(processed))
                throw new InvalidOperationException("The burn prompt did not identify the ISO.");
            return Task.FromResult(approve);
        };
        void Start()
        {
            burn.ConfirmChecked = true;
            if (!burn.StartBurnCommand.CanExecute(null))
                throw new InvalidOperationException("Prepared ISO was not ready to stream.");
            DvdDataReplacementViewTests.Wait(burn.StartBurnCommand.ExecuteAsync(null));
        }

        using var input = File.OpenRead(processed);
        var image = DvdProcessedImage.Inspect(input);
        recorder.Capacity = new OpticalMediaCapacity(image.PhysicalSectors, image.Sectors - 1);
        Start();
        if (recorder.Writes != 0 || prompts != 0 || !shell.LogText.Contains(
                L.Format("DvdReplace.BurnCapacity", image.Sectors, image.Sectors - 1)))
            throw new InvalidOperationException("An oversized ISO was not rejected before confirmation.");

        recorder.Capacity = new OpticalMediaCapacity(image.PhysicalSectors, image.Sectors);
        Start();
        if (recorder.Writes != 0 || prompts != 1 || burn.ConfirmChecked)
            throw new InvalidOperationException("Canceling the burn dialog did not prevent a write.");
        approve = true;
        Start();
        if (prompts != 2 || recorder.Writes != 1 || recorder.Request is not { } request ||
            request.ContentLength != image.Length || request.MediaKind != OpticalBurnMediaKind.DvdData ||
            request.RequiredDvdRwMediaId != (image.ColorMedia == DvdRgbkMediaKind.DvdRw ? DvdRgbkStreamingGenerator.MediaId : null) ||
            request.RequiredDvdRecordableTotalSectors != (image.ColorMedia == DvdRgbkMediaKind.DvdR ? image.PhysicalSectors : null) ||
            !SHA256.HashData(input).SequenceEqual(recorder.Hash))
            throw new InvalidOperationException("The simulated DVD write did not preserve the processed ISO. " + shell.LogText);

        // Simulate an older selection without changing the user's file.
        burn.SetProcessedIso(image with { LastWriteTimeUtc = image.LastWriteTimeUtc.AddSeconds(-1) });
        Start();
        if (recorder.Writes != 1 || prompts != 2 || !shell.LogText.Contains(L.T("DvdReplace.BurnChanged")))
            throw new InvalidOperationException("A changed ISO reached the burn confirmation.");

        burn.UseProjectCommand.Execute(null);
        if (burn.UsesProcessedIso || burn.ConfirmChecked)
            throw new InvalidOperationException("Could not return to the project source.");
        shell.NavigateTo(Workspace.DataReplacement);
        model.SendToBurnCommand.Execute(null);
        shell.NavigateTo(Workspace.Export);
        shell.NavigateTo(Workspace.Burn);
        if (burn.UsesProcessedIso)
            throw new InvalidOperationException("A normal burn entry inherited the previous processed ISO.");
        Console.WriteLine($"dvd-processed-burn: matching SHA-256 for {image.Length:N0} bytes ({image.ColorMedia}, {image.PhysicalSectors} sectors, simulated recorder)");
    }

    private sealed class MemoryRecorder : IOpticalDiscBurner, IOpticalDriveProbe
    {
        public OpticalMediaCapacity Capacity { get; set; } = new(0, 0);
        public int Writes { get; private set; }
        public OpticalBurnRequest? Request { get; private set; }
        public byte[] Hash { get; private set; } = [];

        public Task<OpticalDriveProbeResult> ProbeAsync(string? preferredDeviceId = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new OpticalDriveProbeResult([], null, null));

        public Task<IReadOnlyList<OpticalBurnDevice>> GetDevicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OpticalBurnDevice>>([new("memory", "DVD (simulation)", [])]);

        public Task<long> GetMediaSectorCountAsync(string deviceId, OpticalBurnMediaKind mediaKind,
            CancellationToken cancellationToken = default) => Task.FromResult(Capacity.TotalSectors);

        public Task<OpticalMediaCapacity> GetMediaCapacityAsync(string deviceId, OpticalBurnMediaKind mediaKind,
            CancellationToken cancellationToken = default) => Task.FromResult(Capacity);

        public Task<IReadOnlyList<OpticalWriteSpeed>> GetSupportedWriteSpeedsAsync(string deviceId,
            OpticalBurnMediaKind mediaKind, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OpticalWriteSpeed>>([new(4500, false)]);

        public Task<OpticalBurnResult> BurnAsync(OpticalBurnRequest request,
            IProgress<OpticalBurnProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            request.Validate();
            Writes++;
            Request = request;
            using var sha = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            request.ProduceContent(sink, cancellationToken);
            sink.FlushFinalBlock();
            Hash = sha.Hash!;
            return Task.FromResult(new OpticalBurnResult(request.DeviceId, request.MediaKind,
                request.ContentLength, TimeSpan.FromSeconds(1)));
        }
    }
}
