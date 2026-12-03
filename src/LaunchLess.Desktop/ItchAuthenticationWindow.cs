using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop;

/// <summary>
/// Native LaunchLess dialog for connecting an itch.io account using a personal itch.io API key.
/// Validates the key live via api.itch.io/profile and imports owned games before returning.
/// </summary>
public sealed class ItchAuthenticationWindow : Window
{
    private readonly PasswordBox _apiKeyInput = new() { Height = 36, Padding = new Thickness(10, 6, 10, 6) };
    private readonly CheckBox _windowsOnlyCheck = new()
    {
        Content = LocalizationService.Translate("Importar solo juegos compatibles con Windows"),
        IsChecked = true,
        Margin = new Thickness(0, 12, 0, 0)
    };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button _connectButton = new() { Content = LocalizationService.Translate("Conectar e importar"), MinWidth = 150, IsDefault = true };
    private readonly Button _openKeysButton = new() { Content = LocalizationService.Translate("Obtener clave API en itch.io"), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _cancelButton = new() { Content = LocalizationService.Translate("Cancelar"), IsCancel = true, MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CancellationTokenSource _cancellation = new();
    private bool _closed;
    private bool _busy;

    public AccountLibrarySnapshot? Snapshot { get; private set; }
    public ItchStoredSession? StoredSession { get; private set; }

    public ItchAuthenticationWindow(bool defaultWindowsOnly = true)
    {
        _windowsOnlyCheck.IsChecked = defaultWindowsOnly;
        Title = LocalizationService.Translate("Conectar itch.io");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MinWidth = 460;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _apiKeyInput.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _apiKeyInput.SetResourceReference(ForegroundProperty, "TextBrush");
        _apiKeyInput.SetResourceReference(BorderBrushProperty, "LineBrush");
        _apiKeyInput.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_apiKeyInput, LocalizationService.Translate("Clave API de itch.io"));

        _status.SetResourceReference(ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        _connectButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _openKeysButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _cancelButton.SetResourceReference(StyleProperty, "SecondaryButton");

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Conectar cuenta de itch.io"),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold
        });
        root.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Genera una clave API en los ajustes de tu cuenta de itch.io y pégala aquí. Se guarda cifrada en este equipo y solo importa tus compras y juegos reclamados (excluyendo herramientas, cómics y bandas sonoras)."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 14)
        });
        ((TextBlock)root.Children[^1]).SetResourceReference(ForegroundProperty, "MutedBrush");

        var keyLabel = new TextBlock
        {
            Text = LocalizationService.Translate("Clave API de itch.io"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        root.Children.Add(keyLabel);
        root.Children.Add(_apiKeyInput);
        root.Children.Add(_windowsOnlyCheck);
        root.Children.Add(_status);

        var actions = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 18, 0, 0) };
        DockPanel.SetDock(_openKeysButton, Dock.Left);
        actions.Children.Add(_openKeysButton);
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        rightButtons.Children.Add(_cancelButton);
        rightButtons.Children.Add(_connectButton);
        DockPanel.SetDock(rightButtons, Dock.Right);
        actions.Children.Add(rightButtons);
        root.Children.Add(actions);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);

        _openKeysButton.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(ItchAccountClient.ApiKeysUri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            catch
            {
                _status.Text = LocalizationService.Translate("No se pudo abrir itch.io. Abre https://itch.io/user/settings/api-keys en tu navegador.");
            }
        };
        _connectButton.Click += Connect_Click;
        _cancelButton.Click += (_, _) => Close();
        Loaded += (_, _) => _apiKeyInput.Focus();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && !_busy)
            {
                Close();
                args.Handled = true;
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _apiKeyInput.Clear();
            _cancellation.Cancel();
            _cancellation.Dispose();
        };
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        var apiKey = _apiKeyInput.Password?.Trim() ?? "";
        if (apiKey.Length < 10)
        {
            _status.Text = LocalizationService.Translate("Introduce una clave API válida de itch.io.");
            _apiKeyInput.Focus();
            return;
        }

        _busy = true;
        _connectButton.IsEnabled = false;
        _apiKeyInput.IsEnabled = false;
        _windowsOnlyCheck.IsEnabled = false;
        _status.Text = LocalizationService.Translate("Verificando tu cuenta de itch.io…");
        var windowsOnly = _windowsOnlyCheck.IsChecked != false;

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var progress = new Progress<int>(percent =>
            {
                if (!_closed)
                    _status.Text = LocalizationService.Format("Leyendo tu biblioteca de itch.io… {0}%", percent);
            });
            var snapshot = await new ItchAccountClient(http).ReadAsync(apiKey, _cancellation.Token, progress, windowsOnly);
            if (_closed) return;

            Snapshot = snapshot;
            StoredSession = new ItchStoredSession(snapshot.AccountId, snapshot.DisplayName, apiKey, windowsOnly);
            _apiKeyInput.Clear();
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
            _busy = false;
            if (!_closed)
            {
                _connectButton.IsEnabled = true;
                _apiKeyInput.IsEnabled = true;
                _windowsOnlyCheck.IsEnabled = true;
            }
        }
    }
}
