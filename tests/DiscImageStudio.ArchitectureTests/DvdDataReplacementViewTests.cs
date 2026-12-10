using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DiscImageStudio.Burning;
using DiscImageStudio.Dvd;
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
            string original = Path.Combine(directory, "original.iso");
            DvdImageGenerator.Generate(new DvdImageRequest(drawing, original, new DvdStreamingOptions(512, 24, 58)));

            ShellViewModel shell = new(Dispatcher.CurrentDispatcher, new WindowsImapiBurner());
            shell.SelectWorkspace(Workspace.DataReplacement);
            DvdDataReplacementViewModel model = shell.DataReplacement;
            model.SourceIso = original;
            model.OutputIso = Path.Combine(directory, "processed.iso");
            model.Payload = drawing;
            model.FragmentSize = "63";
            model.CrossSector = true;
            List<double> dockPercentages = [];
            shell.PropertyChanged += (_, e) =>
            {
                if (shell.IsBusy && e.PropertyName == nameof(ShellViewModel.JobProgressValue))
                    dockPercentages.Add(shell.JobProgressValue);
            };
            Wait(model.PackCommand.ExecuteAsync(null));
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
            UiLayoutSnapshot.Save(view, "dvd-data-replacement");

            model.ShowDifference = true;
            view.UpdateLayout();
            if (after.Source != model.DifferenceImage || before.Source != model.BeforeImage)
                throw new InvalidOperationException("The difference toggle did not preserve the original preview.");
            TestRgbk(directory, model, original);
            Console.WriteLine("dvd-data-replacement-view: passed (cross-sector pack, progress, RGBK options and response, before/after)");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    });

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

        model.PlacementIndex = (int)DvdDataPlacement.WhiteSlots;
        model.ReadProtectionIndex = 2;
        model.SourceIso = color;
        if (model.CanUseWhiteSlots || model.CanUseReadProtection || model.ReadProtectionIndex != 0 ||
            model.PlacementIndex != (int)DvdDataPlacement.Texture)
            throw new InvalidOperationException("An RGBK input still offered monochrome post-processing options.");
        model.ReadProtectionIndex = 1;
        model.OutputIso = Path.Combine(directory, "color-processed.iso");
        Wait(model.PackCommand.ExecuteAsync(null));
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

    private static void Wait(Task task)
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        DispatcherFrame frame = new();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        if (!task.IsCompleted) Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
