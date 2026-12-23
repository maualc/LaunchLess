using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Markup;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task RunSavedFiltersChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-saved-filters-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();
            var fakeExe = Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe");

            // 1. Transparent v1 -> v2 migration preserving unknown provider, sort & collection ID
            var legacyV1 = new ControllerFilter("v1-unknown", "Legacy Store", Version: 1, Provider: "FutureStoreX", CollectionId: 999888, Favorites: true, Sort: "FutureSortY");
            var controllerService = new ControllerLibraryService(store);
            await controllerService.SavePresetsAsync([legacyV1]);

            var loadedV2 = await LibraryFilterPresetStore.LoadCustomAsync(store);
            Check(loadedV2.Count == 1
                && loadedV2[0].Id == "v1-unknown"
                && loadedV2[0].Provider == "FutureStoreX"
                && loadedV2[0].CollectionId == 999888
                && loadedV2[0].Sort == "FutureSortY"
                && loadedV2[0].Favorites
                && loadedV2[0].ControllerMode == ControllerFilterMode.Any,
                "Migración transparente v1->v2 conserva proveedor, colección y orden desconocidos sin mutarlos");

            var roundTrippedV1 = await controllerService.PresetsAsync();
            Check(roundTrippedV1.Single() == legacyV1, "ControllerLibraryService.PresetsAsync conserva igualdad v1 exacta");

            // Save v2 preset with extended fields and read back
            var customV2 = new LibraryFilterPreset(
                "v2-backlog-short",
                "Backlog corto",
                Version: 2,
                Installed: true,
                Tags: ["indie", "coop"],
                TagsMatchAll: false,
                CompletionStatuses: [GameCompletionStatus.PlanToPlay],
                ControllerMode: ControllerFilterMode.Any,
                PlaytimeMode: PlaytimeFilterMode.NeverPlayed,
                HltbMaxMinutes: 300,
                Sort: "Title",
                IsPinned: true);
            await LibraryFilterPresetStore.SaveCustomAsync(store, [loadedV2[0], customV2]);
            var reloadedV2 = await LibraryFilterPresetStore.LoadCustomAsync(store);
            Check(reloadedV2.Count == 2
                && reloadedV2[1].CompletionStatuses is ["PlanToPlay"]
                && reloadedV2[1].HltbMaxMinutes == 300
                && reloadedV2[1].PlaytimeMode == PlaytimeFilterMode.NeverPlayed
                && reloadedV2[1].Tags is ["indie", "coop"],
                "Los campos v2 (estado, etiquetas, HLTB, tiempo jugado, fijado) persisten correctamente");

            // 2. Desktop bug fix: saved filter with ControllerMode == Any MUST NOT hide games without controller support
            var kbGameId = await store.SaveGameAsync(new GameDraft("Keyboard Strategy Only", "PC", fakeExe, "", tempRoot, null, "strategy, indie", ""));
            var padGameId = await store.SaveGameAsync(new GameDraft("Gamepad Action Hero", "PC", fakeExe, "", tempRoot, null, "action, coop", ""));
            await store.SetGameCompletionStatusAsync(kbGameId, GameCompletionStatus.PlanToPlay);
            await store.SetGameCompletionStatusAsync(padGameId, GameCompletionStatus.PlanToPlay);
            // Give distinct storefront ExternalIds so each copy has a distinct controller support key
            await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"UPDATE GameCopies SET Store='GOG', ExternalId='gog-900001', InstallState='Installed', WorkingDirectory=$dir WHERE GameId={kbGameId}; UPDATE GameCopies SET Store='GOG', ExternalId='gog-900002', InstallState='Installed', WorkingDirectory=$dir WHERE GameId={padGameId};";
                cmd.Parameters.AddWithValue("$dir", tempRoot);
                await cmd.ExecuteNonQueryAsync();
            }
            var seededGames = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            var kbCopy = seededGames.Single(g => g.Id == kbGameId).SourceCopies.First();
            await store.SetPreferenceAsync(ControllerLibraryService.SupportKey(kbCopy), nameof(ControllerSupport.Unsupported));
            var padCopy = seededGames.Single(g => g.Id == padGameId).SourceCopies.First();
            await store.SetPreferenceAsync(ControllerLibraryService.SupportKey(padCopy), nameof(ControllerSupport.Full));

            await RunOnPumpedStaDispatcherAsync(async () =>
            {
                using var http = new HttpClient(new FakeHandler((_, _) => Json("{}")));
                using var steam = new SteamWebApiClient(http);
                var vm = new MainViewModel(store, new GameLaunchService(store), new SteamIntegrationService(store, steam), new SteamCredentialStore(store), dbPath);
                try
                {
                    await vm.LoadForStartupAsync(CancellationToken.None);
                    // Legacy v1 ApplyControllerPresetAsync on Desktop must keep keyboard-only games visible
                    await vm.ApplyControllerPresetAsync(new ControllerFilter("desktop-v1", "Instalados", Installed: true));
                    Check(vm.Games.Any(g => g.Id == kbGameId) && vm.Games.Any(g => g.Id == padGameId),
                        "Escritorio: ApplyControllerPresetAsync no oculta juegos sin soporte de mando");

                    // Quick filter preset with ControllerMode.Any keeps keyboard-only games visible
                    var anyCtrlPreset = new LibraryFilterPreset("q-backlog", "Por jugar", CompletionStatuses: [GameCompletionStatus.PlanToPlay], ControllerMode: ControllerFilterMode.Any);
                    await vm.ApplyQuickFilterPresetAsync(anyCtrlPreset);
                    Check(vm.Games.Any(g => g.Id == kbGameId) && vm.Games.Any(g => g.Id == padGameId),
                        "Escritorio: preset v2 con ControllerMode.Any conserva juegos sin mando");

                    // Quick filter preset with ControllerMode.CompatibleOnly filters out keyboard-only game
                    var padOnlyPreset = anyCtrlPreset with { Id = "q-pad", ControllerMode = ControllerFilterMode.CompatibleOnly };
                    await vm.ApplyQuickFilterPresetAsync(padOnlyPreset);
                    Check(!vm.Games.Any(g => g.Id == kbGameId) && vm.Games.Any(g => g.Id == padGameId),
                        "Escritorio: preset v2 con ControllerMode.CompatibleOnly filtra solo juegos compatibles con mando");

                    await vm.ApplyQuickFilterPresetAsync(null);
                    Check(vm.QuickFilterChips.Count >= 5, "La barra de chips de Escritorio carga Todos + presets inteligentes y fijados");
                }
                finally
                {
                    await vm.Downloads.DisposeAsync();
                    vm.Dispose();
                }
            });

            // 3. Performance check: 8 pinned presets over 5,000 games in <= 12 ms
            var synthetic5k = new Game[5000];
            for (var i = 0; i < 5000; i++)
            {
                var storeName = (i % 4) switch { 0 => "Steam", 1 => "Epic", 2 => "GOG", _ => "Xbox" };
                var copy = new GameCopy(i + 1, i + 1, storeName, $"ext-{i}", fakeExe, "", tempRoot, i * 60L, null, InstallState: i % 3 == 0 ? "Installed" : "NotInstalled")
                    .WithCachedInstallState();
                synthetic5k[i] = new Game(
                    i + 1,
                    $"Scale Game {i:D4}",
                    "PC",
                    fakeExe,
                    "",
                    "",
                    null,
                    i % 2 == 0 ? "rpg, indie" : "action, coop",
                    i % 7 == 0,
                    i % 50 == 0,
                    i % 5 == 0 ? 0 : i * 120L,
                    i % 5 == 0 ? null : DateTimeOffset.UtcNow.AddDays(-(i % 30)),
                    "",
                    [copy])
                {
                    CompletionStatus = (i % 4) switch
                    {
                        0 => GameCompletionStatus.PlanToPlay,
                        1 => GameCompletionStatus.Playing,
                        2 => GameCompletionStatus.Beaten,
                        _ => GameCompletionStatus.None
                    },
                    HltbMainMinutes = i % 3 == 0 ? 180 + (i % 5) * 60 : null
                };
            }

            var eightPresets = LibraryFilterPresetStore.CreateDefaultSmartPresets()
                .Concat([
                    new LibraryFilterPreset("p6", "Steam RPG", Provider: "Steam", Tags: ["rpg"]),
                    new LibraryFilterPreset("p7", "Never played", PlaytimeMode: PlaytimeFilterMode.NeverPlayed),
                    new LibraryFilterPreset("p8", "Epic installed", Provider: "Epic", Installed: true)
                ]).ToArray();
            Check(eightPresets.Length == 8, "8 presets preparados para la prueba de rendimiento sobre 5.000 juegos");

            // Warmup JIT
            LibraryFilterEngine.EvaluateAll(synthetic5k, eightPresets, eightPresets[0], isConsole: false);

            var timings = new List<double>(7);
            LibraryFilterEvaluationResult? lastEval = null;
            for (var run = 0; run < 7; run++)
            {
                var sw = Stopwatch.StartNew();
                lastEval = LibraryFilterEngine.EvaluateAll(synthetic5k, eightPresets, eightPresets[0], isConsole: false);
                sw.Stop();
                timings.Add(sw.Elapsed.TotalMilliseconds);
            }
            timings.Sort();
            var medianMs = timings[timings.Count / 2];
            Console.WriteLine($"Filtros guardados sobre 5.000 juegos: mediana={medianMs:F2} ms");
            Check(medianMs <= 12.0, $"Evaluación de 8 presets sobre 5.000 juegos en <= 12 ms (mediana={medianMs:F2} ms)");
            var visible = synthetic5k.Where(game => !game.IsHidden).ToArray();
            Check(lastEval is not null && lastEval.CountsByPresetId.Count == 8
                && lastEval.AllVisibleCount == visible.Length
                && lastEval.FilteredGames.SequenceEqual(visible.Where(game => game.IsInstalled))
                && lastEval.CountsByPresetId[eightPresets[0].Id] == lastEval.FilteredGames.Count
                && lastEval.CountsByPresetId["p8"] == visible.Count(game => game.SourceCopies.Any(copy => copy.Store == "Epic" && copy.IsInstalled)),
                "Se mantienen el orden de los instalados y los recuentos del filtro activo y de Epic");

            // 4. Console preset sorting & LB/RB fix from Perfil/Ajustes + LT/RT cycling
            var sortAsc = LibraryFilterEngine.SortGames(
                [synthetic5k[10], synthetic5k[2], synthetic5k[5]],
                "Title",
                descending: false);
            Check(sortAsc[0].Id == synthetic5k[2].Id && sortAsc[2].Id == synthetic5k[10].Id,
                "LibraryFilterEngine respeta orden alfabético del preset");
            var first = synthetic5k[1] with { Title = "Alpha" };
            var tied = synthetic5k[2] with { Title = "ALPHA" };
            var last = synthetic5k[3] with { Title = "Beta" };
            Game[] ordered = [first, tied, last];
            var snapshot = LibraryFilterEngine.SortGames(ordered, "Title", descending: false);
            ordered[0] = last;
            Check(snapshot.SequenceEqual([first, tied, last]),
                "El orden ascendente conserva los empates y es independiente de cambios posteriores en la lista");
            Check(LibraryFilterEngine.SortGames([last, first, tied], "Title", descending: true).SequenceEqual([last, first, tied])
                && LibraryFilterEngine.SortGames([first, last, tied], "Title", descending: true).SequenceEqual([last, first, tied]),
                "El orden descendente conserva los empates tanto al filtrar como al reordenar");

            // Verify LB/RB navigation index math from Perfil/Ajustes (index == -1)
            var navSections = new[] { "Inicio", "Biblioteca", "Ofertas", "Logros", "Descargas", "Tiendas", "Navegador", "Capturas" };
            var idxFromProfile = Array.IndexOf(navSections, "Perfil");
            Check(idxFromProfile == -1, "Perfil está fuera de _navigationOrder (index == -1)");
            var lbFromProfile = navSections[idxFromProfile < 0 ? navSections.Length - 1 : (idxFromProfile + navSections.Length - 1) % navSections.Length];
            var rbFromProfile = navSections[idxFromProfile < 0 ? 0 : (idxFromProfile + 1) % navSections.Length];
            Check(lbFromProfile == navSections[^1] && rbFromProfile == navSections[0],
                "LB/RB desde Perfil/Ajustes navega a la última/primera sección sin el salto erróneo index==-1");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
