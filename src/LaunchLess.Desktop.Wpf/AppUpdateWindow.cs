using LaunchLess.Desktop.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

/// <summary>
/// Integrated LaunchLess update dialog displaying release notes, download progress,
/// and direct installer handoff without native Windows MessageBoxes.
/// </summary>
public sealed class AppUpdateWindow : Window
{
    private readonly AppUpdateService _updater;
    private readonly AppReleaseInfo _release;
    private readonly CancellationTokenSource _downloadCts = new();

    private readonly ProgressBar _progressBar = new() { Height = 6, Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 6) };
    private readonly TextBlock _statusText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly Button _installButton = new() { IsDefault = true };
    private readonly Button _openGitHubButton = new();
    private readonly Button _closeButton = new() { IsCancel = true };
    private bool _downloading;

    public bool InstallerLaunched { get; private set; }

    public AppUpdateWindow(AppUpdateService updater, string currentVersion, AppReleaseInfo release)
    {
        _updater = updater;
        _release = release;

        Title = LocalizationService.TranslateKey("AppUpdateDialogTitle");
        Width = 560;
        Height = 460;
        MinWidth = 440;
        MinHeight = 360;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var body = new DockPanel { Margin = new Thickness(22, 16, 22, 18) };
        Content = body;
        DialogWindowAppearance.UseTitleBar(this);

        var headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(headerPanel, Dock.Top);
        headerPanel.Children.Add(new TextBlock
        {
            Text = LocalizationService.FormatKey("AppUpdateAvailableHeading", release.Version),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var subText = new TextBlock
        {
            Text = LocalizationService.FormatKey("AppUpdateVersionCompare", currentVersion, release.Version),
            Margin = new Thickness(0, 4, 0, 0)
        };
        subText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        headerPanel.Children.Add(subText);
        body.Children.Add(headerPanel);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        _progressBar.SetResourceReference(ProgressBar.BackgroundProperty, "RaisedBrush");
        _progressBar.SetResourceReference(ProgressBar.ForegroundProperty, "AccentBrush");
        footer.Children.Add(_progressBar);
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_statusText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _openGitHubButton.Content = LocalizationService.TranslateKey("AppUpdateOpenGitHub");
        _openGitHubButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _openGitHubButton.Margin = new Thickness(0, 0, 8, 0);
        _openGitHubButton.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(_release.ReleasePageUrl) { UseShellExecute = true })?.Dispose(); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("AppUpdateWindow", "AppUpdateWindow suppressed exception", diagnosticError); }
        };

        _closeButton.Content = LocalizationService.Translate("Cerrar");
        _closeButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _closeButton.Margin = new Thickness(0, 0, 8, 0);
        _closeButton.Click += (_, _) => Close();

        _installButton.Content = LocalizationService.TranslateKey("AppUpdateDownloadInstall");
        _installButton.SetResourceReference(StyleProperty, "PrimaryButton");
        var portable = Infrastructure.AppDataPaths.IsPortable;
        if (portable)
            _statusText.Text = LocalizationService.TranslateKey("PortableUpdateHelp");
        else
        {
            _installButton.IsEnabled = !string.IsNullOrWhiteSpace(release.InstallerDownloadUrl);
            _installButton.Click += async (_, _) => await DownloadAndInstallAsync();
        }

        buttons.Children.Add(_openGitHubButton);
        buttons.Children.Add(_closeButton);
        if (!portable) buttons.Children.Add(_installButton);
        footer.Children.Add(buttons);
        body.Children.Add(footer);

        var notesBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
                ? LocalizationService.TranslateKey("AppUpdateNoReleaseNotes")
                : release.ReleaseNotes,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12)
        };
        body.Children.Add(notesBox);

        Closed += (_, _) =>
        {
            _downloadCts.Cancel();
            _downloadCts.Dispose();
        };
    }

    private async Task DownloadAndInstallAsync()
    {
        if (_downloading) return;
        _downloading = true;
        _installButton.IsEnabled = false;
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.Value = 0;
        _statusText.Text = LocalizationService.TranslateKey("AppUpdateDownloading");
        try
        {
            var progress = new Progress<AppUpdateDownloadProgress>(p =>
            {
                _progressBar.Value = p.Percent;
                _statusText.Text = p.TotalBytes is > 0
                    ? LocalizationService.FormatKey("AppUpdateDownloadProgress", Math.Round(p.Percent))
                    : LocalizationService.TranslateKey("AppUpdateDownloading");
            });
            var installerPath = await _updater.DownloadInstallerAsync(_release, progress, _downloadCts.Token);
            _statusText.Text = LocalizationService.TranslateKey("AppUpdateLaunchingInstaller");
            AppUpdateService.LaunchInstaller(installerPath);
            InstallerLaunched = true;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = LocalizationService.TranslateKey("AppUpdateCancelled");
        }
        catch (Exception error)
        {
            _statusText.Text = LocalizationService.Translate(error.Message);
            _installButton.IsEnabled = true;
        }
        finally
        {
            _downloading = false;
        }
    }
}
