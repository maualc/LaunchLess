using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class EpicAuthenticationWindow : Window
{
    private readonly EpicAuthenticationService _authentication;
    private readonly CancellationTokenSource _cancellation = new();
    public EpicAuthenticationResult? AuthenticationResult { get; private set; }
    public EpicAuthenticationWindow(EpicApiClient api)
    {
        InitializeComponent();
        _authentication = new EpicAuthenticationService(api);
        Closed += (_, _) => _cancellation.Cancel();
    }
    private void OpenSignIn_Click(object sender, RoutedEventArgs e)
    {
        try { EpicAuthenticationService.OpenSignIn(); }
        catch { StatusText.Text = "Windows no pudo abrir el navegador. Comprueba que tienes un navegador predeterminado."; }
    }
    private void OpenCode_Click(object sender, RoutedEventArgs e)
    {
        try { EpicAuthenticationService.OpenAuthorizationCode(); }
        catch { StatusText.Text = "Windows no pudo abrir la página del código de Epic. Comprueba tu navegador predeterminado."; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) { _cancellation.Cancel(); DialogResult = false; }
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        var code = CodeInput.Password;
        CodeInput.Clear();
        try
        {
            var progress = new Progress<string>(text => { if (!_cancellation.IsCancellationRequested) StatusText.Text = text; });
            AuthenticationResult = await _authentication.AuthenticateAsync(code, progress, _cancellation.Token);
            if (!_cancellation.IsCancellationRequested) DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (EpicApiException exception) { StatusText.Text = exception.Message; }
        catch { StatusText.Text = "No se pudo completar la conexión con Epic. Vuelve a intentarlo."; }
        finally { if (!_cancellation.IsCancellationRequested) ConnectButton.IsEnabled = true; }
    }
}
