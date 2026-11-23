using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Friends;
using LauncherLess.Desktop.Services.Storefronts;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop;

internal sealed class SteamFriendChatWindow : Window
{
    private const ulong IndividualSteamIdBase = 76561197960265728;
    private static readonly Uri Community = new("https://steamcommunity.com/");
    private static readonly Uri Login = new("https://login.steampowered.com/");
    private static readonly Uri LaunchPage = new(Community, "updates/chatupdate");
    private static readonly Uri ChatPage = new(Community, "chat/");
    private static readonly Uri RefreshLaunchPage = new(Login, "jwt/refresh?redir=" + Uri.EscapeDataString(LaunchPage.AbsoluteUri));

    private readonly CancellationTokenSource _lifetime = new();
    private readonly Grid _surface = new();
    private WebView2 _opener = new() { Visibility = Visibility.Hidden };
    private WebView2 _chat = new() { Visibility = Visibility.Hidden };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16) };
    private IDisposable? _profileLease;

    internal SteamFriendChatWindow(Window owner, MainViewModel viewModel, FriendAccountEntry friend)
    {
        Owner = owner;
        Title = LocalizationService.FormatKey("FriendsSteamChatTitle", friend.DisplayName);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 1050;
        Height = 760;
        MinWidth = 520;
        MinHeight = 360;

        _surface.Children.Add(_opener);
        _surface.Children.Add(_chat);
        _surface.Children.Add(_status);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_chat, Title);
        SetStatus("FriendsSteamChatLoading");
        Content = _surface;
        DialogWindowAppearance.UseTitleBar(this);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Loaded += async (_, _) => await OpenAsync(viewModel, friend);
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _chat.Dispose();
            _opener.Dispose();
            _profileLease?.Dispose();
            _lifetime.Dispose();
        };
    }

    private async Task OpenAsync(MainViewModel viewModel, FriendAccountEntry friend)
    {
        var ct = _lifetime.Token;
        try
        {
            if (!ulong.TryParse(friend.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var steamId)
                || steamId <= IndividualSteamIdBase || steamId - IndividualSteamIdBase > uint.MaxValue)
            {
                SetStatus("FriendsSteamChatUnavailable");
                return;
            }

            var session = await viewModel.GetSteamFriendChatSessionAsync(friend, ct);
            if (session is null)
            {
                SetStatus("FriendsSteamChatSignIn");
                return;
            }

            var profiles = await viewModel.GetSteamFriendChatProfileIdsAsync(session, ct);
            var initializedAnyProfile = false;
            foreach (var profileId in profiles)
            {
                var isPrimary = string.Equals(profileId, session.ProfileId, StringComparison.Ordinal);
                var path = StorefrontSessionManager.ProfilePath(FriendProviders.Steam, profileId);
                if (isPrimary ? !Directory.Exists(path) : !Directory.Exists(Path.Combine(path, "EBWebView")))
                    continue;

                if (initializedAnyProfile) ReplaceWebViews();
                initializedAnyProfile = true;

                if (await TryOpenWithProfileAsync(path, session, steamId, ct))
                    return;
            }

            SetStatus("FriendsSteamChatSignIn");
        }
        catch (OperationCanceledException) { }
        catch (System.Security.Cryptography.CryptographicException) { SetStatus("FriendsSteamChatSignIn"); }
        catch (Exception error) when (error is not OutOfMemoryException) { SetStatus("FriendsSteamChatUnavailable"); }
    }

    private async Task<bool> TryOpenWithProfileAsync(string path, SteamWebSessionCandidate session, ulong steamId, CancellationToken ct)
    {
        _profileLease = WebProfileLifetime.AcquirePath(path);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: path);
        ct.ThrowIfCancellationRequested();
        await _opener.EnsureCoreWebView2Async(environment);
        ct.ThrowIfCancellationRequested();
        var opener = _opener.CoreWebView2;
        Configure(opener);
        opener.NavigationStarting += (_, e) =>
            e.Cancel = !IsOfficialPath(e.Uri, Community, LaunchPage.AbsolutePath) && !IsSteamRefreshPath(e.Uri);

        var now = DateTimeOffset.UtcNow;
        var communityCookie = FindAccountCookie(await opener.CookieManager.GetCookiesAsync(ChatPage.AbsoluteUri), "steamLoginSecure", session.AccountId);
        ct.ThrowIfCancellationRequested();
        var refreshCookie = FindAccountCookie(await opener.CookieManager.GetCookiesAsync(Login.AbsoluteUri), "steamRefresh_steam", session.AccountId);
        ct.ThrowIfCancellationRequested();

        var canRefresh = refreshCookie is not null && !IsSteamJwtExpired(refreshCookie.Value, now);
        var needsRefresh = communityCookie is null || IsSteamJwtExpired(communityCookie.Value, now);
        if (needsRefresh && !canRefresh) return false;

        var didRefresh = needsRefresh;
        if (!await NavigateOpenerAsync(opener, needsRefresh ? RefreshLaunchPage : LaunchPage, ct))
            return false;

        if (needsRefresh)
        {
            var refreshed = FindAccountCookie(await opener.CookieManager.GetCookiesAsync(ChatPage.AbsoluteUri), "steamLoginSecure", session.AccountId);
            ct.ThrowIfCancellationRequested();
            if (refreshed is null || IsSteamJwtExpired(refreshed.Value, DateTimeOffset.UtcNow))
                return false;
        }

        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = false;
        var launchRequested = false;
        opener.NewWindowRequested += async (_, e) =>
        {
            e.Handled = true;
            if (ct.IsCancellationRequested || !launchRequested || requested || e.Name != "SteamWebChat"
                || e.Uri is not ("about:blank" or "")) return;
            requested = true;
            var attemptLoaded = loaded;
            using var deferral = e.GetDeferral();
            try
            {
                await _chat.EnsureCoreWebView2Async(environment);
                ct.ThrowIfCancellationRequested();
                var chat = _chat.CoreWebView2;
                Configure(chat);
                chat.NewWindowRequested += (_, popup) => popup.Handled = true;
                chat.NavigationStarting += (_, navigation) =>
                {
                    if (navigation.Uri == "about:blank"
                        || IsOfficialPath(navigation.Uri, Community, ChatPage.AbsolutePath)
                        || IsSteamRefreshPath(navigation.Uri)) return;
                    navigation.Cancel = true;
                    if (IsOfficialPath(navigation.Uri, Community, "/login/home/"))
                        attemptLoaded.TrySetResult(false);
                };
                chat.NavigationCompleted += (_, navigation) =>
                {
                    if (navigation.IsSuccess && IsOfficialPath(chat.Source, Community, ChatPage.AbsolutePath))
                        attemptLoaded.TrySetResult(true);
                    else if (navigation.IsSuccess && IsSteamRefreshPath(chat.Source))
                        return;
                    else if (!navigation.IsSuccess && !attemptLoaded.Task.IsCompleted)
                        attemptLoaded.TrySetException(new InvalidOperationException());
                };
                chat.WindowCloseRequested += (_, _) => Dispatcher.BeginInvoke(new Action(() => { if (!ct.IsCancellationRequested) Close(); }));
                e.NewWindow = chat;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { attemptLoaded.TrySetException(error); }
        };

        // Steam's own launcher sets the startup contact and routes FriendsUIReady to the chat popup.
        var accountId = (steamId - IndividualSteamIdBase).ToString(CultureInfo.InvariantCulture);
        while (true)
        {
            launchRequested = true;
            var opened = await opener.ExecuteScriptAsync(
                $"typeof OpenFriendChatInWebChat === 'function' && (OpenFriendChatInWebChat('{steamId.ToString(CultureInfo.InvariantCulture)}', {accountId}), true)");
            if (opened != "true") throw new InvalidOperationException();
            if (await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), ct))
            {
                _status.Visibility = Visibility.Collapsed;
                _chat.Visibility = Visibility.Visible;
                _chat.Focus();
                return true;
            }

            if (didRefresh || !canRefresh) return false;

            didRefresh = true;
            launchRequested = false;
            requested = false;
            loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ReplaceChatWebView();
            if (!await NavigateOpenerAsync(opener, RefreshLaunchPage, ct)) return false;
            var refreshed = FindAccountCookie(await opener.CookieManager.GetCookiesAsync(ChatPage.AbsoluteUri), "steamLoginSecure", session.AccountId);
            ct.ThrowIfCancellationRequested();
            if (refreshed is null || IsSteamJwtExpired(refreshed.Value, DateTimeOffset.UtcNow)) return false;
        }
    }

    private static async Task<bool> NavigateOpenerAsync(CoreWebView2 opener, Uri destination, CancellationToken ct)
    {
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (IsOfficialPath(e.Uri, Community, "/login/home/")) arrived.TrySetResult(false);
        }
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.IsSuccess && IsOfficialPath(opener.Source, Community, LaunchPage.AbsolutePath))
                arrived.TrySetResult(true);
            else if (e.IsSuccess && IsSteamRefreshPath(opener.Source))
                return;
            else if (!e.IsSuccess && !arrived.Task.IsCompleted)
                arrived.TrySetException(new InvalidOperationException());
        }
        opener.NavigationStarting += OnStarting;
        opener.NavigationCompleted += OnCompleted;
        try
        {
            opener.Navigate(destination.AbsoluteUri);
            return await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            opener.NavigationStarting -= OnStarting;
            opener.NavigationCompleted -= OnCompleted;
        }
    }

    private void ReplaceWebViews()
    {
        _surface.Children.Remove(_chat);
        _surface.Children.Remove(_opener);
        _chat.Dispose();
        _opener.Dispose();
        _profileLease?.Dispose();
        _profileLease = null;
        _opener = new WebView2 { Visibility = Visibility.Hidden };
        _chat = new WebView2 { Visibility = Visibility.Hidden };
        AutomationProperties.SetName(_chat, Title);
        _surface.Children.Insert(0, _opener);
        _surface.Children.Insert(1, _chat);
    }

    private void ReplaceChatWebView()
    {
        _surface.Children.Remove(_chat);
        _chat.Dispose();
        _chat = new WebView2 { Visibility = Visibility.Hidden };
        AutomationProperties.SetName(_chat, Title);
        _surface.Children.Insert(1, _chat);
    }

    private static CoreWebView2Cookie? FindAccountCookie(IReadOnlyList<CoreWebView2Cookie> cookies, string name, string accountId) =>
        cookies.FirstOrDefault(cookie => string.Equals(cookie.Name, name, StringComparison.OrdinalIgnoreCase)
            && SafeUnescape(cookie.Value).StartsWith(accountId + "||", StringComparison.Ordinal));

    internal static bool IsSteamJwtExpired(string cookieValue, DateTimeOffset now)
    {
        var unescaped = SafeUnescape(cookieValue);
        var separator = unescaped.IndexOf("||", StringComparison.Ordinal);
        if (separator < 0) return false;
        var token = unescaped[(separator + 2)..];
        var parts = token.Split('.');
        if (parts.Length != 3 || string.IsNullOrEmpty(parts[1])) return false;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = (payload.Length % 4) switch { 2 => payload + "==", 3 => payload + "=", _ => payload };
            var bytes = Convert.FromBase64String(payload);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds))
                return DateTimeOffset.FromUnixTimeSeconds(seconds) <= now.AddMinutes(1);
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentOutOfRangeException) { }
        return false;
    }

    private static string SafeUnescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private static bool IsSteamRefreshPath(string address) =>
        IsOfficialPath(address, Login, "/jwt/refresh")
        || IsOfficialPath(address, Community, "/login/settoken")
        || IsOfficialPath(address, Community, "/login/checkstoredlogin");

    private static bool IsOfficialPath(string address, Uri origin, string path) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == origin.Scheme
        && uri.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && string.Equals(uri.AbsolutePath.TrimEnd('/'), path.TrimEnd('/'), StringComparison.Ordinal);

    private static void Configure(CoreWebView2 browser)
    {
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.Settings.IsWebMessageEnabled = false;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, e) => e.Cancel = true;
    }

    private void SetStatus(string key)
    {
        if (_lifetime.IsCancellationRequested) return;
        _chat.Visibility = Visibility.Hidden;
        _status.Visibility = Visibility.Visible;
        _status.Text = LocalizationService.TranslateKey(key);
    }
}
