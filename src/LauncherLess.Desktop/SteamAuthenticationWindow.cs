using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop;

public sealed class SteamAuthenticationWindow : Window
{
    private const string ReadPageConfigurationScript = "(() => { const node = document.querySelector('#application_config'); if (!node) return null; return JSON.stringify({ userInfo: node.getAttribute('data-userinfo') || '', storeUserConfig: node.getAttribute('data-store_user_config') || '' }); })()";
    private const string ReadCommunitySessionScript = "(() => { const node = document.getElementById('valve-ssr-data'); return node ? node.textContent || '' : ''; })()";
    private readonly SteamWebApiClient _api;
    private readonly StoreWebViewHost _browser;
    private readonly CancellationTokenSource _cancellation;
    private readonly Guid _attemptId;
    private readonly string _profileId;
    private readonly TextBlock _status;
    private readonly Button _connect;
    private int _readingPage;
    private bool _closed;
    private bool _accepted;
    private SteamWebSessionValidation? _verifiedSession;
    private SteamWebSessionValidation? _pendingLibrarySession;
    private SteamWebSessionCandidate? _pendingCommunityCandidate;

    public SteamAuthenticationWindow(SteamWebApiClient api, CancellationToken cancellationToken = default, Guid? attemptId = null)
    {
        _api = api;
        _attemptId = attemptId ?? Guid.NewGuid();
        _profileId = "candidate-" + Guid.NewGuid().ToString("N");
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _cancellation.CancelAfter(TimeSpan.FromMinutes(10));
        _browser = new StoreWebViewHost("Steam", _profileId);
        _status = new TextBlock { Text = LocalizationService.Translate("Abriendo la página oficial de Steam…"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Polite);
        _connect = new Button { Content = LocalizationService.Translate("Conectar con esta cuenta"), IsEnabled = false, MinWidth = 190, Margin = new Thickness(8, 0, 0, 0) };
        Title = LocalizationService.Translate("Iniciar sesión en Steam");
        Width = 920; Height = 760; MinWidth = 680; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var grid = new Grid { Margin = new Thickness(22) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock { Text = LocalizationService.Translate("Conectar Steam"), FontSize = 25, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Inicia sesión en la página oficial. LauncherLess no recibe ni guarda tu contraseña. La biblioteca y las horas se habilitarán solo si la sesión supera la comprobación de Steam."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = (Brush)FindResource("MutedBrush")
        });
        grid.Children.Add(heading);
        var browserFrame = new Border { BorderBrush = (Brush)FindResource("LineBrush"), BorderThickness = new Thickness(1), Child = _browser };
        Grid.SetRow(browserFrame, 1);
        grid.Children.Add(browserFrame);
        var bottom = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.Children.Add(_status);
        var cancel = new Button { Content = LocalizationService.Translate("Cancelar"), MinWidth = 90, IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => { _cancellation.Cancel(); DialogResult = false; };
        Grid.SetColumn(cancel, 1);
        bottom.Children.Add(cancel);
        _connect.SetResourceReference(StyleProperty, "PrimaryButton");
        _connect.Click += (_, _) => Complete();
        Grid.SetColumn(_connect, 2);
        bottom.Children.Add(_connect);
        Grid.SetRow(bottom, 2);
        grid.Children.Add(bottom);
        Content = grid;
        DialogWindowAppearance.UseTitleBar(this);

        _browser.NavigationRejected += () => { if (!_closed) _status.Text = LocalizationService.Translate("Se bloqueó una página ajena al acceso oficial de Steam."); };
        _browser.Browser.NavigationCompleted += Browser_NavigationCompleted;
        Loaded += InitializeBrowser;
        Closed += (_, _) =>
        {
            _closed = true;
            _cancellation.Cancel();
            _browser.Dispose();
            if (!_accepted) _ = DeleteCandidateProfileAsync();
            _cancellation.Dispose();
        };
    }

    public SteamWebSessionValidation? VerifiedSession => _verifiedSession;

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        try
        {
            await _browser.InitializeAsync(new Uri("https://store.steampowered.com/login/"), cancellationToken: _cancellation.Token);
            if (!_closed) _status.Text = LocalizationService.Translate("Completa el inicio de sesión. Steam puede pedir Steam Guard, QR o una verificación adicional.");
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch { if (!_closed) _status.Text = LocalizationService.Translate("No se pudo abrir el acceso de Steam. Comprueba que Microsoft Edge WebView2 Runtime está instalado."); }
    }

    private async void Browser_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_closed || _browser.Browser.Source is not { } current
            || !StoreWebViewHost.IsAllowedOfficialPage("Steam", current)) return;
        if (_pendingLibrarySession is not null && IsCommunityHost(current.Host))
        {
            if (!e.IsSuccess)
            {
                CompleteWithoutCommunitySession();
                return;
            }
            if (Interlocked.CompareExchange(ref _readingPage, 1, 0) != 0) return;
            try { await VerifyCommunitySessionAsync(); }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
            catch { if (!_closed) CompleteWithoutCommunitySession(); }
            finally { Interlocked.Exchange(ref _readingPage, 0); }
            return;
        }
        if (_verifiedSession is not null || _pendingLibrarySession is not null || !e.IsSuccess
            || IsCommunityHost(current.Host)
            || Interlocked.CompareExchange(ref _readingPage, 1, 0) != 0) return;
        var attemptId = _attemptId;
        try
        {
            var serialized = await _browser.Browser.CoreWebView2.ExecuteScriptAsync(ReadPageConfigurationScript);
            if (_closed || _cancellation.IsCancellationRequested || attemptId != _attemptId) return;
            var pageConfigJson = JsonSerializer.Deserialize<string>(serialized);
            if (string.IsNullOrWhiteSpace(pageConfigJson)) return;
            using var pageConfig = JsonDocument.Parse(pageConfigJson);
            var root = pageConfig.RootElement;
            var userInfo = ReadString(root, "userInfo");
            var storeConfig = ReadString(root, "storeUserConfig");
            var result = SteamWebSessionParser.Parse(userInfo, storeConfig, _profileId);
            switch (result.State)
            {
                case SteamWebSessionParseState.NotLoggedIn:
                    _status.Text = LocalizationService.Translate("Steam todavía no ha iniciado sesión. Completa el acceso en esta página.");
                    return;
                case SteamWebSessionParseState.PageFormatChanged:
                    _status.Text = LocalizationService.Translate("Esperando a que Steam termine el acceso. Si la página ha cambiado, usa la opción de clave Web API.");
                    return;
                case SteamWebSessionParseState.InvalidAccount:
                case SteamWebSessionParseState.InvalidToken:
                    _status.Text = LocalizationService.Translate("Steam no devolvió una identidad compatible. No se guardó ninguna sesión.");
                    return;
                case SteamWebSessionParseState.LoggedInWithToken when result.Candidate is { } candidate:
                    _status.Text = LocalizationService.Format("Comprobando la biblioteca de {0}…", SafeDisplayName(candidate.DisplayName));
                    var verified = await new SteamWebSessionService(_api).VerifyAsync(candidate, _cancellation.Token);
                    if (_closed || _cancellation.IsCancellationRequested || attemptId != _attemptId) return;
                    _pendingLibrarySession = verified;
                    _pendingCommunityCandidate = candidate;
                    _status.Text = LocalizationService.Translate("Biblioteca verificada. Comprobando la sesión de Steam Community para habilitar los logros…");
                    _browser.Browser.CoreWebView2.Navigate("https://steamcommunity.com/my/");
                    return;
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_closed) _status.Text = exception is InvalidOperationException
                ? exception.Message
                : "Steam no permitió verificar la biblioteca. No se ha cambiado la conexión guardada.";
        }
        finally { Interlocked.Exchange(ref _readingPage, 0); }
    }

    private async Task VerifyCommunitySessionAsync()
    {
        var serialized = await _browser.Browser.CoreWebView2.ExecuteScriptAsync(ReadCommunitySessionScript);
        if (_closed || _cancellation.IsCancellationRequested) return;
        var communityJson = JsonSerializer.Deserialize<string>(serialized);
        if (string.IsNullOrWhiteSpace(communityJson))
        {
            CompleteWithoutCommunitySession();
            return;
        }

        using var document = JsonDocument.Parse(communityJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("UserConfig", out var user)
            || !user.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind != JsonValueKind.True
            || !string.Equals(ReadScalar(user, "steamid"), _pendingCommunityCandidate?.AccountId, StringComparison.Ordinal))
        {
            CompleteWithoutCommunitySession();
            return;
        }

        var browserCookies = await _browser.Browser.CoreWebView2.CookieManager.GetCookiesAsync("https://steamcommunity.com/");
        var cookies = browserCookies
            .Select(cookie => new SteamCommunityCookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = cookie.Path,
                IsSecure = cookie.IsSecure,
                IsHttpOnly = cookie.IsHttpOnly
            })
            .Where(SteamCommunityCookie.IsValid)
            .OrderBy(cookie => string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Take(100)
            .ToArray();
        if (!cookies.Any(cookie => string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)))
        {
            CompleteWithoutCommunitySession();
            return;
        }

        var candidate = _pendingCommunityCandidate;
        var librarySession = _pendingLibrarySession;
        if (candidate is null || librarySession is null || candidate.AccountId != librarySession.Candidate.AccountId)
        {
            CompleteWithoutCommunitySession();
            return;
        }
        var authenticatedCandidate = candidate.WithCommunityCookies(cookies);
        _verifiedSession = librarySession.WithCandidate(authenticatedCandidate);
        _pendingLibrarySession = null;
        _pendingCommunityCandidate = null;
        _status.Text = LocalizationService.Format("Cuenta verificada: {0} · {1} juegos · logros habilitados.", SafeDisplayName(candidate.DisplayName), _verifiedSession.GameCount);
        _connect.IsEnabled = true;
    }

    private void CompleteWithoutCommunitySession()
    {
        if (_closed || _pendingLibrarySession is null) return;
        _verifiedSession = _pendingLibrarySession;
        _pendingLibrarySession = null;
        _pendingCommunityCandidate = null;
        _status.Text = LocalizationService.Translate("Biblioteca verificada. Steam Community no confirmó la sesión de logros; la biblioteca se puede conectar y los logros requerirán una clave API o volver a iniciar sesión.");
        _connect.IsEnabled = true;
    }

    private void Complete()
    {
        if (_verifiedSession is null || _closed || _cancellation.IsCancellationRequested) return;
        _accepted = true;
        DialogResult = true;
    }

    private async Task DeleteCandidateProfileAsync()
    {
        try
        {
            await Task.Delay(500);
            if (Directory.Exists(_browser.ProfilePath)) Directory.Delete(_browser.ProfilePath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string ReadString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.String
            ? result.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadScalar(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var result)) return string.Empty;
        return result.ValueKind switch
        {
            JsonValueKind.String => result.GetString() ?? string.Empty,
            JsonValueKind.Number => result.GetRawText(),
            _ => string.Empty
        };
    }

    private static bool IsCommunityHost(string host) => host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase);

    private static string SafeDisplayName(string value) => string.IsNullOrWhiteSpace(value) ? "la cuenta Steam" : value;
}
