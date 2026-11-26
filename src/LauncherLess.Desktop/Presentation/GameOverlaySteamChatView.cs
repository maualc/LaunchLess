using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Friends;
using LauncherLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LauncherLess.Desktop.Presentation;

internal sealed class GameOverlaySteamChatView : UserControl, IDisposable
{
    private static readonly Uri Community = new("https://steamcommunity.com/");
    private static readonly Uri Login = new("https://login.steampowered.com/");
    private static readonly Uri ChatPage = new(Community, "chat/");
    private static readonly Uri RefreshChatPage = new(Login, "jwt/refresh?redir=" + Uri.EscapeDataString(ChatPage.AbsoluteUri));

    private readonly Func<CancellationToken, Task<SteamWebSessionCandidate?>> _getSession;
    private readonly Func<SteamWebSessionCandidate, CancellationToken, Task<IReadOnlyList<string>>> _getProfileIds;
    private readonly Grid _surface = new();
    private readonly StackPanel _statusPanel;
    private readonly TextBlock _statusText;
    private readonly Button _retryButton;
    private readonly CancellationTokenSource _lifetime = new();
    private WebView2CompositionControl _chat = new() { Visibility = Visibility.Hidden, Focusable = true };
    private IDisposable? _profileLease;
    private bool _loading;
    private bool _loaded;
    private bool _disposed;

    internal bool DeferWebViewInitializationForTesting { get; set; }
    internal bool IsDisposed => _disposed;
    internal string StatusText => _statusText.Text;
    internal event Action<bool>? WebTextFieldFocusChanged;
    internal event Action? WebTextFieldTyping;

    internal void FocusChatWebView()
    {
        if (!_disposed && _chat.Visibility == Visibility.Visible)
            _chat.Focus();
    }

    internal void NotifyWebTextFieldFocusForTesting(bool focused) =>
        WebTextFieldFocusChanged?.Invoke(focused);

    internal GameOverlaySteamChatView(
        Func<CancellationToken, Task<SteamWebSessionCandidate?>> getSession,
        Func<SteamWebSessionCandidate, CancellationToken, Task<IReadOnlyList<string>>> getProfileIds)
    {
        _getSession = getSession;
        _getProfileIds = getProfileIds;

        _statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            FontSize = 13
        };
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Polite);

        _retryButton = new Button
        {
            Content = LocalizationService.TranslateKey("GameOverlaySteamChatRetry"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _retryButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _retryButton.Click += (_, _) => _ = LoadAsync(_lifetime.Token);

        _statusPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(20),
            MaxWidth = 360
        };
        _statusPanel.Children.Add(_statusText);
        _statusPanel.Children.Add(_retryButton);

        AutomationProperties.SetName(_chat, LocalizationService.TranslateKey("GameOverlaySteamChat"));
        _surface.Children.Add(_chat);
        _surface.Children.Add(_statusPanel);
        Content = _surface;
        SetStatus("GameOverlaySteamChatLoading", showRetry: false);
    }

    internal async Task OnNavigatedToAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        if (DeferWebViewInitializationForTesting)
        {
            SetStatus("GameOverlaySteamChatLoading", showRetry: false);
            return;
        }

        if (_loaded)
        {
            _statusPanel.Visibility = Visibility.Collapsed;
            _chat.Visibility = Visibility.Visible;
            _chat.Focus();
            return;
        }

        await LoadAsync(cancellationToken);
    }

    internal void OnNavigatedFrom()
    {
        if (_disposed) return;
        WebTextFieldFocusChanged?.Invoke(false);
        if (DeferWebViewInitializationForTesting) return;
        if (_chat.CoreWebView2 is not null)
            _ = WebViewPerformance.TrySuspendWhenHiddenAsync(_chat);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _loading) return;
        _loading = true;
        SetStatus("GameOverlaySteamChatLoading", showRetry: false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = linked.Token;
        try
        {
            var session = await _getSession(ct);
            if (session is null)
            {
                SetStatus("GameOverlaySteamChatSignIn", showRetry: true);
                return;
            }

            var profiles = await _getProfileIds(session, ct);
            var initializedAnyProfile = false;
            foreach (var profileId in profiles)
            {
                var isPrimary = string.Equals(profileId, session.ProfileId, StringComparison.Ordinal);
                var path = StorefrontSessionManager.ProfilePath(FriendProviders.Steam, profileId);
                if (isPrimary ? !Directory.Exists(path) : !Directory.Exists(Path.Combine(path, "EBWebView")))
                    continue;

                if (initializedAnyProfile) ReplaceChatWebView();
                initializedAnyProfile = true;

                if (await TryOpenWithProfileAsync(path, session, ct))
                {
                    _loaded = true;
                    _statusPanel.Visibility = Visibility.Collapsed;
                    _chat.Visibility = Visibility.Visible;
                    _chat.Focus();
                    return;
                }
            }

            SetStatus("GameOverlaySteamChatSignIn", showRetry: true);
        }
        catch (OperationCanceledException) { }
        catch (System.Security.Cryptography.CryptographicException) { SetStatus("GameOverlaySteamChatSignIn", showRetry: true); }
        catch (Exception error) when (error is not OutOfMemoryException) { SetStatus("GameOverlaySteamChatUnavailable", showRetry: true); }
        finally { _loading = false; }
    }

    private async Task<bool> TryOpenWithProfileAsync(string path, SteamWebSessionCandidate session, CancellationToken ct)
    {
        _profileLease = WebProfileLifetime.AcquirePath(path);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: path);
        ct.ThrowIfCancellationRequested();
        await _chat.EnsureCoreWebView2Async(environment);
        ct.ThrowIfCancellationRequested();

        var chat = _chat.CoreWebView2;
        Configure(chat);
        await chat.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldFocusScript);
        await chat.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldClickScript);
        ct.ThrowIfCancellationRequested();

        var now = DateTimeOffset.UtcNow;
        var communityCookie = FindAccountCookie(await chat.CookieManager.GetCookiesAsync(ChatPage.AbsoluteUri), "steamLoginSecure", session.AccountId);
        ct.ThrowIfCancellationRequested();
        var refreshCookie = FindAccountCookie(await chat.CookieManager.GetCookiesAsync(Login.AbsoluteUri), "steamRefresh_steam", session.AccountId);
        ct.ThrowIfCancellationRequested();

        var canRefresh = refreshCookie is not null && !SteamFriendChatWindow.IsSteamJwtExpired(refreshCookie.Value, now);
        var needsRefresh = communityCookie is null || SteamFriendChatWindow.IsSteamJwtExpired(communityCookie.Value, now);
        if (needsRefresh && !canRefresh) return false;

        var didRefresh = needsRefresh;
        while (true)
        {
            var destination = didRefresh && needsRefresh ? RefreshChatPage : ChatPage;
            var arrived = await NavigateChatAsync(chat, destination, ct);
            if (arrived) return true;
            if (didRefresh || !canRefresh) return false;

            didRefresh = true;
            needsRefresh = true;
            var refreshed = FindAccountCookie(await chat.CookieManager.GetCookiesAsync(Login.AbsoluteUri), "steamRefresh_steam", session.AccountId);
            ct.ThrowIfCancellationRequested();
            if (refreshed is null || SteamFriendChatWindow.IsSteamJwtExpired(refreshed.Value, DateTimeOffset.UtcNow))
                return false;
        }
    }

    private static async Task<bool> NavigateChatAsync(CoreWebView2 chat, Uri destination, CancellationToken ct)
    {
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (IsOfficialPath(e.Uri, Community, "/login/home/"))
            {
                e.Cancel = true;
                arrived.TrySetResult(false);
                return;
            }

            if (!IsAllowedSteamChatUri(e.Uri))
                e.Cancel = true;
        }

        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.IsSuccess && IsSteamChatPath(chat.Source))
                arrived.TrySetResult(true);
            else if (e.IsSuccess && IsSteamRefreshPath(chat.Source))
                return;
            else if (!e.IsSuccess && !arrived.Task.IsCompleted)
                arrived.TrySetException(new InvalidOperationException());
        }

        chat.NavigationStarting += OnStarting;
        chat.NavigationCompleted += OnCompleted;
        try
        {
            chat.Navigate(destination.AbsoluteUri);
            return await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            chat.NavigationStarting -= OnStarting;
            chat.NavigationCompleted -= OnCompleted;
        }
    }

    private void ReplaceChatWebView()
    {
        WebTextFieldFocusChanged?.Invoke(false);
        _surface.Children.Remove(_chat);
        _chat.Dispose();
        _profileLease?.Dispose();
        _profileLease = null;
        _chat = new WebView2CompositionControl { Visibility = Visibility.Hidden, Focusable = true };
        AutomationProperties.SetName(_chat, LocalizationService.TranslateKey("GameOverlaySteamChat"));
        _surface.Children.Insert(0, _chat);
    }

    private void Configure(CoreWebView2 browser)
    {
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.Settings.IsWebMessageEnabled = true;
        browser.Settings.AreHostObjectsAllowed = false;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, e) => e.Cancel = true;
        browser.NewWindowRequested += (_, e) => e.Handled = true;
        browser.NavigationStarting += (_, e) =>
        {
            if (!IsAllowedSteamChatUri(e.Uri)) e.Cancel = true;
        };
        browser.WebMessageReceived += (_, e) => HandleWebMessage(e);
        browser.FrameCreated += (_, e) => e.Frame.WebMessageReceived += (_, message) => HandleWebMessage(message);
    }

    private void HandleWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || !IsAllowedSteamChatUri(e.Source)) return;
        try
        {
            using var json = JsonDocument.Parse(e.TryGetWebMessageAsString());
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!json.RootElement.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();
            if (type == "textFieldTyping")
            {
                WebTextFieldTyping?.Invoke();
                return;
            }
            if (type == "textFieldFocus" && json.RootElement.TryGetProperty("value", out var valueProp)
                && valueProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                WebTextFieldFocusChanged?.Invoke(valueProp.GetBoolean());
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or COMException or ArgumentException)
        {
        }
    }

    internal static bool IsAllowedSteamChatUri(string address) =>
        address == "about:blank"
        || IsSteamChatPath(address)
        || IsSteamRefreshPath(address);

    internal static bool IsSteamChatPath(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == Community.Scheme
        && uri.Host.Equals(Community.Host, StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (string.Equals(uri.AbsolutePath.TrimEnd('/'), "/chat", StringComparison.Ordinal)
            || uri.AbsolutePath.StartsWith("/chat/", StringComparison.Ordinal));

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

    private static CoreWebView2Cookie? FindAccountCookie(IReadOnlyList<CoreWebView2Cookie> cookies, string name, string accountId) =>
        cookies.FirstOrDefault(cookie => string.Equals(cookie.Name, name, StringComparison.OrdinalIgnoreCase)
            && SafeUnescape(cookie.Value).StartsWith(accountId + "||", StringComparison.Ordinal));

    private static string SafeUnescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private void SetStatus(string key, bool showRetry)
    {
        if (_disposed) return;
        _chat.Visibility = Visibility.Hidden;
        _statusPanel.Visibility = Visibility.Visible;
        _statusText.Text = LocalizationService.TranslateKey(key);
        _retryButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _chat.Dispose();
        _profileLease?.Dispose();
        _profileLease = null;
        _lifetime.Dispose();
    }
}
