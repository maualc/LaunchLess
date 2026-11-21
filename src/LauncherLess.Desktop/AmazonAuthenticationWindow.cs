using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.AccountLibraries;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Downloads;

namespace LauncherLess.Desktop;

public sealed class AmazonAuthenticationWindow : Window
{
    private readonly string _profileId = "candidate-" + Guid.NewGuid().ToString("N");
    private readonly StoreWebViewHost _browser;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly NileAuthenticationAttempt _attempt = NileAuthentication.CreateAttempt();
    private readonly NileCandidateVerifier _verifier;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private int _processing;
    private bool _closed;

    public AccountLibrarySnapshot? Snapshot { get; private set; }
    public byte[]? ProtectedProfile { get; private set; }

    public AmazonAuthenticationWindow(LibraryStore store)
    {
        _browser = new StoreWebViewHost("Amazon", _profileId);
        _verifier = new(new DownloadEngineProfileHost(store));
        Title = LocalizationService.Translate("Conectar Amazon Games");
        Width = 920; Height = 760; MinWidth = 680; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var layout = new Grid { Margin = new Thickness(20) };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _status.Text = LocalizationService.Translate("Inicia sesión en Amazon y completa cualquier verificación requerida.");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Polite);
        layout.Children.Add(_status);
        Grid.SetRow(_browser, 1); layout.Children.Add(_browser);
        var cancel = new Button { Content = LocalizationService.Translate("Cancelar"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => Close();
        Grid.SetRow(cancel, 2); layout.Children.Add(cancel);
        Content = layout;
        DialogWindowAppearance.UseTitleBar(this);
        _browser.AuthorizationRedirected += OnAuthorized;
        _browser.NavigationRejected += () => { if (!_closed) _status.Text = LocalizationService.Translate("Amazon intentó abrir una página no admitida. Vuelve a intentarlo."); };
        Loaded += async (_, _) =>
        {
            try { await _browser.InitializeAsync(_attempt.LoginUri, uri => NileAuthentication.TryReadAuthorizationCode(uri, out _), cancellationToken: _cancellation.Token); }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
            catch { if (!_closed) _status.Text = LocalizationService.Translate("No se pudo abrir el acceso de Amazon. Comprueba WebView2 e inténtalo de nuevo."); }
        };
        Closed += (_, _) => { _closed = true; _cancellation.Cancel(); _browser.Dispose(); WebProfileLifetime.Retire("Amazon", _profileId); };
    }

    private async void OnAuthorized(Uri callback)
    {
        if (_closed || !NileAuthentication.TryReadAuthorizationCode(callback, out var code)
            || Interlocked.CompareExchange(ref _processing, 1, 0) != 0) return;
        _browser.CloseAuthenticationPopups();
        _status.Text = LocalizationService.Translate("Verificando la cuenta y leyendo la biblioteca de Amazon…");
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var registration = await new NileAuthentication(http).RegisterAsync(_attempt, code, _cancellation.Token);
            var verified = await _verifier.VerifyAsync(registration, _cancellation.Token);
            if (_closed) { CryptographicOperations.ZeroMemory(verified.ProtectedProfile); return; }
            Snapshot = verified.Snapshot;
            ProtectedProfile = verified.ProtectedProfile;
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_closed) _status.Text = LocalizationService.Translate("No se pudo verificar la cuenta o la biblioteca de Amazon. Cierra esta ventana y vuelve a intentarlo.");
        }
        finally { Interlocked.Exchange(ref _processing, 0); }
    }
}
