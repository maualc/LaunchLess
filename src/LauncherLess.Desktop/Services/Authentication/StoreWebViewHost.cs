using LauncherLess.Desktop.Models.Authentication;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Services.Authentication;

public sealed class StoreWebViewHost : Grid, IDisposable
{
    private readonly string _provider;
    private readonly string _profilePath;
    private Func<Uri, bool>? _isAuthorizationCallback;
    private bool _hasSeenOfficialPage;
    private bool _disposed;
    private readonly IDisposable _profileLease;
    private CoreWebView2Environment? _environment;
    private readonly Dictionary<WebView2, Window> _popups = [];

    public StoreWebViewHost(string provider, string profileId = "default", string? profileRoot = null)
    {
        _provider = provider;
        var safeProvider = provider.ToUpperInvariant() switch
        {
            "EPIC" => "Epic",
            "STEAM" => "Steam",
            "GOG" => "GOG",
            "AMAZON" => "Amazon",
            "XBOX" => "Xbox",
            "PLAYSTATION" => "PlayStation",
            "EA" => "EA",
            "UBISOFT" => "Ubisoft",
            "BATTLENET" => "BattleNet",
            _ => throw new ArgumentOutOfRangeException(nameof(provider), "Proveedor de acceso no compatible.")
        };
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > 64
            || profileId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("Identificador de perfil no válido.", nameof(profileId));

        var root = Path.Combine(profileRoot ?? LauncherLess.Desktop.Infrastructure.AppDataPaths.WebProfilesRoot, safeProvider);
        _profilePath = Path.GetFullPath(profileId == "default" ? root : Path.Combine(root, profileId));
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (profileId != "default" && !_profilePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("El perfil web debe estar dentro de la carpeta de LauncherLess.", nameof(profileId));

        _profileLease = WebProfileLifetime.AcquirePath(_profilePath);
        Browser = new WebView2();
        Children.Add(Browser);
    }

    public WebView2 Browser { get; }
    public string ProfilePath => _profilePath;
    public event Action<Uri>? AuthorizationRedirected;
    public event Action? NavigationRejected;
    public event Action<CoreWebView2>? OfficialPageCompleted;
    public event Action? ExternalAuthenticationRequired;

    public async Task InitializeAsync(
        Uri initialUri,
        Func<Uri, bool>? isAuthorizationCallback = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default,
        bool clearSession = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsAllowedOfficialPage(_provider, initialUri))
            throw new ArgumentException("La página inicial debe pertenecer al proveedor autenticado.", nameof(initialUri));
        _isAuthorizationCallback = isAuthorizationCallback;
        Directory.CreateDirectory(_profilePath);
        cancellationToken.ThrowIfCancellationRequested();
        var environment = _environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _profilePath);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        await Browser.EnsureCoreWebView2Async(environment);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (clearSession) await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
        ConfigureBrowser(Browser, userAgent);
        Browser.CoreWebView2.Navigate(initialUri.AbsoluteUri);
    }

    private void ConfigureBrowser(WebView2 view, string? userAgent = null)
    {
        var core = view.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsWebMessageEnabled = false;
        if (!string.IsNullOrWhiteSpace(userAgent)) core.Settings.UserAgent = userAgent;
        core.PermissionRequested += (_, request) => request.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, request) => request.Cancel = true;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += (_, args) =>
        {
            if (!_disposed && args.IsSuccess && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri)
                && IsAllowedOfficialPage(_provider, uri)) OfficialPageCompleted?.Invoke(core);
        };
        core.NewWindowRequested += OnNewWindowRequested;
        core.WindowCloseRequested += (_, _) =>
        {
            if (view != Browser) Dispatcher.BeginInvoke(new Action(() => ClosePopup(view)));
        };
    }

    public static bool IsAllowedOfficialPage(string provider, Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        && (uri.IsDefaultPort || uri.Port == 443)
        && StoreNavigationPolicy.IsProviderHost(provider, uri.Host);

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (_disposed) { args.Cancel = true; return; }
        if (args.Uri == "about:blank" && sender is CoreWebView2 popupCore && popupCore != Browser.CoreWebView2) return;
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            args.Cancel = true;
            NavigationRejected?.Invoke();
            return;
        }

        var core = sender as CoreWebView2 ?? Browser.CoreWebView2;
        var fromOfficialPage = _hasSeenOfficialPage || core is not null && Uri.TryCreate(core.Source, UriKind.Absolute, out var current)
            && StoreWebViewHost.IsAllowedOfficialPage(_provider, current);
        var decision = StoreNavigationPolicy.Classify(_provider, uri,
            callback => fromOfficialPage && (_isAuthorizationCallback?.Invoke(callback) ?? false));
        if (decision == StoreNavigationDecision.CaptureAuthorization)
        {
            args.Cancel = true;
            AuthorizationRedirected?.Invoke(uri);
            return;
        }

        if (decision == StoreNavigationDecision.OpenVerifiedFederatedPopup && RequiresExternalBrowser(_provider, uri))
        {
            args.Cancel = true;
            RequestExternalAuthentication(core);
            return;
        }
        if (decision == StoreNavigationDecision.OpenVerifiedFederatedPopup && core == Browser.CoreWebView2
            && !(IsIntegratedGoogleProvider(_provider) && IsGoogle(uri)))
        {
            args.Cancel = true;
            _ = OpenFederatedPopupAsync(uri);
            return;
        }
        if (decision is StoreNavigationDecision.AllowOfficialPage or StoreNavigationDecision.OpenVerifiedFederatedPopup)
        {
            if (decision == StoreNavigationDecision.AllowOfficialPage) _hasSeenOfficialPage = true;
            return;
        }

        args.Cancel = true;
        NavigationRejected?.Invoke();
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (_disposed || _environment is null || _popups.Count >= 4) return;
        var opener = sender as CoreWebView2 ?? Browser.CoreWebView2;
        var sourceIsOfficial = Uri.TryCreate(opener.Source, UriKind.Absolute, out var current)
            && IsAllowedOfficialPage(_provider, current);
        var decision = Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)
            ? StoreNavigationPolicy.Classify(_provider, uri,
                callback => sourceIsOfficial && (_isAuthorizationCallback?.Invoke(callback) ?? false))
            : StoreNavigationDecision.Reject;
        if (decision == StoreNavigationDecision.CaptureAuthorization)
        { AuthorizationRedirected?.Invoke(uri!); return; }
        if (decision == StoreNavigationDecision.OpenVerifiedFederatedPopup && RequiresExternalBrowser(_provider, uri!))
        { RequestExternalAuthentication(opener); return; }
        if (args.Uri != "about:blank" && decision is not (StoreNavigationDecision.AllowOfficialPage or StoreNavigationDecision.OpenVerifiedFederatedPopup))
        { NavigationRejected?.Invoke(); return; }

        using var deferral = args.GetDeferral();
        WebView2? popup = null;
        try
        {
            popup = new WebView2();
            var popupView = popup;
            var window = new Window
            {
                Owner = Window.GetWindow(this), Width = 1000, Height = 760,
                Title = _provider,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            window.Content = DialogWindowAppearance.BrowserSurface(popup, window.Title, window.Close);
            DialogWindowAppearance.Apply(window);
            window.Closed += (_, _) => Dispatcher.BeginInvoke(new Action(() => ClosePopup(popupView)));
            _popups.Add(popup, window); window.Show();
            await popup.EnsureCoreWebView2Async(_environment);
            if (_disposed || !_popups.ContainsKey(popup)) return;
            ConfigureBrowser(popup, opener.Settings.UserAgent);
            args.NewWindow = popup.CoreWebView2;
            popup.Focus();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (popup is not null) ClosePopup(popup);
            if (!_disposed) NavigationRejected?.Invoke();
        }
    }

    private void RequestExternalAuthentication(CoreWebView2? source)
    {
        // Epic may first open an empty popup and redirect that popup to Google.
        // Close it after WebView2's callback returns so it cannot cover the instructions.
        var popup = _popups.Keys.FirstOrDefault(view => view.CoreWebView2 == source);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            if (popup is not null) ClosePopup(popup);
            ExternalAuthenticationRequired?.Invoke();
        }));
    }

    public static bool RequiresExternalBrowser(string provider, Uri destination) =>
        !IsIntegratedGoogleProvider(provider) && IsGoogle(destination);

    private static bool IsIntegratedGoogleProvider(string provider) =>
        provider.Equals("Epic", StringComparison.OrdinalIgnoreCase) || provider.Equals("GOG", StringComparison.OrdinalIgnoreCase);

    private static bool IsGoogle(Uri destination) =>
        destination.IsAbsoluteUri && destination.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase);

    private async Task OpenFederatedPopupAsync(Uri destination)
    {
        if (_disposed || _environment is null || _popups.Count >= 4) return;
        WebView2? popup = null;
        try
        {
            popup = new WebView2();
            var popupView = popup;
            var window = new Window
            {
                Owner = Window.GetWindow(this), Width = 1000, Height = 760,
                Title = destination.Host, WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            window.Content = DialogWindowAppearance.BrowserSurface(popup, window.Title, window.Close);
            DialogWindowAppearance.Apply(window);
            window.Closed += (_, _) => Dispatcher.BeginInvoke(new Action(() => ClosePopup(popupView)));
            _popups.Add(popup, window);
            window.Show();
            await popup.EnsureCoreWebView2Async(_environment);
            if (_disposed || !_popups.ContainsKey(popup)) return;
            ConfigureBrowser(popup, Browser.CoreWebView2.Settings.UserAgent);
            // A same-window OAuth redirect continues in the parent after the provider returns.
            popup.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && IsAllowedOfficialPage(_provider, uri))
                {
                    args.Cancel = true;
                    Browser.CoreWebView2.Navigate(uri.AbsoluteUri);
                    Dispatcher.BeginInvoke(new Action(() => ClosePopup(popupView)));
                }
            };
            popup.CoreWebView2.Navigate(destination.AbsoluteUri);
            popup.Focus();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (popup is not null) ClosePopup(popup);
            if (!_disposed) NavigationRejected?.Invoke();
        }
    }

    private void ClosePopup(WebView2 popup)
    {
        if (_disposed || !_popups.Remove(popup, out var window)) return;
        window.Close();
        popup.Dispose();
        (_popups.Keys.LastOrDefault() ?? Browser).Focus();
    }

    public void CloseAuthenticationPopups()
    {
        // A navigation callback may still be running in one of these controls.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            foreach (var popup in _popups.Keys.ToArray()) ClosePopup(popup);
        }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AuthorizationRedirected = null;
        NavigationRejected = null;
        OfficialPageCompleted = null;
        ExternalAuthenticationRequired = null;
        foreach (var popup in _popups) { popup.Value.Close(); popup.Key.Dispose(); }
        _popups.Clear();
        Browser.Dispose();
        _profileLease.Dispose();
    }
}
