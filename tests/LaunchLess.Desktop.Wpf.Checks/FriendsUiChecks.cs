using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static partial class Program
{
    // The friends panel of the desktop with synthetic friends of every platform: collapsed at the start, expanded, searched, and a
    // friend's card. Uses a temporary library and the avatars bundled with the app as the friends' pictures; no network.
    // PNGs go to work/friends/.
    private static int RunFriendsUiChecks(bool signInOnly = false, bool steamChatOnly = false, bool comparisonOnly = false)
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
            AppearancePaletteService.Apply(app.Resources, false, "charcoal", "neutral");
            LocalizationService.SetLanguage("es-ES");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = comparisonOnly ? CheckSteamLibraryComparisonAsync()
                : steamChatOnly ? CheckSteamFriendChatAsync()
                : signInOnly ? CheckFriendsSignInAsync()
                : CheckFriendsUiAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} friends UI checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckSteamFriendChatAsync()
    {
        using var library = new TemporaryLibrary();
        using var steam = new SteamWebApiClient();
        await library.Store.InitializeAsync();
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, steam),
            new SteamCredentialStore(library.Store), library.DatabasePath);
        const string ownerId = "76561198000000001";
        const string friendId = "76561198000000002";
        const string profile = "synthetic-chat";
        const string provider = FriendProviders.Steam;
        var originalRoot = AppDataPaths.ProfileDataRoot;
        var owner = new Window { ShowInTaskbar = false, Width = 400, Height = 300 };
        try
        {
            AppDataPaths.ProfileDataRoot = library.Root;
            await library.Store.ApplyFriendListAsync(provider, ownerId, [new(provider, friendId, "Amigo de prueba")]);
            var stored = (await library.Store.GetFriendPeopleAsync()).Single().Accounts.Single();
            var friend = new FriendAccountEntry(stored.Id, provider, provider, stored.DisplayName, friendId, null, FriendAvailability.Online,
                "", null, null, null, FriendProviders.ChatUri(provider, friendId), false);
            Check(await vm.GetSteamFriendChatSessionAsync(friend, default) is null, "El chat requiere una sesión web");
            var sessions = new SteamWebSessionStore(library.Store);
            await sessions.SaveAsync(new SteamWebSessionValidation(new("76561198000000003", "", "synthetic-web-token-123456", profile), []));
            Check(await vm.GetSteamFriendChatSessionAsync(friend, default) is null, "Una sesión de otra cuenta no abre este chat");
            await sessions.SaveAsync(new SteamWebSessionValidation(new(ownerId, "", "synthetic-web-token-123456", profile), []));
            Directory.CreateDirectory(StorefrontSessionManager.ProfilePath(provider, profile));
            owner.Show();
            var window = new SteamFriendChatWindow(owner, vm, friend);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var opener = (WebView2)typeof(SteamFriendChatWindow).GetField("_opener", flags)!.GetValue(window)!;
            var chat = (WebView2)typeof(SteamFriendChatWindow).GetField("_chat", flags)!.GetValue(window)!;
            opener.CoreWebView2InitializationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return;
                var cookies = opener.CoreWebView2.CookieManager;
                var cookie = cookies.CreateCookie("steamLoginSecure", ownerId + "%7C%7Csynthetic", "steamcommunity.com", "/");
                cookie.IsSecure = true;
                cookies.AddOrUpdateCookie(cookie);
                MockPage(opener.CoreWebView2, """
                    <script>
                    function OpenFriendChatInWebChat(steamid, accountid) {
                        const popup = window.open('', 'SteamWebChat');
                        window.addEventListener('message', e => {
                            if (e.source === popup && e.data === 'FriendsUIReady')
                                popup.postMessage({steamid, accountid}, location.origin);
                        });
                        popup.location.href = '/chat/';
                    }
                    </script>
                    """);
            };
            chat.CoreWebView2InitializationCompleted += (_, e) =>
            {
                if (e.IsSuccess) MockPage(chat.CoreWebView2, """
                    <output id="contact"></output>
                    <script>
                    window.addEventListener('message', e => {
                        document.getElementById('contact').textContent = e.data.steamid + ':' + e.data.accountid;
                    });
                    window.opener.postMessage('FriendsUIReady', location.origin);
                    </script>
                    """);
            };
            try
            {
                window.Show();
                var recipient = "";
                for (var attempt = 0; attempt < 100 && recipient != $"\"{friendId}:39734274\""; attempt++)
                {
                    await Task.Delay(100);
                    if (chat.IsVisible && chat.CoreWebView2 is { } core)
                        recipient = await core.ExecuteScriptAsync("document.querySelector('#contact')?.textContent");
                }
                Check(recipient == $"\"{friendId}:39734274\"", "Steam Web Chat recibe el contacto correcto a través de FriendsUIReady");
            }
            finally { window.Close(); }

            var now = DateTimeOffset.UtcNow;
            var expiredToken = MakeSyntheticSteamJwt(ownerId, now.AddHours(-2));
            var freshToken = MakeSyntheticSteamJwt(ownerId, now.AddHours(12));
            Check(SteamFriendChatWindow.IsSteamJwtExpired(expiredToken, now), "Un JWT de steamLoginSecure caducado se detecta como vencido");
            Check(!SteamFriendChatWindow.IsSteamJwtExpired(freshToken, now), "Un JWT de steamLoginSecure vigente no se marca como vencido");
            Check(!SteamFriendChatWindow.IsSteamJwtExpired(ownerId + "%7C%7Csynthetic", now), "Una cookie sin formato JWT no se descarta por caducidad");

            // Expired steamLoginSecure + valid steamRefresh_steam silently refreshes via login.steampowered.com/jwt/refresh -> /login/settoken.
            const string refreshProfile = "synthetic-chat-refresh";
            await sessions.SaveAsync(new SteamWebSessionValidation(new(ownerId, "", "synthetic-web-token-123456", refreshProfile), []));
            Directory.CreateDirectory(StorefrontSessionManager.ProfilePath(provider, refreshProfile));
            try
            {
                var refreshedWindow = new SteamFriendChatWindow(owner, vm, friend);
                var refreshOpener = (WebView2)typeof(SteamFriendChatWindow).GetField("_opener", flags)!.GetValue(refreshedWindow)!;
                var refreshChat = (WebView2)typeof(SteamFriendChatWindow).GetField("_chat", flags)!.GetValue(refreshedWindow)!;
                var sawRefresh = false;
                var sawSetToken = false;
                refreshOpener.CoreWebView2InitializationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess) return;
                    var core = refreshOpener.CoreWebView2;
                    var expiredCookie = core.CookieManager.CreateCookie("steamLoginSecure", expiredToken, "steamcommunity.com", "/");
                    expiredCookie.IsSecure = true;
                    core.CookieManager.AddOrUpdateCookie(expiredCookie);
                    var refreshCookie = core.CookieManager.CreateCookie("steamRefresh_steam", freshToken, "login.steampowered.com", "/");
                    refreshCookie.IsSecure = true;
                    core.CookieManager.AddOrUpdateCookie(refreshCookie);
                    core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
                    core.WebResourceRequested += (_, req) =>
                    {
                        var uri = new Uri(req.Request.Uri);
                        if (uri.Host == "login.steampowered.com" && uri.AbsolutePath == "/jwt/refresh")
                        {
                            sawRefresh = true;
                            req.Response = core.Environment.CreateWebResourceResponse(Stream.Null, 302, "Found",
                                "Location: https://steamcommunity.com/login/settoken?nonce=synthetic");
                            return;
                        }
                        if (uri.Host == "steamcommunity.com" && uri.AbsolutePath == "/login/settoken")
                        {
                            sawSetToken = true;
                            var updated = core.CookieManager.CreateCookie("steamLoginSecure", freshToken, "steamcommunity.com", "/");
                            updated.IsSecure = true;
                            core.CookieManager.AddOrUpdateCookie(updated);
                            req.Response = core.Environment.CreateWebResourceResponse(Stream.Null, 302, "Found",
                                "Location: https://steamcommunity.com/updates/chatupdate");
                            return;
                        }
                        req.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
                            <script>
                            function OpenFriendChatInWebChat(steamid, accountid) {
                                const popup = window.open('', 'SteamWebChat');
                                window.addEventListener('message', e => {
                                    if (e.source === popup && e.data === 'FriendsUIReady')
                                        popup.postMessage({steamid, accountid}, location.origin);
                                });
                                popup.location.href = '/chat/';
                            }
                            </script>
                            """)), 200, "OK", "Content-Type: text/html; charset=utf-8");
                    };
                };
                refreshChat.CoreWebView2InitializationCompleted += (_, e) =>
                {
                    if (e.IsSuccess) MockPage(refreshChat.CoreWebView2, """
                        <output id="contact"></output>
                        <script>
                        window.addEventListener('message', e => {
                            document.getElementById('contact').textContent = e.data.steamid + ':' + e.data.accountid;
                        });
                        window.opener.postMessage('FriendsUIReady', location.origin);
                        </script>
                        """);
                };
                try
                {
                    refreshedWindow.Show();
                    var recipient = "";
                    for (var attempt = 0; attempt < 100 && recipient != $"\"{friendId}:39734274\""; attempt++)
                    {
                        await Task.Delay(100);
                        if (refreshChat.IsVisible && refreshChat.CoreWebView2 is { } core)
                            recipient = await core.ExecuteScriptAsync("document.querySelector('#contact')?.textContent");
                    }
                    Check(sawRefresh && sawSetToken && recipient == $"\"{friendId}:39734274\"",
                        "Steam Web Chat renueva silenciosamente un steamLoginSecure caducado mediante login.steampowered.com/jwt/refresh");
                }
                finally { refreshedWindow.Close(); }
            }
            finally { await WebProfileLifetime.RetireAsync(provider, refreshProfile); }

            // A refresh cookie belonging to a different Steam account must not be used.
            const string wrongRefreshProfile = "synthetic-chat-wrong-refresh";
            await sessions.SaveAsync(new SteamWebSessionValidation(new(ownerId, "", "synthetic-web-token-123456", wrongRefreshProfile), []));
            Directory.CreateDirectory(StorefrontSessionManager.ProfilePath(provider, wrongRefreshProfile));
            try
            {
                var rejectedWindow = new SteamFriendChatWindow(owner, vm, friend);
                var rejectedOpener = (WebView2)typeof(SteamFriendChatWindow).GetField("_opener", flags)!.GetValue(rejectedWindow)!;
                var rejectedStatus = (TextBlock)typeof(SteamFriendChatWindow).GetField("_status", flags)!.GetValue(rejectedWindow)!;
                rejectedOpener.CoreWebView2InitializationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess) return;
                    var core = rejectedOpener.CoreWebView2;
                    var otherRefresh = core.CookieManager.CreateCookie("steamRefresh_steam", MakeSyntheticSteamJwt("76561198000000003", now.AddHours(12)), "login.steampowered.com", "/");
                    otherRefresh.IsSecure = true;
                    core.CookieManager.AddOrUpdateCookie(otherRefresh);
                };
                try
                {
                    rejectedWindow.Show();
                    var expectedText = LocalizationService.TranslateKey("FriendsSteamChatSignIn");
                    for (var attempt = 0; attempt < 100 && rejectedStatus.Text != expectedText; attempt++)
                        await Task.Delay(100);
                    Check(rejectedStatus.Text == expectedText, "Un steamRefresh_steam de otra cuenta no se usa para renovar el chat");
                }
                finally { rejectedWindow.Close(); }
            }
            finally { await WebProfileLifetime.RetireAsync(provider, wrongRefreshProfile); }
        }
        finally
        {
            owner.Close();
            await WebProfileLifetime.RetireAsync(provider, profile);
            AppDataPaths.ProfileDataRoot = originalRoot;
        }

        static string MakeSyntheticSteamJwt(string steamId, DateTimeOffset expiresAt)
        {
            static string Base64Url(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var header = Base64Url("{\"typ\":\"JWT\",\"alg\":\"EdDSA\"}");
            var payload = Base64Url($"{{\"sub\":\"{steamId}\",\"exp\":{expiresAt.ToUnixTimeSeconds()}}}");
            return $"{steamId}%7C%7C{header}.{payload}.sig";
        }

        static void MockPage(CoreWebView2 browser, string html)
        {
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += (_, e) =>
                e.Response = browser.Environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8");
        }
    }

    private static async Task CheckFriendsSignInAsync()
    {
        using var library = new TemporaryLibrary();
        var originalRoot = AppDataPaths.ProfileDataRoot;
        AppDataPaths.ProfileDataRoot = library.Root;
        try
        {
            var redirect = typeof(FriendsSignInWindow).GetMethod("AuthorizationRedirected", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var callback = new Uri("https://example.invalid/return");
            foreach (var provider in new[] { FriendProviders.Xbox, FriendProviders.PlayStation })
            {
                foreach (var authorized in new[] { false, true })
                {
                    // An invalid initial page keeps this window test independent of the provider and WebView2 runtime.
                    var window = new FriendsSignInWindow(provider, new Uri("https://example.invalid/"), _ => false) { ShowInTaskbar = false };
                    var browser = ((Grid)window.Content).Children.OfType<StoreWebViewHost>().Single();
                    Directory.CreateDirectory(browser.ProfilePath);
                    window.ContentRendered += (_, _) =>
                    {
                        if (authorized) redirect.Invoke(window, [callback]);
                        else window.Close();
                    };
                    var action = authorized ? "Confirmar" : "Cancelar";
                    Check(window.ShowDialog() == authorized && window.AuthorizationCallback == (authorized ? callback : null),
                        $"{action} el acceso de {provider} devuelve el resultado del diálogo");

                    for (var attempt = 0; attempt < 50 && Directory.Exists(browser.ProfilePath); attempt++) await Task.Delay(100);
                    Check(!Directory.Exists(browser.ProfilePath), $"{action} el acceso de {provider} borra su perfil web temporal");
                }
            }
            var actionConverter = new LaunchLess.Desktop.Presentation.FriendsConnectionActionConverter();
            Check(Equals(actionConverter.Convert([FriendProviders.Rockstar, FriendListState.NotConnected], typeof(Visibility), "library", System.Globalization.CultureInfo.InvariantCulture), Visibility.Visible)
                && Equals(actionConverter.Convert([FriendProviders.Rockstar, FriendListState.NotConnected], typeof(Visibility), "connect", System.Globalization.CultureInfo.InvariantCulture), Visibility.Collapsed),
                "Rockstar usa la conexión persistente de Conexiones en Ajustes de Amigos");
        }
        finally { AppDataPaths.ProfileDataRoot = originalRoot; }
    }

    private sealed record SyntheticFriend(string Provider, string Id, string Name, string Avatar, FriendAvailability State, string? Game = null, string? GameId = null,
        string? Detail = null, double HoursAgo = 0, string? Platform = null);

    // Invented people and the avatars of Assets/Avatars: nothing here is a real account.
    private static readonly SyntheticFriend[] SyntheticFriends =
    [
        new("Steam", "76561198000000101", "Lucía_M", "lorelei-luna", FriendAvailability.Playing, "Counter-Strike 2", "730"),
        new("Steam", "76561198000000102", "marcoplays", "notionists-atlas", FriendAvailability.Online),
        new("Steam", "76561198000000103", "Ana", "pixel-art-nova", FriendAvailability.Away),
        new("Steam", "76561198000000104", "Tomás R.", "lorelei-orbit", FriendAvailability.Offline, HoursAgo: 5),
        new("Epic", "0123456789abcdef0123456789ab0001", "IkerGG", "notionists-comet", FriendAvailability.Playing, "Fortnite", "fortnite", "Battle Royale"),
        new("Epic", "0123456789abcdef0123456789ab0002", "LuciaMtz", "lorelei-luna", FriendAvailability.Offline, HoursAgo: 30),
        new("GOG", "48600000000000001", "clara.gog", "pixel-art-vega", FriendAvailability.Offline, HoursAgo: 72),
        new("Xbox", "2533274900000001", "Sofi Vela", "lorelei-vega", FriendAvailability.Playing, "Hades II", null, null, 0, "PC"),
        new("Xbox", "2533274900000002", "BrunoXP", "pixel-art-atlas", FriendAvailability.Offline, HoursAgo: 2),
        new("PlayStation", "1000000000000000001", "elena_ps", "notionists-luna", FriendAvailability.Playing, "Astro Bot", "PPSA00001_00", null, 0, "PS5"),
        new("PlayStation", "1000000000000000002", "dani-ps", "notionists-orbit", FriendAvailability.Online, Platform: "PS5"),
        new("PlayStation", "1000000000000000003", "Marta", "pixel-art-comet", FriendAvailability.Offline, HoursAgo: 240)
    ];

    private static string SyntheticAvatarUrl(SyntheticFriend friend) => "https://avatars.example/" + friend.Avatar + ".png";

    private static FriendsService InstallSyntheticFriends(MainViewModel viewModel, string libraryRoot)
    {
        var folder = Path.Combine(libraryRoot, "Media", "Friends");
        Directory.CreateDirectory(folder);
        foreach (var friend in SyntheticFriends)
        {
            var target = Path.Combine(folder, FriendAvatarCache.FileNameFor(SyntheticAvatarUrl(friend)));
            if (!File.Exists(target)) File.Copy($"src/LaunchLess.Core/Assets/Avatars/{friend.Avatar}.png", target);
        }
        var friends = viewModel.Friends;
        foreach (var group in SyntheticFriends.GroupBy(friend => friend.Provider))
        {
            var provider = group.Key;
            var list = group.ToArray();
            friends.AddSource(new FakeFriendSource(provider, mode => new FriendSourceResult(provider, "synthetic-owner", FriendListState.Complete,
                list.Select(friend => new FriendIdentity(provider, friend.Id, friend.Name, SyntheticAvatarUrl(friend))).ToArray(),
                list.Select(friend => new FriendPresence(provider, friend.Id, friend.State, friend.Game, friend.GameId, friend.Detail,
                    friend.State == FriendAvailability.Offline ? DateTimeOffset.UtcNow.AddHours(-friend.HoursAgo) : DateTimeOffset.UtcNow, friend.Platform)).ToArray(),
                mode == FriendReadMode.Full)));
        }
        return friends;
    }

    private static async Task CheckFriendsUiAsync()
    {
        await CheckSteamLibraryComparisonAsync();
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Counter-Strike 2','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','730','steam://rungameid/730');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(2,'Hades II','Windows','','2026-01-01');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(3,'Baldur''s Gate 3','Windows','','2026-01-01');
            """);
        var window = new MainWindow(library.DatabasePath) { ShowActivated = true, ShowInTaskbar = false, Left = 0, Top = 0, Width = 1440, Height = 900 };
        window.Show();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(1500);
            var titleBar = (FrameworkElement)window.FindName("DesktopTitleBar");
            var background = (FrameworkElement)window.FindName("DesktopDialogBackground");
            var modal = new Window { Owner = window, ShowInTaskbar = false, Width = 400, Height = 300 };
            var captionIsClear = false;
            modal.Loaded += (_, _) =>
            {
                captionIsClear = background.Effect is System.Windows.Media.Effects.BlurEffect
                    && !background.IsAncestorOf(titleBar) && titleBar.Effect is null
                    && ((UIElement)window.Content).Effect is null;
                modal.Close();
            };
            typeof(MainWindow).GetMethod("ShowDesktopBlurredDialog", flags)!.Invoke(window, [modal]);
            Check(captionIsClear && background.Effect is null,
                "La barra de título queda nítida durante el diálogo y el difuminado se retira al cerrarlo");
            var viewModel = Field<MainViewModel>("_viewModel");
            var friends = InstallSyntheticFriends(viewModel, library.Root);
            await friends.RefreshAsync();
            for (var wait = 0; wait < 50 && Descendants(window).OfType<System.Windows.Shapes.Ellipse>().Count(e => e.Fill is ImageBrush { ImageSource: not null }) < 6; wait++) await Task.Delay(100);
            window.UpdateLayout();

            var column = (ColumnDefinition)window.FindName("DesktopFriendsColumn");
            var collapsedList = (ItemsControl)window.FindName("DesktopFriendsCollapsedList");
            Check(column.ActualWidth == 60 && ((FrameworkElement)window.FindName("DesktopFriendsCollapsed")).IsVisible,
                "El panel de amigos empieza contraído a la derecha");
            Check(collapsedList.Items.Count == SyntheticFriends.Length && friends.PlayingCount == 4 && friends.OnlineCount == 7,
                "Contraído muestra a todos los amigos, los que juegan primero");
            var panel = (FrameworkElement)window.FindName("DesktopFriendsPanel");
            Check(collapsedList.Items.Cast<FriendEntry>().SequenceEqual(
                    friends.PlayingFriends.Concat(friends.OnlineFriends).Concat(friends.OfflineFriends)),
                "La lista contraída coloca los estados en el mismo orden que las categorías del panel abierto");
            var expand = (Button)window.FindName("DesktopFriendsExpandButton");
            var collapse = (Button)window.FindName("DesktopFriendsCollapseButton");
            double BottomGap(Button button) => panel.ActualHeight - button.TranslatePoint(new Point(0, button.ActualHeight), panel).Y;
            Check(BottomGap(expand) is >= 0 and <= 12, "El botón de desplegar está al pie del panel");
            expand.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            Check(collapse.IsVisible && BottomGap(collapse) is >= 0 and <= 12, "El botón de plegar está al pie del panel abierto");
            collapse.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            Check(expand.IsVisible && column.ActualWidth == 60, "Los botones del pie abren y cierran el panel");
            Check(Descendants(window).OfType<System.Windows.Shapes.Ellipse>().Count(e => e.Fill is ImageBrush { ImageSource: not null }) >= SyntheticFriends.Length,
                "Cada amigo tiene su foto de perfil");
            CaptureFriends(window, null, "friends-1-collapsed");

            Check(MainWindow.DesktopFriendsDragExpands(false, 30) && !MainWindow.DesktopFriendsDragExpands(false, 10)
                && !MainWindow.DesktopFriendsDragExpands(true, -30) && MainWindow.DesktopFriendsDragExpands(true, -10),
                "Un tirón corto a la izquierda del borde lo abre y a la derecha lo cierra");
            // a real drag of the edge with the mouse, as with the sidebar at the left: to the left opens, to the right closes
            var thumb = (Thumb)window.FindName("DesktopFriendsResizeThumb");
            window.Topmost = true;
            window.Activate();
            await DragWithMouseAsync(window, thumb, -70);
            Check(column.ActualWidth == 300 && ((FrameworkElement)window.FindName("DesktopFriendsExpanded")).IsVisible,
                "Arrastrar el borde a la izquierda con el ratón abre la lista completa");
            await DragWithMouseAsync(window, thumb, 70);
            Check(column.ActualWidth == 60 && ((FrameworkElement)window.FindName("DesktopFriendsCollapsed")).IsVisible,
                "Arrastrarlo a la derecha la vuelve a plegar");
            await DragWithMouseAsync(window, thumb, -12);
            Check(column.ActualWidth == 60, "Un roce del borde no la abre");
            await DragWithMouseAsync(window, thumb, -70);
            window.Topmost = false;
            Check(column.ActualWidth == 300, "Se vuelve a abrir arrastrando");
            var lucia = friends.Friends.First(friend => friend.PrimaryName == "Lucía_M");
            Check(lucia.ActivityText == "Jugando a Counter-Strike 2" && lucia.LinkedGameId == 1 && lucia.Providers.SequenceEqual(["Steam"]),
                "Cada amigo muestra su actividad y la marca de su plataforma");
            var rows = Descendants(window).OfType<Button>().Where(button => button.Tag is FriendEntry && button.IsVisible && button.ActualWidth > 200).ToArray();
            Check(rows.Length == SyntheticFriends.Length, "Cada amigo tiene su fila en el panel abierto");
            Check(Descendants(window).OfType<System.Windows.Shapes.Path>().Count(path => path.IsVisible && path.Width == 13 && path.Data is not null) >= SyntheticFriends.Length,
                "Las filas llevan el logotipo de su plataforma");

            var offline = (Expander)window.FindName("DesktopFriendsOfflineSection");
            var online = (Expander)window.FindName("DesktopFriendsOnlineSection");
            var offlineRows = (ItemsControl)offline.Content;
            var toggle = (IExpandCollapseProvider)new ExpanderAutomationPeer(offline).GetPattern(PatternInterface.ExpandCollapse)!;
            toggle.Collapse();
            window.UpdateLayout();
            Check(offline.IsVisible && !offlineRows.IsVisible && online.IsExpanded,
                "Plegar desconectados mantiene su encabezado y deja abiertas las demás categorías");
            toggle.Expand();
            window.UpdateLayout();
            Check(offlineRows.IsVisible, "Volver a desplegar muestra las filas de desconectados");

            // a nickname and joining the same person's Steam and Epic accounts
            await friends.SetNicknameAsync(lucia.PersonId, "Lucía");
            var luciaEpic = friends.Friends.First(friend => friend.PrimaryName == "LuciaMtz");
            await friends.MergeAsync(lucia.PersonId, luciaEpic.PersonId);
            await friends.SetFavoriteAsync(lucia.PersonId, true);
            window.UpdateLayout();
            await Task.Delay(300);
            Check(lucia.Name == "Lucía" && lucia.Accounts.Count == 2 && lucia.OtherNames == "Lucía_M · LuciaMtz" && lucia.Providers.SequenceEqual(["Steam", "Epic"]),
                "Un apodo sustituye al nombre y las dos cuentas quedan en una persona");
            CaptureFriends(window, null, "friends-2-expanded");

            var search = (TextBox)window.FindName("DesktopFriendsSearchInput");
            search.Text = "ps";
            window.UpdateLayout();
            await Task.Delay(200);
            var shown = Descendants(window).OfType<Button>().Count(button => button.Tag is FriendEntry && button.IsVisible && button.ActualWidth > 200);
            Check(shown == SyntheticFriends.Count(friend => friend.Name.Contains("ps", StringComparison.OrdinalIgnoreCase)), "La búsqueda filtra por cualquiera de los nombres");
            search.Text = "";
            window.UpdateLayout();
            await Task.Delay(200);

            var row = Descendants(window).OfType<Button>().First(button => button.Tag is FriendEntry entry && entry == lucia && button.ActualWidth > 200);
            typeof(MainWindow).GetMethod("ShowFriendDetail", flags)!.Invoke(window, [lucia, row]);
            await Task.Delay(500);
            var popup = (Popup)window.FindName("FriendDetailPopup");
            Check(popup.IsOpen && ((FrameworkElement)popup.Child).IsVisible, "La ficha del amigo se abre junto al panel");
            var detail = (FrameworkElement)window.FindName("FriendDetailContent");
            Check(Descendants(detail).OfType<TextBlock>().Any(text => text.Text == "Ver Counter-Strike 2 en la biblioteca"),
                "La ficha lleva al juego de la biblioteca al que está jugando");
            Check(((FrameworkElement)window.FindName("FriendDetailAchievements")).Visibility == Visibility.Visible
                && Descendants(detail).OfType<TextBlock>().Any(text => text.Text == "Comparar logros de Counter-Strike 2"),
                "La ficha permite comparar los logros del juego de Steam al que juega");
            Check(((Button)window.FindName("FriendDetailCompareLibraryButton")).IsVisible,
                "La ficha permite comparar la biblioteca de un amigo de Steam");
            CaptureFriends(window, popup, "friends-3-detail");
            popup.IsOpen = false;

            typeof(MainWindow).GetMethod("OpenFriendsSettings", flags)!.Invoke(window, []);
            await Task.Delay(600);
            window.UpdateLayout();
            var providers = (ItemsControl)window.FindName("FriendsSettingsProviders");
            Check(providers.IsVisible && providers.Items.Count == FriendProviders.All.Count, "Ajustes › Amigos muestra todas las plataformas de amigos");
            CaptureFriends(window, null, "friends-4-settings");

            // the page of a game shows the friends playing it now
            viewModel.SelectLibraryGameCommand.Execute(viewModel.FindLibraryGame(1));
            await Task.Delay(800);
            window.UpdateLayout();
            Check(viewModel.SelectedGameFriendsPlaying.SequenceEqual([lucia]) && viewModel.SelectedGameFriendsLabel == "Lucía está jugando ahora",
                "La página de Counter-Strike 2 dice qué amigo está jugando ahora");
            var gameContent = (ContentControl)window.FindName("SelectedGameContent");
            FrameworkElement FindGameElement(string name) =>
                Descendants(gameContent).OfType<FrameworkElement>().Single(element => element.Name == name);
            var notice = FindGameElement("SelectedGameFriendsStrip");
            var achievements = FindGameElement("DesktopGameAchievementsCard");
            Check(notice.IsVisible && ReferenceEquals(notice.Parent, achievements.Parent)
                && notice.TranslatePoint(new Point(0, notice.ActualHeight), achievements).Y < 0
                && Descendants(gameContent).OfType<TextBlock>().Count(text => text.Text == viewModel.SelectedGameFriendsLabel) == 1,
                "El aviso de amigos aparece una vez encima de Logros y lo desplaza hacia abajo");
            CaptureFriends(window, null, "friends-5-game");

            viewModel.SelectLibraryGameCommand.Execute(viewModel.FindLibraryGame(3));
            window.UpdateLayout();
            notice = FindGameElement("SelectedGameFriendsStrip");
            Check(viewModel.SelectedGame?.Id == 3 && notice.Visibility == Visibility.Collapsed && notice.ActualHeight == 0,
                "El aviso no ocupa espacio cuando no hay amigos jugando");
        }
        finally { window.Close(); SqliteConnection.ClearAllPools(); }
    }

    private static async Task CheckSteamLibraryComparisonAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var sessions = new SteamWebSessionStore(library.Store);
        const string privateId = "76561198000000004";
        await sessions.SaveAsync(new SteamWebSessionValidation(new(FriendA, "", "synthetic-web-token-123456", "synthetic-compare"), []));
        using var http = new HttpClient(new SequenceHttpHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var games = query.Contains(FriendA) ? """[{"appid":10,"name":"Alpha"},{"appid":20,"name":"Beta"}]"""
                : query.Contains(FriendB) ? """[{"appid":10,"name":"Alpha"},{"appid":30,"name":"Gamma"}]"""
                : """[{"appid":20,"name":"Beta"},{"appid":30,"name":"Gamma"}]""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(query.Contains(privateId) ? """{"response":{}}"""
                    : $$$"""{"response":{"game_count":2,"games":{{{games}}} }}""")
            };
        }));
        using var api = new SteamWebApiClient(http);
        var steam = new SteamFriendSource(api, sessions, new SteamCredentialStore(library.Store), () => null);
        var artworkPath = Path.Combine(library.Root, "comparison-artwork.png");
        File.WriteAllBytes(artworkPath, DetailPicture());
        Game LibraryGame(long id, string title) => new(id, title, "Windows", "", "", "", artworkPath, "", false, false, 0, null, "",
            [new GameCopy(id, id, "Steam", id.ToString(System.Globalization.CultureInfo.InvariantCulture), "", "", "", 0, null)]);
        FriendEntry Friend(long id, string steamId, string name) => new(id)
        {
            PrimaryName = name,
            Accounts = [new(id, "Steam", "Steam", name, steamId, artworkPath, FriendAvailability.Offline, "", null, null, null, null, false)]
        };
        var ana = Friend(1, FriendB, "Ana");
        var bruno = Friend(2, FriendC, "Bruno");
        var carla = Friend(3, privateId, "Carla");
        var owner = new Window { ShowInTaskbar = false, Width = 1100, Height = 720 };
        owner.Show();
        var comparison = new DesktopSteamLibraryComparisonWindow(owner, steam, ana, ana.Accounts[0], [ana, bruno, carla],
            [LibraryGame(10, "Alpha"), LibraryGame(20, "Beta"), LibraryGame(30, "Gamma")], default);
        try
        {
            comparison.Show();
            await Dispatcher.Yield(DispatcherPriority.Background);
            var list = (ItemsControl)comparison.FindName("GameList");
            var search = (TextBox)comparison.FindName("GameSearch");
            var filter = (ComboBox)comparison.FindName("GameFilter");
            var own = (CheckBox)comparison.FindName("IncludeOwnLibrary");
            var profiles = (ItemsControl)comparison.FindName("Participants");
            var add = (Button)comparison.FindName("AddFriendButton");
            OfferArtworkImage[] Covers()
            {
                comparison.UpdateLayout();
                return Descendants(list).OfType<OfferArtworkImage>().ToArray();
            }
            double Top(FrameworkElement element) => element.TranslatePoint(new Point(), comparison).Y;
            double Left(FrameworkElement element) => element.TranslatePoint(new Point(), comparison).X;
            var initialCovers = Covers();
            Check(initialCovers.Length == 3 && initialCovers.All(cover => cover.HasLoadedImage),
                "La unión por AppID muestra las tres carátulas reutilizando las imágenes de la biblioteca");
            Check(Top(profiles) < Top(filter) && Top(filter) < Top(list) &&
                initialCovers[0].TranslatePoint(new Point(), list).X < initialCovers[1].TranslatePoint(new Point(), list).X,
                "Los perfiles y los filtros preceden a la cuadrícula de carátulas");
            Check(Left(add) + add.ActualWidth <= Left(profiles) && Top(add) < Top(profiles) + profiles.ActualHeight,
                "Añadir amigo queda a la izquierda de los perfiles");
            Check(Left(search) < Left(filter) && Left(filter) < Left(own),
                "La búsqueda, el filtro y la casilla de mi biblioteca aparecen en ese orden");
            var tick = (System.Windows.Shapes.Path)own.Template.FindName("CheckMark", own);
            Check(tick.IsVisible, "El control de mi biblioteca muestra el tick integrado al estar activo");
            var cards = Descendants(list).OfType<RadioButton>().ToArray();
            void SelectCard(RadioButton card) =>
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(card).GetPattern(PatternInterface.SelectionItem)!).Select();
            SelectCard(cards[0]);
            Check(cards[0].IsChecked == true && cards.Skip(1).All(card => card.IsChecked == false),
                "Seleccionar la primera carátula no selecciona la fila");
            SelectCard(cards[1]);
            Check(cards[1].IsChecked == true && cards[0].IsChecked == false && cards[2].IsChecked == false,
                "Al seleccionar otra carátula se quita la selección anterior");
            filter.SelectedIndex = 1;
            Check(Covers().Length == 1, "El filtro de compartidos muestra la carátula del juego que tienen los dos");
            Check(Descendants(list).OfType<RadioButton>().Single().IsChecked == false,
                "Al filtrar un juego seleccionado, la selección no se transfiere a otra carátula");
            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(Covers().Length == 3, "Añadir a Bruno compara los juegos con las tres bibliotecas");
            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(Covers().Length == 3 && Descendants(comparison).OfType<TextBlock>().Any(text =>
                text.Text == "Detalles de juegos ocultos en Steam"), "Una biblioteca privada conserva la comparación anterior y muestra su estado");
            ((IToggleProvider)new CheckBoxAutomationPeer(own).GetPattern(PatternInterface.Toggle)!).Toggle();
            filter.SelectedIndex = 2;
            Check(!tick.IsVisible, "Al excluir mi biblioteca desaparece el tick integrado");
            Check(profiles.Items.Count == 3, $"Solo se muestran los perfiles incluidos en la comparación ({profiles.Items.Count} perfiles)");
            Check(Covers().Length == 1 && Descendants(list).OfType<TextBlock>().Any(text => text.Text == "Ana · Bruno"),
                "La comparación entre amigos muestra los propietarios del único juego en común");
        }
        finally
        {
            comparison.Close();
            owner.Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    private struct NativePoint { public int X, Y; }

    // Presses the mouse on the middle of an element, moves it sideways in small steps and lets go, then puts the cursor back.
    private static async Task DragWithMouseAsync(Window window, FrameworkElement element, double distance)
    {
        window.UpdateLayout();
        GetCursorPos(out var before);
        var start = element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
        SetCursorPos((int)start.X, (int)start.Y);
        await Task.Delay(120);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(80);
        for (var step = 1; step <= 10; step++)
        {
            SetCursorPos((int)(start.X + distance * step / 10), (int)start.Y);
            await Task.Delay(30);
        }
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(250);
        SetCursorPos(before.X, before.Y);
        window.UpdateLayout();
    }

    // The window, with the friend's card drawn over it where the popup stands.
    private static void CaptureFriends(Window window, Popup? popup, string name)
    {
        window.UpdateLayout();
        var width = (int)window.ActualWidth;
        var height = (int)window.ActualHeight;
        var page = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        page.Render(window);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(page, new Rect(0, 0, width, height));
            if (popup is { IsOpen: true, Child: FrameworkElement child })
            {
                var card = new RenderTargetBitmap((int)child.ActualWidth, (int)child.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                card.Render(child);
                var origin = child.PointToScreen(new Point(0, 0));
                var windowOrigin = window.PointToScreen(new Point(0, 0));
                context.DrawImage(card, new Rect(origin.X - windowOrigin.X, origin.Y - windowOrigin.Y, child.ActualWidth, child.ActualHeight));
            }
        }
        var output = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        output.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(output));
        Directory.CreateDirectory("work/friends");
        using var file = File.Create($"work/friends/{name}.png");
        encoder.Save(file);
    }
}
