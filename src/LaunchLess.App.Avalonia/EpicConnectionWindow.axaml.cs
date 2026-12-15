using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.App.Avalonia;

internal sealed partial class EpicConnectionWindow : Window
{
    private readonly LibraryStore _library;
    private readonly EpicLibraryConnection _connection;
    private readonly CancellationTokenSource _closing = new();
    private bool _busy;
    private bool _closeRequested;

    public EpicConnectionWindow(LibraryStore library, EpicLibraryConnection connection)
    {
        _library = library;
        _connection = connection;
        AvaloniaXamlLoader.Load(this);
        Opened += async (_, _) => await RunAsync(null);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !_busy) return;
        e.Cancel = true;
        _closeRequested = true;
        _closing.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        Find<TextBox>("CodeBox").Text = "";
        _closing.Dispose();
        base.OnClosed(e);
    }

    private async Task RunAsync(Func<IProgress<string>, CancellationToken, Task<string>>? action)
    {
        if (_busy) return;
        _busy = true;
        var status = Find<TextBlock>("StatusText");
        var buttons = new[] { Find<Button>("BrowserButton"), Find<Button>("CodePageButton"), Find<Button>("ConnectButton"), Find<Button>("SyncButton"), Find<Button>("DisconnectButton") };
        foreach (var button in buttons) button.IsEnabled = false;
        var progress = new Progress<string>(message => { if (_busy && !_closeRequested) status.Text = message; });
        try
        {
            if (action is not null) status.Text = await action(progress, _closing.Token);
        }
        catch (OperationCanceledException) when (_closeRequested) { }
        catch (EpicApiException error) { status.Text = error.Message; }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Epic connection", $"Operation failed ({error.GetType().Name})");
            status.Text = "The Epic connection could not be updated.";
        }
        finally
        {
            if (!_closeRequested)
            {
                try
                {
                    var account = (await _library.GetEpicSessionAsync(_closing.Token))?.Account;
                    Find<TextBlock>("AccountText").Text = account is null ? "No Epic account connected" : account.DisplayName;
                    Find<Button>("SyncButton").IsEnabled = Find<Button>("DisconnectButton").IsEnabled = account is not null;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                {
                    if (!_closeRequested) Find<TextBlock>("AccountText").Text = "Saved account unavailable";
                }
                Find<Button>("BrowserButton").IsEnabled = Find<Button>("CodePageButton").IsEnabled = Find<Button>("ConnectButton").IsEnabled = true;
            }
            _busy = false;
            if (_closeRequested) Close();
        }
    }

    private void OpenBrowserClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            EpicAuthenticationService.OpenSignInForAuthorizationCode();
            Find<TextBlock>("StatusText").Text = "Complete Epic sign-in in your browser. If you are redirected to your account page instead of JSON, click '2. Get code'.";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Find<TextBlock>("StatusText").Text = "Could not open the system browser.";
        }
    }

    private void OpenCodePageClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            EpicAuthenticationService.OpenAuthorizationCode();
            Find<TextBlock>("StatusText").Text = "Copy the authorizationCode value (or the full JSON) from the browser and paste it above.";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Find<TextBlock>("StatusText").Text = "Could not open the system browser.";
        }
    }

    internal bool Connected { get; private set; }

    private async void ConnectClicked(object? sender, RoutedEventArgs e)
    {
        var input = Find<TextBox>("CodeBox");
        var code = input.Text;
        if (string.IsNullOrWhiteSpace(code))
        {
            Find<TextBlock>("StatusText").Text = "Enter the authorization code from Epic.";
            input.Focus();
            return;
        }
        input.Text = "";
        await RunAsync(async (progress, ct) =>
        {
            var report = await _connection.ConnectAsync(code, progress, ct);
            Connected = true;
            return Describe(report);
        });
        if (Connected && !_closeRequested) Close();
    }

    private async void SyncClicked(object? sender, RoutedEventArgs e) =>
        await RunAsync(async (progress, ct) => Describe(await _connection.SyncAsync(progress, ct)));

    private async void DisconnectClicked(object? sender, RoutedEventArgs e) =>
        await RunAsync(async (_, ct) =>
        {
            await _connection.DisconnectAsync(ct);
            return "Epic account disconnected.";
        });

    private static string Describe(EpicSyncReport report) => $"Imported {report.Added} new Epic titles. {report.Pending} pending.";
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
