using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services.Offers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;

internal static partial class Program
{
    private sealed class ControllerFixtureBackend : IGamepadBackend
    {
        public string Name => "Fixture";
        public bool PlayStation => false;
        public HashSet<ControllerAction> Read() => [];
        public void Dispose() { }
    }
    private static async Task RunControllerChecksAsync()
    {
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Unknown, true), "Compatibilidad desconocida nunca se incluye");
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Unsupported, true), "Sin soporte nunca se incluye");
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Partial, false) && ControllerLibraryService.Eligible(ControllerSupport.Partial, true), "Soporte parcial requiere opción explícita");
        var fortnite = new GameCopy(1, 1, "Epic", "Fortnite", "", "", "", 0, null, ProviderNamespace: "fn", CatalogItemId: "4fe75bbc5a674f4f9b356b5c90567da5", ArtifactId: "Fortnite");
        var rocket = new GameCopy(2, 2, "Epic", "Sugar", "", "", "", 0, null, ProviderNamespace: "9773aa1aa54f4f7b80e44bef04986cea", CatalogItemId: "530145df28a24424923f5828cc9031a1", ArtifactId: "Sugar");
        var gta = new GameCopy(3, 3, "Epic", "9d2d0eb64d5c44529cece33fe2a46482", "", "", "", 0, null, ProviderNamespace: "0584d2013f0149a791e7b9bad0eec102", CatalogItemId: "6e563a2c0f5f46e3b4e88b5f4ed50cca", ArtifactId: "9d2d0eb64d5c44529cece33fe2a46482");
        Check(VerifiedControllerCatalog.Resolve(fortnite, new Dictionary<string, string>()) == ControllerSupport.Full && VerifiedControllerCatalog.Resolve(rocket, new Dictionary<string, string>()) == ControllerSupport.Full, "Fortnite y Rocket League tienen soporte publicado sin requerir copia de Steam");
        Check(VerifiedControllerCatalog.Resolve(gta, new Dictionary<string, string>()) == ControllerSupport.Partial, "GTA V conserva el soporte parcial y no se anuncia como completo");
        Check(VerifiedControllerCatalog.Find(fortnite with { CatalogItemId = "editor", ArtifactId = "Fortnite_Studio" }) is null, "El espacio de Fortnite no habilita Unreal Editor ni DLC por asociación");
        Check(VerifiedControllerCatalog.Resolve(fortnite, new Dictionary<string, string> { [ControllerLibraryService.OverrideKey(fortnite)] = "Unsupported" }) == ControllerSupport.Unsupported, "La evidencia publicada no anula la corrección manual");
        using (var tags = System.Text.Json.JsonDocument.Parse("{\"tags\":[{\"name\":\"Controller Support\",\"groupName\":\"Features\"}]}"))
            Check(LauncherLess.Desktop.Services.Epic.EpicApiClient.ReadControllerSupport(tags.RootElement) == ControllerSupport.Full, "Las características de Epic importan compatibilidad para cualquier producto");
        using (var tags = System.Text.Json.JsonDocument.Parse("{\"tags\":[{\"name\":\"Single Player\"}]}"))
            Check(LauncherLess.Desktop.Services.Epic.EpicApiClient.ReadControllerSupport(tags.RootElement) == ControllerSupport.Unknown, "La ausencia de etiqueta de mando no inventa soporte");
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Compatible','Windows','','2026-01-01'),(2,'Unknown','Windows','','2026-01-01'),(3,'Partial','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100'),(2,1,'Epic','e',''),(3,2,'Steam','200',''),(4,3,'Equipo','local','');
            """);
        await library.Store.SetPreferenceAsync("controller.support.Steam.100", "Full");
        await library.Store.SetPreferenceAsync("controller.override.Equipo.local", "Partial");
        var service = new ControllerLibraryService(library.Store);
        var all = await service.LoadAsync(false, new("all", "All"));
        Check(all.Count == 1 && all[0].Copies.Count == 1 && all[0].Copies[0].Store == "Steam", "Agrupación excluye copias incompatibles y desconocidas");
        Check((await service.LoadAsync(true, new("all", "All"))).Count == 2, "Solo completos más parciales confirmados");
        await library.Store.SetPreferenceAsync("controller.override.Steam.100", "Unsupported");
        Check((await service.LoadAsync(false, new("all", "All"))).Count == 0, "Corrección manual tiene prioridad sobre la tienda");
        await library.Store.DeletePreferencesAsync(["controller.override.Steam.100"]);
        var preset = new ControllerFilter("id", "Favoritos", Favorites: true, Search: "Compatible");
        await service.SavePresetsAsync([preset]); Check((await service.PresetsAsync()).Single() == preset, "Filtro guardado conserva identidad y opciones");
        try { await service.LoadAsync(false, preset with { CollectionId = 999 }); throw new Exception("Missing collection accepted"); }
        catch (InvalidOperationException) { Check(true, "Colección eliminada no amplía silenciosamente el filtro"); }
        await library.Store.SetPreferenceAsync("library.controllerPresets", "invalid");
        try { await service.PresetsAsync(); throw new Exception("Invalid JSON accepted"); }
        catch (InvalidOperationException) { Check(true, "Preferencias corruptas tienen error recuperable"); }
        await library.Store.SaveSteamStoreMetadataAsync(1, new(100, new Dictionary<GameMetadataField, string?>(), ControllerSupport.Partial));
        Check(await library.Store.GetPreferenceAsync("controller.support.Steam.100") == "Partial", "Importación Steam guarda soporte por identidad de copia");
        await library.SqlAsync("""
            UPDATE GameCopies SET ProviderNamespace='sandbox',CatalogItemId='catalog',ArtifactId='e' WHERE Id=2;
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive) VALUES(99,'Epic','fixture','Fixture',1);
            INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId) VALUES(99,2,1,'2026-10-29','fixture');
            """);
        await library.Store.ApplyEpicCatalogMetadataAsync("fixture", [new(new("sandbox", "catalog", "e", "LIVE", "Compatible"), "Compatible", null, new("Compatible", [], false, null, [], ControllerSupport: ControllerSupport.Full))]);
        Check(await library.Store.GetPreferenceAsync("controller.support.Epic.e") == "Full", "Epic guarda el soporte aunque no publique descripción ni otros metadatos");
        await library.Store.ApplyEpicCatalogMetadataAsync("fixture", [new(new("sandbox", "catalog", "not-owned", "LIVE", "Compatible"), "Compatible", null, new("Compatible", [], false, null, [], ControllerSupport: ControllerSupport.Full))]);
        Check(await library.Store.GetPreferenceAsync("controller.support.Epic.not-owned") is null, "La importación verifica la copia y cuenta antes de asociar soporte");
        await library.Store.DeletePreferencesAsync(["library.controllerPresets"]);
        await library.SqlAsync("""
            WITH RECURSIVE numbers(x) AS (SELECT 10 UNION ALL SELECT x+1 FROM numbers WHERE x<1010)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT x,'Juego con mando '||x,'Windows','','2026-01-01' FROM numbers;
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Equipo',CAST(Id AS TEXT),'' FROM Games WHERE Id>=10;
            INSERT INTO Preferences(Key,Value) SELECT 'controller.override.Equipo.'||Id,'Full' FROM Games WHERE Id>=10;
            """);
        using var steamHttp = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var api = new SteamWebApiClient(steamHttp);
        var vm = new LauncherLess.Desktop.ViewModels.MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, api), new SteamCredentialStore(library.Store), library.DatabasePath);
        var offersCache = new OffersCacheStore(Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "offers.db"));
        await offersCache.InitializeAsync();
        var eligibleGame = (await new ControllerLibraryService(library.Store).LoadAsync(true, new("current", "Biblioteca")))
            .First(game => game.Title == "Juego con mando 10");
        var country = vm.CurrentOfferCountry;
        var stores = vm.CurrentOfferStoreIds;
        var linkedId = Guid.NewGuid().ToString();
        var unsupportedId = Guid.NewGuid().ToString();
        var controllerOffer = new GameOffer("IsThereAnyDeal", linkedId, "Controller sale", GameOfferKind.Discount, OfferProductKind.Game,
            "Steam", country, new OfferMoney(999, "EUR", 2), new OfferMoney(1999, "EUR", 2), 50, $"https://itad.link/{linkedId}/",
            null, null, null, null, linkedId, "IsThereAnyDeal", "https://isthereanydeal.com/", DateTimeOffset.UtcNow);
        var unsupportedOffer = controllerOffer with { OfferId = unsupportedId, Title = "Unsupported game sale", CanonicalGameId = unsupportedId };
        await library.Store.LinkOfferToGameAsync(eligibleGame.Id, "IsThereAnyDeal", linkedId);
        await library.Store.LinkOfferToGameAsync(2, "IsThereAnyDeal", unsupportedId);
        await offersCache.SaveCompleteSnapshotAsync("IsThereAnyDeal", OffersCatalogService.ScopeFor("IsThereAnyDeal", country, stores),
            DateTimeOffset.UtcNow, [controllerOffer, unsupportedOffer]);
        var window = new ControllerWindow(library.Store, vm, offersCache, _ => { }, _ => { }); window.Show();
        await Task.Delay(500);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var go = typeof(ControllerWindow).GetMethod("Go", flags)!;
        go.Invoke(window, ["Biblioteca"]); await WaitUntilAsync(() => Task.FromResult(((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Count == 12), TimeSpan.FromSeconds(15));
        var covers = (System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!;
        Check(covers.Count == 12, "Biblioteca extensa realiza solo una página de doce portadas");
        go.Invoke(window, ["Ofertas"]);
        await WaitUntilAsync(() => Task.FromResult(((System.Collections.IList)typeof(ControllerWindow).GetField("_linkedOffers", flags)!.GetValue(window)!).Count == 1), TimeSpan.FromSeconds(15));
        var controllerOffers = (System.Collections.IList)typeof(ControllerWindow).GetField("_linkedOffers", flags)!.GetValue(window)!;
        Check(controllerOffers.Count == 1 && ((Game)((ValueTuple<GameOffer, Game>)controllerOffers[0]!).Item2).Id == eligibleGame.Id,
            "Modo mando muestra solo descuentos enlazados a juegos con compatibilidad confirmada");
        go.Invoke(window, ["Biblioteca"]); await Task.Delay(200);
        var output = Path.Combine("artifacts", "controller-ui"); Directory.CreateDirectory(output);
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout(); await Task.Delay(100);
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, $"library-{size.Item1}.png")); encoder.Save(file);
        }
        go.Invoke(window, ["Perfil"]); await Task.Delay(150); go.Invoke(window, ["Ajustes"]); await Task.Delay(150);
        Check(window.IsVisible, "Perfil y ajustes se abren en la ventana WPF real");
        go.Invoke(window, ["Logros"]); await Task.Delay(350);
        Check(ControllerDescendants(window).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == "Tus trofeos"), "La pantalla de trofeos es accesible desde la navegación del mando");
        var achievementTemplate = (System.Windows.DataTemplate)typeof(ControllerWindow).GetMethod("AchievementRowTemplate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, null)!;
        Check(achievementTemplate.LoadContent() is System.Windows.Controls.Grid, "Las filas de logros cargan el icono vectorial de reserva y el conversor de imágenes");
        var trophyImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); trophyImage.Render(window);
        var trophyEncoder = new PngBitmapEncoder(); trophyEncoder.Frames.Add(BitmapFrame.Create(trophyImage)); using (var trophyFile = File.Create(Path.Combine(output, "trophies.png"))) trophyEncoder.Save(trophyFile);
        typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window, eligibleGame);
        vm.SelectLibraryGameCommand.Execute(eligibleGame); await Task.Delay(250);
        typeof(ControllerWindow).GetMethod("Achievements", flags)!.Invoke(window, null);
        var sampleAchievement = new GameAchievement("controller-fixture", "Trofeo de prueba", "Descripción de logro para comprobar el ajuste de texto.", null, true, DateTimeOffset.UtcNow, false, Tier: "Gold");
        vm.SelectedAchievements.Add(sampleAchievement); vm.VisibleAchievements.Add(sampleAchievement); window.UpdateLayout(); await Task.Delay(150);
        Check((bool)typeof(ControllerWindow).GetField("_achievementPage", flags)!.GetValue(window)! && typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is null,
            "Los logros ocupan una pantalla del modo mando sin abrir un modal");
        Check(ControllerDescendants(window).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text.Contains("Oro  1 / 1")), "Los trofeos cuentan únicamente las categorías verificadas del proveedor");
        var detailImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); detailImage.Render(window);
        var detailEncoder = new PngBitmapEncoder(); detailEncoder.Frames.Add(BitmapFrame.Create(detailImage)); using (var detailFile = File.Create(Path.Combine(output, "achievement-detail.png"))) detailEncoder.Save(detailFile);
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null);
        Check(!(bool)typeof(ControllerWindow).GetField("_achievementPage", flags)!.GetValue(window)! && typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window) is Game,
            "Volver desde logros conserva el juego seleccionado");
        go.Invoke(window, ["Inicio"]); await Task.Delay(300);
        Check(covers.Count == 12, "Inicio sin última partida usa juegos compatibles en vez de mostrar un falso vacío");
        ((System.Windows.Controls.Button)covers[1]!).Focus(); await Task.Delay(450);
        var focusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        Check(focusFrame.Visibility == Visibility.Visible && focusFrame.ActualWidth > 0, "El marco móvil sigue el foco entre portadas");
        typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
        ((System.Windows.Controls.Button)covers[0]!).Focus(); await Task.Delay(100);
        Check(((System.Windows.Controls.Button)covers[0]!).RenderTransform is ScaleTransform { ScaleX: 1, ScaleY: 1 }, "Reducir movimiento elimina la ampliación animada de la portada");
        var nativeIcons = ControllerDescendants(window).OfType<System.Windows.Shapes.Path>().Count();
        Check(nativeIcons >= 8, "La navegación utiliza iconos vectoriales accesibles");
        var homeImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); homeImage.Render(window);
        var homeEncoder = new PngBitmapEncoder(); homeEncoder.Frames.Add(BitmapFrame.Create(homeImage)); using (var imageFile = File.Create(Path.Combine(output, "home.png"))) homeEncoder.Save(imageFile);
        window.Close(); vm.Dispose();
    }
    private static IEnumerable<DependencyObject> ControllerDescendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in ControllerDescendants(child)) yield return nested; }
    }
    private static int ReportControllerLibrary()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db");
        var service = new ControllerLibraryService(new LauncherLess.Desktop.Infrastructure.LibraryStore(path));
        var games = service.LoadAsync(true, new("all", "All")).GetAwaiter().GetResult();
        Console.WriteLine($"Controller-compatible games: {games.Count}");
        foreach (var title in new[] { "Fortnite", "Grand Theft Auto V", "Rocket League" }) Console.WriteLine(title + ": " + games.Count(game => game.Title.StartsWith(title, StringComparison.OrdinalIgnoreCase)));
        return 0;
    }
    private static int RunControllerUiChecks()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(@"<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" xmlns:sys=""clr-namespace:System;assembly=mscorlib"">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using (var input = new ControllerInputService(new ControllerFixtureBackend()))
            {
                var received = new List<ControllerAction>(); input.Action += received.Add;
                var now = DateTime.UtcNow;
                input.Process([], true, now); input.Process([ControllerAction.Confirm], true, now);
                input.Process([ControllerAction.Confirm], true, now.AddSeconds(1)); Check(received.Count == 1, "Confirmar sostenido no se repite");
                input.Process([ControllerAction.Confirm], false, now); input.Process([ControllerAction.Confirm], true, now.AddSeconds(2)); Check(received.Count == 1, "Regresar con un botón pulsado no activa acciones");
                input.Process([], true, now); input.Process([ControllerAction.Down], true, now); input.Process([ControllerAction.Down], true, now.AddMilliseconds(500));
                Check(received.Count == 3, "Direcciones mantenidas tienen repetición controlada");
            }
            using (var sdl = new SdlGamepadBackend()) { sdl.Read(); Check(!sdl.Name.Contains("SDL3"), "SDL3 x64 carga e inicializa en el hilo WPF"); }
            var task = RunControllerChecksAsync();
            while (!task.IsCompleted) { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} controller checks"); app.Shutdown(); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
