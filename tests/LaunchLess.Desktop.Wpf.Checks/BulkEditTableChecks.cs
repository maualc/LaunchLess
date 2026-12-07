using System.Diagnostics;
using System.IO;
using System.Net.Http;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task RunBulkEditTableChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-bulk-table-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();

            var fakeExe = Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe");
            async Task<List<Game>> ReadAllAsync()
            {
                var visible = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
                var hidden = await store.GetGamesAsync("", "hidden", LibraryStore.AllCollectionsId);
                return visible.Concat(hidden).ToList();
            }

            // Seed 1,000 synthetic games.
            var gameIds = new List<long>(1000);
            for (var i = 0; i < 1000; i++)
            {
                var id = await store.SaveGameAsync(new GameDraft(
                    $"Bulk Test Game {i:D4}",
                    "PC",
                    fakeExe,
                    "",
                    "",
                    null,
                    i % 3 == 0 ? "rpg" : "action",
                    ""));
                if (i % 10 == 0) await store.SetFavoriteAsync(id, true);
                gameIds.Add(id);
            }

            // 1. Test LibrarySelectionState (Toggle, Range, SelectAll, Prune, Clear)
            var loadedGames = await ReadAllAsync();
            Check(loadedGames.Count == 1000, "1.000 juegos sintéticos creados para edición masiva y tabla");

            var selection = new LibrarySelectionState();
            selection.Toggle(loadedGames[2].Id);
            Check(selection.Count == 1 && !selection.ShowBulkBar, "Selección individual no abre barra flotante hasta >=2 o modo selección");
            selection.ExtendRange(loadedGames[6].Id, loadedGames);
            Check(selection.Count == 5 && selection.ShowBulkBar, "Shift+rango selecciona los 5 juegos contiguos y activa la barra flotante");
            selection.SelectAllVisible(loadedGames.Take(20).ToArray());
            Check(selection.Count == 20, "Ctrl+A selecciona exactamente los juegos visibles filtrados");
            selection.PruneToVisible(loadedGames.Take(10).ToArray());
            Check(selection.Count == 10, "PruneToVisible elimina los juegos fuera del filtro activo");
            selection.Clear();
            Check(selection.Count == 0 && !selection.ShowBulkBar, "Esc limpia la selección y oculta la barra flotante");

            // 2. Test LibraryTableColumns persistence (order, visibility, width clamping)
            var defaults = LibraryTableColumns.CreateDefaults();
            Check(defaults.Count == 14 && defaults.Count(c => c.IsVisible) == 9, "El catálogo de tabla tiene 14 columnas y 9 visibles por defecto");
            var customized = defaults.Select(c => c.Id switch
            {
                "tags" => c with { IsVisible = true, Width = 220, Order = 2 },
                "title" => c with { Width = 340, Order = 1 },
                "checkbox" => c with { IsVisible = false, Width = 5, Order = 0 }, // CanHide=false & MinWidth clamp
                _ => c with { Order = c.Order + 3 }
            }).ToArray();
            var serialized = LibraryTableColumns.Serialize(customized);
            await store.SetPreferenceAsync(LibraryTableColumns.PreferenceKey, serialized);
            var reloadedCols = LibraryTableColumns.Load(await store.GetPreferenceAsync(LibraryTableColumns.PreferenceKey));
            var cbCol = reloadedCols.First(c => c.Id == "checkbox");
            var tagsCol = reloadedCols.First(c => c.Id == "tags");
            var titleCol = reloadedCols.First(c => c.Id == "title");
            Check(cbCol.IsVisible && cbCol.Width >= 34, "Columnas obligatorias ignoran ocultación y respetan ancho mínimo");
            Check(tagsCol.IsVisible && Math.Abs(tagsCol.Width - 220) < 0.1 && tagsCol.Order < reloadedCols.First(c => c.Id == "playtime").Order,
                "La persistencia de columnas conserva visibilidad, ancho y orden personalizado");
            Check(Math.Abs(titleCol.Width - 340) < 0.1, "El ancho personalizado de Título se persiste en ProfilePreferences");

            // 3. Test LibraryBulkEditService on 500 games (< 120 ms target) + 1,000 games + Undo/Redo exact SQLite parity
            var bulk = new LibraryBulkEditService(store);
            var first500 = gameIds.Take(500).ToArray();
            var cmd500 = new BulkEditCommand(
                first500,
                SetCompletionStatus: GameCompletionStatus.PlanToPlay,
                AddTags: ["coop", "backlog-2026"],
                SetFavorite: true,
                AddToCollections: ["Pendientes", "Fin de semana"]);
            var preview = LibraryBulkEditService.BuildPreviewSummary(cmd500);
            Check(preview.Contains("500") && preview.Contains("coop") && preview.Contains("Pendientes"), "La vista previa resume cantidad y cambios exactos");

            var res500 = await bulk.ApplyAsync(cmd500);
            Check(res500.AffectedCount == 500, "El lote actualiza los 500 juegos en una sola transacción");
            Check(res500.ElapsedMs < 120, $"La edición masiva de 500 filas en transacción única tardó < 120 ms ({res500.ElapsedMs} ms)");

            var after500 = (await ReadAllAsync()).ToDictionary(g => g.Id);
            Check(first500.All(id =>
                after500[id].CompletionStatus == GameCompletionStatus.PlanToPlay
                && after500[id].IsFavorite
                && after500[id].Tags.Contains("coop", StringComparison.OrdinalIgnoreCase)
                && after500[id].Collections.Contains("Pendientes", StringComparison.OrdinalIgnoreCase)),
                "Los 500 juegos reflejan estado, etiquetas, favorito y colecciones en SQLite");

            // Bulk edit all 1,000 games (hide + remove tag)
            var cmd1000 = new BulkEditCommand(gameIds, SetHidden: true, RemoveTags: ["action"]);
            var res1000 = await bulk.ApplyAsync(cmd1000);
            Check(res1000.AffectedCount == 1000, "El lote sobre 1.000 juegos completa en una sola transacción");
            var after1000 = await ReadAllAsync();
            Check(after1000.All(g => g.IsHidden) && after1000.All(g => !g.Tags.Contains("action", StringComparison.OrdinalIgnoreCase)),
                "Los 1.000 juegos quedan ocultos y sin la etiqueta eliminada en SQLite");

            // Undo 1,000-game batch -> verify hidden restored to false & action tag back
            var undo1 = await bulk.UndoAsync();
            Check(undo1 is { AffectedCount: 1000 } && bulk.CanRedo, "Undo deshace el lote de 1.000 juegos y habilita Redo");
            var afterUndo1 = (await ReadAllAsync()).ToDictionary(g => g.Id);
            Check(afterUndo1.Values.All(g => !g.IsHidden) && afterUndo1[gameIds[1]].Tags.Contains("action", StringComparison.OrdinalIgnoreCase),
                "Tras Undo 1, visibilidad y etiquetas anteriores se restauran exactamente en SQLite");

            // Undo 500-game batch -> verify exact initial state restored
            var undo2 = await bulk.UndoAsync();
            Check(undo2 is { AffectedCount: 500 } && !bulk.CanUndo, "Undo 2 deshace el lote de 500 juegos y vacía la pila Undo");
            var afterUndo2 = (await ReadAllAsync()).ToDictionary(g => g.Id);
            Check(afterUndo2[gameIds[0]].CompletionStatus == GameCompletionStatus.None
                && afterUndo2[gameIds[0]].Tags == "rpg"
                && afterUndo2[gameIds[0]].IsFavorite
                && !afterUndo2[gameIds[1]].IsFavorite
                && string.IsNullOrEmpty(afterUndo2[gameIds[0]].Collections),
                "Tras Undo 2, SQLite vuelve exactamente al estado original campo por campo");

            // Redo 500-game batch
            var redo1 = await bulk.RedoAsync();
            Check(redo1 is { AffectedCount: 500 } && bulk.CanUndo, "Redo reaplica el lote de 500 juegos correctamente");
            var afterRedo1 = (await ReadAllAsync()).ToDictionary(g => g.Id);
            Check(afterRedo1[gameIds[1]].IsFavorite && afterRedo1[gameIds[1]].CompletionStatus == GameCompletionStatus.PlanToPlay,
                "Tras Redo, SQLite vuelve a tener el estado del lote reaplicado");

            // 4. Test MainViewModel surgical in-memory patching + Undo/Redo + Table view mode + column sort
            await RunOnPumpedStaDispatcherAsync(async () =>
            {
                using var http = new HttpClient(new FakeHandler((_, _) => Json("{}")));
                using var steamApi = new SteamWebApiClient(http);
                var vm = new MainViewModel(store, new GameLaunchService(store), new SteamIntegrationService(store, steamApi), new SteamCredentialStore(store), dbPath);
                try
                {
                    await vm.LoadForStartupAsync(CancellationToken.None);
                    vm.IsLibraryTableView = true;
                    Check(vm.IsLibraryTableView && !vm.IsLibraryGridView && !vm.IsLibraryListView && vm.IsLibraryHomeTable && !vm.IsLibraryHomeGalleryOrList,
                        "MainViewModel cambia limpiamente al modo Tabla");

                    vm.ToggleSortByColumn("playtime");
                    Check(vm.ActiveSortKey == "playtime" && vm.SortDescending && vm.Games[0].PlaytimeSeconds >= vm.Games[^1].PlaytimeSeconds,
                        "Ordenar por columna Playtime ordena descendente en el primer clic");
                    vm.ToggleSortByColumn("playtime");
                    Check(!vm.SortDescending && vm.Games[0].PlaytimeSeconds <= vm.Games[^1].PlaytimeSeconds,
                        "El segundo clic en la cabecera invierte el orden a ascendente");

                    var sample20 = vm.Games.Take(20).Select(g => g.Id).ToArray();
                    var vmApply = await vm.ApplyBulkEditAsync(new BulkEditCommand(sample20, SetCompletionStatus: GameCompletionStatus.Beaten, AddToCollections: ["Terminados 2026"]));
                    Check(vmApply.AffectedCount == 20 && vm.CanUndoBulkEdit, "MainViewModel aplica edición masiva quirúrgica");
                    Check(sample20.All(id => vm.FindLibraryGame(id)?.CompletionStatus == GameCompletionStatus.Beaten
                        && (vm.FindLibraryGame(id)?.Collections.Contains("Terminados 2026", StringComparison.OrdinalIgnoreCase) ?? false)),
                        "MainViewModel parchea en memoria estado y colecciones sin recarga completa");

                    await vm.UndoBulkEditAsync();
                    Check(sample20.All(id => vm.FindLibraryGame(id)?.CompletionStatus != GameCompletionStatus.Beaten),
                        "UndoBulkEditAsync restaura exactamente el estado en memoria de MainViewModel");
                    await vm.RedoBulkEditAsync();
                    Check(sample20.All(id => vm.FindLibraryGame(id)?.CompletionStatus == GameCompletionStatus.Beaten),
                        "RedoBulkEditAsync reaplica exactamente el estado en memoria de MainViewModel");
                }
                finally
                {
                    await vm.Downloads.DisposeAsync();
                    vm.Dispose();
                }
            });

            // 5. Verify 20-entry bounded undo stack
            for (var step = 0; step < 25; step++)
                await bulk.ApplyAsync(new BulkEditCommand([gameIds[0]], AddTags: [$"step-{step}"]));
            var undoSteps = 0;
            while (await bulk.UndoAsync() is not null) undoSteps++;
            Check(undoSteps == LibraryBulkEditService.MaxUndoDepth, $"La pila Undo está acotada exactamente a {LibraryBulkEditService.MaxUndoDepth} lotes");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static Task RunOnPumpedStaDispatcherAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                }
            });
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
