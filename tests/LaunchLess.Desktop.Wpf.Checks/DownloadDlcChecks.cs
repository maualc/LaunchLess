using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunDownloadDlcChecksAsync()
    {
        // 1. Parse real gogdl 1.3.0 info --with-dlcs JSON (base size at root, each DLC's size nested under dlc.size)
        var gogJson = """
            {
              "languages": ["en-US", "es-ES"],
              "size": {
                "*": { "download_size": 1000000000, "disk_size": 2000000000 },
                "es-ES": { "download_size": 100000000, "disk_size": 200000000 }
              },
              "dlcs": [
                {
                  "id": "2001",
                  "title": "Expansion Alpha",
                  "size": {
                    "*": { "download_size": 300000000, "disk_size": 500000000 }
                  }
                },
                {
                  "id": "2002",
                  "title": "Soundtrack Pack",
                  "size": {
                    "*": { "download_size": 400000000, "disk_size": 600000000 }
                  }
                },
                {
                  "id": "2003",
                  "title": "Empty DLC Without Size"
                }
              ]
            }
            """;
        var gogInspection = DownloadContentInspector.ParseGogContentInspection(gogJson, "1207658924", "es-ES", new HashSet<string> { "2001" });
        Check(gogInspection.SupportsSelectiveDlc && gogInspection.Dlcs.Count == 3
            && gogInspection.Dlcs.First(d => d.Id == "2001").IsInstalled
            && gogInspection.Dlcs.First(d => d.Id == "2001").DownloadBytes == 300_000_000
            && gogInspection.Dlcs.First(d => d.Id == "2003").DownloadBytes is null
            && gogInspection.BaseEstimate.DownloadBytes == 1_100_000_000
            && gogInspection.BaseEstimate.InstalledBytes == 2_200_000_000,
            "ParseGogContentInspection lee el esquema real de gogdl 1.3.0 sin heredar el tamaño del juego base en DLCs sin tamaño");

        var effectiveGog = gogInspection.ComputeEffectiveEstimate(DownloadDlcSelectionMode.SelectedOnly, ["2002"]);
        Check(effectiveGog.DownloadBytes == 1_500_000_000 && effectiveGog.InstalledBytes == 2_800_000_000,
            "ComputeEffectiveEstimate suma solo los DLCs seleccionados para GOG");

        var allGog = gogInspection.ComputeEffectiveEstimate(DownloadDlcSelectionMode.AllOwned);
        Check(allGog.DownloadBytes == 1_800_000_000 && allGog.InstalledBytes == 3_300_000_000 && !allGog.IsExact,
            "ComputeEffectiveEstimate suma todos los DLCs conocidos en modo AllOwned y marca no exacto si alguno no trae tamaño");

        // 2. Parse real legendary 0.21.1 list --json (owned DLCs nested in game.dlcs; unowned metadata.dlcItemList ignored)
        //    and legendary info --json (installable owned_dlc vs entitlement-only unlock)
        var legendaryInfo = """
            {
              "game": {
                "app_name": "BaseGameApp",
                "owned_dlc": [
                  { "app_name": null, "title": "Entitlement Only Skin", "installable": null, "id": "cat-skin-only" },
                  { "app_name": null, "title": "Installable Via ReleaseInfo", "installable": [{ "appId": "DlcAppThree" }], "id": "cat-dlc-3" }
                ]
              },
              "manifest": { "download_size": 5000000000, "disk_size": 8000000000 }
            }
            """;
        var legendaryList = """
            [
              {
                "app_name": "BaseGameApp",
                "app_title": "Base Game",
                "metadata": {
                  "id": "cat-base",
                  "dlcItemList": [
                    { "id": "cat-unowned", "title": "Unowned Store DLC", "releaseInfo": [{ "appId": "UnownedDlcApp" }] }
                  ]
                },
                "dlcs": [
                  {
                    "app_name": "DlcAppOne",
                    "app_title": "Story Expansion",
                    "is_dlc": true,
                    "download_size": 1000000000,
                    "disk_size": 1500000000
                  },
                  {
                    "app_name": "DlcAppTwo",
                    "app_title": "Bonus Cosmetics",
                    "is_dlc": true
                  }
                ]
              },
              {
                "app_name": "UnrelatedGame",
                "app_title": "Other Game",
                "dlcs": [
                  { "app_name": "OtherGameDlc", "app_title": "Other DLC", "is_dlc": true }
                ]
              }
            ]
            """;
        var epicInspection = DownloadContentInspector.ParseLegendaryContentInspection(legendaryInfo, legendaryList, "BaseGameApp");
        Check(epicInspection.SupportsSelectiveDlc && epicInspection.Dlcs.Count == 3
            && epicInspection.Dlcs.Any(d => d.Id == "DlcAppOne" && d.DownloadBytes == 1_000_000_000)
            && epicInspection.Dlcs.Any(d => d.Id == "DlcAppTwo")
            && epicInspection.Dlcs.Any(d => d.Id == "DlcAppThree")
            && epicInspection.Dlcs.All(d => d.Id != "UnownedDlcApp" && d.Id != "cat-skin-only" && d.Id != "OtherGameDlc"),
            "ParseLegendaryContentInspection lee game.dlcs y owned_dlc instalables sin mezclar DLCs no comprados ni desbloqueos sin descarga");

        // 3. CLI arguments generation for gogdl & legendary across SkipAll / AllOwned / SelectedOnly
        var gogSkip = new DownloadJob("g1", 1, 1, "GOG", "1207658924", "Test", @"C:\Games", @"C:\Games\Test", "es-ES",
            dlcSelectionMode: DownloadDlcSelectionMode.SkipAll);
        var gogAll = new DownloadJob("g2", 1, 1, "GOG", "1207658924", "Test", @"C:\Games", @"C:\Games\Test", "es-ES",
            dlcSelectionMode: DownloadDlcSelectionMode.AllOwned);
        var gogSel = new DownloadJob("g3", 1, 1, "GOG", "1207658924", "Test", @"C:\Games", @"C:\Games\Test", "es-ES",
            dlcSelectionMode: DownloadDlcSelectionMode.SelectedOnly, selectedDlcIds: ["2001", "2002"]);

        Check(DownloadContentInspector.BuildGogdlArguments(gogSkip).Contains("--skip-dlcs"), "gogdl SkipAll usa --skip-dlcs");
        Check(DownloadContentInspector.BuildGogdlArguments(gogAll).Contains("--with-dlcs"), "gogdl AllOwned usa --with-dlcs");
        var gogSelArgs = DownloadContentInspector.BuildGogdlArguments(gogSel);
        Check(gogSelArgs.Contains("--with-dlcs") && gogSelArgs.Contains("--dlcs") && gogSelArgs.Contains("2001,2002"),
            "gogdl SelectedOnly incluye --with-dlcs junto a --dlcs id1,id2 para que gogdl no los omita");

        var epicSkip = new DownloadJob("e1", 1, 1, "Epic", "BaseGameApp", "Test", @"C:\Games", @"C:\Games\Test", "engine-default",
            dlcSelectionMode: DownloadDlcSelectionMode.SkipAll);
        var epicAll = new DownloadJob("e2", 1, 1, "Epic", "BaseGameApp", "Test", @"C:\Games", @"C:\Games\Test", "engine-default",
            dlcSelectionMode: DownloadDlcSelectionMode.AllOwned);
        var epicSel = new DownloadJob("e3", 1, 1, "Epic", "BaseGameApp", "Test", @"C:\Games", @"C:\Games\Test", "engine-default",
            operation: "Update", dlcSelectionMode: DownloadDlcSelectionMode.SelectedOnly, selectedDlcIds: ["DlcAppOne"]);
        var epicDlcArgs = DownloadContentInspector.BuildLegendarySelectedDlcArguments(epicSel, "DlcAppOne");
        Check(DownloadContentInspector.BuildLegendaryArguments(epicSkip).Contains("--skip-dlcs"), "legendary SkipAll usa --skip-dlcs");
        Check(DownloadContentInspector.BuildLegendaryArguments(epicAll).Contains("--with-dlcs"), "legendary AllOwned usa --with-dlcs");
        Check(DownloadContentInspector.BuildLegendaryArguments(epicSel).Contains("--skip-dlcs")
            && epicDlcArgs.Contains("DlcAppOne") && !epicDlcArgs.Contains("--update-only"),
            "legendary SelectedOnly instala juego base con --skip-dlcs y cada DLC seleccionado sin --update-only para permitir añadir DLCs nuevos al actualizar");

        // 4. Cumulative disk space policy subtracting reserved bytes on same volume
        var est10GiB = new DownloadSizeEstimate(5L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024, null, 10L * 1024 * 1024 * 1024, "C:", true);
        var enoughAlone = DownloadStoragePolicy.EvaluateWithQueueReserve("Install", est10GiB, 15L * 1024 * 1024 * 1024, 0, "C:");
        var insufficientWithQueue = DownloadStoragePolicy.EvaluateWithQueueReserve("Install", est10GiB, 15L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, "C:");
        Check(enoughAlone.State == DownloadStorageState.Ready
            && insufficientWithQueue.State == DownloadStorageState.Insufficient
            && insufficientWithQueue.MissingBytes == 3L * 1024 * 1024 * 1024
            && insufficientWithQueue.ReservedByQueueBytes == 8L * 1024 * 1024 * 1024,
            "EvaluateWithQueueReserve descuenta el espacio reservado por descargas en cola del mismo volumen");

        // 5. SQLite v42 persistence round-trip for DownloadJob DLC fields
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-dlc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new LibraryStore(Path.Combine(tempRoot, "library.db"));
            await store.InitializeAsync();
            var fakeExe = Path.Combine(tempRoot, "dlc-test.exe");
            await File.WriteAllTextAsync(fakeExe, "stub");
            var gameId = await store.SaveGameAsync(new GameDraft("DLC Test Game", "PC", fakeExe, "", tempRoot, null, "", ""));
            var savedGame = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single(g => g.Id == gameId);
            var copy = savedGame.Copies.First();
            var job = new DownloadJob("dlc-job-1", savedGame.Id, copy.Id, "GOG", "1207658924", "DLC Test Game",
                tempRoot, Path.Combine(tempRoot, "DLC Test Game"), "es-ES",
                dlcSelectionMode: DownloadDlcSelectionMode.SelectedOnly, selectedDlcIds: ["2001", "2002"]);
            await store.SaveDownloadJobAsync(job);
            var reloaded = (await store.GetDownloadJobsAsync()).Single(j => j.Id == "dlc-job-1");
            Check(reloaded.DlcSelectionMode == DownloadDlcSelectionMode.SelectedOnly
                && reloaded.SelectedDlcIds.SequenceEqual(["2001", "2002"]),
                "SQLite v42 persiste y recupera DlcSelectionMode y SelectedDlcIdsJson en DownloadJobs");

            // 6. DownloadSetupWindow renders DLC checklist and updates estimates dynamically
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
                    var gogCopy = new GameCopy(1, 1, "GOG", "1207658924", "gog://1207658924", "", "", 0, null);
                    var testGame = new Game(1, "DLC Test Game", "PC", "", "", "", null, "", false, false, 0, null, "", [gogCopy]);
                    var win = new DownloadSetupWindow(testGame, gogCopy, tempRoot, "es-ES", "Install",
                        getReservedBytesForPath: _ => 512L * 1024 * 1024);
                    win.SetContentInspection(gogInspection);
                    Check(win.DlcSelectionMode == DownloadDlcSelectionMode.SelectedOnly
                        && win.SelectedDlcIds.Count == 1
                        && win.Estimate?.InstalledBytes == 2_700_000_000,
                        "DownloadSetupWindow preselecciona DLCs ya instalados y actualiza la estimación efectiva");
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
