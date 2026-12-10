using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Desktop.Services.SaveGames.Cloud;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunCloudSaveChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-csave-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var localSaves = Path.Combine(tempRoot, "local-saves");
            var usbSyncRoot = Path.Combine(tempRoot, "usb-sync");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(localSaves);
            Directory.CreateDirectory(usbSyncRoot);

            var store = new LibraryStore(Path.Combine(dataDir, "library.db"));
            await store.InitializeAsync();

            var fakeExe = Path.Combine(tempRoot, "game.exe");
            await File.WriteAllTextAsync(fakeExe, "stub");
            var gameId = await store.SaveGameAsync(new GameDraft("Cloud Save Test Game", "PC", fakeExe, "", tempRoot, null, "", ""));
            var game = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single(g => g.Id == gameId);
            await store.AddGameSaveTargetAsync(gameId, localSaves);

            var active = false;
            var snapshots = new GameSaveSnapshotService(store, _ => active);
            var epicSessions = new EpicSessionManager(new EpicApiClient(), new EpicSessionStore(store));
            var coordinator = WindowsCloudSaveSync.Create(store, snapshots, epicSessions, _ => active);

            // 1. Heroic-style CLI argument builders for Legendary & gogdl
            var legUp = LegendaryCloudSaveBackend.BuildSyncArguments("SugarApp", localSaves, CloudSaveResolution.KeepLocalUpload);
            var legDown = LegendaryCloudSaveBackend.BuildSyncArguments("SugarApp", localSaves, CloudSaveResolution.UseRemoteDownload);
            Check(legUp.Contains("sync-saves") && legUp.Contains("--skip-download") && legUp.Contains("--force-upload"),
                "LegendaryCloudSaveBackend genera flags exactos de subida forzada");
            Check(legDown.Contains("sync-saves") && legDown.Contains("--skip-upload") && legDown.Contains("--force-download"),
                "LegendaryCloudSaveBackend genera flags exactos de descarga forzada");

            var gogUp = GogdlCloudSaveBackend.BuildSyncArguments("1207658924", localSaves, 1700000000, "default", CloudSaveResolution.KeepLocalUpload);
            var gogDown = GogdlCloudSaveBackend.BuildSyncArguments("1207658924", localSaves, 1700000000, "default", CloudSaveResolution.UseRemoteDownload);
            Check(gogUp.Contains("save-sync") && gogUp.Contains("--ts") && gogUp.Contains("--name") && gogUp.Contains("--force-upload"),
                "GogdlCloudSaveBackend genera flags exactos de subida");
            Check(gogDown.Contains("save-sync") && gogDown.Contains("--skip-upload") && gogDown.Contains("--force-download"),
                "GogdlCloudSaveBackend genera flags exactos de descarga");

            Check(LegendaryCloudSaveBackend.TryParseRemoteSaveTimestamp("[{\"app_name\":\"SugarApp\",\"dt\":\"2026-12-01T10:00:00Z\"}]", "SugarApp", out var parsedTs)
                && parsedTs?.Year == 2026,
                "LegendaryCloudSaveBackend analiza timestamps JSON de list-saves");
            Check(LegendaryCloudSaveBackend.TryParseRemoteSaveTimestamp(
                "Save games:\n- Sugar Game (\"SugarApp\")\n + 2026.03.15-14.22.09.manifest\n", "SugarApp", out var parsedPlain)
                && parsedPlain?.Year == 2026 && parsedPlain?.Month == 3 && parsedPlain?.Day == 15,
                "LegendaryCloudSaveBackend analiza la salida real de texto plano ` + YYYY.MM.DD-HH.MM.SS.manifest` de list-saves");

            // 2. Local folder / USB sync: Upload -> UpToDate -> 3-way Conflict -> UseRemote with MANDATORY pre-sync snapshot!
            await File.WriteAllTextAsync(Path.Combine(localSaves, "slot1.sav"), "progress-v1");
            await coordinator.SaveConfigAsync(new GameCloudSaveConfig(
                gameId,
                CloudSaveProviderKind.LocalFolder,
                TargetFolderRoot: usbSyncRoot,
                AutoSyncBeforeLaunch: true,
                AutoSyncAfterExit: true));

            var cmp1 = await coordinator.InspectAsync(game);
            Check(cmp1.State == CloudSaveComparisonState.UploadNeeded, "Detecta UploadNeeded cuando el destino local/USB está vacío");

            var upRes = await coordinator.SyncWithResolutionAsync(game, CloudSaveResolution.KeepLocalUpload);
            Check(upRes.Succeeded && upRes.FinalState == CloudSaveComparisonState.UpToDate, "Sube correctamente las partidas a la carpeta local/USB");

            var cmp2 = await coordinator.InspectAsync(game);
            Check(cmp2.State == CloudSaveComparisonState.UpToDate, "Tras subir, la comparación 3-way devuelve UpToDate");

            // Modify BOTH local (including an extra stale file) and remote to create a genuine 3-way conflict
            await File.WriteAllTextAsync(Path.Combine(localSaves, "slot1.sav"), "local-branch-v2");
            await File.WriteAllTextAsync(Path.Combine(localSaves, "stale-local-only.sav"), "should-be-removed-on-download");
            var stableId = await store.GetSaveGameIdentityAsync(gameId);
            var remoteSlotFile = Path.Combine(usbSyncRoot, stableId, "files", "slot1.sav");
            await File.WriteAllTextAsync(remoteSlotFile, "remote-branch-v2");

            var cmpConflict = await coordinator.InspectAsync(game);
            Check(cmpConflict.State == CloudSaveComparisonState.Conflict
                && cmpConflict.DifferingRelativePaths.Contains("slot1.sav", StringComparer.OrdinalIgnoreCase),
                "La comparación 3-way detecta conflicto real y lista los archivos divergentes");

            // Resolve using remote -> MUST create a local recovery snapshot first, mirror deletions, and reach UpToDate!
            var downRes = await coordinator.SyncWithResolutionAsync(game, CloudSaveResolution.UseRemoteDownload);
            var afterContent = await File.ReadAllTextAsync(Path.Combine(localSaves, "slot1.sav"));
            var staleStillExists = File.Exists(Path.Combine(localSaves, "stale-local-only.sav"));
            var cmpAfterDown = await coordinator.InspectAsync(game);
            var snapshotList = await snapshots.ListAsync(gameId);
            Check(downRes.Succeeded
                && !string.IsNullOrWhiteSpace(downRes.PreSyncSnapshotId)
                && afterContent == "remote-branch-v2"
                && !staleStillExists
                && cmpAfterDown.State == CloudSaveComparisonState.UpToDate
                && snapshotList.Any(s => s.SnapshotId == downRes.PreSyncSnapshotId && s.IsComplete),
                "UseRemoteDownload crea copia local obligatoria, elimina archivos obsoletos y queda en UpToDate");

            // First-time download into an EMPTY configured save folder must succeed without throwing on empty snapshot
            File.Delete(Path.Combine(localSaves, "slot1.sav"));
            var freshDown = await coordinator.SyncWithResolutionAsync(game, CloudSaveResolution.UseRemoteDownload);
            Check(freshDown.Succeeded && freshDown.PreSyncSnapshotId is null && File.Exists(Path.Combine(localSaves, "slot1.sav")),
                "UseRemoteDownload en carpeta configurada vacía descarga sin fallar al omitir snapshot vacío");

            // 3. Disconnected USB / unavailable folder fails cleanly without crashing
            await coordinator.SaveConfigAsync((await coordinator.GetConfigAsync(gameId)) with { TargetFolderRoot = Path.Combine(tempRoot, "disconnected-usb") });
            var cmpOffline = await coordinator.InspectAsync(game);
            Check(cmpOffline.State == CloudSaveComparisonState.Unavailable, "Carpeta/USB desconectado informa Unavailable sin lanzar excepción");

            // 4. Blocks sync while game is running
            active = true;
            var blockedWhilePlaying = false;
            try { await coordinator.SyncWithResolutionAsync(game, CloudSaveResolution.KeepLocalUpload); }
            catch (InvalidOperationException) { blockedWhilePlaying = true; }
            active = false;
            Check(blockedWhilePlaying, "Bloquea sincronización mientras el juego está en ejecución");

            // 5. Portable .zip export + SHA-256 verified import with recovery backup
            var zipPath = Path.Combine(tempRoot, "portable-saves.zip");
            var exportedHash = await coordinator.ExportPortableZipAsync(game, zipPath);
            Check(File.Exists(zipPath) && exportedHash.Length == 64, "Exporta paquete portátil .zip con manifiesto SHA-256");

            await File.WriteAllTextAsync(Path.Combine(localSaves, "slot1.sav"), "modified-before-zip-import");
            var (importedCount, zipRecoverySnap) = await coordinator.ImportPortableZipAsync(game, zipPath);
            var restoredFromZip = await File.ReadAllTextAsync(Path.Combine(localSaves, "slot1.sav"));
            Check(importedCount == 1 && !string.IsNullOrWhiteSpace(zipRecoverySnap) && restoredFromZip == "remote-branch-v2",
                "Importa paquete portátil .zip verificando SHA-256 y creando snapshot previo");

            // 6. History persistence
            var history = await coordinator.GetHistoryAsync(gameId);
            Check(history.Count >= 4, "SQLite v44 registra historial de sincronizaciones y exportaciones");

            // 7. GameSaveConflictWindow constructs cleanly on STA thread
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
                    var dlg = new GameSaveConflictWindow(null, game.Title, cmpConflict);
                    Check(dlg.Content is not null && dlg.Resolution == CloudSaveResolution.Skip,
                        "GameSaveConflictWindow construye la comparación lado a lado con Skip por defecto");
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
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
