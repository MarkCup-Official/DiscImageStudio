using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using DiscImageStudio.Burning;
using DiscImageStudio.Dvd;
using DiscImageStudio.Dvd.PostProcessing;
using DiscImageStudio.Localization;
using DiscImageStudio.ViewModels;
using DiscImageStudio.Views;
using static DvdDataReplacementViewTests;

internal static class DvdAddressTableTests
{
    internal static void Run(string directory, string source, string payload, DvdDataReplacementViewModel model)
    {
        if (model.TableLocationIndex != 0 || !model.TableUsage.Rows.Any(row => row.Name == L.T("DvdReplace.TableSetup")))
            throw new InvalidOperationException("Missing the default inner address table or Setup breakdown.");

        string random = Path.Combine(directory, "table-test.bin");
        byte[] data = new byte[36001];
        new Random(304).NextBytes(data);
        File.WriteAllBytes(random, data);
        model.Payload = random;
        model.AdditionalFiles = [payload];
        Wait(model.MeasureArchiveCommand.ExecuteAsync("exact"));
        model.TableLocationIndex = (int)DvdAddressTableLocation.Mirrored;
        model.EndPercent = "50";
        string before = model.TableUsage.Total;
        if (model.TableUsage.Rows.Count != 5 || !model.ShowMirrorNote || model.TableUsage.Outer == "0 mm")
            throw new InvalidOperationException("The usage panel did not display both table copies.");
        model.CompressionIndex = 0;
        if (model.TableUsage.Total == before)
            throw new InvalidOperationException("Address table estimate did not respond to fragment settings.");
        model.AlignmentIndex = 6;
        model.CompressionIndex = 1;
        model.ShowOptimization = true;
        Snapshot(model);
        model.ShowOptimization = false;
        model.AlignmentIndex = 0;
        model.ReaderPath = random;
        if (!model.TableUsage.Rows.Any(row => row.Name == L.T("DvdReplace.TableReader")
            && row.Content == $"{data.Length:N0} B"))
            throw new InvalidOperationException("The custom reader was not reflected in inner usage.");
        model.ReaderPath = "";
        model.TableLocationIndex = 0;
        model.EndPercent = "75";
        model.AdditionalFiles = [];
        model.Payload = payload;
        Wait(model.MeasureArchiveCommand.ExecutionTask!);

        var size = DvdAddressTableEstimate.MeasureArchive(random, [payload], true, default);
        foreach (var location in Enum.GetValues<DvdAddressTableLocation>())
        {
            string output = Path.Combine(directory, "table-" + location + ".iso");
            var request = new DvdDataReplacementRequest(source, random, output,
                Placement: DvdDataPlacement.Random, TableLocation: location, EndPercent: 50, AdditionalFiles: [payload]);
            var estimate = DvdAddressTableEstimate.Estimate(request, size.Bytes);
            DvdDataReplacement.Pack(request);
            using var iso = File.OpenRead(output);
            var g = DiscLayout.FromImage(iso);
            var root = DiscLayout.ReadRoot(iso).Values.Single();
            if (g.Length != size.Bytes || !g.TableChecksums || g.TableLocation != location ||
                !g.Sliding || estimate.Reader.ContentBytes != root.Item2 ||
                DvdAddressTableEstimate.Read(output) != DvdAddressTableEstimate.FromIndex(g, root.Item2))
                throw new InvalidOperationException("The estimated layout did not match the authored DVD.");
            Validate(iso, g);
        }
        CheckRounding();
        CheckLegacyTables();
        Console.WriteLine("dvd-address-table: layout, estimates, SHA-256, read errors and mirrored recovery passed");
    }

    private static void CheckLegacyTables()
    {
        foreach (bool subsectors in new[] { false, true })
        {
            // WGD2 and WGD3 stored entries immediately after Setup, with no checksum.
            var old = new GameIndex
            {
                Sectors = 512, First = 42, FilesEnd = 42, Carrier = 48, UsesSectors = true,
                CrossSector = subsectors, FragmentBytes = subsectors ? 128 : 2048,
                Title = "Legacy", Hash = new byte[32], Length = 128,
            };
            var index = GameIndex.Parse(old.Bytes());
            var map = index.ReadMap((start, bytes, count) =>
            {
                if (start != 42 || count != 2048) throw new InvalidDataException("Incorrect legacy table location.");
                WhiteCodec.Put32(bytes, 0, 50);
                if (subsectors) WhiteCodec.Put32(bytes, 4, 17);
            });
            if (index.TableChecksums || map.Single().Lba != 50 || map[0].LayoutSeed != (subsectors ? 17u : 0u))
                throw new InvalidDataException("Failed to read an original WGD2/3 table.");
        }
    }

    private static void CheckRounding()
    {
        // A full table fits 252 8-byte entries and a 32-byte checksum per first sector.
        GameIndex g = new() { Sectors = 4096, FilesEnd = 52, UsesSectors = true, TableChecksums = true,
            CrossSector = true, FragmentBytes = 128, TableLocation = DvdAddressTableLocation.Mirrored };
        g.Length = 252 * g.SectorDataBytes;
        if (g.Table.InnerSectors != 1 || g.Table.OuterSectors != 1)
            throw new InvalidOperationException("Checksum alignment wasted a full sector.");
        g.Length++;
        if (g.Table.InnerSectors != 2 || g.Table.OuterSectors != 2)
            throw new InvalidOperationException("The checksum trailer was not reserved.");
        g.TableLocation = DvdAddressTableLocation.Split;
        if (g.Table.InnerSectors != 1 || g.Table.OuterSectors != 1 || g.Table.InnerBytes != g.Table.OuterBytes)
            throw new InvalidOperationException("The two halves are unbalanced.");
    }

    private static void Validate(FileStream iso, GameIndex g)
    {
        AddressTable t = g.Table;
        var geometry = new SpiralMap(g).Geometry;
        double limit = geometry.ArcLengthAtRadius((g.Inner + g.Outer) / 2) / geometry.TrackLengthMm * g.Sectors;
        void Read(uint start, byte[] bytes, int count)
        {
            iso.Position = start * 2048L;
            iso.ReadExactly(bytes, 0, count);
            if (!SHA256.HashData(bytes.AsSpan(0, count - 32)).AsSpan().SequenceEqual(bytes.AsSpan(count - 32)))
                throw new InvalidDataException("Incorrect SHA-256 trailer.");
        }
        var map = g.ReadMap(Read);
        if (map.Any(entry => entry.Lba < t.InnerEnd || entry.Lba + g.SectorsPerUnit > Math.Min(limit, t.OuterStart))
            || t.InnerStart != g.FilesEnd || t.OuterStart + t.OuterSectors != g.Sectors)
            throw new InvalidOperationException("Tables or payload crossed a physical boundary.");
        if (t.Location != DvdAddressTableLocation.Mirrored)
            return;
        var recovered = g.ReadMap((lba, bytes, count) =>
        {
            if (lba == t.InnerStart) throw new IOException("Simulated unreadable A");
            Read(lba, bytes, count);
        });
        if (!map.SequenceEqual(recovered))
            throw new InvalidOperationException("A failed read did not switch to backup B.");
        var viaB = g.ReadMap((lba, bytes, count) =>
        {
            Read(lba, bytes, count);
            if (lba == t.InnerStart) bytes[0] ^= 1;
        });
        if (!map.SequenceEqual(viaB))
            throw new InvalidOperationException("A corrupt entry did not switch to backup B.");
        try
        {
            g.ReadMap((lba, bytes, count) =>
            {
                Read(lba, bytes, count);
                bytes[count - 1] ^= 1;
            });
            throw new InvalidOperationException("Accepted two corrupt address tables.");
        }
        catch (InvalidDataException ex) when (ex.InnerException is AggregateException) { }
    }

    private static void Snapshot(DvdDataReplacementViewModel model)
    {
        model.ShowTableDetails = true;
        DvdDataReplacementView view = new(model);
        var size = new Size(1370, 1620);
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
        UiLayoutSnapshot.Save(view, "dvd-address-table");
        model.ShowTableDetails = false;
    }

    // Explicit integration test. Read the provided drawing and payload, author
    // only a temporary disc and compare its SHA-256 against a simulated recorder.
    internal static void FullDisc(string original, string payload)
    {
        ShellViewModel shell = new(Dispatcher.CurrentDispatcher, new WindowsImapiBurner(), new NoDriveProbe());
        shell.State.DvdOutputPath = original;
        shell.NavigateTo(Workspace.DataReplacement);
        var model = shell.DataReplacement;
        model.Payload = payload;
        model.TableLocationIndex = (int)DvdAddressTableLocation.Mirrored;
        model.PlacementIndex = (int)DvdDataPlacement.Random;
        model.GroupingPercent = 50;
        model.EndPercent = "50";
        Wait(model.MeasureArchiveCommand.ExecuteAsync("exact"));
        var estimate = model.TableUsage;
        Snapshot(model);
        string temp = Path.Combine(Path.GetTempPath(), "dvd-mirror-" + Guid.NewGuid().ToString("N") + ".iso");
        try
        {
            model.OutputIso = temp;
            Wait(model.PackCommand.ExecuteAsync(null));
            if (!File.Exists(temp) || estimate.Rows.Count != model.TableUsage.Rows.Count)
                throw new InvalidOperationException("Full-size layout mismatch. " + shell.LogText);
            using var iso = File.OpenRead(temp);
            var g = DiscLayout.FromImage(iso);
            Validate(iso, g);
            if (!model.TableUsage.Rows.Any(row => row.Content == $"{g.EncodedBytes + 32:N0} B"))
                throw new InvalidDataException("The UI did not switch to the authored size.");
            Snapshot(model);
            Console.WriteLine($"ZIP={g.Length} old={g.FragmentCount * 8L + 32} packed={g.PackedBytes + 32} encoded={g.EncodedBytes + 32} per copy");
            DvdOptimizationTests.VerifyRead(iso, g, model.GroupingPercent);
            Console.WriteLine($"Mirrored tables, {g.Sectors:N0} sectors at 50% radial payload limit");
            foreach (var row in model.TableUsage.Rows)
                Console.WriteLine($"{row.Name}, LBA {row.Lba}, {row.Content}, {row.Allocated}, {row.Width}");
            DvdProcessedBurnTests.Run(original, temp);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
