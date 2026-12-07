using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunEmulationGuidedChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-emuguided-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new LibraryStore(Path.Combine(tempRoot, "library.db"));
            await store.InitializeAsync();

            var fakeEmu = Path.Combine(tempRoot, "snes9x.exe");
            var fakeRetroArch = Path.Combine(tempRoot, "retroarch.exe");
            var missingCore = Path.Combine(tempRoot, "cores", "missing_libretro.dll");
            await File.WriteAllTextAsync(fakeEmu, "emu");
            await File.WriteAllTextAsync(fakeRetroArch, "ra");

            // 1. EmulatorProfileValidator detects missing exe/core and previews dry-run args
            var okProfile = await store.SaveEmulatorProfileAsync(new EmulatorProfile(
                0, "Snes9x", "snes9x", fakeEmu, "\"{rom}\"", tempRoot, "", "snes", false, true, DateTimeOffset.UtcNow));
            var okReport = EmulatorProfileValidator.Validate(okProfile, @"C:\ROMs\SMW.sfc");
            Check(okReport.IsReady && okReport.Issues.Count == 0 && okReport.DryRunCommandPreview.Contains("SMW.sfc", StringComparison.OrdinalIgnoreCase),
                "EmulatorProfileValidator aprueba perfil válido y genera vista previa dry-run");

            var badCoreProfile = new EmulatorProfile(
                0, "RetroArch SNES", "retroarch", fakeRetroArch, "-L \"{core}\" \"{rom}\"", tempRoot, missingCore, "snes", false, true, DateTimeOffset.UtcNow);
            var badCoreReport = EmulatorProfileValidator.Validate(badCoreProfile);
            Check(!badCoreReport.IsReady && badCoreReport.Issues.Any(i => i.Code == "MissingCore"),
                "EmulatorProfileValidator detecta core DLL de RetroArch ausente");

            var placeholderCoreProfile = new EmulatorProfile(
                0, "RetroArch Default", "retroarch", fakeRetroArch, "-L \"<core>\" \"{rom}\"", tempRoot, "", "snes", false, true, DateTimeOffset.UtcNow);
            var placeholderCoreReport = EmulatorProfileValidator.Validate(placeholderCoreProfile);
            Check(placeholderCoreReport.Issues.Any(i => i.Code == "NoRetroArchCore"),
                "EmulatorProfileValidator avisa cuando RetroArch solo conserva el marcador <core> sin configurar");

            // 2. Incremental rescan classifies New, Unchanged, SkippedWithReason, Duplicate, and skips redundant SQLite updates
            var romDir = Path.Combine(tempRoot, "snes-roms");
            Directory.CreateDirectory(romDir);
            var rom1 = Path.Combine(romDir, "Chrono Trigger (USA).sfc");
            var readme = Path.Combine(romDir, "notes.txt");
            var emptyRom = Path.Combine(romDir, "corrupt-empty.sfc");
            await File.WriteAllBytesAsync(rom1, Enumerable.Range(0, 2048).Select(i => (byte)(i & 0xFF)).ToArray());
            await File.WriteAllTextAsync(readme, "not a rom");
            await File.WriteAllBytesAsync(emptyRom, []);

            var folder = await store.SaveRomScanFolderAsync(new RomScanFolder(
                0, romDir, "snes", 3, okProfile.Id, true, "", true, null));
            var scanner = new RomScannerService(store, new RomHashCalculator());

            var preview1 = await scanner.ScanFolderAsync(folder, okProfile, refreshRaIndex: false);
            Check(preview1.NewCount == 1
                && preview1.SkippedFileDetails.Any(s => s.ReasonCode == "UnsupportedExtension" && s.FilePath.EndsWith("notes.txt", StringComparison.OrdinalIgnoreCase))
                && preview1.SkippedFileDetails.Any(s => s.ReasonCode == "EmptyFile" && s.FilePath.EndsWith("corrupt-empty.sfc", StringComparison.OrdinalIgnoreCase)),
                "RomScannerService clasifica New y reporta SkippedWithReason exactos para extensión no admitida y archivo vacío");

            var import1 = await store.ImportScannedRomsAsync(folder, okProfile, preview1.Candidates);
            Check(import1.Added == 1 && import1.Updated == 0 && import1.Unchanged == 0,
                "Primera importación añade 1 ROM nueva");

            // Second scan with NO file changes -> MUST classify Unchanged and perform 0 redundant SQLite updates!
            var preview2 = await scanner.ScanFolderAsync(folder, okProfile, refreshRaIndex: false);
            Check(preview2.UnchangedCount == 1 && preview2.NewCount == 0 && preview2.UpdatedCount == 0,
                "Segundo escaneo sin cambios clasifica la ROM como Unchanged");
            var import2 = await store.ImportScannedRomsAsync(folder, okProfile, preview2.Candidates);
            Check(import2.Added == 0 && import2.Updated == 0 && import2.Unchanged == 1,
                "ImportScannedRomsAsync omite escrituras SQLite redundantes en ROMs sin cambios (Unchanged=1, Updated=0)");

            // Add an exact duplicate ROM file -> classified as Duplicate
            var dupRom = Path.Combine(romDir, "Chrono Trigger Copy.sfc");
            File.Copy(rom1, dupRom);
            var preview3 = await scanner.ScanFolderAsync(folder, okProfile, refreshRaIndex: false);
            Check(preview3.DuplicateCount == 1 && preview3.UnchangedCount == 1,
                "RomScannerService detecta duplicados por hash manteniendo el original como Unchanged");

            // 3. Passive RomFolderWatchService detects folder changes with debounce and clears dirty flag
            var paused = false;
            using var watcher = new RomFolderWatchService(() => paused, debounceDelay: TimeSpan.FromMilliseconds(150));
            var dirtySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.DirtyFoldersChanged += () => dirtySignal.TrySetResult();
            watcher.UpdateWatchedFolders([folder]);
            await File.WriteAllBytesAsync(Path.Combine(romDir, "EarthBound (USA).sfc"), [1, 2, 3, 4]);
            await dirtySignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(watcher.HasDirtyFolders && watcher.IsFolderDirty(folder.Id),
                "RomFolderWatchService marca la carpeta como modificada tras debounce sin escribir en SQLite");
            watcher.ClearDirty(folder.Id);
            Check(!watcher.HasDirtyFolders, "ClearDirty limpia el aviso tras reescanear");

            // 4. EmulationSetupWizardWindow constructs cleanly on STA thread and preserves zero built-in download catalogs
            Exception? uiError = null;
            var sta = new Thread(() =>
            {
                Application? createdApp = null;
                try
                {
                    if (Application.Current is null)
                    {
                        createdApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
                        var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
                        createdApp.Resources = (ResourceDictionary)XamlReader.Parse(
                            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                            + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
                    }
                    var wizard = new EmulationSetupWizardWindow(null, store, new EmulatorDetectorService(), scanner);
                    Check(wizard.Content is not null, "EmulationSetupWizardWindow construye el asistente guiado de 3 pasos");
                }
                catch (Exception ex) { uiError = ex; }
                finally
                {
                    createdApp?.Shutdown();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (uiError is not null) throw uiError;
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
