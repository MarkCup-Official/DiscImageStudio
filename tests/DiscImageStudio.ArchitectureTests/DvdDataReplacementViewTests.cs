using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DiscImageStudio.Burning;
using DiscImageStudio.Controls;
using DiscImageStudio.Dvd;
using DiscImageStudio.Core;
using DiscImageStudio.Dvd.PostProcessing;
using DiscImageStudio.ImageIO;
using DiscImageStudio.Localization;
using DiscImageStudio.ViewModels;
using DiscImageStudio.Views;

internal static class DvdDataReplacementViewTests
{
    internal static void Run() => WpfTestHost.Run(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "dvd-replacement-view-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string drawing = Path.Combine(directory, "drawing.png");
            byte[] pixels = Enumerable.Range(0, 64 * 64).Select(i => (byte)(i % 64 * 4)).ToArray();
            RasterCodec.SavePng(drawing, 64, 64, pixels, grayscale: true);
            string original = Path.Combine(directory, "法棍.测试.iso");
            DvdImageGenerator.Generate(new DvdImageRequest(drawing, original, new DvdStreamingOptions(512, 24, 58)));

            ShellViewModel shell = new(Dispatcher.CurrentDispatcher, new WindowsImapiBurner(), new NoDriveProbe());
            TestExportPaths(shell, original);
            DvdDataReplacementViewModel model = shell.DataReplacement;
            shell.ConfirmHandler = (_, _, _) => throw new InvalidOperationException("Unexpected overwrite prompt for new ISO.");
            model.Payload = drawing;
            if (model.GroupingPercent != 0 || !model.RefineTexture || model.FragmentSize != "128" || !model.CrossSector || model.PlacementIndex != (int)DvdDataPlacement.Texture)
                throw new InvalidOperationException("Expected cross-sector texture matching at 128 bytes.");
            model.ReaderName = "光影纪念册";
            model.DirectOpen = true;
            if (model.CanSkipOpening || model.ReaderActionIndex != (int)DvdReaderAction.Image)
                throw new InvalidOperationException("Direct open did not select the image action.");
            model.EndPercent = "75";
            Wait(model.LoadMapCommand.ExecuteAsync(null));
            VerifyBrush(model);
            if (model.Artwork is null || !model.UsesMedia || model.ZoneOverlay is null
                || model.WriteRing.FillContains(new Point(200, 6)))
                throw new InvalidOperationException("The safe-zone artwork or radial overlays are missing.");
            List<double> dockPercentages = [];
            shell.PropertyChanged += (_, e) =>
            {
                if (shell.IsBusy && e.PropertyName == nameof(ShellViewModel.JobProgressValue))
                    dockPercentages.Add(shell.JobProgressValue);
            };
            Wait(model.PackCommand.ExecuteAsync(null));
            using (FileStream iso = File.OpenRead(model.OutputIso))
            {
                GameIndex info = DiscLayout.FromImage(iso);
                if (!info.Reader.DirectOpen || info.Reader.Name != model.ReaderName || info.Reader.Action != DvdReaderAction.Image ||
                    info.Reader.Media != "drawing.png" || !info.CrossSector || info.FragmentBytes != 128)
                    throw new InvalidOperationException("Reader or layout options were lost during authoring.");
            }
            VerifyRegion(original, model.OutputIso, 0, 75, [], ReadMask(model));
            Wait(model.ReadbackCommand.ExecuteAsync(null));
            if (!dockPercentages.Any(value => value is > 0 and < 100)
                || !shell.LogText.Contains(L.T("DvdReplace.Progress.Write"), StringComparison.Ordinal)
                || !shell.LogText.Contains(L.T("DvdReplace.Progress.Read"), StringComparison.Ordinal))
                throw new InvalidOperationException("DVD pack and read-back progress did not reach the job dock and log.");

            DvdDataReplacementView view = new(model);
            view.Measure(new Size(1050, 1080));
            view.Arrange(new Rect(0, 0, 1050, 1080));
            view.UpdateLayout();
            var before = (Image)((ScrollViewer)view.FindName("BeforeScroll")).Content;
            var after = (Image)((ScrollViewer)view.FindName("AfterScroll")).Content;
            if (model.BeforeImage is null || model.AfterImage is null || model.DifferenceImage is null
                || before.Source != model.BeforeImage || after.Source != model.AfterImage)
                throw new InvalidOperationException("The page did not display both read-back images.");
            ClickMode(view, "OptionBRadio", "DvdReplace.Brush");
            if (!model.IsEraser || !model.DirectOpen)
                throw new InvalidOperationException("The eraser toggle affected Setup or did not select the eraser.");
            ClickMode(view, "OptionARadio", "DvdReplace.Brush");
            if (model.IsEraser)
                throw new InvalidOperationException("Could not return to the paint brush.");
            UiLayoutSnapshot.Save(view, "dvd-data-replacement");

            ClickMode(view, "OptionARadio");
            if (!model.CanSkipOpening)
                throw new InvalidOperationException("Extract mode did not restore the do-not-open option.");
            model.ReaderActionIndex = (int)DvdReaderAction.Recover;
            if (model.UsesMedia)
                throw new InvalidOperationException("Extract-only mode retained the media selector.");
            ClickMode(view, "OptionBRadio");
            if (!model.DirectOpen || model.CanSkipOpening || model.ReaderActionIndex != (int)DvdReaderAction.Image)
                throw new InvalidOperationException("The Setup selector did not restore the image action.");
            VerifyLightSetupOptions(model);
            model.ShowDifference = true;
            view.UpdateLayout();
            if (after.Source != model.DifferenceImage || before.Source != model.BeforeImage)
                throw new InvalidOperationException("The difference toggle did not preserve the original preview.");
            TestOverwrite(shell, model);
            DvdProcessedBurnTests.Run(original, model.OutputIso);
            model.UndoZoneCommand.Execute(null);
            model.ReaderPath = "external.exe";
            if (model.ZoneOverlay != null || model.UsesMedia || model.BuiltInReader)
                throw new InvalidOperationException("Undo or external reader options are inconsistent.");
            model.ReaderPath = "";
            DvdAddressTableTests.Run(directory, original, drawing, model);
            DvdSlidingTests.CheckIntervals();
            DvdOptimizationTests.Reads();
            TestWriteRegion(directory, original);
            TestRgbk(directory, model, original);
            // Allow the final selection to complete its queued ItemsControl layout
            // before a standalone test process tears down WPF's binding engine.
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Console.WriteLine("dvd-data-replacement-view: passed (export paths, ISO burn stream, overwrite confirmation, Setup modes, brush/erase/undo, inner metadata, write regions, cross-sector pack, progress, RGBK options and response, before/after)");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    });

    private static void TestExportPaths(ShellViewModel shell, string original)
    {
        var model = shell.DataReplacement;
        string directory = Path.GetDirectoryName(original)!;
        string expected = Path.Combine(directory, "法棍.测试_with-data.iso");
        shell.State.DvdOutputPath = original;
        shell.NavigateTo(Workspace.DataReplacement);
        if (model.SourceIso != original || model.OutputIso != expected)
            throw new InvalidOperationException("DVD export paths were not populated on navigation.");

        string another = Path.Combine(directory, "新 盘.ISO");
        model.ApplyExportPath(another, regenerated: true);
        if (model.SourceIso != another || model.OutputIso != Path.Combine(directory, "新 盘_with-data.iso"))
            throw new InvalidOperationException("The suggested output did not follow the new export.");
        model.SourceIso = original;
        if (model.OutputIso != expected)
            throw new InvalidOperationException("Choosing a different original did not update the default output.");
        model.OutputIso = Path.Combine(directory, "custom.iso");
        string manual = Path.Combine(directory, "手动.iso");
        model.SourceIso = manual;
        shell.NavigateTo(Workspace.Export);
        shell.NavigateTo(Workspace.DataReplacement);
        if (model.SourceIso != manual || model.OutputIso != Path.Combine(directory, "custom.iso"))
            throw new InvalidOperationException("Navigation discarded a manual path.");
        model.UseLastExportCommand.Execute(null);
        if (model.SourceIso != original || model.OutputIso != expected)
            throw new InvalidOperationException("Using the export did not restore the two default paths.");
    }

    // Background device warnings must not affect the ISO-only job log assertions.
    internal sealed class NoDriveProbe : IOpticalDriveProbe
    {
        public Task<OpticalDriveProbeResult> ProbeAsync(string? preferredDeviceId = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new OpticalDriveProbeResult([], null, null));
    }

    private static void TestOverwrite(ShellViewModel shell, DvdDataReplacementViewModel model)
    {
        string target = model.OutputIso;
        byte[] previous = File.ReadAllBytes(target);
        var preview = model.AfterImage;
        string log = shell.LogText;
        ConfirmModal modal = new();
        shell.ConfirmHandler = modal.ShowAsync;
        model.ReaderName = "Updated";

        Task declined = model.PackCommand.ExecuteAsync(null);
        if (!modal.IsOpen || shell.IsBusy || !((TextBlock)modal.FindName("MessageText")).Text.Contains(target) ||
            !Equals(((Button)modal.FindName("ConfirmButton")).Content, L.T("DvdReplace.Overwrite")))
            throw new InvalidOperationException("Missing overwrite prompt or wrong target path.");
        modal.Measure(new Size(620, 360));
        modal.Arrange(new Rect(0, 0, 620, 360));
        modal.UpdateLayout();
        UiLayoutSnapshot.Save(modal, "dvd-overwrite");
        ((Button)modal.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(declined);
        if (shell.LogText != log)
            throw new InvalidOperationException("Log changed while declining overwrite: " + shell.LogText[Math.Min(log.Length, shell.LogText.Length)..]);
        if (model.AfterImage != preview)
            throw new InvalidOperationException("Declining overwrite changed the preview.");
        if (!previous.SequenceEqual(File.ReadAllBytes(target)))
            throw new InvalidOperationException("Declining overwrite changed the ISO.");

        var request = new DvdDataReplacementRequest(model.SourceIso, model.Payload, target);
        try
        {
            DvdDataReplacement.Pack(request);
            throw new InvalidOperationException("Unattended overwrite was accepted.");
        }
        catch (IOException) { }

        using (var cancel = new CancellationTokenSource())
        {
            try
            {
                DvdDataReplacement.Pack(request with { Overwrite = true }, cancellationToken: cancel.Token,
                    progress: new CancelDuringWrite(cancel));
                throw new InvalidOperationException("Canceled overwrite published an ISO.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        if (!previous.SequenceEqual(File.ReadAllBytes(target)) ||
            Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.partial").Any())
            throw new InvalidOperationException("A canceled overwrite damaged the old image or leaked a partial file.");

        // An in-use target cannot be replaced on Windows. The old image must
        // survive a publish failure even after the new file has been written.
        using (File.OpenRead(target))
        {
            try
            {
                DvdDataReplacement.Pack(request with { Overwrite = true });
                throw new InvalidOperationException("A locked ISO was replaced.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!previous.SequenceEqual(File.ReadAllBytes(target)) ||
            Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.partial").Any())
            throw new InvalidOperationException("Failed publication lost the old ISO or leaked a partial file.");

        Task accepted = model.PackCommand.ExecuteAsync(null);
        if (!modal.IsOpen)
            throw new InvalidOperationException("Retry did not ask for overwrite approval.");
        ((Button)modal.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(accepted);
        using (FileStream iso = File.OpenRead(target))
            if (DiscLayout.FromImage(iso).Reader.Name != model.ReaderName || model.AfterImage != null)
                throw new InvalidOperationException("The approved job did not replace the ISO and invalidate the preview.");

        shell.ConfirmHandler = (_, _, _) => throw new InvalidOperationException("An input file was offered for overwrite.");
        model.OutputIso = model.SourceIso;
        Wait(model.PackCommand.ExecuteAsync(null));
        model.OutputIso = target;
        foreach (string input in new[] { model.SourceIso, model.SourceIso + ".json", model.Payload })
        {
            if (!(request with { OutputIso = input, Overwrite = true }).OutputConflictsWithInput())
                throw new InvalidOperationException("Overwrite failed to protect an input.");
        }
        shell.ConfirmHandler = null;
    }

    private sealed class CancelDuringWrite(CancellationTokenSource cancellation) : IProgress<DiscJobProgress>
    {
        public void Report(DiscJobProgress progress)
        {
            if (progress.Stage == "write" && progress.Fraction > 0.9)
                cancellation.Cancel();
        }
    }

    private static void ClickMode(DependencyObject root, string option, string label = "DvdReplace.Extract")
    {
        SegmentedControl? FindSelector(DependencyObject node)
        {
            if (node is SegmentedControl selector && selector.LabelA == L.T(label))
                return selector;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindSelector(VisualTreeHelper.GetChild(node, i)) is { } child)
                    return child;
            return null;
        }
        var selector = FindSelector(root) ?? throw new InvalidOperationException("Missing mode selector for " + label + ".");
        ((RadioButton)selector.FindName(option)).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
    }

    private static void VerifyLightSetupOptions(DvdDataReplacementViewModel model)
    {
        var palettes = Application.Current.Resources.MergedDictionaries;
        var light = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/DiscImageStudio;component/Themes/Palette.Light.xaml"),
        };
        palettes.Insert(1, light);
        try
        {
            DvdDataReplacementView view = new(model);
            view.Measure(new Size(1050, 1080));
            view.Arrange(new Rect(0, 0, 1050, 1080));
            view.UpdateLayout();
            ClickMode(view, "OptionARadio");
            if (model.DirectOpen || !model.CanSkipOpening)
                throw new InvalidOperationException("The light theme Setup selector did not switch to extraction.");
            model.ReaderActionIndex = (int)DvdReaderAction.Recover;
            view.UpdateLayout();
            ClickMode(view, "OptionBRadio", "DvdReplace.Brush");
            UiLayoutSnapshot.Save(view, "dvd-data-replacement-light");
            ClickMode(view, "OptionARadio", "DvdReplace.Brush");
        }
        finally
        {
            palettes.Remove(light);
        }
    }

    private static byte[] ReadMask(DvdDataReplacementViewModel model)
    {
        const int size = DvdProtectionMask.Size;
        byte[] pixels = new byte[size * size];
        model.ZoneOverlay!.CopyPixels(pixels, size, 0);
        return pixels;
    }

    private static void VerifyBrush(DvdDataReplacementViewModel model)
    {
        const int size = DvdProtectionMask.Size;
        model.BrushSize = 32;
        model.PaintZone(new Point(120, 100), new Point(200, 72), newStroke: true, erase: false);
        model.PaintZone(new Point(200, 72), new Point(275, 100), newStroke: false, erase: false);
        byte[] painted = ReadMask(model);
        if (painted[86 * size + 160] == 0 || painted[86 * size + 240] == 0 || painted[72 * size + 200] == 0
            || painted[40 * size + 200] != 0)
            throw new InvalidOperationException("The brush did not connect fast pointer movements.");
        model.BrushSize = 10;
        model.PaintZone(new Point(200, 72), new Point(200, 72), newStroke: true, erase: true);
        byte[] erased = ReadMask(model);
        if (erased[72 * size + 200] != 0 || erased[82 * size + 200] == 0)
            throw new InvalidOperationException("The eraser did not honor its diameter.");
        model.ClearZonesCommand.Execute(null);
        if (model.ZoneOverlay != null || !model.UndoZoneCommand.CanExecute(null))
            throw new InvalidOperationException("Clear could not be undone.");
        model.UndoZoneCommand.Execute(null);
        if (!ReadMask(model).SequenceEqual(erased))
            throw new InvalidOperationException("Undo did not restore the erased stroke.");
        model.UndoZoneCommand.Execute(null);
        if (!ReadMask(model).SequenceEqual(painted))
            throw new InvalidOperationException("Undo did not restore the original brush stroke.");
        model.BrushSize = 32;
    }

    private static void TestWriteRegion(string directory, string original)
    {
        string payload = Path.Combine(directory, "sample.mp4");
        byte[] bytes = new byte[40_000];
        new Random(31).NextBytes(bytes);
        File.WriteAllBytes(payload, bytes);
        // The centre square covers the entire inner filesystem including LBA 17.
        DvdSafeZone[] zones = [new(22, 22, 78, 78), new(36, 10, 64, 24)];
        var paint = new DvdZonePainter();
        paint.Paint(new Point(28, 180), new Point(56, 260), 19, 24.0 / 58, false, true);
        byte[] pixels = new byte[DvdProtectionMask.Size * DvdProtectionMask.Size];
        paint.Overlay.CopyPixels(pixels, DvdProtectionMask.Size, 0);
        var request = new DvdDataReplacementRequest(original, payload, Path.Combine(directory, "white.iso"),
            FragmentBytes: 97, CrossSector: true, ReadProtection: 1, StartPercent: 24.5, EndPercent: 82,
            ProtectionMask: paint.Snapshot(), SafeZones: zones, ReaderName: "Showtime.exe", OnComplete: DvdReaderAction.Video);
        paint.Clear(); // The request must own a stable snapshot of the painted pixels.
        foreach (var placement in new[] { DvdDataPlacement.Texture, DvdDataPlacement.Random })
        foreach (int grouping in new[] { 0, 50, 100 })
        {
            string result = Path.Combine(directory, $"{placement}-{grouping}.iso");
            var log = new List<string>();
            DvdDataReplacement.Pack(request with { OutputIso = result, Placement = placement, GroupingPercent = grouping,
                TableLocation = grouping == 0 ? DvdAddressTableLocation.Inner : grouping == 50
                    ? DvdAddressTableLocation.Split : DvdAddressTableLocation.Mirrored }, log.Add);
            if (log.Any(line => line.StartsWith("Selecting random", StringComparison.Ordinal)) != (placement == DvdDataPlacement.Random) ||
                log.Any(line => line.StartsWith("Matching file", StringComparison.Ordinal)) != (placement == DvdDataPlacement.Texture))
                throw new InvalidOperationException("The selected placement was mixed with the other mode.");
            VerifyRegion(original, result, 24.5, 82, zones, pixels);
            using var stream = File.OpenRead(result);
            var index = DiscLayout.FromImage(stream);
            DvdOptimizationTests.VerifyRead(stream, index, grouping);
            if (index.Reader.Media != "sample.mp4" || !DiscLayout.ReadRoot(stream).ContainsKey("SHOWTIME.EXE"))
                throw new InvalidOperationException("Custom ISO name or video target did not round-trip.");
        }

        string small = Path.Combine(directory, "small.wav");
        File.WriteAllBytes(small, bytes[..256]);
        var white = request with { Payload = small, Placement = DvdDataPlacement.WhiteSlots, FragmentBytes = 2048,
            CrossSector = false, ReadProtection = 0, OnComplete = DvdReaderAction.Audio, GroupingPercent = 100 };
        DvdDataReplacement.Pack(white);
        VerifyRegion(original, white.OutputIso, 24.5, 82, zones, pixels);

        // A completely painted disc has no capacity. Erase one corridor and
        // ensure every payload sector is wholly within that corridor.
        var center = new Point(200, 200);
        paint.Paint(center, center, 200, 24.0 / 58, erase: false, newStroke: true);
        var corridor = new DvdDataReplacementRequest(original, small, Path.Combine(directory, "erased.iso"),
            ProtectionMask: paint.Snapshot());
        try
        {
            DvdDataReplacement.Pack(corridor);
            throw new InvalidOperationException("File data was allowed on a fully protected disc.");
        }
        catch (IOException ex) when (ex.Message.Contains("容量不足", StringComparison.Ordinal)) { }
        paint.Paint(new Point(290, 200), new Point(380, 200), 45, 24.0 / 58, erase: true, newStroke: true);
        paint.Overlay.CopyPixels(pixels, DvdProtectionMask.Size, 0);
        DvdDataReplacement.Pack(corridor with { ProtectionMask = paint.Snapshot() });
        VerifyRegion(original, corridor.OutputIso, 0, 100, [], pixels);

        var invalid = request with { OutputIso = Path.Combine(directory, "invalid.iso") };
        foreach (var bad in new[]
        {
            invalid with { EndPercent = 22 }, invalid with { FragmentBytes = 0 },
            invalid with { SafeZones = [new(0, 0, 100, 100)] },
            invalid with { SafeZones = [new(-1, 0, 10, 10)] },
            invalid with { StartPercent = 80, EndPercent = 80.1 },
            invalid with { MediaPath = "../sample.mp4" }, invalid with { ReaderName = "NUL.exe" },
            invalid with { OnComplete = DvdReaderAction.Image },
            invalid with { DirectOpen = true, OnComplete = DvdReaderAction.Recover },
            invalid with { DirectOpen = true, ReaderPath = "third-party.exe" },
        })
        {
            try
            {
                DvdDataReplacement.Pack(bad);
                throw new InvalidOperationException("Accepted invalid placement or reader settings.");
            }
            catch (Exception error) when (error is IOException or ArgumentException or InvalidDataException) { }
            if (File.Exists(bad.OutputIso) || Directory.EnumerateFiles(directory, "*.partial").Any())
                throw new InvalidOperationException("A failed pack left partial output.");
        }
    }

    // Independently sample each changed sector, including both ends. This catches
    // centre-only filtering, writes to the second half of a pair and protection edits.
    private static void VerifyRegion(string original, string result, double start, double end, DvdSafeZone[] zones, byte[] pixels)
    {
        using var iso = File.OpenRead(result);
        var info = DiscLayout.FromImage(iso);
        byte[] before = File.ReadAllBytes(original), after = File.ReadAllBytes(result);
        double step = 38688 * info.BitNm * 1e-6;
        var geometry = DvdTrackGeometry.Create(info.Inner, info.Outer, info.Sectors * step,
            info.Linear, info.Quadratic, info.Cubic);
        var occupied = new HashSet<uint>();
        if (info.UsesSectors)
        {
            var locations = info.ReadMap((lba, table, count) =>
            {
                iso.Position = lba * 2048L;
                iso.ReadExactly(table, 0, count);
            });
            foreach (var location in locations)
                for (uint offset = 0; offset < info.SectorsPerUnit; offset++)
                    occupied.Add(location.Lba + offset);
        }
        int changes = 0;
        for (uint lba = 0; lba < info.Sectors; lba++)
        {
            int index = (int)lba * 2048;
            if (!occupied.Contains(lba) && before.AsSpan(index, 2048).SequenceEqual(after.AsSpan(index, 2048)))
                continue;
            bool metadata = (lba >= 16 && lba < info.MetadataEnd) || (info.UsesSectors && lba >= info.Table.OuterStart);
            if (metadata)
            {
                if (occupied.Contains(lba))
                    throw new InvalidOperationException("File data occupied reserved filesystem sectors.");
                continue;
            }
            changes++;
            for (int j = 0; j <= 256; j++)
            {
                (double radius, double angle) = geometry.AtArcLengthFast((lba + j / 256.0) * step);
                double radial = 100 * (radius - info.Inner) / (info.Outer - info.Inner);
                double x = 50 + 50 * radius * Math.Cos(angle) / info.Outer;
                double y = 50 + (info.Rgbk || info.Clockwise ? 50 : -50) * radius * Math.Sin(angle) / info.Outer;
                const int size = DvdProtectionMask.Size;
                int row = Math.Clamp((int)(y * size / 100), 0, size - 1);
                int col = Math.Clamp((int)(x * size / 100), 0, size - 1);
                if (radial < start || radial > end || pixels[row * size + col] != 0 ||
                    zones.Any(z => x >= z.Left && x <= z.Right && y >= z.Top && y <= z.Bottom))
                    throw new InvalidOperationException($"Write outside requested area at sector {lba}.");
            }
        }
        if (changes == 0)
            throw new InvalidOperationException("No sectors were written in the selected band.");
    }

    private static void TestRgbk(string directory, DvdDataReplacementViewModel model, string binary)
    {
        const int sectors = 512;
        const uint psn = 0x30000;
        var raw = new byte[WhiteCodec.Sector];
        byte[] mask = WhiteCodec.Mask(psn);
        for (int recipe = 0; recipe < 3; recipe++)
        {
            ReadOnlySpan<byte> template = DvdRgbkStreamingGenerator.PayloadFrameTexture(0, recipe);
            for (int i = 0; i < template.Length; i++)
                raw[i] = (byte)(template[i] ^ mask[i]);
            Vector3 before = RgbkTextureResponse.Frame(raw, 0, mask, 0);
            raw[template.Length - 1] ^= 1;
            Vector3 after = RgbkTextureResponse.Frame(raw, 0, mask, 0);
            if (DominantBand(before) != recipe || DominantBand(after) != recipe
                || !float.IsFinite(Vector3.DistanceSquared(before, after)))
                throw new InvalidOperationException("A partial RGBK overwrite lost its original dominant wavelength band.");
        }

        string color = Path.Combine(directory, "color.iso");
        using (FileStream iso = File.Create(color))
        {
            for (uint lba = 0; lba < sectors; lba++)
            {
                mask = WhiteCodec.Mask(lba + psn);
                for (int frame = 0; frame < DrawingTexture.Frames; frame++)
                {
                    int recipe = (int)((lba / 4 + frame / 6) % 4);
                    int offset = DrawingTexture.FrameStart[frame];
                    ReadOnlySpan<byte> template = DvdRgbkStreamingGenerator.PayloadFrameTexture(frame, recipe);
                    for (int i = 0; i < template.Length; i++)
                        raw[offset + i] = (byte)(template[i] ^ mask[offset + i]);
                }
                iso.Write(raw);
            }
        }
        File.WriteAllText(color + ".json", JsonSerializer.Serialize(new
        {
            format = DvdImageMetadata.RgbkPayloadFormat, startLba = 0,
            fillSectors = sectors, totalSectors = sectors, sectorBytes = WhiteCodec.Sector, iso = (object?)null,
            imageMapping = new { totalSectors = sectors, innerRadiusMm = 24, outerRadiusMm = 58, channelBitLengthNm = 133.3 },
        }));

        DvdOptimizationTests.CompareWorkers(color, 80);
        model.PlacementIndex = (int)DvdDataPlacement.WhiteSlots;
        model.ReadProtectionIndex = 2;
        model.SourceIso = color;
        if (model.CanUseWhiteSlots || model.CanUseReadProtection || model.ReadProtectionIndex != 0 ||
            model.PlacementIndex != (int)DvdDataPlacement.Texture)
            throw new InvalidOperationException("An RGBK input still offered monochrome post-processing options.");
        model.ReadProtectionIndex = 1;
        model.PlacementIndex = (int)DvdDataPlacement.Random;
        model.BrushSize = 64;
        model.PaintZone(new Point(60, 155), new Point(340, 155), newStroke: true, erase: false);
        model.OutputIso = Path.Combine(directory, "color-processed.iso");
        Wait(model.PackCommand.ExecuteAsync(null));
        VerifyRegion(color, model.OutputIso, 0, 75, [], ReadMask(model));
        string preview = Path.Combine(directory, "color-preview.png");
        DvdDataReplacement.Readback(model.OutputIso, preview, color);
        using JsonDocument report = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(preview, ".json")));
        JsonElement difference = report.RootElement.GetProperty("meanAbsoluteLinearRgbDifference");
        double[] channels = new[] { "red", "green", "blue" }.Select(key => difference.GetProperty(key).GetDouble()).ToArray();
        if (channels.Any(channel => !double.IsFinite(channel) || channel <= 0) || channels.Distinct().Count() < 2)
            throw new InvalidOperationException("The RGBK comparison did not report distinct RGB errors.");

        model.SourceIso = binary;
        if (!model.CanUseWhiteSlots || !model.CanUseReadProtection)
            throw new InvalidOperationException("Monochrome options were not restored for a binary drawing.");
    }

    private static int DominantBand(Vector3 response) => response.X > response.Y && response.X > response.Z ? 0
        : response.Y > response.Z ? 1 : 2;

    internal static void Wait(Task task)
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        DispatcherFrame frame = new();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        if (!task.IsCompleted) Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
