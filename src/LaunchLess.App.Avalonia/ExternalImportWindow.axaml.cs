using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class ExternalImportWindow : Window
{
    private readonly LibraryStore _store;
    private readonly Func<string> _buildDiagnostics;
    private readonly ListBox _list;
    private readonly Button[] _actions;
    private IReadOnlyList<LinuxDiscoveredExternalGame> _discovered;
    private bool _busy;
    private bool _importedAny;

    public ExternalImportWindow(LibraryStore store, IReadOnlyList<LinuxDiscoveredExternalGame> discovered, Func<string> buildDiagnostics)
    {
        (_store, _discovered, _buildDiagnostics) = (store, discovered, buildDiagnostics);
        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("GamesList");
        _actions = [Find<Button>("ImportAllButton"), Find<Button>("ImportSelectedButton"),
            Find<Button>("ExportDiagnosticsButton"), Find<Button>("CloseButton")];
        _list.ItemsSource = _discovered;
        if (_discovered.Count > 0) _list.SelectedIndex = 0;
        Find<TextBlock>("SummaryText").Text = _discovered.Count == 0
            ? "No installed Heroic or Lutris games were detected on this machine. You can still export a sanitized diagnostics report."
            : $"Found {_discovered.Count} installed game(s) from Heroic and Lutris. Existing games are skipped automatically.";
        UpdateButtons();
        Opened += (_, _) => (_discovered.Count > 0 ? (Control)_list : Find<Button>("ExportDiagnosticsButton")).Focus();
    }

    internal bool ImportedAny => _importedAny;

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(_importedAny); return; }
        var actions = _actions.Where(button => button.IsEnabled && button.IsEffectivelyVisible).ToArray();
        var index = Array.FindIndex(actions, button => button.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Right or GamepadNavigationAction.Left)
        {
            var next = index + (action == GamepadNavigationAction.Right ? 1 : -1);
            if (next < 0 && _list.ItemCount > 0) _list.Focus();
            else if (actions.Length > 0) actions[Math.Clamp(next, 0, actions.Length - 1)].Focus();
        }
        else if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down && _list.ItemCount > 0)
        {
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _list.ItemCount - 1);
            _list.ScrollIntoView(_list.SelectedIndex);
            _list.Focus();
        }
        else if (action == GamepadNavigationAction.Play && index >= 0)
            actions[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is not null) UpdateButtons();
    }

    private void UpdateButtons()
    {
        Find<Button>("ImportAllButton").IsEnabled = !_busy && _discovered.Count > 0;
        Find<Button>("ImportSelectedButton").IsEnabled = !_busy && _list.SelectedItem is LinuxDiscoveredExternalGame;
        Find<Button>("ExportDiagnosticsButton").IsEnabled = !_busy;
        Find<Button>("CloseButton").IsEnabled = !_busy;
    }

    private async void ImportAllClicked(object? sender, RoutedEventArgs e) =>
        await RunImportAsync(_discovered);

    private async void ImportSelectedClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is LinuxDiscoveredExternalGame selected)
            await RunImportAsync([selected]);
    }

    private async Task RunImportAsync(IReadOnlyList<LinuxDiscoveredExternalGame> items)
    {
        if (_busy || items.Count == 0) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var summary = await LinuxExternalLauncherDiscovery.ImportAsync(_store, items);
            if (summary.Imported > 0) _importedAny = true;
            Find<TextBlock>("StatusText").Text = summary.Imported > 0
                ? $"Imported {summary.Imported} game(s) ({summary.Skipped} skipped)."
                : $"No new games were imported ({summary.Skipped} already in library or unavailable).";
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "External launcher import failed.", error);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(error.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void ExportDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export sanitized diagnostics",
                SuggestedFileName = $"launchless-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmm}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Text report") { Patterns = ["*.txt"] }]
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            var report = _buildDiagnostics();
            await File.WriteAllTextAsync(path, report);
            Find<TextBlock>("StatusText").Text = $"Sanitized diagnostics saved to {path}.";
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Diagnostics", "Could not export Linux diagnostics.", error);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(error.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close(_importedAny);
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
