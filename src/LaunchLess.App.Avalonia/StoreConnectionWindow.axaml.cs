using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class StoreConnectionWindow : Window
{
    private readonly string _store;
    private readonly LibraryStore _library;
    private readonly LinuxDownloadQueue _downloads;
    private readonly CancellationTokenSource _closing = new();
    private NileAuthenticationAttempt? _amazonAttempt;
    private bool _busy;
    private bool _closeRequested;

    public StoreConnectionWindow(string store, LibraryStore library, LinuxDownloadQueue downloads)
    {
        (_store, _library, _downloads) = (store, library, downloads);
        AvaloniaXamlLoader.Load(this);
        Title = store;
        Opened += async (_, _) =>
        {
            await RunAsync(null);
            if (!_closeRequested) Find<Button>("BrowserButton").Focus();
        };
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
        Find<TextBox>("CallbackBox").Text = "";
        _amazonAttempt = null;
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var buttons = new[] { "BrowserButton", "SyncButton", "DisconnectButton", "ConnectButton", "CloseButton" }
            .Select(Find<Button>).Where(button => button.IsEnabled).ToArray();
        var focused = Array.FindIndex(buttons, button => button.IsFocused);
        switch (action)
        {
            case GamepadNavigationAction.Left or GamepadNavigationAction.Up:
                buttons[Math.Max(0, focused - 1)].Focus();
                break;
            case GamepadNavigationAction.Right or GamepadNavigationAction.Down:
                buttons[Math.Min(buttons.Length - 1, focused + 1)].Focus();
                break;
            case GamepadNavigationAction.Play when focused >= 0:
                buttons[focused].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task<string>>? action)
    {
        if (_busy) return;
        _busy = true;
        var status = Find<TextBlock>("StatusText");
        var browser = Find<Button>("BrowserButton");
        var connect = Find<Button>("ConnectButton");
        var sync = Find<Button>("SyncButton");
        var disconnect = Find<Button>("DisconnectButton");
        browser.IsEnabled = connect.IsEnabled = sync.IsEnabled = disconnect.IsEnabled = false;
        try
        {
            if (action is not null) status.Text = await action(_closing.Token);
        }
        catch (OperationCanceledException) when (_closeRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Store connection", $"{_store} operation failed ({error.GetType().Name}).");
            status.Text = error is ArgumentException or InvalidOperationException or InvalidDataException
                ? error.Message : $"Could not update the {_store} connection.";
        }
        finally
        {
            if (!_closeRequested)
            {
                try
                {
                    var account = await _library.GetStorefrontAccountAsync(_store, _closing.Token);
                    Find<TextBlock>("AccountText").Text = account?.Name ?? $"No {_store} account connected";
                    sync.IsEnabled = disconnect.IsEnabled = account is not null;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                {
                    if (!_closeRequested) Find<TextBlock>("AccountText").Text = "Saved account unavailable";
                }
                browser.IsEnabled = connect.IsEnabled = true;
            }
            _busy = false;
            if (_closeRequested) Close();
        }
    }

    private async void OpenBrowserClicked(object? sender, RoutedEventArgs e)
    {
        _amazonAttempt = _store == "Amazon" ? NileAuthentication.CreateAttempt() : null;
        var loginUri = _amazonAttempt?.LoginUri ?? LinuxDownloadQueue.GogLoginUri;
        try
        {
            if (!await XdgPortalClient.TryOpenUriAsync(loginUri.AbsoluteUri, _closing.Token))
            {
                using var browser = Process.Start(new ProcessStartInfo(loginUri.AbsoluteUri) { UseShellExecute = true });
            }
            Find<TextBlock>("StatusText").Text = "Complete sign-in in your browser, then paste the redirected URL below.";
            Find<TextBox>("CallbackBox").Focus();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Find<TextBlock>("StatusText").Text = "Could not open the system browser.";
        }
    }

    internal bool Connected { get; private set; }

    private async void ConnectClicked(object? sender, RoutedEventArgs e)
    {
        var box = Find<TextBox>("CallbackBox");
        if (!Uri.TryCreate(box.Text?.Trim(), UriKind.Absolute, out var callback))
        {
            Find<TextBlock>("StatusText").Text = "Paste the complete sign-in address.";
            box.Focus();
            return;
        }
        box.Text = "";
        await RunAsync(async ct =>
        {
            var report = _store == "GOG"
            ? await _downloads.ConnectGogAsync(callback, ct)
            : await _downloads.ConnectAmazonAsync(_amazonAttempt ?? throw new InvalidOperationException("Open Amazon sign-in first."), callback, ct);
            Connected = true;
            return Describe(report);
        });
        if (Connected && !_closeRequested) Close();
    }

    private async void SyncClicked(object? sender, RoutedEventArgs e)
        => await RunAsync(async ct => Describe(await _downloads.SyncStoreAsync(_store, ct)));

    private async void DisconnectClicked(object? sender, RoutedEventArgs e)
        => await RunAsync(async ct =>
        {
            await _downloads.DisconnectStoreAsync(_store, ct);
            return $"{_store} account disconnected.";
        });

    private string Describe(AccountLibraryReport report) => $"{report.Total} games in the {_store} library. {report.Added} new.";
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
