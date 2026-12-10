using System.Globalization;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class UpdateWindow : Window
{
    private readonly string _dataRoot;
    private readonly LibraryStore? _store;
    private readonly AppUpdateChannel _channel;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBlock _heading;
    private readonly TextBlock _versionText;
    private readonly WrapPanel _releaseMetaPanel;
    private readonly Border _releaseTitleBadge;
    private readonly TextBlock _releaseTitleText;
    private readonly Border _publishedDateBadge;
    private readonly TextBlock _publishedDateText;
    private readonly Border _shaBadge;
    private readonly TextBlock _shaText;
    private readonly TextBlock _channelText;
    private readonly TextBox _releaseNotesBox;
    private readonly ProgressBar _progress;
    private readonly TextBlock _status;
    private readonly CheckBox _startupCheckBox;
    private readonly Button _check;
    private readonly Button _openGitHub;
    private readonly Button _update;
    private readonly Button _close;
    private AppReleaseInfo? _actionableRelease;
    private AppReleaseInfo? _displayedRelease;
    private bool _loadingStartupPreference;
    private bool _busy;
    private bool _closed;
    private bool _currentImageReplaced;

    public UpdateWindow(string dataRoot, LibraryStore? store = null, AppReleaseInfo? preloadedRelease = null)
    {
        _dataRoot = dataRoot;
        _store = store;
        _channel = LinuxAppImageUpdater.GetChannel(AppContext.BaseDirectory);

        AvaloniaXamlLoader.Load(this);

        Title = Loc.T("AppUpdateDialogTitle", "LaunchLess updates");
        _heading = this.FindControl<TextBlock>("HeadingText")!;
        _versionText = this.FindControl<TextBlock>("VersionText")!;
        _releaseMetaPanel = this.FindControl<WrapPanel>("ReleaseMetaPanel")!;
        _releaseTitleBadge = this.FindControl<Border>("ReleaseTitleBadge")!;
        _releaseTitleText = this.FindControl<TextBlock>("ReleaseTitleText")!;
        _publishedDateBadge = this.FindControl<Border>("PublishedDateBadge")!;
        _publishedDateText = this.FindControl<TextBlock>("PublishedDateText")!;
        _shaBadge = this.FindControl<Border>("ShaBadge")!;
        _shaText = this.FindControl<TextBlock>("ShaText")!;
        _channelText = this.FindControl<TextBlock>("ChannelText")!;
        _releaseNotesBox = this.FindControl<TextBox>("ReleaseNotesBox")!;
        _progress = this.FindControl<ProgressBar>("DownloadProgress")!;
        _status = this.FindControl<TextBlock>("StatusText")!;
        _startupCheckBox = this.FindControl<CheckBox>("StartupCheckBox")!;
        _check = this.FindControl<Button>("CheckButton")!;
        _openGitHub = this.FindControl<Button>("OpenGitHubButton")!;
        _update = this.FindControl<Button>("UpdateButton")!;
        _close = this.FindControl<Button>("CloseButton")!;

        _heading.Text = Loc.T("AppUpdateDialogTitle", "LaunchLess updates");
        _versionText.Text = $"Installed version {AppUpdateService.CurrentVersion}";
        _channelText.Text = DescribeChannel(_channel);
        _check.Content = Loc.T("AppUpdateCheckNow", "Check for updates");
        _openGitHub.Content = Loc.T("AppUpdateOpenGitHub", "Open on GitHub");
        _close.Content = Loc.T("UiClose", "Close");
        _update.Content = _channel == AppUpdateChannel.AppImage
            ? Loc.T("AppUpdateDownloadInstall", "Download & install")
            : Loc.T("AppUpdateOpenGitHub", "Open on GitHub");

        _startupCheckBox.Content = Loc.T("AppUpdateCheckOnStartup", "Check for LaunchLess updates on startup");
        if (_store is not null)
        {
            _startupCheckBox.IsVisible = true;
            _startupCheckBox.IsCheckedChanged += StartupCheckChanged;
            _ = LoadStartupPreferenceAsync();
        }

        if (preloadedRelease is not null)
        {
            var isNewer = AppUpdateService.CompareVersions(preloadedRelease.Version, AppUpdateService.CurrentVersion) > 0;
            ApplyRelease(preloadedRelease, AppUpdateService.CurrentVersion, isNewer);
        }
        else
        {
            _releaseNotesBox.Text = InitialNotesGuidance(_channel);
            _status.Text = InitialStatusGuidance(_channel);
        }

        Opened += (_, _) =>
        {
            if (_update.IsVisible && _update.IsEnabled) _update.Focus();
            else if (_check.IsVisible && _check.IsEnabled) _check.Focus();
            else _close.Focus();
        };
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

        var actions = new[] { _check, _openGitHub, _update, _close }
            .Where(button => button.IsEnabled && button.IsVisible)
            .ToArray();
        if (actions.Length == 0) return;

        var focused = Array.FindIndex(actions, button => button.IsFocused);
        if (action is GamepadNavigationAction.Left or GamepadNavigationAction.Up)
        {
            var target = focused <= 0 ? 0 : focused - 1;
            actions[target].Focus();
        }
        else if (action is GamepadNavigationAction.Right or GamepadNavigationAction.Down)
        {
            var target = focused < 0 ? 0 : Math.Min(actions.Length - 1, focused + 1);
            actions[target].Focus();
        }
        else if (action == GamepadNavigationAction.Play && focused >= 0)
        {
            actions[focused].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }

    private async Task LoadStartupPreferenceAsync()
    {
        if (_store is null) return;
        try
        {
            _loadingStartupPreference = true;
            var stored = await _store.GetPreferenceAsync(AppUpdateService.CheckOnStartupPreference, _closing.Token);
            if (_closed) return;
            _startupCheckBox.IsChecked = !string.Equals(stored, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch
        {
            if (!_closed) _startupCheckBox.IsChecked = true;
        }
        finally
        {
            _loadingStartupPreference = false;
        }
    }

    private async void StartupCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingStartupPreference || _store is null || _closed) return;
        try
        {
            var enabled = _startupCheckBox.IsChecked == true;
            await _store.SetPreferenceAsync(
                AppUpdateService.CheckOnStartupPreference,
                enabled ? "true" : "false",
                _closing.Token);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch { }
    }

    private async void CheckClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        _actionableRelease = null;
        _update.IsVisible = false;
        _status.Text = Loc.T("AppUpdateChecking", "Checking GitHub Releases…");
        using var service = new AppUpdateService(_dataRoot, channel: _channel);
        var result = await service.CheckForUpdatesAsync(ct: ct);
        if (_closed) return;

        if (result.LatestRelease is null)
        {
            ResetReleaseDisplay(result.CurrentVersion);
            _status.Text = Loc.F("AppUpdateUpToDate", "You are running the latest version ({0}).", result.CurrentVersion);
            return;
        }

        ApplyRelease(result.LatestRelease, result.CurrentVersion, result.UpdateAvailable);
    });

    private async void OpenGitHubClicked(object? sender, RoutedEventArgs e)
    {
        var rawUrl = !string.IsNullOrWhiteSpace(_displayedRelease?.ReleasePageUrl)
            ? _displayedRelease.ReleasePageUrl
            : $"https://github.com/{AppUpdateService.DefaultRepository}/releases";

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            uri = new Uri($"https://github.com/{AppUpdateService.DefaultRepository}/releases");
        }

        try
        {
            if (!await Launcher.LaunchUriAsync(uri) && !_closed)
                _status.Text = "The release page could not be opened in your browser.";
        }
        catch
        {
            if (!_closed) _status.Text = "The release page could not be opened in your browser.";
        }
    }

    private async void UpdateClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_actionableRelease is not { } release) return;
        if (_channel == AppUpdateChannel.LinuxPortable)
        {
            var targetUrl = !string.IsNullOrWhiteSpace(release.ReleasePageUrl)
                ? release.ReleasePageUrl
                : $"https://github.com/{AppUpdateService.DefaultRepository}/releases";
            if (!await Launcher.LaunchUriAsync(new Uri(targetUrl)) && !_closed)
                _status.Text = "The release downloads could not be opened.";
            return;
        }

        var image = LinuxAppImageUpdater.RunningImagePath ?? throw new IOException("The AppImage is unavailable.");
        _status.Text = Loc.T("AppUpdateDownloading", "Downloading installer…");
        _progress.Value = 0;
        _progress.IsIndeterminate = true;
        _progress.IsVisible = true;
        using var updater = new LinuxAppImageUpdater();
        var progress = new Progress<AppUpdateDownloadProgress>(snapshot =>
        {
            if (_closed) return;
            _progress.IsIndeterminate = snapshot.TotalBytes is not > 0;
            _progress.Value = snapshot.Percent;
            _status.Text = FormatDownloadProgress(snapshot);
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

    private void ApplyRelease(AppReleaseInfo release, string currentVersion, bool isNewer)
    {
        _displayedRelease = release;
        _actionableRelease = null;
        _update.IsVisible = false;

        _heading.Text = isNewer
            ? LocalizationService.FormatKey("AppUpdateAvailableHeading", release.Version)
            : Loc.T("AppUpdateDialogTitle", "LaunchLess updates");

        _versionText.Text = isNewer
            ? LocalizationService.FormatKey("AppUpdateVersionCompare", currentVersion, release.Version)
            : Loc.F("AppUpdateUpToDate", "You are running the latest version ({0}).", currentVersion);

        var hasTitle = !string.IsNullOrWhiteSpace(release.Title);
        _releaseTitleText.Text = release.Title;
        _releaseTitleBadge.IsVisible = hasTitle;

        var hasDate = release.PublishedAtUtc.HasValue;
        _publishedDateText.Text = hasDate
            ? release.PublishedAtUtc!.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)
            : string.Empty;
        _publishedDateBadge.IsVisible = hasDate;

        var hasValidSha = release.ExpectedSha256 is { Length: 64 } digest && digest.All(Uri.IsHexDigit);
        if (hasValidSha)
        {
            _shaText.Text = $"SHA-256: {release.ExpectedSha256![..12]}…";
            _shaBadge.IsVisible = true;
        }
        else
        {
            _shaBadge.IsVisible = false;
        }

        _releaseMetaPanel.IsVisible = _releaseTitleBadge.IsVisible || _publishedDateBadge.IsVisible || _shaBadge.IsVisible;

        _releaseNotesBox.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? LocalizationService.TranslateKey("AppUpdateNoReleaseNotes")
            : release.ReleaseNotes.Trim();

        if (!isNewer)
        {
            _status.Text = Loc.F("AppUpdateUpToDate", "You are running the latest version ({0}).", currentVersion);
            return;
        }

        if (_channel == AppUpdateChannel.Flatpak)
        {
            _status.Text = $"LaunchLess {release.Version} is available. Run 'flatpak update io.github.maualc.LaunchLess' or update via Discover / GNOME Software.";
            return;
        }

        if (_channel == AppUpdateChannel.LinuxSystemPackage)
        {
            _status.Text = $"LaunchLess {release.Version} is available. Update LaunchLess using your distribution package manager.";
            return;
        }

        if (_channel == AppUpdateChannel.LinuxPortable)
        {
            _actionableRelease = release;
            _update.Content = Loc.T("AppUpdateOpenGitHub", "Open on GitHub");
            _update.IsVisible = true;
            _status.Text = LocalizationService.TranslateKey("PortableUpdateHelp");
            return;
        }

        // AppImage channel
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            _status.Text = $"LaunchLess {release.Version} is available on GitHub, but no matching AppImage asset was found.";
            return;
        }

        if (!hasValidSha)
        {
            _status.Text = $"LaunchLess {release.Version} is available. The release needs a SHA-256 digest for installation here.";
            return;
        }

        _actionableRelease = release;
        _update.Content = Loc.T("AppUpdateDownloadInstall", "Download & install");
        _update.IsVisible = true;
        _status.Text = LocalizationService.FormatKey("AppUpdateAvailableHeading", release.Version);
    }

    private void ResetReleaseDisplay(string currentVersion)
    {
        _displayedRelease = null;
        _actionableRelease = null;
        _heading.Text = Loc.T("AppUpdateDialogTitle", "LaunchLess updates");
        _versionText.Text = $"Installed version {currentVersion}";
        _releaseMetaPanel.IsVisible = false;
        _releaseNotesBox.Text = InitialNotesGuidance(_channel);
        _update.IsVisible = false;
    }

    private static string FormatDownloadProgress(AppUpdateDownloadProgress snapshot)
    {
        const double bytesPerMb = 1024d * 1024d;
        var receivedMb = snapshot.BytesReceived / bytesPerMb;
        if (snapshot.TotalBytes is { } total && total > 0)
        {
            var totalMb = total / bytesPerMb;
            var baseText = LocalizationService.FormatKey("AppUpdateDownloadProgress", Math.Round(snapshot.Percent));
            return $"{baseText} ({receivedMb.ToString("0.0", CultureInfo.InvariantCulture)} / {totalMb.ToString("0.0", CultureInfo.InvariantCulture)} MB)";
        }

        var downloading = LocalizationService.TranslateKey("AppUpdateDownloading");
        return snapshot.BytesReceived > 0
            ? $"{downloading} ({receivedMb.ToString("0.0", CultureInfo.InvariantCulture)} MB)"
            : downloading;
    }

    private static string DescribeChannel(AppUpdateChannel channel) => channel switch
    {
        AppUpdateChannel.AppImage => "Channel: AppImage (in-place verified update with .bak rollback)",
        AppUpdateChannel.Flatpak => "Channel: Flatpak (managed via Discover, GNOME Software, or flatpak update)",
        AppUpdateChannel.LinuxPortable => "Channel: Linux portable archive",
        _ => "Channel: Linux system package"
    };

    private static string InitialStatusGuidance(AppUpdateChannel channel) => channel switch
    {
        AppUpdateChannel.Flatpak => "Check for newer releases here, then update via Discover, GNOME Software, or 'flatpak update'.",
        AppUpdateChannel.LinuxSystemPackage => "Check for newer releases here, then update through your distribution package manager.",
        AppUpdateChannel.LinuxPortable => LocalizationService.TranslateKey("PortableUpdateHelp"),
        _ => "Check GitHub Releases for a newer AppImage."
    };

    private static string InitialNotesGuidance(AppUpdateChannel channel) => channel switch
    {
        AppUpdateChannel.Flatpak => "Select 'Check for updates' to fetch the latest release notes from GitHub Releases.",
        AppUpdateChannel.LinuxSystemPackage => "Select 'Check for updates' to fetch the latest release notes from GitHub Releases.",
        AppUpdateChannel.LinuxPortable => "Select 'Check for updates' to view release notes and open the portable archive on GitHub.",
        _ => "Select 'Check for updates' to check GitHub Releases and preview the release notes before installing."
    };

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed || _currentImageReplaced) return;
        _busy = true;
        _check.IsEnabled = _update.IsEnabled = false;
        try
        {
            await operation(_closing.Token);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            if (!_closed)
                _status.Text = Loc.F("AppUpdateCheckFailed", "Could not check for updates: {0}", error.Message);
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
