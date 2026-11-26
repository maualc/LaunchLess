using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    // Friends in Console: the tile of Home's rail with its panel, the page of all friends and a friend's dialog, with the synthetic
    // friends of --friends-ui. Uses a temporary library; no network. PNGs go to work/friends/.
    private static int RunFriendsConsoleChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            LocalizationService.SetLanguage("es-ES");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckFriendsConsoleAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} friends Console checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckFriendsConsoleAsync()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        var art = Path.Combine(library.Root, "art");
        Directory.CreateDirectory(art);
        WriteSceneImage(Path.Combine(art, "cs2.png"), 1280, 720, Color.FromRgb(214, 120, 40), Color.FromRgb(40, 30, 24), Color.FromRgb(255, 220, 140), false);
        WriteSceneImage(Path.Combine(art, "hades.png"), 1280, 720, Color.FromRgb(120, 40, 90), Color.FromRgb(30, 10, 20), Color.FromRgb(255, 120, 60), false);
        WriteSceneImage(Path.Combine(art, "bg3.png"), 1280, 720, Color.FromRgb(40, 70, 120), Color.FromRgb(20, 26, 40), Color.FromRgb(230, 220, 160), false);
        string Sql(string file) => Path.Combine(art, file).Replace("'", "''", StringComparison.Ordinal);
        var launcher = Path.Combine(library.Root, "friends-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc,CoverPath) VALUES(1,'Counter-Strike 2','Windows','','2026-01-01','{Sql("cs2.png")}');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc,CoverPath) VALUES(2,'Hades II','Windows','','2026-01-01','{Sql("hades.png")}');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc,CoverPath) VALUES(3,'Baldur''s Gate 3','Windows','','2026-01-01','{Sql("bg3.png")}');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Steam','730','{launcherSql}'),(2,2,'Equipo','hades-ii','{launcherSql}'),(3,3,'Equipo','bg3','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Steam.730','Full'),('controller.override.Equipo.hades-ii','Full'),('controller.override.Equipo.bg3','Full');
            """);

        using var steamHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        vm.InitializeFriends(steam);
        var friends = InstallSyntheticFriends(vm, library.Root);
        await friends.StartAsync();
        await friends.RefreshAsync();
        var lucia = friends.Friends.First(friend => friend.PrimaryName == "Lucía_M");
        await friends.SetNicknameAsync(lucia.PersonId, "Lucía");
        for (var wait = 0; wait < 50 && friends.Friends.Count(friend => friend.AvatarPath is not null) < SyntheticFriends.Length; wait++) await Task.Delay(100);

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", flags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 2), TimeSpan.FromSeconds(30));
            window.Width = 1600; window.Height = 900;
            await Task.Delay(900);
            var input = typeof(ControllerWindow).GetMethod("Input", flags)!;
            async Task Press(ControllerAction action, int wait = 500) { input.Invoke(window, [action]); await Task.Delay(wait); window.UpdateLayout(); }

            var tile = ControllerDescendants(window).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "home-tile:friends"));
            Check(tile is not null, "Amigos es una tarjeta del carril de Inicio, a la izquierda de los juegos");
            var tiles = HomeRailField<List<Button>>(window, "_homeTiles");
            Check(tiles.Count == 4 && ReferenceEquals(tiles[^1], tile), "Amigos es la tarjeta más cercana a los juegos");
            tile!.Focus();
            await Task.Delay(900);
            window.UpdateLayout();
            var cards = HomeRailField<List<Button>>(window, "_homeTileCards");
            Check(cards.Count == 7, $"Bajo el carril aparecen los amigos en línea ({cards.Count})");
            var panelTexts = ControllerDescendants(HomeRailField<StackPanel>(window, "_homeTilePanel")).OfType<TextBlock>().Select(text => text.Text).ToArray();
            Check(panelTexts.Contains("4 amigos jugando") && panelTexts.Any(text => text.Contains("Lucía juega a Counter-Strike 2")),
                "El panel dice quién juega y a qué");
            SaveFriendsShot(window, "console-1-home-tile");
            await Press(ControllerAction.Down, 600);
            SaveFriendsShot(window, "console-2-home-cards");

            await Press(ControllerAction.Up, 400);
            tile.Focus();
            var rail = HomeRailField<List<Button>>(window, "_homeRailItems").ToArray();
            await Press(ControllerAction.Confirm, 1200);
            Check(HomeRailField<string>(window, "_screen") == "Amigos", "Abrir la tarjeta lleva a la página de amigos");
            await Press(ControllerAction.Back);
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, tile)
                && rail.SequenceEqual(HomeRailField<List<Button>>(window, "_homeRailItems")),
                "Volver desde Amigos restaura su tarjeta y el carril que ya estaba cargado");
            await Press(ControllerAction.Confirm, 1200);
            var pageCards = ControllerDescendants(window).OfType<Button>().Where(button => (button.Tag as string)?.StartsWith("friend:") == true).ToArray();
            Check(pageCards.Length == SyntheticFriends.Length - 0, $"La página muestra a todos los amigos ({pageCards.Length})");
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: string focusTag } && focusTag.StartsWith("friend:"), "La página empieza en el primer amigo");
            SaveFriendsShot(window, "console-3-page");

            await Press(ControllerAction.Up);
            const string playingSectionTag = "friends-section:FriendsSectionPlaying";
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: playingSectionTag }, "Arriba desde la primera fila lleva a su categoría");
            await Press(ControllerAction.Confirm);
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: playingSectionTag }
                && ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("friend:") == true)
                    == pageCards.Length - friends.PlayingCount,
                "Confirmar pliega solo la categoría seleccionada y conserva el foco en su encabezado");
            await Press(ControllerAction.Confirm);
            Check(ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("friend:") == true) == pageCards.Length,
                "Confirmar otra vez despliega los amigos de la categoría");
            await Press(ControllerAction.Up);
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "friends-search" }, "Arriba desde la primera categoría lleva a la búsqueda");
            await Press(ControllerAction.Right);
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "friends-filter" }, "Desde la lupa se llega al filtro con la cruceta");
            await Press(ControllerAction.Down);
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: playingSectionTag }, "Abajo desde el filtro vuelve a la primera categoría");
            await Press(ControllerAction.Down);
            Check(System.Windows.Input.Keyboard.FocusedElement is Button firstFriend && Equals(firstFriend.Tag, pageCards[0].Tag),
                "Abajo desde la categoría desplegada lleva al primer amigo");
            await Press(ControllerAction.Confirm, 700);
            var modal = HomeRailField<FrameworkElement?>(window, "_modal");
            Check(modal is not null && ControllerDescendants(modal).OfType<Button>().Any(button => Equals(button.Tag, "friend-nickname")),
                "Un amigo abre su ficha con la opción de ponerle un apodo");
            SaveFriendsShot(window, "console-4-friend");
            var nickname = ControllerDescendants(modal!).OfType<Button>().First(button => Equals(button.Tag, "friend-nickname"));
            nickname.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(700);
            window.UpdateLayout();
            Check(HomeRailField<FrameworkElement?>(window, "_modal") is ConsoleVirtualKeyboard, "El apodo se escribe con el teclado en pantalla");
            SaveFriendsShot(window, "console-5-nickname");
            await Press(ControllerAction.Back, 500);

            var luciaEpic = friends.Friends.Single(friend => friend.PrimaryName == "LuciaMtz");
            await friends.MergeAsync(lucia.PersonId, luciaEpic.PersonId);
            await Task.Delay(200);
            Button FindButton(string tag) => ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, tag));
            string[] VisibleFriends() => ControllerDescendants(window).OfType<Button>()
                .Select(button => button.Tag as string).OfType<string>().Where(tag => tag.StartsWith("friend:", StringComparison.Ordinal)).ToArray();
            var search = FindButton("friends-search");
            Check(search.Content is System.Windows.Shapes.Path && FindButton("friends-filter").Content is System.Windows.Shapes.Path,
                "La búsqueda y el filtro de amigos se muestran como iconos");
            search.Focus();
            await Press(ControllerAction.Confirm);
            var overlay = HomeRailField<FrameworkElement?>(window, "_modal") as ConsoleSearchOverlay;
            Check(overlay is not null, "La lupa abre el buscador de Console");
            overlay!.Type("luciamtz");
            await Press(ControllerAction.Menu);
            Check(VisibleFriends().SequenceEqual([$"friend:{lucia.PersonId}"]) && FindButton("friends-search").IsKeyboardFocused,
                "La búsqueda reconoce el nombre de una cuenta enlazada y devuelve el foco a la lupa");

            async Task SelectStore(string store)
            {
                FindButton("friends-filter").Focus();
                await Press(ControllerAction.Confirm);
                var option = FindButton("friends-store:" + store);
                if (store != "all")
                    Check(ControllerDescendants(option).OfType<Viewbox>().Any(), "El filtro muestra la marca de la tienda");
                option.Focus();
                await Press(ControllerAction.Confirm);
                Check(FindButton("friends-filter").IsKeyboardFocused, "Seleccionar una tienda devuelve el foco al filtro");
            }
            await SelectStore("Epic");
            Check(VisibleFriends().SequenceEqual([$"friend:{lucia.PersonId}"]), "El filtro incluye a la persona por su cuenta de Epic");
            await SelectStore("Xbox");
            Check(VisibleFriends().Length == 0 && ControllerDescendants(window).OfType<TextBlock>().Any(text =>
                text.Text == LocalizationService.TranslateKey("FriendsNoMatches")), "La búsqueda se combina con la tienda y avisa si no hay resultados");
            await SelectStore("all");
            Check(VisibleFriends().SequenceEqual([$"friend:{lucia.PersonId}"]), "Todas las tiendas conserva la búsqueda activa");

            // the page of a game shows the friends playing it now
            var counterStrike = HomeRailField<List<LauncherLess.Desktop.Models.Game>>(window, "_games").First(game => game.Id == 1);
            typeof(ControllerWindow).GetMethod("OpenGameDetails", flags)!.Invoke(window, [counterStrike]);
            await Task.Delay(1500);
            window.UpdateLayout();
            Check(ControllerDescendants(window).OfType<TextBlock>().Any(text => text.Text == "Lucía está jugando ahora"),
                "La página de Counter-Strike 2 en Console dice qué amigo está jugando ahora");
            SaveFriendsShot(window, "console-6-game");
        }
        finally { window.Close(); vm.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
    }

    private static void SaveFriendsShot(Window window, string name)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory("work/friends");
        using var output = File.Create($"work/friends/{name}.png");
        encoder.Save(output);
    }
}
