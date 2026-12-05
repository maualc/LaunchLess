using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class SaveBackupWindow : Window
{
    private readonly LudusaviToolService _tool;
    private readonly long _gameId;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBox _gameTitle;
    private readonly TextBox _output;
    private readonly TextBlock _status;
    private readonly Button _scan;
    private readonly Button _backup;
    private readonly Button _close;
    private LudusaviBackupReview? _review;
    private bool _busy;
    private bool _closed;

    public SaveBackupWindow(LudusaviToolService tool, long gameId, string title)
    {
        _tool = tool;
        _gameId = gameId;
        AvaloniaXamlLoader.Load(this);
        _gameTitle = this.FindControl<TextBox>("GameTitleBox")!;
        _output = this.FindControl<TextBox>("ReviewText")!;
        _status = this.FindControl<TextBlock>("BackupStatus")!;
        _scan = this.FindControl<Button>("ScanButton")!;
        _backup = this.FindControl<Button>("BackupButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        _gameTitle.Text = title;
        _gameTitle.TextChanged += (_, _) => InvalidateReview();
        _scan.Content = _tool.IsInstalled ? "Scan saves" : "Install Ludusavi and scan";
        Opened += (_, _) => _scan.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back)
        {
            Close();
            return;
        }
        var actions = new[] { _scan, _backup, _close }.Where(button => button.IsEnabled).ToArray();
        var index = Array.FindIndex(actions, button => button.IsFocused);
        switch (action)
        {
            case GamepadNavigationAction.Left or GamepadNavigationAction.Up:
                actions[Math.Max(0, index - 1)].Focus();
                break;
            case GamepadNavigationAction.Right or GamepadNavigationAction.Down:
                actions[Math.Min(actions.Length - 1, index + 1)].Focus();
                break;
            case GamepadNavigationAction.Play when index >= 0:
                actions[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private void InvalidateReview()
    {
        _review = null;
        _backup.IsEnabled = false;
        _output.Text = "";
    }

    private async void ScanClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        InvalidateReview();
        var title = _gameTitle.Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            _status.Text = "Enter a game title to scan for saves.";
            return;
        }

        if (!_tool.IsInstalled)
        {
            _status.Text = "Installing the verified Ludusavi release…";
            await _tool.InstallPinnedVersionAsync(ct);
            if (_closed) return;
            _scan.Content = "Scan saves";
        }
        if (!_tool.HasManifest)
        {
            _status.Text = "Downloading the save-location manifest…";
            if ((await _tool.UpdateManifestAsync(ct)).ExitCode != 0)
            {
                if (!_closed) _status.Text = "Ludusavi could not download its save-location manifest.";
                return;
            }
        }
        if (_closed) return;
        _status.Text = "Scanning saves…";
        var result = await _tool.PreviewBackupAsync(_gameId, title, ct);
        if (_closed) return;
        _output.Text = string.Join(Environment.NewLine, new[] { result.StandardOutput, result.StandardError }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        if (result.PreviewExitCode == 0) _review = result;
        _status.Text = _review is not null ? "Review the scan before creating a backup." : "Ludusavi could not scan this game.";
    });

    private async void BackupClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_review is not { } reviewed) return;
        _review = null;
        _status.Text = "Backing up saves…";
        await _tool.BackupReviewedAsync(reviewed, ct);
        if (!_closed) _status.Text = $"Backup saved to {_tool.BackupPath}.";
    });

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        _scan.IsEnabled = _backup.IsEnabled = _gameTitle.IsEnabled = false;
        try { await operation(_closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            if (!_closed) _status.Text = "Ludusavi could not start. Check its Linux runtime dependencies.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException
            or InvalidOperationException or ArgumentException or Win32Exception or OperationCanceledException)
        {
            if (!_closed) _status.Text = "The save operation failed. Scan the game again before retrying.";
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                _scan.IsEnabled = _gameTitle.IsEnabled = true;
                _backup.IsEnabled = _review is not null;
                if (!_close.IsFocused) (_backup.IsEnabled ? _backup : _scan).Focus();
            }
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
