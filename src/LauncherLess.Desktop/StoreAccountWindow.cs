using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.AccountLibraries;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;

namespace LauncherLess.Desktop;

public sealed class StoreAccountWindow : Window
{
    private readonly string _provider;
    private readonly WebView2 _browser = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _import = new() { Content = "Importar biblioteca", IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _reset = new() { Content = "Cambiar cuenta", IsEnabled = false };
    private readonly CancellationTokenSource _cancellation = new();
    private bool _closed;
    private bool _isImporting;
    public AccountLibrarySnapshot? Result { get; private set; }
    public event Action<string>? ProgressChanged;

    public StoreAccountWindow(string provider)
    {
        if (provider != "GOG") throw new ArgumentException("Proveedor no compatible", nameof(provider));
        _provider = provider;
        Title = "Conectar GOG";
        Width = 920; Height = 760; MinWidth = 640; MinHeight = 540; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var instructions = new StackPanel();
        instructions.Children.Add(new TextBlock { Text = "Inicia sesión en el formulario oficial y pulsa Importar biblioteca.", FontSize = 17, TextWrapping = TextWrapping.Wrap });
        instructions.Children.Add(_status); grid.Children.Add(instructions);
        Grid.SetRow(_browser, 1); grid.Children.Add(_browser);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(_reset); actions.Children.Add(_import); Grid.SetRow(actions, 2); grid.Children.Add(actions);
        _import.SetResourceReference(StyleProperty, "PrimaryButton"); _reset.SetResourceReference(StyleProperty, "SecondaryButton");
        Content = grid;
        Loaded += InitializeAsync; _import.Click += ImportAsync; _reset.Click += ResetAsync;
        Closed += (_, _) => { _closed = true; _cancellation.Cancel(); _browser.Dispose(); };
    }

    private const string LoginUrl = "https://www.gog.com/account/";
    private bool Allowed(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && (uri.Host.Equals("gog.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase));

    private async void InitializeAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "WebProfiles", _provider);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (_closed) return;
            await _browser.EnsureCoreWebView2Async(environment);
            if (_closed) return;
            var core = _browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false; core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.PermissionRequested += (_, request) => request.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, request) => request.Cancel = true;
            core.NavigationStarting += (_, request) => { if (!Allowed(request.Uri)) { request.Cancel = true; _status.Text = "Utiliza el acceso directo de la tienda; las páginas externas no se abren en esta ventana."; } };
            core.NewWindowRequested += (_, request) => { request.Handled = true; if (Allowed(request.Uri)) core.Navigate(request.Uri); };
            core.Navigate(LoginUrl);
            _status.Text = "La sesión web se guarda en este equipo. LauncherLess no solicita tu contraseña fuera del formulario oficial.";
            _import.IsEnabled = true; _reset.IsEnabled = true;
            ProgressChanged?.Invoke("BrowserReady");
        }
        catch { if (!_closed) _status.Text = "No se pudo abrir el navegador de acceso. Comprueba que Microsoft Edge WebView2 Runtime está instalado."; }
    }

    private async void ImportAsync(object sender, RoutedEventArgs e)
    {
        if (_closed || _isImporting || _browser.CoreWebView2 is null) return;
        _isImporting = true;
        _import.IsEnabled = false; _reset.IsEnabled = false;
        ProgressChanged?.Invoke("ImportStarted");
        _status.Text = "Leyendo tu biblioteca. Los juegos guardados se conservan si la conexión falla…";
        try
        {
            var cookies = new CookieContainer();
                foreach (var cookie in await _browser.CoreWebView2.CookieManager.GetCookiesAsync("https://www.gog.com"))
                    if (cookie.Domain.TrimStart('.').Equals("gog.com", StringComparison.OrdinalIgnoreCase) || cookie.Domain.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase))
                        cookies.Add(new Cookie(cookie.Name, cookie.Value, cookie.Path, cookie.Domain) { Secure = cookie.IsSecure, HttpOnly = cookie.IsHttpOnly });
            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var client = new AccountLibraryClient(http);
            var result = await Task.Run(() => client.ReadGogAsync(_cancellation.Token), _cancellation.Token);
            if (_closed) return;
            ProgressChanged?.Invoke("LibraryRead"); Result = result; DialogResult = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException) { if (!_closed) _status.Text = "La tienda tardó demasiado en responder. Vuelve a intentar la importación."; }
        catch (AccountLibraryException exception) { ProgressChanged?.Invoke("ImportRejected:" + exception.Code); if (!_closed) _status.Text = exception.Message; }
        catch (InvalidOperationException exception) { ProgressChanged?.Invoke("ImportRejected:InvalidInventory"); if (!_closed) _status.Text = exception.Message; }
        catch { ProgressChanged?.Invoke("InvalidResponse"); if (!_closed) _status.Text = "La tienda no devolvió una biblioteca válida. Comprueba la sesión y vuelve a intentar; los juegos guardados se conservan."; }
        finally { _isImporting = false; if (!_closed) { _import.IsEnabled = true; _reset.IsEnabled = true; } }
    }

    private async void ResetAsync(object sender, RoutedEventArgs e)
    {
        if (_browser.CoreWebView2 is null) return;
        try
        {
            await _browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
            _browser.CoreWebView2.Navigate(LoginUrl);
            _status.Text = "Sesión web eliminada. Inicia sesión con la cuenta que quieras importar.";
        }
        catch { _status.Text = "No se pudo limpiar la sesión web. Cierra y vuelve a abrir esta ventana."; }
    }
}
