using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public partial class EpicAuthenticationWindow : Window
{
    private readonly EpicAuthenticationService _authentication;
    private readonly CancellationTokenSource _cancellation;
    private readonly Guid _attemptId;
    private readonly bool _changeAccount;
    private readonly StoreWebViewHost _browser;
    private readonly StoreAuthorizationCaptureGate _authorizationGate = new();
    private int _authenticationRunning;
    private int _authorizationVersion;
    private CancellationTokenSource? _activeExchange;
    private bool _closed;
    public EpicAuthenticationResult? AuthenticationResult { get; private set; }
    public EpicAuthenticationWindow(EpicApiClient api, CancellationToken cancellationToken = default, Guid? attemptId = null, bool manualCode = false, bool changeAccount = false)
    {
        InitializeComponent();
        DialogWindowAppearance.UseTitleBar(this);
        _authentication = new EpicAuthenticationService(api);
        _attemptId = attemptId ?? Guid.NewGuid();
        _changeAccount = changeAccount;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _cancellation.CancelAfter(TimeSpan.FromMinutes(10));
        _browser = new StoreWebViewHost("Epic", "library-sign-in");
        BrowserHost.Children.Add(_browser);
        _browser.AuthorizationRedirected += AuthorizationRedirected;
        _browser.NavigationRejected += NavigationRejected;
        _browser.ExternalAuthenticationRequired += () =>
        {
            if (_closed) return;
            ShowManual();
            OpenExternalSignIn_Click(this, new RoutedEventArgs());
        };
        _browser.OfficialPageCompleted += Browser_NavigationCompleted;
        if (manualCode) ShowManual();
        Loaded += InitializeBrowser;
        Closed += (_, _) => { _closed = true; _cancellation.Cancel(); _browser.Dispose(); };
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        StatusText.Text = LocalizationService.Translate("Abriendo la página oficial de Epic…");
        try
        {
            await _browser.InitializeAsync(EpicAuthenticationService.IntegratedLoginUri,
                EpicAuthorizationCapture.IsCallbackUri,
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) EpicGamesLauncher",
                _cancellation.Token,
                clearSession: _changeAccount);
            if (!_closed) StatusText.Text = LocalizationService.Translate("Inicia sesión en Epic. Cuando termine la verificación, LaunchLess comprobará la cuenta.");
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_closed) { StatusText.Text = LocalizationService.Translate("No se pudo abrir el acceso integrado. Usa el código manual o comprueba que WebView2 está instalado."); ShowManual(); }
        }
    }

    private void AuthorizationRedirected(Uri uri)
    {
        if (!EpicAuthorizationCapture.TryGetCode(uri, out var code))
        {
            if (!_closed) { StatusText.Text = LocalizationService.Translate("Epic devolvió una dirección de retorno no válida. Puedes usar el código manual."); ShowManual(); }
            return;
        }
        _ = AuthenticateCapturedCodeAsync(code);
    }

    private async void Browser_NavigationCompleted(CoreWebView2 core)
    {
        if (_closed || !Uri.TryCreate(core.Source, UriKind.Absolute, out var currentPage)
            || !StoreWebViewHost.IsAllowedOfficialPage("Epic", currentPage)
            || !currentPage.Host.Equals("www.epicgames.com", StringComparison.OrdinalIgnoreCase)) return;
        var isCodeResponse = currentPage.AbsolutePath.Equals("/id/api/redirect", StringComparison.Ordinal)
            || currentPage.AbsolutePath is "/id/login" or "/id/login/";
        if (!isCodeResponse) return;
        try
        {
            var encodedText = await core.ExecuteScriptAsync("document.body ? document.body.innerText : ''");
            if (_closed || _cancellation.IsCancellationRequested) return;
            var pageText = JsonSerializer.Deserialize<string>(encodedText) ?? string.Empty;
            if (EpicAuthorizationCapture.TryGetCodeFromRedirectResponse(currentPage, pageText, out var code)
                || EpicAuthorizationCapture.TryGetCodeFromLoginPage(currentPage, pageText, out code))
                await AuthenticateCapturedCodeAsync(code);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception) { if (!_closed) StatusText.Text = LocalizationService.Translate("Epic no devolvió una autorización legible. Puedes usar el código manual."); }
    }

    private void NavigationRejected()
    {
        if (!_closed) StatusText.Text = LocalizationService.Translate("El proveedor intentó abrir una dirección no compatible. Reintenta el acceso o usa el código manual.");
    }

    private async void RestartSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_browser.Browser.CoreWebView2 is null || _closed) return;
        try
        {
            Interlocked.Increment(ref _authorizationVersion);
            _activeExchange?.Cancel();
            _authorizationGate.Reset();
            await _browser.Browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
            _browser.Browser.CoreWebView2.Navigate(EpicAuthenticationService.IntegratedLoginUri.AbsoluteUri);
            StatusText.Text = LocalizationService.Translate("Sesión web de Epic limpiada. Inicia sesión con la cuenta deseada.");
        }
        catch { StatusText.Text = LocalizationService.Translate("No se pudo reiniciar la sesión web. Cierra y vuelve a abrir esta ventana."); }
    }

    private void ShowManual_Click(object sender, RoutedEventArgs e) => ShowManual();
    private void ShowManual()
    {
        ManualPanel.Visibility = Visibility.Visible;
        ConnectButton.Visibility = Visibility.Visible;
    }

    private void OpenExternalSignIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EpicAuthenticationService.OpenSignIn();
            ShowManual();
            StatusText.Text = LocalizationService.Translate("Inicia sesión en Epic en el navegador, también con Google si lo prefieres. Cuando hayas terminado, vuelve aquí y pulsa Obtener código en ese mismo navegador.");
        }
        catch { StatusText.Text = LocalizationService.Translate("Windows no pudo abrir la página de autorización de Epic. Puedes volver a intentar el acceso integrado."); }
    }

    private void OpenCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EpicAuthenticationService.OpenAuthorizationCode();
            ShowManual();
            StatusText.Text = LocalizationService.Translate("Si ya has iniciado sesión en Epic en este navegador, copia la respuesta JSON o el valor authorizationCode y pégalo aquí. Si aparece null, termina primero el inicio de sesión y vuelve a pulsar Obtener código.");
            CodeInput.Focus();
        }
        catch { StatusText.Text = LocalizationService.Translate("Windows no pudo abrir la página de autorización de Epic. Puedes volver a intentar el acceso integrado."); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) { _cancellation.Cancel(); DialogResult = false; }
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var input = CodeInput.Password;
        CodeInput.Clear();
        try
        {
            var code = EpicApiClient.ParseAuthorizationCode(input);
            _browser.CloseAuthenticationPopups();
            await AuthenticateCodeAsync(code, manual: true, Volatile.Read(ref _authorizationVersion));
        }
        catch (EpicApiException error) { StatusText.Text = LocalizationService.Translate(error.Message); }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("EpicAuth", "Unexpected error while authenticating Epic code", error);
            StatusText.Text = LocalizationService.Translate(error.Message);
        }
    }

    private async Task AuthenticateCapturedCodeAsync(string code)
    {
        if (!_authorizationGate.TryClaim()) return;
        _browser.CloseAuthenticationPopups();
        await AuthenticateCodeAsync(code, manual: false, Volatile.Read(ref _authorizationVersion));
    }

    private async Task AuthenticateCodeAsync(string code, bool manual, int expectedVersion)
    {
        if (_closed || _cancellation.IsCancellationRequested || !EpicAuthorizationCapture.IsValidCode(code)
            || !manual && !_authorizationGate.IsClaimed
            || Interlocked.CompareExchange(ref _authenticationRunning, 1, 0) != 0) return;

        ConnectButton.IsEnabled = false;
        StatusText.Text = LocalizationService.Translate("Comprobando la cuenta de Epic y leyendo su biblioteca…");
        var attemptId = _attemptId;
        using var exchangeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
        var previousExchange = Interlocked.Exchange(ref _activeExchange, exchangeCancellation);
        previousExchange?.Cancel();
        try
        {
            var progress = new Progress<string>(text => { if (!_closed && !_cancellation.IsCancellationRequested && attemptId == _attemptId && expectedVersion == Volatile.Read(ref _authorizationVersion)) StatusText.Text = text; });
            var result = await _authentication.AuthenticateAsync(code, progress, exchangeCancellation.Token);
            if (!_closed && !_cancellation.IsCancellationRequested && attemptId == _attemptId && expectedVersion == Volatile.Read(ref _authorizationVersion))
            {
                AuthenticationResult = result;
                DialogResult = true;
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested || exchangeCancellation.IsCancellationRequested) { }
        catch (EpicApiException exception)
        {
            if (!_closed && expectedVersion == Volatile.Read(ref _authorizationVersion)) { StatusText.Text = exception.Message; ShowManual(); }
        }
        catch { if (!_closed && expectedVersion == Volatile.Read(ref _authorizationVersion)) { StatusText.Text = LocalizationService.Translate("No se pudo completar la conexión con Epic. Vuelve a intentarlo."); ShowManual(); } }
        finally
        {
            if (!manual && AuthenticationResult is null && expectedVersion == Volatile.Read(ref _authorizationVersion)) _authorizationGate.Reset();
            Interlocked.CompareExchange(ref _activeExchange, null, exchangeCancellation);
            Interlocked.Exchange(ref _authenticationRunning, 0);
            if (!_closed && !_cancellation.IsCancellationRequested) ConnectButton.IsEnabled = true;
        }
    }
}
