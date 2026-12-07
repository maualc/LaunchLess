using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class UpdateWindow : Window
{
    private readonly string _dataRoot;
    private readonly AppUpdateChannel _channel;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly Button _check;
    private readonly Button _update;
    private AppReleaseInfo? _release;
    private bool _busy;
    private bool _closed;
    private bool _currentImageReplaced;

    public UpdateWindow(string dataRoot)
    {
        _dataRoot = dataRoot;
        _channel = LinuxAppImageUpdater.GetChannel(AppContext.BaseDirectory);
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("VersionText")!.Text = $"Installed version {AppUpdateService.CurrentVersion}";
        _status = this.FindControl<TextBlock>("StatusText")!;
        _progress = this.FindControl<ProgressBar>("DownloadProgress")!;
        _check = this.FindControl<Button>("CheckButton")!;
        _update = this.FindControl<Button>("UpdateButton")!;
        _check.IsVisible = true;
        _update.Content = _channel == AppUpdateChannel.AppImage ? "Install AppImage update" : "Open release downloads";
        _status.Text = _channel switch
        {
            AppUpdateChannel.Flatpak => "Check for newer releases here, then update via Discover, GNOME Software, or 'flatpak update'.",
            AppUpdateChannel.LinuxSystemPackage => "Check for newer releases here, then update through your distribution package manager.",
            AppUpdateChannel.LinuxPortable => "Portable updates are available as separate archives.",
            _ => "Check GitHub Releases for a newer AppImage."
        };
        Opened += (_, _) => (_check.IsVisible ? _check : this.FindControl<Button>("CloseButton"))?.Focus();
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
        var actions = new[] { _check, _update, this.FindControl<Button>("CloseButton")! }
            .Where(button => button.IsEnabled && button.IsVisible).ToArray();
        var focused = Array.FindIndex(actions, button => button.IsFocused);
        if (action is GamepadNavigationAction.Left or GamepadNavigationAction.Up)
            actions[Math.Max(0, focused - 1)].Focus();
        else if (action is GamepadNavigationAction.Right or GamepadNavigationAction.Down)
            actions[Math.Min(actions.Length - 1, focused + 1)].Focus();
        else if (action == GamepadNavigationAction.Play && focused >= 0)
            actions[focused].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private async void CheckClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        _release = null;
        _update.IsVisible = false;
        _status.Text = "Checking for updates…";
        using var service = new AppUpdateService(_dataRoot, channel: _channel);
        var result = await service.CheckForUpdatesAsync(ct: ct);
        if (_closed) return;
        if (!result.UpdateAvailable || result.LatestRelease is not { InstallerDownloadUrl: not null } available)
        {
            _status.Text = "No newer package is available for this installation.";
            return;
        }
        if (_channel == AppUpdateChannel.AppImage
            && (available.ExpectedSha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)))
        {
            _status.Text = $"LaunchLess {available.Version} is available. The release needs a SHA-256 digest for installation here.";
            return;
        }
        if (_channel is AppUpdateChannel.Flatpak or AppUpdateChannel.LinuxSystemPackage)
        {
            _status.Text = _channel == AppUpdateChannel.Flatpak
                ? $"LaunchLess {available.Version} is available. Run 'flatpak update io.github.maualc.LaunchLess' or update via Discover / GNOME Software."
                : $"LaunchLess {available.Version} is available. Update LaunchLess using your distribution package manager.";
            return;
        }
        _release = available;
        _update.IsVisible = true;
        _status.Text = $"LaunchLess {available.Version} is available.";
    });

    private async void UpdateClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_release is not { } release) return;
        if (_channel == AppUpdateChannel.LinuxPortable)
        {
            if (!await Launcher.LaunchUriAsync(new Uri($"https://github.com/{AppUpdateService.DefaultRepository}/releases")) && !_closed)
                _status.Text = "The release downloads could not be opened.";
            return;
        }

        var image = LinuxAppImageUpdater.RunningImagePath ?? throw new IOException("The AppImage is unavailable.");
        _status.Text = "Downloading and verifying the AppImage…";
        _progress.Value = 0;
        _progress.IsIndeterminate = true;
        _progress.IsVisible = true;
        using var updater = new LinuxAppImageUpdater();
        var progress = new Progress<AppUpdateDownloadProgress>(snapshot =>
        {
            if (_closed) return;
            _progress.IsIndeterminate = snapshot.TotalBytes is not > 0;
            _progress.Value = snapshot.Percent;
        });
        await updater.ApplyAsync(image, release, progress, ct);
        if (_closed) return;
        _currentImageReplaced = true;
        _update.IsVisible = false;
        if (LinuxAppImageUpdater.TryRelaunch(image))
        {
            _status.Text = "Update installed (backup saved as .bak). Relaunching LaunchLess…";
            Close();
        }
        else
        {
            _status.Text = "Update installed (backup saved as .bak). Close and reopen LaunchLess to use it.";
        }
    });

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed || _currentImageReplaced) return;
        _busy = true;
        _check.IsEnabled = _update.IsEnabled = false;
        try { await operation(_closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            if (!_closed) _status.Text = "The update operation failed. Check your connection and package permissions.";
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                _progress.IsVisible = false;
                _check.IsEnabled = _update.IsEnabled = !_currentImageReplaced;
                if (_update.IsVisible && _update.IsEnabled) _update.Focus();
            }
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
