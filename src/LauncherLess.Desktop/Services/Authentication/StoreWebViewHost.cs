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

    public StoreWebViewHost(string provider, string profileId = "default")
    {
        _provider = provider;
        var safeProvider = provider.ToUpperInvariant() switch
        {
            "EPIC" => "Epic",
            "STEAM" => "Steam",
            "GOG" => "GOG",
            _ => throw new ArgumentOutOfRangeException(nameof(provider), "Proveedor de acceso no compatible.")
        };
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > 64
            || profileId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("Identificador de perfil no válido.", nameof(profileId));

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "WebProfiles", safeProvider);
        _profilePath = Path.GetFullPath(profileId == "default" ? root : Path.Combine(root, profileId));
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (profileId != "default" && !_profilePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("El perfil web debe estar dentro de la carpeta de LauncherLess.", nameof(profileId));

        _profileLease = WebProfileLifetime.Acquire(provider, profileId);
        Browser = new WebView2();
        Children.Add(Browser);
    }

    public WebView2 Browser { get; }
    public string ProfilePath => _profilePath;
    public event Action<Uri>? AuthorizationRedirected;
    public event Action? NavigationRejected;

    public async Task InitializeAsync(
        Uri initialUri,
        Func<Uri, bool>? isAuthorizationCallback = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsAllowedOfficialPage(_provider, initialUri))
            throw new ArgumentException("La página inicial debe pertenecer al proveedor autenticado.", nameof(initialUri));
        _isAuthorizationCallback = isAuthorizationCallback;
        Directory.CreateDirectory(_profilePath);
        cancellationToken.ThrowIfCancellationRequested();
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _profilePath);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        await Browser.EnsureCoreWebView2Async(environment);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var core = Browser.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsWebMessageEnabled = false;
        if (!string.IsNullOrWhiteSpace(userAgent)) core.Settings.UserAgent = userAgent;
        core.PermissionRequested += (_, request) => request.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, request) => request.Cancel = true;
        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.Navigate(initialUri.AbsoluteUri);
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
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            args.Cancel = true;
            NavigationRejected?.Invoke();
            return;
        }

        var core = Browser.CoreWebView2;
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

        if (decision is StoreNavigationDecision.AllowOfficialPage or StoreNavigationDecision.OpenVerifiedFederatedPopup)
        {
            _hasSeenOfficialPage = decision == StoreNavigationDecision.AllowOfficialPage;
            return;
        }

        args.Cancel = true;
        NavigationRejected?.Invoke();
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (_disposed) return;
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            NavigationRejected?.Invoke();
            return;
        }

        var sourceIsOfficial = Browser.CoreWebView2 is { } core
            && Uri.TryCreate(core.Source, UriKind.Absolute, out var current)
            && IsAllowedOfficialPage(_provider, current);
        var decision = StoreNavigationPolicy.Classify(_provider, uri,
            callback => sourceIsOfficial && (_isAuthorizationCallback?.Invoke(callback) ?? false));
        if (decision is StoreNavigationDecision.AllowOfficialPage or StoreNavigationDecision.OpenVerifiedFederatedPopup)
            Browser.CoreWebView2?.Navigate(uri.AbsoluteUri);
        else
            NavigationRejected?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AuthorizationRedirected = null;
        NavigationRejected = null;
        Browser.Dispose();
        _profileLease.Dispose();
    }
}
