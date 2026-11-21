using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Downloads;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class GogAuthenticationWindow : Window
{
    private readonly string _profileId = "downloads-auth-" + Guid.NewGuid().ToString("N");
    private readonly StoreWebViewHost _browser;
    private bool _closed;
    public string? AuthorizationCode { get; private set; }

    public GogAuthenticationWindow()
    {
        InitializeComponent();
        DialogWindowAppearance.UseTitleBar(this);
        _browser = new StoreWebViewHost("GOG", _profileId);
        Title = LocalizationService.Translate("Conectar GOG para descargas");
        StatusText.Text = LocalizationService.Translate("Inicia sesión en GOG para autorizar las descargas integradas.");
        BrowserHost.Children.Add(_browser);
        _browser.AuthorizationRedirected += AuthorizationRedirected;
        _browser.NavigationRejected += () => { if (!_closed) StatusText.Text = LocalizationService.Translate("Se bloqueó una página no autorizada durante el inicio de sesión de GOG."); };
        Loaded += InitializeBrowser;
        Closed += (_, _) => { _closed = true; _browser.Dispose(); WebProfileLifetime.Retire("GOG", _profileId); };
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        try
        {
            await _browser.InitializeAsync(GogAuthorization.LoginUri, uri => GogAuthorization.TryGetCode(uri, out _),
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LauncherLess", CancellationToken.None);
        }
        catch (Exception) when (!_closed)
        {
            StatusText.Text = LocalizationService.Translate("No se pudo abrir el acceso oficial de GOG. Comprueba que WebView2 está instalado e inténtalo de nuevo.");
        }
    }

    private void AuthorizationRedirected(Uri uri)
    {
        if (_closed) return;
        if (!GogAuthorization.TryGetCode(uri, out var code))
        {
            StatusText.Text = LocalizationService.Translate("GOG no devolvió un código de autorización válido. Cierra esta ventana y vuelve a intentarlo.");
            return;
        }
        AuthorizationCode = code;
        StatusText.Text = LocalizationService.Translate("GOG autorizó la cuenta. Guardando una sesión protegida en este equipo…");
        DialogResult = true;
    }
}
