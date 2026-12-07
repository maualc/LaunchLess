using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class PluginsWindow : Window
{
    private readonly PluginManagerService _manager;
    private readonly PluginHostClient _host;
    private readonly ListBox _list;
    private readonly Button[] _actions;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _pending = Task.CompletedTask;
    private PluginSettingsWindow? _settings;
    private InstalledPluginRecord? _approval;
    private string? _removing;
    private bool _busy;
    private bool _closed;

    public PluginsWindow(PluginManagerService manager, PluginHostClient host)
    {
        (_manager, _host) = (manager, host);
        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("PluginList");
        _actions = [Find<Button>("ToggleButton"), Find<Button>("SettingsButton"), Find<Button>("InstallButton"),
            Find<Button>("RemoveButton"), Find<Button>("SafeModeButton"), Find<Button>("CloseButton")];
        _manager.PluginsChanged += OnPluginsChanged;
        RefreshCatalog();
        Opened += (_, _) => _list.Focus();
    }

    internal bool IsInteractionActive => IsActive || _settings?.IsActive == true;
    internal Task FinishPendingWorkAsync() => _pending;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _manager.PluginsChanged -= OnPluginsChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_settings is { } settings) { settings.HandleGamepad(action); return; }
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var actions = _actions.Where(button => button.IsEnabled && button.IsEffectivelyVisible).ToArray();
        var index = Array.FindIndex(actions, button => button.IsKeyboardFocusWithin);
        if (action == GamepadNavigationAction.Right || action == GamepadNavigationAction.Left)
        {
            var next = index + (action == GamepadNavigationAction.Right ? 1 : -1);
            if (next < 0) _list.Focus();
            else actions[Math.Min(next, actions.Length - 1)].Focus();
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

    private void OnPluginsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed && !_busy) RefreshCatalog();
    });

    private void RefreshCatalog()
    {
        if (_closed) return;
        var selected = (_list.SelectedItem as InstalledPluginRecord)?.Id;
        _list.ItemsSource = _manager.Plugins;
        _list.SelectedItem = _manager.Plugins.FirstOrDefault(plugin => plugin.Id == selected) ?? _manager.Plugins.FirstOrDefault();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var item = _list.SelectedItem as InstalledPluginRecord;
        Find<TextBlock>("PluginTitle").Text = item is null ? "No plugins installed" : $"{item.Manifest.Name} {item.Manifest.Version}";
        Find<TextBlock>("PluginDescription").Text = item?.Manifest.Description;
        Find<TextBlock>("PluginError").Text = item?.State?.LastError ?? item?.CompatibilityError;
        Find<TextBlock>("PluginPermissions").Text = item is null ? null : DescribePermissions(item.Manifest);
        var toggle = Find<Button>("ToggleButton");
        toggle.IsEnabled = !_busy && item?.IsCompatible == true;
        toggle.Content = _approval is not null ? "Approve and enable"
            : item?.EffectiveHealth == PluginHealthState.Faulted ? "Retry"
            : item?.IsEnabled == true ? "Disable" : "Enable";
        Find<Button>("SettingsButton").IsEnabled = !_busy && item?.Manifest.EffectiveContributions.SettingsSchema is { Count: > 0 };
        Find<Button>("InstallButton").IsEnabled = !_busy;
        Find<Button>("RemoveButton").IsEnabled = !_busy && item is not null;
        Find<Button>("RemoveButton").Content = _removing is null ? "Remove" : "Confirm removal";
        Find<Button>("SafeModeButton").IsVisible = _manager.IsSafeModeActive;
        Find<Button>("SafeModeButton").IsEnabled = !_busy;
    }

    private static string DescribePermissions(PluginManifest manifest)
    {
        var permissions = manifest.EffectivePermissions;
        var result = new List<string>
        {
            manifest.Kind == PluginKind.DotNet ? ".NET plugin runs code with your account permissions." : "Declarative plugin",
            $"Library access · {permissions.Library}"
        };
        if (permissions.LaunchHooks.Count > 0) result.Add("Launch hooks · " + string.Join(", ", permissions.LaunchHooks));
        if (permissions.AllowedNetworkHosts.Count > 0) result.Add("Network hosts · " + string.Join(", ", permissions.AllowedNetworkHosts));
        if (permissions.Notifications) result.Add("Notifications");
        if (permissions.Secrets) result.Add("Encrypted settings");
        if (permissions.ExternalProcess) result.Add("External processes");
        return string.Join(Environment.NewLine, result);
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is null) return;
        _approval = null;
        _removing = null;
        Find<TextBlock>("StatusText").Text = _manager.IsSafeModeActive ? "Plugin safe mode is active." : "";
        UpdateSelection();
    }

    private async void ToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _list.SelectedItem is not InstalledPluginRecord item) return;
        if (item.IsEnabled)
        {
            await StartAsync(async ct =>
            {
                if (item.EffectiveHealth == PluginHealthState.Faulted) await _manager.RetryFaultedPluginAsync(item.Id, ct);
                else await _manager.DisableAsync(item.Id, ct);
                await _host.SyncEnabledCodePluginsAsync(ct);
            });
        }
        else
        {
            var permSummary = DescribePermissions(item.Manifest);
            var perms = string.IsNullOrWhiteSpace(permSummary) ? Array.Empty<string>() : permSummary.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var dialog = new PluginPermissionDialog(item.Manifest.Name, item.Id, perms);
            var approved = await dialog.ShowDialog<bool>(this);
            if (approved && !_closed)
            {
                await StartAsync(async ct =>
                {
                    await _manager.ApproveAndEnableAsync(item.Id, ct);
                    await _host.SyncEnabledCodePluginsAsync(ct);
                });
            }
        }
    }

    private async void InstallClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Install plugin package",
            FileTypeFilter = [new FilePickerFileType("Plugin packages") { Patterns = ["*.llplugin", "*.zip"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path || _closed) return;
        await _host.ForceReleasePluginAssembliesAsync(ct);
        try { await _manager.InstallPackageAsync(path, ct); }
        finally { if (!ct.IsCancellationRequested) await _host.SyncEnabledCodePluginsAsync(ct); }
    });

    private async void RemoveClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _list.SelectedItem is not InstalledPluginRecord item) return;
        if (_removing != item.Id)
        {
            _removing = item.Id;
            _approval = null;
            Find<TextBlock>("StatusText").Text = $"Remove {item.Manifest.Name} and its settings for this profile?";
            UpdateSelection();
            return;
        }
        _removing = null;
        await StartAsync(async ct =>
        {
            await _host.ForceReleasePluginAssembliesAsync(ct);
            try { await _manager.UninstallAsync(item.Id, ct); }
            finally { if (!ct.IsCancellationRequested) await _host.SyncEnabledCodePluginsAsync(ct); }
        });
    }

    private async void SettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not InstalledPluginRecord item) return;
        await StartAsync(async ct =>
        {
            var current = await _manager.GetSettingsAsync(item.Id, ct);
            var storedSecrets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (item.Manifest.EffectivePermissions.Secrets)
            {
                foreach (var field in item.Manifest.EffectiveContributions.SettingsSchema ?? [])
                {
                    if (field.Type == "secret" && await _manager.Secrets.HasSecretAsync(item.Id, field.Key, ct))
                        storedSecrets.Add(field.Key);
                }
            }
            if (_closed) return;
            var dialog = new PluginSettingsWindow(item, current, storedSecrets);
            _settings = dialog;
            try
            {
                if (await dialog.ShowDialog<PluginSettingsResult?>(this) is not { } edited || _closed) return;
                await _manager.SaveSettingsAsync(item.Id, edited.Values, ct);
                foreach (var (key, value) in edited.Secrets) await _manager.Secrets.SetSecretAsync(item.Id, key, value, ct);
                await _host.ReloadPluginAsync(item.Id, ct);
            }
            finally
            {
                _settings = null;
                if (!_closed) _list.Focus();
            }
        });
    }

    private async void SafeModeClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        await _manager.ExitSafeModeAsync(disableSuspectsFirst: true, ct);
        _host.ResetCrashCounter();
        await _host.SyncEnabledCodePluginsAsync(ct);
    });

    private Task StartAsync(Func<CancellationToken, Task> work) =>
        _busy || _closed ? Task.CompletedTask : _pending = RunAsync(work);

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _busy = true;
        UpdateSelection();
        Exception? failure = null;
        try { await work(_lifetime.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Plugin operation failed.", error);
            failure = error;
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                RefreshCatalog();
                if (failure is not null) Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(failure.Message);
            }
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
