using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Friends;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

/// <summary>
/// Interactive Microsoft / Xbox Live OAuth sign-in dialog for connecting an Xbox / PC Game Pass
/// account library. Uses an isolated temporary WebView2 profile and persists only the validated
/// refresh token via <see cref="XboxSessionStore"/> after library verification succeeds.
/// </summary>
public sealed class XboxAuthenticationWindow : Window
{
    private readonly string _profileId = "xbox-library-" + Guid.NewGuid().ToString("N");
    private readonly StoreWebViewHost _browser;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private int _processing;
    private bool _closed;

    public AccountLibrarySnapshot? Snapshot { get; private set; }
    public XboxStoredSession? StoredSession { get; private set; }
    public XboxSession? ActiveSession { get; private set; }

    public XboxAuthenticationWindow(bool changeAccount = false)
    {
        _browser = new StoreWebViewHost("Xbox", _profileId);
        Title = LocalizationService.Translate("Conectar Xbox");
        Width = 920;
        Height = 760;
        MinWidth = 680;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var layout = new Grid { Margin = new Thickness(20) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel();
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Inicia sesión con tu cuenta de Microsoft / Xbox para importar tu biblioteca de PC, PC Game Pass y logros."),
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap
        });
        _status.Text = LocalizationService.Translate("LaunchLess no guarda tu contraseña; solo conserva una sesión renovable cifrada en este equipo.");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        header.Children.Add(_status);
        layout.Children.Add(header);

        Grid.SetRow(_browser, 1);
        layout.Children.Add(_browser);

        var cancel = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 110,
            Margin = new Thickness(0, 12, 0, 0)
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => Close();
        Grid.SetRow(cancel, 2);
        layout.Children.Add(cancel);

        Content = layout;
        DialogWindowAppearance.UseTitleBar(this);

        _browser.AuthorizationRedirected += OnAuthorized;
        _browser.NavigationRejected += () =>
        {
            if (!_closed)
                _status.Text = LocalizationService.Translate("Utiliza el inicio de sesión oficial de Microsoft / Xbox; las páginas externas no se abren aquí.");
        };

        Loaded += async (_, _) =>
        {
            try
            {
                await _browser.InitializeAsync(
                    XboxAuthorization.LoginUri,
                    uri => XboxAuthorization.TryGetCode(uri, out _),
                    cancellationToken: _cancellation.Token,
                    clearSession: changeAccount || true);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
            catch
            {
                if (!_closed)
                    _status.Text = LocalizationService.Translate("No se pudo abrir el acceso de Xbox. Comprueba WebView2 e inténtalo de nuevo.");
            }
        };

        Closed += (_, _) =>
        {
            _closed = true;
            _cancellation.Cancel();
            _browser.Dispose();
            _cancellation.Dispose();
            WebProfileLifetime.Retire("Xbox", _profileId);
        };
    }

    private async void OnAuthorized(Uri callback)
    {
        if (_closed || !XboxAuthorization.TryGetCode(callback, out var code)
            || Interlocked.CompareExchange(ref _processing, 1, 0) != 0)
            return;

        _browser.CloseAuthenticationPopups();
        _status.Text = LocalizationService.Translate("Verificando la cuenta de Xbox y leyendo tu biblioteca de PC…");

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var client = new XboxAccountClient(http);
            var session = await client.ExchangeCodeAsync(code, _cancellation.Token);
            if (_closed) return;

            var progress = new Progress<int>(percent =>
            {
                if (!_closed)
                    _status.Text = LocalizationService.Format("Leyendo tu biblioteca de Xbox y PC Game Pass… {0}%", percent);
            });
            var snapshot = await client.ReadLibraryAsync(session, _cancellation.Token, progress);
            if (_closed) return;

            Snapshot = snapshot;
            ActiveSession = session;
            StoredSession = new XboxStoredSession(session.Xuid, snapshot.DisplayName, session.RefreshToken);
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closed)
                _status.Text = LocalizationService.Translate(error.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _processing, 0);
        }
    }
}
