using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Plugins;
using Microsoft.Win32;

namespace LaunchLess.Desktop.Views;

public partial class DesktopEmulationView
{
    private IReadOnlyList<RomScanFolder> _pluginRomFolders = [];
    private IReadOnlyList<ResolvedPluginEmulatorEntry> _pluginEmulatorEntries = [];
    private IReadOnlyList<ResolvedPluginRomProvider> _pluginRomProviders = [];
    private (string PluginId, string Title, string? System, int Page) _pluginRomQuery = ("", "", null, 1);
    private (string FilePath, string SystemKey)? _lastDownloadedPluginRom;
    private CancellationTokenSource? _pluginRomOperation;

    internal void UpdatePluginCatalogs(
        IReadOnlyList<ResolvedPluginEmulatorCatalog> emulatorCatalogs,
        IReadOnlyList<ResolvedPluginRomProvider> romProviders)
    {
        UpdatePluginEmulatorCatalog(emulatorCatalogs);
        UpdatePluginRomCatalog(romProviders);
    }

    private void UpdatePluginEmulatorCatalog(IReadOnlyList<ResolvedPluginEmulatorCatalog> catalogs)
    {
        var entries = catalogs.SelectMany(c => c.Emulators).ToArray();
        _pluginEmulatorEntries = entries;

        if (entries.Length == 0)
        {
            PluginEmulatorCatalogPanel.Visibility = Visibility.Collapsed;
            PluginEmulatorItems.ItemsSource = null;
            return;
        }

        PluginEmulatorCatalogPanel.Visibility = Visibility.Visible;
        var primaryTitle = catalogs.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.SectionTitle))?.SectionTitle;
        PluginEmulatorCatalogTitle.Text = !string.IsNullOrWhiteSpace(primaryTitle)
            ? primaryTitle
            : LocalizationService.TranslateKey("DesktopPluginEmulatorCatalogTitle");
        PluginEmulatorSourceText.Text = string.Join(" · ", catalogs.Select(c => c.PluginName).Distinct(StringComparer.OrdinalIgnoreCase));

        var previousSystem = (PluginEmulatorSystemFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var systems = catalogs
            .SelectMany(c => c.Systems)
            .DistinctBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        PluginEmulatorSystemFilter.Items.Clear();
        PluginEmulatorSystemFilter.Items.Add(new ComboBoxItem
        {
            Content = LocalizationService.TranslateKey("DesktopEmulationAllSystems"),
            IsSelected = previousSystem is null
        });
        foreach (var system in systems)
        {
            var item = new ComboBoxItem { Tag = system.Key, Content = system.DisplayName };
            if (string.Equals(previousSystem, system.Key, StringComparison.OrdinalIgnoreCase))
                item.IsSelected = true;
            PluginEmulatorSystemFilter.Items.Add(item);
        }

        if (PluginEmulatorSystemFilter.SelectedIndex < 0)
            PluginEmulatorSystemFilter.SelectedIndex = 0;

        ApplyPluginEmulatorFilter();
    }

    private void PluginEmulatorFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (PluginEmulatorItems is null) return;
        ApplyPluginEmulatorFilter();
    }

    private void ApplyPluginEmulatorFilter()
    {
        var systemKey = (PluginEmulatorSystemFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var term = PluginEmulatorSearchInput.Text.Trim();
        var filtered = _pluginEmulatorEntries.Where(option =>
        {
            var matchingSystems = option.Systems.Where(s => systemKey is null || string.Equals(s.Key, systemKey, StringComparison.OrdinalIgnoreCase));
            return matchingSystems.Any() && (term.Length == 0
                || option.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || matchingSystems.Any(s => s.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || s.ShortName.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }).ToArray();

        PluginEmulatorItems.ItemsSource = filtered;
        PluginEmulatorNoResults.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PluginEmulatorError.Visibility = Visibility.Collapsed;
    }

    private void OpenPluginEmulatorDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ResolvedPluginEmulatorEntry option }) return;
        PluginEmulatorError.Visibility = Visibility.Collapsed;
        try
        {
            if (option.DownloadPage.Scheme != Uri.UriSchemeHttps) return;
            Process.Start(new ProcessStartInfo(option.DownloadPage.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("Plugins", "Could not open plugin emulator download page", error);
            PluginEmulatorError.Visibility = Visibility.Visible;
            PluginEmulatorError.BringIntoView();
        }
    }

    private void UpdatePluginRomCatalog(IReadOnlyList<ResolvedPluginRomProvider> providers)
    {
        var previousPluginId = SelectedPluginRomProvider?.PluginId;
        _pluginRomProviders = providers;

        if (providers.Count == 0)
        {
            _pluginRomOperation?.Cancel();
            PluginRomCatalogPanel.Visibility = Visibility.Collapsed;
            PluginRomResults.ItemsSource = null;
            PluginRomPagination.Visibility = Visibility.Collapsed;
            SetPluginRomStatus(null);
            return;
        }

        PluginRomCatalogPanel.Visibility = Visibility.Visible;
        PluginRomProviderSelector.Items.Clear();
        foreach (var provider in providers)
        {
            var item = new ComboBoxItem { Tag = provider, Content = provider.Title };
            if (string.Equals(provider.PluginId, previousPluginId, StringComparison.OrdinalIgnoreCase))
                item.IsSelected = true;
            PluginRomProviderSelector.Items.Add(item);
        }
        if (PluginRomProviderSelector.SelectedIndex < 0)
            PluginRomProviderSelector.SelectedIndex = 0;

        PluginRomProviderRow.Visibility = providers.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ApplySelectedRomProviderUi();
    }

    private ResolvedPluginRomProvider? SelectedPluginRomProvider =>
        (PluginRomProviderSelector?.SelectedItem as ComboBoxItem)?.Tag as ResolvedPluginRomProvider
        ?? _pluginRomProviders.FirstOrDefault();

    private void PluginRomProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PluginRomCatalogPanel is null || _pluginRomProviders.Count == 0) return;
        ApplySelectedRomProviderUi();
        PluginRomResults.ItemsSource = null;
        PluginRomPagination.Visibility = Visibility.Collapsed;
        SetPluginRomStatus(null);
    }

    private void ApplySelectedRomProviderUi()
    {
        var provider = SelectedPluginRomProvider;
        if (provider is null) return;

        PluginRomCatalogTitle.Text = !string.IsNullOrWhiteSpace(provider.Title)
            ? provider.Title
            : LocalizationService.TranslateKey("DesktopPluginRomCatalogTitle");
        PluginRomSourceText.Text = provider.PluginName;

        PluginRomCatalogDescription.Text = provider.Description ?? "";
        PluginRomCatalogDescription.Visibility = string.IsNullOrWhiteSpace(provider.Description)
            ? Visibility.Collapsed
            : Visibility.Visible;

        var previousSystem = (PluginRomSystemFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        PluginRomSystemFilter.Items.Clear();
        PluginRomSystemFilter.Items.Add(new ComboBoxItem
        {
            Content = LocalizationService.TranslateKey("DesktopEmulationAllSystems"),
            IsSelected = previousSystem is null
        });
        foreach (var system in provider.Systems)
        {
            var item = new ComboBoxItem { Tag = system.Key, Content = system.DisplayName };
            if (string.Equals(previousSystem, system.Key, StringComparison.OrdinalIgnoreCase))
                item.IsSelected = true;
            PluginRomSystemFilter.Items.Add(item);
        }
        if (PluginRomSystemFilter.SelectedIndex < 0)
            PluginRomSystemFilter.SelectedIndex = 0;
    }

    private void PluginRomSearch_Click(object sender, RoutedEventArgs e) =>
        _ = AppDiagnosticsLog.RunSafelyAsync(SearchPluginRomsFromInputsAsync, "PluginRoms", SetPluginRomStatus);

    private void PluginRomTitleInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(SearchPluginRomsFromInputsAsync, "PluginRoms", SetPluginRomStatus);
    }

    private Task SearchPluginRomsFromInputsAsync()
    {
        var provider = SelectedPluginRomProvider;
        if (provider is null) return Task.CompletedTask;
        var systemKey = (PluginRomSystemFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        return SearchPluginRomsAsync(provider, PluginRomTitleInput.Text, systemKey, 1);
    }

    private void PluginRomPreviousPage_Click(object sender, RoutedEventArgs e)
    {
        var provider = _pluginRomProviders.FirstOrDefault(p => p.PluginId == _pluginRomQuery.PluginId) ?? SelectedPluginRomProvider;
        if (provider is null) return;
        _ = AppDiagnosticsLog.RunSafelyAsync(
            () => SearchPluginRomsAsync(provider, _pluginRomQuery.Title, _pluginRomQuery.System, _pluginRomQuery.Page - 1),
            "PluginRoms", SetPluginRomStatus);
    }

    private void PluginRomNextPage_Click(object sender, RoutedEventArgs e)
    {
        var provider = _pluginRomProviders.FirstOrDefault(p => p.PluginId == _pluginRomQuery.PluginId) ?? SelectedPluginRomProvider;
        if (provider is null) return;
        _ = AppDiagnosticsLog.RunSafelyAsync(
            () => SearchPluginRomsAsync(provider, _pluginRomQuery.Title, _pluginRomQuery.System, _pluginRomQuery.Page + 1),
            "PluginRoms", SetPluginRomStatus);
    }

    private Task SearchPluginRomsAsync(ResolvedPluginRomProvider provider, string title, string? system, int page) =>
        RunPluginRomOperationAsync("DesktopPluginRomSearching", "DesktopPluginRomSearchFailed", async ct =>
        {
            if (HostWindow?.PluginsCoordinator is not { } coordinator) return;
            var result = await coordinator.SearchPluginRomsAsync(provider.PluginId, title, system, page, ct);
            if (!result.Succeeded)
            {
                SetPluginRomStatus(result.ErrorMessage ?? LocalizationService.TranslateKey("DesktopPluginRomSearchFailed"));
                return;
            }

            _pluginRomQuery = (provider.PluginId, title, system, result.CurrentPage);
            var sourceLabel = provider.SourceLabel ?? LocalizationService.TranslateKey("DesktopPluginRomOpenSource");
            PluginRomResults.ItemsSource = result.Items
                .Select(item => new PluginRomDisplayItem(item, sourceLabel))
                .ToArray();
            PluginRomPagination.Visibility = result.TotalPages > 1 ? Visibility.Visible : Visibility.Collapsed;
            PluginRomPreviousPage.IsEnabled = result.CurrentPage > 1;
            PluginRomNextPage.IsEnabled = result.CurrentPage < result.TotalPages;
            PluginRomPageLabel.Text = LocalizationService.FormatKey("DesktopPluginRomPage", result.CurrentPage, result.TotalPages);
            SetPluginRomStatus(result.Items.Count == 0 ? LocalizationService.TranslateKey("DesktopPluginRomNoResults") : null);
        });

    private void DownloadPluginRom_Click(object sender, RoutedEventArgs e)
    {
        if (_pluginRomOperation is not null
            || sender is not Button { DataContext: PluginRomDisplayItem display }
            || HostWindow is not { } window)
            return;

        var game = display.Entry;
        var extension = Path.GetExtension(game.FileName);
        var compatibleFolders = _pluginRomFolders.Where(folder => SupportsPluginRom(folder, game, extension)).ToArray();
        var dialog = new SaveFileDialog
        {
            Title = LocalizationService.TranslateKey("DesktopPluginRomSave"),
            FileName = game.FileName,
            DefaultExt = extension,
            Filter = $"{game.SystemName} (*{extension})|*{extension}",
            InitialDirectory = compatibleFolders.FirstOrDefault(folder => Directory.Exists(folder.FolderPath))?.FolderPath ?? "",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(window) != true) return;

        _ = AppDiagnosticsLog.RunSafelyAsync(
            () => SavePluginRomAsync(game, dialog.FileName, overwrite: File.Exists(dialog.FileName)),
            "PluginRoms", SetPluginRomStatus);
    }

    private Task SavePluginRomAsync(ResolvedPluginRomEntry game, string path, bool overwrite) =>
        RunPluginRomOperationAsync("DesktopPluginRomDownloading", "DesktopPluginRomDownloadFailed", async ct =>
        {
            if (HostWindow?.PluginsCoordinator is not { } coordinator) return;
            await coordinator.DownloadPluginRomAsync(game, path, overwrite, ct);
            var extension = Path.GetExtension(path);
            var canScan = _pluginRomFolders.Any(folder => SupportsPluginRom(folder, game, extension) && ContainsSavedPluginRom(folder, path));
            _lastDownloadedPluginRom = (path, game.SystemKey);
            PluginRomScanButton.Visibility = canScan ? Visibility.Visible : Visibility.Collapsed;
            PluginRomAddFolderAndImportButton.Visibility = canScan ? Visibility.Collapsed : Visibility.Visible;
            SetPluginRomStatus(LocalizationService.FormatKey(
                canScan ? "DesktopPluginRomSavedForScan" : "DesktopPluginRomSaved", path));
        });

    private static bool SupportsPluginRom(RomScanFolder folder, ResolvedPluginRomEntry game, string extension) =>
        folder.IsEnabled
        && string.Equals(
            (EmulationSystemCatalog.FindByKey(folder.SystemKey) ?? EmulationSystemCatalog.FindByRaConsoleId(folder.RaConsoleId))?.Key ?? folder.SystemKey,
            game.SystemKey,
            StringComparison.OrdinalIgnoreCase)
        && EmulationSystemCatalog.ResolveExtensions(folder).Contains(extension);

    private static bool ContainsSavedPluginRom(RomScanFolder folder, string path)
    {
        var relative = Path.GetRelativePath(folder.FolderPath, path);
        return !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && (folder.IncludeSubfolders || string.IsNullOrEmpty(Path.GetDirectoryName(relative)));
    }

    private void PluginRomScanDownloaded_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } window) return;
        ScanButton.BringIntoView();
        ScanButton.Focus();
        _ = AppDiagnosticsLog.RunSafelyAsync(window.ScanDesktopRomFoldersAsync, "RomScan", SetPluginRomStatus);
    }

    private void PluginRomAddFolderAndImport_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } window || _lastDownloadedPluginRom is not { } downloaded) return;
        PluginRomAddFolderAndImportButton.Visibility = Visibility.Collapsed;
        _ = AppDiagnosticsLog.RunSafelyAsync(
            () => window.ImportRomFileDirectlyAsync(downloaded.FilePath, downloaded.SystemKey),
            "RomImport",
            SetPluginRomStatus);
    }

    private void OpenPluginRomSource_Click(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (e.Uri.Scheme != Uri.UriSchemeHttps) return;
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("PluginRoms", "Could not open plugin ROM source page", error);
            SetPluginRomStatus(LocalizationService.TranslateKey("DesktopPluginRomSourceFailed"));
        }
    }

    private void PluginRomCancel_Click(object sender, RoutedEventArgs e) => _pluginRomOperation?.Cancel();

    private async Task RunPluginRomOperationAsync(string busyKey, string errorKey, Func<CancellationToken, Task> action)
    {
        if (_pluginRomOperation is not null || HostWindow is not { } window) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(window.EmulationCancellationToken);
        _pluginRomOperation = operation;
        PluginRomSearchForm.IsEnabled = PluginRomResults.IsEnabled = PluginRomPagination.IsEnabled = false;
        PluginRomScanButton.Visibility = Visibility.Collapsed;
        PluginRomAddFolderAndImportButton.Visibility = Visibility.Collapsed;
        PluginRomCancelButton.Visibility = Visibility.Visible;
        SetPluginRomStatus(LocalizationService.TranslateKey(busyKey));
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            SetPluginRomStatus(LocalizationService.TranslateKey("DesktopPluginRomCancelled"));
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("PluginRoms", "Plugin ROM operation failed", error);
            SetPluginRomStatus(error is IOException or InvalidDataException
                ? LocalizationService.TranslateKey(errorKey) + " " + error.Message
                : LocalizationService.TranslateKey(errorKey));
        }
        finally
        {
            _pluginRomOperation = null;
            PluginRomSearchForm.IsEnabled = PluginRomResults.IsEnabled = PluginRomPagination.IsEnabled = true;
            PluginRomCancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void SetPluginRomStatus(string? text)
    {
        PluginRomStatus.Text = text;
        PluginRomStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record PluginRomDisplayItem(ResolvedPluginRomEntry Entry, string SourceLabel)
    {
        public string Title => Entry.Title;
        public string Details => Entry.Details;
        public string? ScreenshotUrl => Entry.ScreenshotUrl;
        public Uri? SourceUri => Entry.SourceUri;
    }
}
