using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.ViewModels;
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

internal static partial class Program
{
    private const BindingFlags AvatarUiFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    // The avatar picker of the Console profile dialog: the animated avatar the Steam account wears comes right after "+", the Xbox gamer
    // pictures and the Steam avatars of the library's games load under the presets by themselves, and creating the profile keeps the GIF
    // itself. Steam and Xbox answer from fixtures.
    private static int RunConsoleProfileAvatarChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckConsoleProfileAvatarsAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console profile avatar checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static byte[] SolidJpeg()
    {
        var pixels = new byte[32 * 32 * 3];
        Array.Fill(pixels, (byte)180);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgr24, null, pixels, 32 * 3)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static byte[] SolidPng()
    {
        var pixels = new byte[32 * 32 * 3];
        Array.Fill(pixels, (byte)90);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgr24, null, pixels, 32 * 3)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static async Task CheckConsoleProfileAvatarsAsync()
    {
        Check(XboxGamerpicCatalog.Ids.Count == 415 && XboxGamerpicCatalog.Ids.Distinct().Count() == 415
            && XboxGamerpicCatalog.ImageUri("00006-00010", large: false)?.AbsoluteUri == "https://dlassets-ssl.xboxlive.com/public/content/ppl/gamerpics/00006-00010-md.png"
            && XboxGamerpicCatalog.ImageUri("00006-00010", large: true)?.AbsoluteUri.EndsWith("/00006-00010-xl.png", StringComparison.Ordinal) == true
            && XboxGamerpicCatalog.ImageUri("../x", large: true) is null && XboxGamerpicCatalog.ImageUri("6-10", large: false) is null,
            "Las imágenes de jugador de Xbox se piden por su nombre al servidor público de Microsoft y se rechaza cualquier otro nombre");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = Path.Combine(library.Root, "avatar-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES (1,'Avatar Game','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES (1,1,'Steam','1091500','{launcherSql}');
            """);
        await library.Store.SetPreferenceAsync("steam.id", "76561198000000000");

        var gif = BuildGif(8, 8, new GifFrame(0, 0, 0, 8, 8, 5, 1), new GifFrame(1, 0, 0, 8, 8, 5, 1));
        var jpeg = SolidJpeg();
        var png = SolidPng();
        var requests = new List<string>();
        using var steamHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            requests.Add(address);
            HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json") };
            if (address.Contains("QueryRewardItems", StringComparison.Ordinal)) return Json(RewardItemsJson(1091500));
            if (address.Contains("GetProfileItemsEquipped", StringComparison.Ordinal))
                return Json("{\"response\":{\"animated_avatar\":{\"communityitemid\":\"98765\",\"appid\":1091500,\"image_small\":\"" + AvatarHashB + ".gif\",\"image_large\":\"" + StillHash + ".jpg\",\"item_title\":\"Mi avatar\"},\"avatar_frame\":{}}}");
            if (address.EndsWith(".gif", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gif) };
            if (address.EndsWith(".jpg", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
            if (address.StartsWith("https://dlassets-ssl.xboxlive.com/public/content/ppl/gamerpics/", StringComparison.Ordinal) && address.EndsWith(".png", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var offlineHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(offlineHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            // the library the picker draws the apps from, and the catalog answering from fixtures
            var steamGame = new Game(1, "Avatar Game", "Windows", "", "", "", null, "", false, false, 3600, null, "",
                [new GameCopy(1, 1, "Steam", "1091500", launcher, "", "", 3600, null)]);
            typeof(ControllerWindow).GetField("_games", AvatarUiFlags)!.SetValue(window, new List<Game> { steamGame });
            typeof(ControllerWindow).GetField("_steamAvatarCatalog", AvatarUiFlags)!.SetValue(window, new SteamCommunityItemCatalog(library.Root, steamHttp));
            typeof(ControllerWindow).GetField("_xboxGamerpicCatalog", AvatarUiFlags)!.SetValue(window, new XboxGamerpicCatalog(library.Root, steamHttp));

            typeof(ControllerWindow).GetMethod("ShowQuickProfileCreationDialog", AvatarUiFlags)!.Invoke(window, [null]);
            // the tiles sit in a ScrollViewer, whose template is only built by a layout pass
            List<Button> Tiles() { window.UpdateLayout(); return ControllerDescendants(window).OfType<Button>().Where(button => Equals(button.Tag, "console-avatar-choice")).ToList(); }
            Button? AccountTile() => Tiles().FirstOrDefault(button => System.Windows.Automation.AutomationProperties.GetAutomationId(button) == "console-steam-account-avatar");
            await WaitUntilAsync(() => Task.FromResult(AccountTile() is { Content: System.Windows.Shapes.Ellipse { Fill: ImageBrush } }), TimeSpan.FromSeconds(15));
            var account = AccountTile()!;
            var accountBrush = (ImageBrush)((System.Windows.Shapes.Ellipse)account.Content).Fill;
            var initialAccountFrame = accountBrush.ImageSource;
            await WaitUntilAsync(() => Task.FromResult(!ReferenceEquals(accountBrush.ImageSource, initialAccountFrame)), TimeSpan.FromSeconds(5));
            var ownGrid = (System.Windows.Controls.Primitives.UniformGrid)account.Parent;
            Check(ownGrid.Children.IndexOf(account) == 1,
                "El avatar de la cuenta de Steam va justo después de la imagen propia y se mueve cuando la cuenta lleva uno animado");
            bool IsXbox(Button tile) => System.Windows.Automation.AutomationProperties.GetName(tile).StartsWith("Xbox ", StringComparison.Ordinal);
            await WaitUntilAsync(() => Task.FromResult(Tiles().Any(IsXbox)), TimeSpan.FromSeconds(15));
            var presets = Tiles().FindIndex(IsXbox);
            // with no button to press, the Xbox gamer pictures and then the two avatars of the game follow the presets
            // (the third answer of the fixture lacks pictures; the one the account wears is not repeated)
            await WaitUntilAsync(() => Task.FromResult(Tiles().Count == presets + XboxGamerpicCatalog.Ids.Count + 2), TimeSpan.FromSeconds(15));
            var tiles = Tiles();
            Check(presets == 8 && tiles.Skip(2).Take(6).All(tile =>
                    System.Windows.Automation.AutomationProperties.GetName(tile).StartsWith("pixel-art · ", StringComparison.Ordinal)),
                "El selector incluye los seis avatares Pixel Art como únicos predeterminados");
            var xboxTiles = tiles.Skip(presets).Take(XboxGamerpicCatalog.Ids.Count).ToArray();
            var xboxLabels = xboxTiles.Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
            Check(xboxLabels.Take(67).Select(label => label[5..10]).Distinct()
                    .SequenceEqual(["00011", "00016", "00022", "00023", "00039", "00067", "00072", "00111", "00113"])
                && xboxLabels[66] == "Xbox 00113-00004" && xboxLabels[67] == "Xbox 00000-00000",
                "Los avatares seleccionados de Xbox salen justo después de Pixel Art, delante del resto de Xbox");
            Check(xboxTiles.All(IsXbox) && !tiles.Skip(presets + XboxGamerpicCatalog.Ids.Count).Any(IsXbox)
                && tiles.All(tile => tile.Parent == ownGrid),
                "Los avatares de Steam siguen después de todos los de Xbox en la misma cuadrícula");
            Check(!ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Tag, "console-steam-avatars") || Equals(button.Tag, "console-xbox-gamerpics")),
                "No quedan botones para cargar avatares");
            Check(requests.Any(address => address.Contains("GetProfileItemsEquipped", StringComparison.Ordinal) && address.Contains("76561198000000000", StringComparison.Ordinal))
                && requests.Any(address => address.Contains("QueryRewardItems", StringComparison.Ordinal) && Uri.UnescapeDataString(address).Contains("[1091500]", StringComparison.Ordinal)),
                "Se consultan la cuenta conectada y solo los juegos de Steam de la biblioteca");
            var avatarScroll = ControllerDescendants(window).OfType<ScrollViewer>().First(viewer => viewer.Content is StackPanel panel && panel.Children.Contains(ownGrid));
            Check(avatarScroll.ActualHeight >= 220, "La lista de avatares ocupa el alto de la columna");

            // only the tiles in view are downloaded: the first Xbox ones now, the Steam ones at the bottom once scrolled to
            await WaitUntilAsync(() => Task.FromResult(Tiles().Skip(presets).Take(6).All(tile => tile.Content is System.Windows.Shapes.Ellipse { Fill: ImageBrush })), TimeSpan.FromSeconds(15));
            await Task.Delay(300);
            var smallRequests = requests.Count(address => address.EndsWith("-md.png", StringComparison.Ordinal));
            Check(smallRequests > 0 && smallRequests < 120 && Tiles()[^1].Content is System.Windows.Shapes.Ellipse { Fill: not ImageBrush },
                "Solo se descargan las imágenes que quedan a la vista");
            avatarScroll.ScrollToEnd();
            await WaitUntilAsync(() => Task.FromResult(Tiles().TakeLast(2).All(tile => tile.Content is System.Windows.Shapes.Ellipse { Fill: ImageBrush })), TimeSpan.FromSeconds(15));
            Check(true, "Las vistas previas de los avatares de Steam se descargan al llegar a ellas");
            avatarScroll.ScrollToHome();

            var firstXbox = Tiles()[presets];
            firstXbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(requests.Any(address => address.EndsWith("/00011-00000-xl.png", StringComparison.Ordinal))), TimeSpan.FromSeconds(15));
            await Task.Delay(300);
            Check(firstXbox.Content is System.Windows.Shapes.Ellipse { StrokeThickness: 3 }, "Elegir una imagen de Xbox descarga la grande y la marca como elegida");

            account.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(300);

            var name = (TextBox)typeof(ControllerWindow).GetField("_quickProfileNameInput", AvatarUiFlags)!.GetValue(window)!;
            name.Text = "Fan de Steam";
            var create = (Button)typeof(ControllerWindow).GetField("_quickProfileCreateButton", AvatarUiFlags)!.GetValue(window)!;
            create.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            // Next leads to the look of the profile: backgrounds, palettes and a preview of Home; nothing is created yet
            Button? Tagged(string tag) { window.UpdateLayout(); return ControllerDescendants(window).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, tag)); }
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-save") is not null), TimeSpan.FromSeconds(10));
            Check((await library.Store.GetLocalProfilesAsync()).Count == 1
                && Tagged("profile-look-background:wallpaper-kanagawa") is not null && Tagged("profile-look-background:wallpaper-matte-black-ship-at-sea") is not null
                && Tagged("profile-look-more-backgrounds") is not null && Tagged("profile-look-palette:default") is not null
                && Tagged("profile-look-palette:theme:last-horizon") is not null,
                "Siguiente abre los fondos y las paletas sin crear todavía el perfil");
            Check(Tagged("profile-look-background:theme-default") is null && Tagged("profile-look-background:wallpaper-catppuccin-waves") is null,
                "Los fondos del tema y el resto de imágenes quedan para la pantalla de más fondos");
            Check(Tagged("profile-look-background:local") is null && Tagged("profile-look-home-art") is null,
                "El paso de apariencia no abre selectores de archivos ni tiene el interruptor del arte del juego");
            var backButton = Tagged("profile-look-back")!;
            var saveButton = Tagged("profile-look-save")!;
            var backTop = backButton.TranslatePoint(new Point(0, 0), window).Y;
            var saveTop = saveButton.TranslatePoint(new Point(0, 0), window).Y;
            Check(Math.Abs(backTop - saveTop) < .5 && Math.Abs(backButton.ActualHeight - saveButton.ActualHeight) < .5
                && Math.Abs(backButton.ActualWidth - saveButton.ActualWidth) < .5,
                "Volver y Guardar quedan alineados y del mismo tamaño");
            // what the background is while a game is selected: the game's art unless the person chooses the background
            Border ChoiceFace(string tag) => (Border)Tagged(tag)!.Content;
            Check(Tagged("profile-look-game-art") is not null && Tagged("profile-look-chosen-background") is not null
                && ChoiceFace("profile-look-game-art").BorderThickness.Left == 3 && ChoiceFace("profile-look-chosen-background").BorderThickness.Left == 0,
                "El paso de apariencia deja elegir el fondo al seleccionar un juego, con la imagen del juego por defecto");
            Tagged("profile-look-chosen-background")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check(ChoiceFace("profile-look-chosen-background").BorderThickness.Left == 3 && ChoiceFace("profile-look-game-art").BorderThickness.Left == 0,
                "Elegir el fondo elegido lo marca");
            Tagged("profile-look-game-art")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(300);
            Tagged("profile-look-game-art")!.Focus();
            await Task.Delay(200);
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, Tagged("profile-look-game-art"))
                && ChoiceFace("profile-look-game-art").BorderThickness.Left == 0,
                "Al enfocar un botón de texto seleccionado no se dibuja doble borde");
            Shoot("LL_PROFILE_LOOK_TEXT_FOCUS_SHOT");
            saveButton.Focus();
            await Task.Delay(450);
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, saveButton)
                && ChoiceFace("profile-look-game-art").BorderThickness.Left == 3
                && ReferenceEquals(saveButton.BorderBrush, Brushes.Transparent)
                && !ReferenceEquals(backButton.BorderBrush, Brushes.Transparent),
                "Al enfocar los botones de texto del pie solo se muestra el selector global");
            Shoot("LL_PROFILE_LOOK_SAVE_FOCUS_SHOT");
            Tagged("profile-look-palette:theme:nord")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            void Shoot(string variable)
            {
                if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path || window.Content is not FrameworkElement shotRoot) return;
                window.UpdateLayout();
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)shotRoot.ActualWidth, (int)shotRoot.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                image.Render(shotRoot);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var file = File.Create(path);
                png.Save(file);
            }
            // the plus opens every background: the theme's ones and the rest of the pictures, with Home large under them
            Tagged("profile-look-more-backgrounds")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-use-background") is not null), TimeSpan.FromSeconds(10));
            // (the screen puts the focus on the chosen background once it is laid out)
            await Task.Delay(400);
            Check(Tagged("profile-look-background:theme-default") is not null && Tagged("profile-look-background:wallpaper-catppuccin-waves") is not null
                && Tagged("profile-look-save") is null && Tagged("profile-look-background:wallpaper-kanagawa") is null
                && Tagged("profile-look-background:blue-waves") is null && Tagged("profile-look-background:solid") is null,
                "Más fondos muestra solo los fondos que no están en la apariencia del perfil");
            var firstWallpaper = Tagged("profile-look-background:wallpaper-catppuccin-waves")!;
            var lastWallpaper = Tagged("profile-look-background:wallpaper-" + ConsoleWallpapers.All[^1])!;
            Image Thumbnail(Button tile) => ControllerDescendants(tile).OfType<Image>().Single();
            await WaitUntilAsync(() => Task.FromResult(Thumbnail(firstWallpaper).Source is BitmapSource { IsFrozen: true }), TimeSpan.FromSeconds(5));
            Check(Thumbnail(lastWallpaper).Source is null,
                "Más fondos carga las miniaturas visibles y deja las filas fuera de pantalla pendientes");
            TextBlock? MoreTitle() { window.UpdateLayout(); return ControllerDescendants(window).OfType<TextBlock>().FirstOrDefault(text => Equals(text.Tag, "profile-look-background-name")); }
            firstWallpaper.Focus();
            await Task.Delay(500);
            var wavesTitle = MoreTitle()?.Text;
            Check(!string.IsNullOrWhiteSpace(wavesTitle) && wavesTitle.Contains("Catppuccin", StringComparison.Ordinal),
                "En más fondos el título bajo la vista previa muestra el fondo enfocado");
            Tagged("profile-look-background:theme-default")!.Focus();
            await Task.Delay(500);
            Check(MoreTitle() is { Text.Length: > 0 } themeTitle && themeTitle.Text != wavesTitle,
                "Cambiar el fondo enfocado actualiza el título bajo la vista previa");
            var scrollCue = ControllerDescendants(window).OfType<Border>().FirstOrDefault(border => Equals(border.Tag, "profile-look-more-scroll-cue"));
            Check(scrollCue is { Visibility: Visibility.Visible, Focusable: false, IsHitTestVisible: false },
                "La flecha inferior de más fondos indica que hay más elementos abajo sin ser seleccionable");
            var sendDirection = typeof(ControllerWindow).GetMethod("Input", AvatarUiFlags, [typeof(ControllerAction)])!;
            // Up on the first row must stay on the first row and never wrap to the bottom
            sendDirection.Invoke(window, [ControllerAction.Up]);
            await Task.Delay(150);
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, Tagged("profile-look-background:theme-default")),
                "En la primera fila de más fondos, pulsar arriba mantiene el foco en la primera fila");
            // From Back, Up goes directly to the last wallpaper and hides the downward scroll arrow
            var moreBack = Tagged("profile-look-more-back")!;
            moreBack.Focus();
            await Task.Delay(150);
            sendDirection.Invoke(window, [ControllerAction.Up]);
            await Task.Delay(250);
            window.UpdateLayout();
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, lastWallpaper),
                "Desde Volver en más fondos, pulsar arriba lleva al último fondo de pantalla");
            Check(scrollCue is { Visibility: Visibility.Collapsed },
                "Al llegar al final de más fondos, la flecha inferior desaparece");
            await WaitUntilAsync(() => Task.FromResult(Thumbnail(lastWallpaper).Source is BitmapSource { IsFrozen: true }), TimeSpan.FromSeconds(5));
            Shoot("LL_PROFILE_LOOK_MORE_BOTTOM_SHOT");
            Tagged("profile-look-background:theme-default")!.Focus();
            await Task.Delay(300);
            Shoot("LL_PROFILE_LOOK_MORE_SHOT");
            Tagged("profile-look-background:theme-default")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-save") is not null), TimeSpan.FromSeconds(10));
            Check(Tagged("profile-look-use-background") is null && Tagged("profile-look-background:theme-default") is null,
                "Elegir un fondo en más fondos vuelve a la apariencia del perfil");
            await Task.Delay(700);
            Check(ControllerDescendants(window).OfType<TextBlock>().Any(text => Equals(text.Tag, "profile-look-palette-name") && text.Text == "Nord")
                && ControllerDescendants(window).OfType<StackPanel>().FirstOrDefault(panel => Equals(panel.Tag, "profile-look-palette-strip")) is { Children.Count: 10 } strip
                && strip.Children.OfType<UIElement>().All(pill => pill.Opacity > .9),
                "Bajo la vista previa aparecen el nombre y los colores de la paleta");
            await Task.Delay(400);
            Shoot("LL_PROFILE_LOOK_SHOT");
            Tagged("profile-look-save")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(async () => (await library.Store.GetLocalProfilesAsync()).Count == 2, TimeSpan.FromSeconds(20));
            await Task.Delay(500);
            var created = (await library.Store.GetLocalProfilesAsync()).Single(profile => profile.Name == "Fan de Steam");
            Check(created.AvatarPath == $"profiles/{created.Id}/avatar.gif", "El perfil nuevo guarda como GIF el avatar animado de la cuenta de Steam");
            var saved = Path.Combine(library.Root, "profiles", created.Id, "avatar.gif");
            Check(File.Exists(saved) && (await File.ReadAllBytesAsync(saved)).SequenceEqual(gif) && AnimatedGifDecoder.Decode(saved, 64) is { Count: 2 },
                "El GIF guardado es el original descargado y sigue moviéndose");
            Check(await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.appearance.surface") == "theme:nord"
                && await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.appearance.linked") == "false"
                && await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.appearance.iconColor") == "accent"
                && await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.focusColor") == "accent"
                && await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.background.homeMode") == "game"
                && await library.Store.GetLocalProfilePreferenceAsync(created.Id, "controller.background.mode") == "game",
                "El perfil nuevo guarda la paleta y el fondo elegidos en el paso de apariencia");
        }
        finally { window.Close(); }
    }
}
