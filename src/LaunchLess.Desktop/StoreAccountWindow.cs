using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.AccountLibraries;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;

namespace LaunchLess.Desktop;

public sealed class StoreAccountWindow : Window
{
    private readonly string _provider;
    private readonly StoreWebViewHost _browser;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _import = new() { Content = LocalizationService.Translate("Importar biblioteca"), IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _reset = new() { Content = LocalizationService.Translate("Cambiar cuenta"), IsEnabled = false };
    private readonly CancellationTokenSource _cancellation = new();
    private bool _closed;
    private bool _isImporting;
    private readonly bool _autoImport;
    private readonly bool _forceSignIn;
    private bool _waitingForLogin;
    private bool _retryPending;
    private string? _lastRejectedUbisoftFingerprint;
    private DateTimeOffset _lastAutoRetryUtc;
    private readonly System.Windows.Threading.DispatcherTimer _autoRetryTimer;
    public AccountLibrarySnapshot? Result { get; private set; }
    public UbisoftWebSession? CapturedUbisoftSession { get; private set; }
    public IReadOnlyList<StoredWebCookie>? CapturedBattleNetCookies { get; private set; }
    public bool RequiresReauthentication { get; private set; }
    public event Action<string>? ProgressChanged;

    public StoreAccountWindow(string provider, bool autoImport = false, bool forceSignIn = false)
    {
        if (!StoreAccountLibraryReader.Supports(provider)) throw new ArgumentException("Proveedor no compatible", nameof(provider));
        _provider = provider;
        _loginUri = provider == "BattleNet" && autoImport && !forceSignIn
            ? BattleNetAccountClient.SessionRefreshUri
            : StoreAccountLibraryReader.LoginUri(provider);
        var storeName = Services.Storefronts.ConnectionProviderRegistry.Find(provider)?.Name ?? provider;
        _autoImport = autoImport;
        _forceSignIn = forceSignIn;
        _browser = new StoreWebViewHost(provider, "library-sign-in");
        Title = provider == "GOG" ? LocalizationService.Translate("Conectar GOG") : LocalizationService.Format("Connect {0}", storeName);
        Width = 920; Height = 760; MinWidth = 640; MinHeight = 540; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var instructions = new StackPanel();
        instructions.Children.Add(new TextBlock
        {
            Text = provider != "GOG" && _autoImport
                ? LocalizationService.Format("Sign in on the official {0} page. The library imports automatically when your account is verified.", storeName)
                : LocalizationService.Translate(_autoImport
                ? "Sign in on the official GOG page. The library imports automatically when your account is verified."
                : "Inicia sesión en el formulario oficial y pulsa Importar biblioteca."),
            FontSize = 17, TextWrapping = TextWrapping.Wrap
        });
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Polite);
        instructions.Children.Add(_status); grid.Children.Add(instructions);
        Grid.SetRow(_browser, 1); grid.Children.Add(_browser);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = LocalizationService.Translate("Cancelar"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => Close();
        actions.Children.Add(cancel); actions.Children.Add(_reset); actions.Children.Add(_import); Grid.SetRow(actions, 2); grid.Children.Add(actions);
        _import.SetResourceReference(StyleProperty, "PrimaryButton"); _reset.SetResourceReference(StyleProperty, "SecondaryButton");
        Content = grid;
        DialogWindowAppearance.UseTitleBar(this);
        Loaded += InitializeAsync; _import.Click += ImportAsync; _reset.Click += ResetAsync;
        _autoRetryTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _autoRetryTimer.Tick += async (_, _) => await RetryFromTimerAsync();
        _browser.OfficialPageCompleted += _ => RetryAfterSignIn(fromTimer: false);
        _browser.NavigationRejected += () =>
        {
            if (_closed) return;
            _status.Text = provider == "GOG"
                ? LocalizationService.Translate("Utiliza el formulario oficial de GOG; las páginas externas no se abren en esta ventana.")
                : LocalizationService.Format("Use the official {0} sign-in; external pages do not open in this window.", storeName);
        };
        Closed += (_, _) => { _closed = true; _autoRetryTimer.Stop(); _cancellation.Cancel(); _browser.Dispose(); _cancellation.Dispose(); };
    }

    private readonly Uri _loginUri;

    private async Task RetryFromTimerAsync()
    {
        if (!_autoImport || !_waitingForLogin || _closed || _isImporting || _browser.Browser.CoreWebView2 is not { } core) return;
        if (_provider == "Ubisoft")
        {
            var fingerprint = await ReadUbisoftStorageFingerprintAsync(core);
            if (string.IsNullOrEmpty(fingerprint) || string.Equals(fingerprint, _lastRejectedUbisoftFingerprint, StringComparison.Ordinal))
                return;
        }
        RetryAfterSignIn(fromTimer: true);
    }

    private static async Task<string?> ReadUbisoftStorageFingerprintAsync(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("connect.ubisoft.com", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var raw = System.Text.Json.JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync("""
                (() => {
                  try {
                    const parts = [];
                    for (let i = 0; i < localStorage.length; i++) {
                      const key = localStorage.key(i);
                      if (/loginData$/i.test(key) || /rememberMe$/i.test(key)) {
                        const value = localStorage.getItem(key) || '';
                        parts.push(key + ':' + value.length + ':' + value.slice(0, 24) + ':' + value.slice(-16));
                      }
                    }
                    return parts.length ? parts.sort().join('|') : '';
                  } catch (e) { return ''; }
                })()
                """));
            return string.IsNullOrWhiteSpace(raw) ? null : uri.AbsolutePath + "|" + raw;
        }
        catch { return null; }
    }

    private void RetryAfterSignIn(bool fromTimer = false)
    {
        if (!_autoImport || !_waitingForLogin || _closed) return;
        if (_isImporting)
        {
            if (!fromTimer) _retryPending = true;
            return;
        }
        var cooldown = fromTimer ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(900);
        if (DateTimeOffset.UtcNow - _lastAutoRetryUtc < cooldown)
        {
            if (!fromTimer) _retryPending = true;
            return;
        }
        _retryPending = false;
        _lastAutoRetryUtc = DateTimeOffset.UtcNow;
        _ = ImportLibraryAsync();
    }

    private async void InitializeAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            await _browser.InitializeAsync(_loginUri, cancellationToken: _cancellation.Token, clearSession: _forceSignIn);
            if (_closed) return;
            _status.Text = LocalizationService.Translate("La sesión web se guarda en este equipo. LaunchLess no solicita tu contraseña fuera del formulario oficial.");
            _import.IsEnabled = true; _reset.IsEnabled = true;
            ProgressChanged?.Invoke("BrowserReady");
            if (_autoImport)
            {
                if (_provider is "Ubisoft" or "BattleNet" or "Rockstar")
                {
                    // These stores complete OAuth/cookie handshakes after the initial page finishes navigating.
                    _waitingForLogin = true;
                    _autoRetryTimer.Start();
                }
                else
                {
                    await ImportLibraryAsync();
                }
            }
        }
        catch
        {
            if (_closed) return;
            _status.Text = LocalizationService.Translate("No se pudo abrir el navegador de acceso. Comprueba que Microsoft Edge WebView2 Runtime está instalado.");
            ProgressChanged?.Invoke("ImportFailed|" + _status.Text);
        }
    }

    private async void ImportAsync(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(ImportLibraryAsync, "StoreAccount", null, _cancellation.Token);

    private async Task ImportLibraryAsync()
    {
        if (_closed || _isImporting || _browser.Browser.CoreWebView2 is null) return;
        _isImporting = true;
        _import.IsEnabled = false; _reset.IsEnabled = false;
        ProgressChanged?.Invoke("ImportStarted");
        _status.Text = LocalizationService.Translate("Leyendo tu biblioteca. Los juegos guardados se conservan si la conexión falla…");
        try
        {
            var progress = new Progress<int>(percent =>
            {
                if (_closed) return;
                _status.Text = LocalizationService.Translate("Leyendo tu biblioteca. Los juegos guardados se conservan si la conexión falla…") + $" ({percent}%)";
                ProgressChanged?.Invoke($"ImportProgress:{percent}");
            });
            var core = _browser.Browser.CoreWebView2;
            UbisoftWebSession? capturedUbi = null;
            IReadOnlyList<StoredWebCookie>? capturedBnet = null;
            var result = await StoreAccountLibraryReader.ReadAsync(
                _provider,
                core,
                interactive: true,
                _cancellation.Token,
                progress,
                onUbisoftSessionUpdated: (ubi, _) => { capturedUbi = ubi; return Task.CompletedTask; },
                onBattleNetCookiesUpdated: (_, cookies, _) => { capturedBnet = cookies; return Task.CompletedTask; });
            if (_closed) return;
            _waitingForLogin = false;
            _retryPending = false;
            _lastRejectedUbisoftFingerprint = null;
            _autoRetryTimer.Stop();
            RequiresReauthentication = false;
            CapturedUbisoftSession = capturedUbi;
            CapturedBattleNetCookies = capturedBnet;
            ProgressChanged?.Invoke("LibraryRead"); Result = result; DialogResult = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                _status.Text = LocalizationService.Translate("La tienda tardó demasiado en responder. Vuelve a intentar la importación.");
                ProgressChanged?.Invoke("ImportFailed|" + _status.Text);
            }
        }
        catch (AccountLibraryException exception)
        {
            RequiresReauthentication = exception.Code is "Http401" or "Http403";
            _waitingForLogin = _autoImport && RequiresReauthentication;
            if (_provider == "Ubisoft" && _browser.Browser.CoreWebView2 is { } coreForError)
                _lastRejectedUbisoftFingerprint = await ReadUbisoftStorageFingerprintAsync(coreForError);
            if (_waitingForLogin && !_closed) _autoRetryTimer.Start();
            ProgressChanged?.Invoke("ImportRejected:" + (RequiresReauthentication ? "AuthenticationRequired" : exception.Code) + "|" + exception.Message);
            if (!_closed) _status.Text = exception.Message + (_waitingForLogin ? " " + LocalizationService.Translate("Complete sign-in in this window; the library import will retry automatically.") : "");
        }
        catch (InvalidOperationException exception)
        {
            RequiresReauthentication = StoreAccountLibraryReader.IsSignInRequired(exception);
            _waitingForLogin = _autoImport && RequiresReauthentication;
            if (_provider == "Ubisoft" && _browser.Browser.CoreWebView2 is { } coreForError)
                _lastRejectedUbisoftFingerprint = await ReadUbisoftStorageFingerprintAsync(coreForError);
            if (_waitingForLogin && !_closed) _autoRetryTimer.Start();
            ProgressChanged?.Invoke("ImportRejected:" + (RequiresReauthentication ? "AuthenticationRequired" : "InvalidInventory") + "|" + exception.Message);
            if (!_closed) _status.Text = exception.Message + (_waitingForLogin ? " " + LocalizationService.Translate("Complete sign-in in this window; the library import will retry automatically.") : "");
        }
        catch (Exception)
        {
            if (!_closed)
            {
                _status.Text = LocalizationService.Translate("La tienda no devolvió una biblioteca válida. Comprueba la sesión y vuelve a intentar; los juegos guardados se conservan.");
                ProgressChanged?.Invoke("ImportFailed|" + _status.Text);
            }
        }
        finally
        {
            _isImporting = false;
            if (!_closed)
            {
                _import.IsEnabled = true;
                _reset.IsEnabled = true;
                if (_retryPending && _autoImport && _waitingForLogin)
                    _ = Dispatcher.InvokeAsync(() => RetryAfterSignIn(fromTimer: false), System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }

    private async void ResetAsync(object sender, RoutedEventArgs e)
    {
        if (_browser.Browser.CoreWebView2 is null) return;
        try
        {
            await _browser.Browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
            _browser.Browser.CoreWebView2.Navigate(_loginUri.AbsoluteUri);
            _status.Text = LocalizationService.Translate("Sesión web eliminada. Inicia sesión con la cuenta que quieras importar.");
        }
        catch { _status.Text = LocalizationService.Translate("No se pudo limpiar la sesión web. Cierra y vuelve a abrir esta ventana."); }
    }
}
