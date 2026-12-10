using Microsoft.Win32;
using System.Windows;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? _portableCopyWork;

    private void InitializePortablePresentation()
    {
        DesktopSettingsViewHost.PortableStatus.Text = LocalizationService.FormatKey(
            AppDataPaths.IsPortable ? "PortableActiveAt" : "PortableInstalledAt", AppDataPaths.ApplicationRoot);
        DesktopSettingsViewHost.PortableCreation.Visibility =
            !AppDataPaths.IsPortable && _store.Profiles is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void PortableCopyCancel_Click(object sender, RoutedEventArgs e) => _portableCopyWork?.Cancel();

    internal async void PortableCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_portableCopyWork is not null || _store.Profiles is not { } profiles || AppDataPaths.IsPortable) return;
        var view = DesktopSettingsViewHost;
        var library = view.PortableIncludeLibrary.IsChecked == true ? profiles : null;
        var archive = view.PortableCreateZip.IsChecked == true;
        var dialog = new OpenFolderDialog { Title = LocalizationService.TranslateKey("PortableChooseFolder"), Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        var token = work.Token;
        _portableCopyWork = work;
        view.PortableCopyButton.IsEnabled = view.PortableCreationOptions.IsEnabled = false;
        view.PortableCancelButton.Visibility = Visibility.Visible;
        view.PortableCopyStatus.Text = LocalizationService.FormatKey("PortableCopying", 0);
        var showingProgress = true;
        var progress = new Progress<int>(percent =>
        {
            if (showingProgress && !token.IsCancellationRequested)
                view.PortableCopyStatus.Text = LocalizationService.FormatKey("PortableCopying", percent);
        });
        var resumeDownloads = false;
        try
        {
            Task<string> CreateCopyAsync() => Task.Run(
                () => PortableLibraryCopy.CreateAsync(AppContext.BaseDirectory, dialog.FolderName, library, archive, token, progress), token);
            string created;
            if (library is null)
                created = await CreateCopyAsync();
            else
            {
                if (await HasRunningGameAsync())
                {
                    view.PortableCopyStatus.Text = LocalizationService.TranslateKey("PortableCloseGames");
                    return;
                }
                await using var sync = await _syncCoordinator.EnterMaintenanceAsync(token);
                resumeDownloads = await PauseDownloadsForProfileSwitchAsync();
                await using var gate = await _libraryOperationGate.EnterAsync(token);
                created = await CreateCopyAsync();
            }
            view.PortableCopyStatus.Text = LocalizationService.FormatKey(
                archive ? "PortableArchiveCreated" : "PortableCopied", created);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            view.PortableCopyStatus.Text = LocalizationService.TranslateKey("PortableCopyCanceled");
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Portable", "Could not create the portable copy", error);
            view.PortableCopyStatus.Text = LocalizationService.FormatKey("PortableCopyFailed", error.Message);
        }
        finally
        {
            showingProgress = false;
            if (!_exitCancellation.IsCancellationRequested && resumeDownloads)
                await AppDiagnosticsLog.RunSafelyAsync(ResumeDownloadsAfterProfileSwitchAsync, "Portable");
            _portableCopyWork = null;
            view.PortableCopyButton.IsEnabled = view.PortableCreationOptions.IsEnabled = true;
            view.PortableCancelButton.Visibility = Visibility.Collapsed;
        }
    }
}
