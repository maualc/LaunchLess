using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private PluginRuntimeCoordinator? _plugins;

    internal PluginRuntimeCoordinator? PluginsCoordinator => _plugins;

    private async Task InitializePluginsAsync(CancellationToken ct)
    {
        if (_plugins is null)
        {
            var profileDataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            _plugins = new PluginRuntimeCoordinator(
                _store,
                AppDataPaths.PluginsRoot,
                profileDataRoot,
                _viewModel.ApplicationVersion,
                _viewModel.GameLauncher,
                _viewModel.Notifications);
            _plugins.ProvidersChanged += OnPluginProvidersChanged;
            _plugins.Manager.PluginsChanged += OnPluginsCatalogChanged;
            _viewModel.Plugins = _plugins;
        }

        await _plugins.InitializeAsync(Program.NoPluginsRequested, ct);
        ApplyPluginProvidersToServices();
        RenderDesktopPluginsPanel();
    }

    private async Task DisposePluginsAsync()
    {
        if (_plugins is null) return;
        _plugins.ProvidersChanged -= OnPluginProvidersChanged;
        _plugins.Manager.PluginsChanged -= OnPluginsCatalogChanged;
        await _plugins.DisposeAsync();
        _plugins = null;
        _viewModel.Plugins = null;
    }

    private void OnPluginsCatalogChanged()
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            RenderDesktopPluginsPanel();
            RefreshPluginDependentUi();
        }));
    }

    private void OnPluginProvidersChanged()
    {
        _ = Dispatcher.BeginInvoke(new Action(ApplyPluginProvidersToServices));
    }

    private void ApplyPluginProvidersToServices()
    {
        if (_plugins is null) return;
        _offersService.SetPluginProviders(_plugins.GetOffersProviders());
        _viewModel.AchievementSync.SetPluginProviders(_plugins.GetAchievementProviders());
        _viewModel.Friends?.SetPluginSources(_plugins.GetFriendSources());
        var libraryProviders = _plugins.GetLibraryProviderDefinitions();
        Services.Storefronts.ConnectionProviderRegistry.SetPluginProviders(libraryProviders);
        _syncCoordinator.SetPluginProviders(libraryProviders.Select(p => p.Id));
        RenderDesktopPluginsPanel();
        if (_desktopEmulationView is not null)
            _ = AppDiagnosticsLog.RunSafelyAsync(() => RefreshDesktopEmulationPluginCatalogsAsync(), "EmulationPlugins", SetDesktopEmulationStatus, _exitCancellation.Token);
    }

    private void RefreshPluginDependentUi()
    {
        try
        {
            AppearancePaletteService.Apply(Application.Current.Resources, AppearancePaletteService.HighContrast || SystemParameters.HighContrast);
            if (_paletteTilePanel is not null) RefreshAppearancePalettePanel();
            if (DesktopSettingsViewHost?.LanguageCombo is { } langCombo)
            {
                _synchronizingLanguageSelection = true;
                try
                {
                    langCombo.ItemsSource = LocalizationService.Languages;
                    langCombo.SelectedValue = LocalizationService.CurrentCode;
                }
                finally { _synchronizingLanguageSelection = false; }
            }
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Failed refreshing UI after plugin change", error);
        }
    }

    private void RenderDesktopPluginsPanel()
    {
        if (DesktopSettingsViewHost?.PluginsListPanel is null) return;
        var panel = DesktopSettingsViewHost.PluginsListPanel;
        panel.Children.Clear();

        var safeBanner = DesktopSettingsViewHost.PluginsSafeModeBanner;
        if (safeBanner is not null)
        {
            var isSafeMode = _plugins?.Manager.IsSafeModeActive == true;
            safeBanner.Visibility = isSafeMode ? Visibility.Visible : Visibility.Collapsed;
            if (isSafeMode && DesktopSettingsViewHost.PluginsSafeModeSuspectsText is { } suspectsText)
            {
                var suspects = _plugins?.Manager.SafeModeSuspectPluginIds ?? [];
                if (suspects.Count > 0)
                {
                    suspectsText.Text = LocalizationService.FormatKey("PluginsSafeModeSuspectsLine", string.Join(", ", suspects));
                    suspectsText.Visibility = Visibility.Visible;
                }
                else
                {
                    suspectsText.Visibility = Visibility.Collapsed;
                }
                if (DesktopSettingsViewHost.PluginsSafeModeDisableAndResumeButton is { } disableBtn)
                    disableBtn.Visibility = suspects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        if (DesktopSettingsViewHost.PluginsHostStatusText is { } hostStatus)
        {
            if (_plugins is null)
            {
                hostStatus.Visibility = Visibility.Collapsed;
            }
            else
            {
                hostStatus.Visibility = Visibility.Visible;
                hostStatus.Text = _plugins.Manager.IsSafeModeActive
                    ? LocalizationService.TranslateKey("PluginsHostStatusSafeMode")
                    : _plugins.IsHostRunning && _plugins.HostProcessId is { } pid
                        ? LocalizationService.FormatKey("PluginsHostStatusRunning", pid)
                        : LocalizationService.TranslateKey("PluginsHostStatusIdle");
            }
        }

        var plugins = _plugins?.Manager.Plugins ?? [];
        if (DesktopSettingsViewHost.PluginsEmptyState is not null)
            DesktopSettingsViewHost.PluginsEmptyState.Visibility = plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var plugin in plugins)
            panel.Children.Add(BuildPluginCard(plugin));
    }

    private Border BuildPluginCard(InstalledPluginRecord plugin)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { LastChildFill = true };
        var statusText = LocalizationService.TranslateKey(plugin.EffectiveHealth switch
        {
            PluginHealthState.Ready => "PluginsStateActive",
            PluginHealthState.Disabled => "PluginsStateDisabled",
            PluginHealthState.NeedsApproval => "PluginsStateNeedsApproval",
            PluginHealthState.Incompatible => "PluginsStateIncompatible",
            PluginHealthState.Faulted => "PluginsStateFaulted",
            PluginHealthState.Quarantined => "PluginsStateQuarantined",
            _ => "PluginsStateDisabled"
        });
        var kindText = LocalizationService.TranslateKey(plugin.Manifest.Kind == PluginKind.DotNet
            ? "PluginsKindDotNet"
            : "PluginsKindDeclarative");

        var badge = new Border
        {
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        badge.SetResourceReference(Border.BackgroundProperty, plugin.IsEnabled ? "SelectedBrush" : "RaisedBrush");
        var failureSuffix = plugin.State is { ConsecutiveFailures: > 0 } st
            ? $" ({st.ConsecutiveFailures}/{PluginManagerService.QuarantineFailureThreshold})"
            : string.Empty;
        var badgeText = new TextBlock
        {
            Text = $"{kindText} · {statusText}{failureSuffix}",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, plugin.IsEnabled ? "AccentBrush" : "MutedBrush");
        badge.Child = badgeText;
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{plugin.Manifest.Name}  v{plugin.Manifest.Version}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var sub = new TextBlock
        {
            Text = $"{plugin.Manifest.Author} · {plugin.Id} · API {plugin.Manifest.ApiVersion}",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0)
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titleStack.Children.Add(sub);
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        var detailStack = new StackPanel { Margin = new Thickness(0, 10, 0, 12) };
        detailStack.Children.Add(new TextBlock
        {
            Text = plugin.Manifest.Description,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });

        var errorText = plugin.CompatibilityError ?? plugin.State?.LastError;
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var err = new TextBlock
            {
                Text = errorText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            err.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            detailStack.Children.Add(err);
        }
        Grid.SetRow(detailStack, 1);
        layout.Children.Add(detailStack);

        var actions = new WrapPanel();
        if (plugin.EffectiveHealth == PluginHealthState.Faulted && plugin.IsCompatible)
        {
            var retryBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionRetry"), primary: true);
            retryBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
                () => RetryFaultedPluginAsync(plugin), "Plugins", SetPluginsStatus);
            actions.Children.Add(retryBtn);
        }
        if (plugin.IsEnabled)
        {
            var disableBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionDisable"), primary: false);
            disableBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
                () => TogglePluginAsync(plugin, enable: false), "Plugins", SetPluginsStatus);
            actions.Children.Add(disableBtn);

            if (_plugins?.HasLibraryProvider(plugin.Id) == true)
            {
                var syncBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionSyncLibrary"), primary: true);
                syncBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
                    () => SyncPluginLibraryAsync(plugin), "Plugins", SetPluginsStatus);
                actions.Children.Add(syncBtn);
            }
        }
        else if (plugin.IsCompatible)
        {
            var enableLabel = LocalizationService.TranslateKey(
                plugin.EffectiveHealth is PluginHealthState.NeedsApproval or PluginHealthState.Quarantined
                    ? "PluginsActionReviewAndEnable"
                    : "PluginsActionEnable");
            var enableBtn = CreatePluginActionButton(enableLabel, primary: true);
            enableBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
                () => TogglePluginAsync(plugin, enable: true), "Plugins", SetPluginsStatus);
            actions.Children.Add(enableBtn);
        }

        if (plugin.Manifest.EffectiveContributions.SettingsSchema is { Count: > 0 })
        {
            var settingsBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionSettings"), primary: false);
            settingsBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
                () => EditPluginSettingsAsync(plugin), "Plugins", SetPluginsStatus);
            actions.Children.Add(settingsBtn);
        }

        var permsBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionPermissions"), primary: false);
        permsBtn.Click += (_, _) => new PluginPermissionDialog(this, plugin.Manifest, inspectionOnly: true, installedRecord: plugin).ShowDialog();
        actions.Children.Add(permsBtn);

        var removeBtn = CreatePluginActionButton(LocalizationService.TranslateKey("PluginsActionUninstall"), primary: false);
        removeBtn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(
            () => UninstallPluginAsync(plugin), "Plugins", SetPluginsStatus);
        actions.Children.Add(removeBtn);

        Grid.SetRow(actions, 2);
        layout.Children.Add(actions);

        card.Child = layout;
        return card;
    }

    private static Button CreatePluginActionButton(string label, bool primary)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 6)
        };
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        return button;
    }

    private void SetPluginsStatus(string message)
    {
        if (DesktopSettingsViewHost?.PluginsStatusText is null) return;
        DesktopSettingsViewHost.PluginsStatusText.Text = message;
        DesktopSettingsViewHost.PluginsStatusText.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async Task TogglePluginAsync(InstalledPluginRecord plugin, bool enable)
    {
        if (_plugins is null) return;
        if (enable)
        {
            var dialog = new PluginPermissionDialog(this, plugin.Manifest, inspectionOnly: false, installedRecord: plugin);
            if (dialog.ShowDialog() != true) return;
            await _plugins.Manager.ApproveAndEnableAsync(plugin.Id);
            await _plugins.SyncRuntimeAsync();
            SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusEnabled", plugin.Manifest.Name));
        }
        else
        {
            await _plugins.Manager.DisableAsync(plugin.Id);
            await _plugins.SyncRuntimeAsync();
            SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusDisabled", plugin.Manifest.Name));
        }
    }

    private async Task SyncPluginLibraryAsync(InstalledPluginRecord plugin)
    {
        if (_plugins is null) return;
        SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusSyncing", plugin.Manifest.Name));
        var report = await _plugins.SyncLibraryProviderAsync(plugin.Id, _exitCancellation.Token);
        await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
        SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusSynced", plugin.Manifest.Name, report.Added, report.Updated));
    }

    private async Task EditPluginSettingsAsync(InstalledPluginRecord plugin)
    {
        if (_plugins is null) return;
        var current = await _plugins.Manager.GetSettingsAsync(plugin.Id);
        var secretKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in plugin.Manifest.EffectiveContributions.SettingsSchema ?? [])
        {
            if (field.Type == "secret" && await _plugins.Manager.Secrets.HasSecretAsync(plugin.Id, field.Key))
                secretKeys.Add(field.Key);
        }

        var dialog = new PluginSettingsDialog(this, plugin.Manifest, current, secretKeys);
        if (dialog.ShowDialog() != true) return;

        await _plugins.Manager.SaveSettingsAsync(plugin.Id, dialog.SavedPlainSettings);
        foreach (var (key, value) in dialog.SecretUpdates)
            await _plugins.Manager.Secrets.SetSecretAsync(plugin.Id, key, value);

        if (plugin.IsEnabled && plugin.Manifest.Kind == PluginKind.DotNet)
            await _plugins.ReloadPluginAsync(plugin.Id);

        SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusSettingsSaved", plugin.Manifest.Name));
    }

    private async Task UninstallPluginAsync(InstalledPluginRecord plugin)
    {
        if (_plugins is null) return;
        var confirmed = DialogService.Confirm(
            this,
            LocalizationService.FormatKey("PluginsUninstallConfirm", plugin.Manifest.Name),
            LocalizationService.TranslateKey("PluginsUninstallTitle"),
            LocalizationService.TranslateKey("PluginsActionUninstall"),
            AppDialogKind.Warning);
        if (!confirmed) return;

        await _plugins.UninstallPluginAsync(plugin.Id);
        SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusUninstalled", plugin.Manifest.Name));
    }

    internal void InstallPluginPackage_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_plugins is null) return;
            var picker = new OpenFileDialog
            {
                Title = LocalizationService.TranslateKey("PluginsInstallPackageDialogTitle"),
                Filter = LocalizationService.TranslateKey("PluginsInstallPackageFilter")
            };
            if (picker.ShowDialog(this) != true) return;

            var installed = await _plugins.Manager.InstallPackageAsync(picker.FileName);
            SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusInstalledPackage", installed.Manifest.Name));
        }, "Plugins", SetPluginsStatus);
    }

    internal void InstallPluginFolder_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_plugins is null) return;
            var picker = new OpenFolderDialog { Title = LocalizationService.TranslateKey("PluginsInstallFolderDialogTitle") };
            if (picker.ShowDialog(this) != true) return;

            var installed = await _plugins.Manager.InstallFolderAsync(picker.FolderName);
            SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusInstalledFolder", installed.Manifest.Name));
        }, "Plugins", SetPluginsStatus);
    }

    internal void OpenPluginsFolder_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(() =>
        {
            var root = _plugins?.Manager.PluginsRoot ?? AppDataPaths.PluginsRoot;
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
            return Task.CompletedTask;
        }, "Plugins", SetPluginsStatus);
    }

    private async Task RetryFaultedPluginAsync(InstalledPluginRecord plugin)
    {
        if (_plugins is null) return;
        await _plugins.RetryFaultedPluginAsync(plugin.Id);
        SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusRetried", plugin.Manifest.Name));
        RenderDesktopPluginsPanel();
    }

    internal void PluginsExitSafeModeDisableSuspects_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_plugins is null) return;
            await _plugins.ExitSafeModeAsync(disableSuspectsFirst: true);
            SetPluginsStatus(LocalizationService.TranslateKey("PluginsStatusSafeModeExitedDisabled"));
            RenderDesktopPluginsPanel();
        }, "Plugins", SetPluginsStatus);
    }

    internal void PluginsExitSafeModeResumeAll_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_plugins is null) return;
            await _plugins.ExitSafeModeAsync(disableSuspectsFirst: false);
            SetPluginsStatus(LocalizationService.TranslateKey("PluginsStatusSafeModeExitedAll"));
            RenderDesktopPluginsPanel();
        }, "Plugins", SetPluginsStatus);
    }

    internal void ReloadPlugins_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_plugins is null) return;
            await _plugins.Manager.ReloadCatalogAsync();
            await _plugins.SyncRuntimeAsync();
            SetPluginsStatus(LocalizationService.FormatKey("PluginsStatusReloaded", _plugins.Manager.Plugins.Count));
        }, "Plugins", SetPluginsStatus);
    }
}
