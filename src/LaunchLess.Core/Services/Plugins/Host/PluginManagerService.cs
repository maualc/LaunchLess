using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Core.Platform;
using System.Text;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed class PluginManagerService
{
    public const int QuarantineFailureThreshold = 3;

    private readonly LibraryStore _store;
    private readonly PluginPackageInstaller _installer;
    private readonly PluginSecretStore _secrets;
    private readonly PluginStartupSentinel _sentinel;
    private readonly string _profileDataRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<InstalledPluginRecord> _plugins = [];
    private DeclarativePluginContributionsSnapshot _declarative = new([], [], [], new Dictionary<string, IReadOnlyDictionary<string, string>>(), []);

    public PluginManagerService(
        LibraryStore store,
        string pluginsRoot,
        string profileDataRoot,
        ISecretProtector protector)
    {
        _store = store;
        _profileDataRoot = Path.GetFullPath(profileDataRoot);
        _installer = new PluginPackageInstaller(pluginsRoot);
        _secrets = new PluginSecretStore(AppDataPaths.PluginSecretsRootFor(_profileDataRoot), protector);
        _sentinel = new PluginStartupSentinel(AppDataPaths.MachineRuntimeFor(_profileDataRoot));
    }

    public string PluginsRoot => _installer.PluginsRoot;
    public bool IsSafeModeActive => _sentinel.SafeModeTriggered;
    public IReadOnlyList<string> SafeModeSuspectPluginIds => _sentinel.PreviousActivePluginIds;
    public IReadOnlyList<InstalledPluginRecord> Plugins => _plugins;
    public PluginSecretStore Secrets => _secrets;
    internal DeclarativePluginContributionsSnapshot DeclarativeContributions => _declarative;

    public event Action? PluginsChanged;

    public async Task InitializeAsync(bool forceNoPlugins = false, CancellationToken ct = default)
    {
        await ReloadCatalogCoreAsync(raiseChanged: false, ct).ConfigureAwait(false);
        var activeCodeIds = _plugins
            .Where(p => p.IsEnabled && p.Manifest.Kind == PluginKind.DotNet)
            .Select(p => p.Id)
            .ToArray();
        _sentinel.CheckPreviousCrashAndArm(activeCodeIds, forceNoPlugins);
        ApplyDeclarativeContributions();
        AppDiagnosticsLog.PluginSummaryProvider = BuildDiagnosticSummary;
    }

    public void MarkStartupCompleted() => _sentinel.Clear();

    public Task<IReadOnlyList<InstalledPluginRecord>> ReloadCatalogAsync(CancellationToken ct = default) =>
        ReloadCatalogCoreAsync(raiseChanged: true, ct);

    private async Task<IReadOnlyList<InstalledPluginRecord>> ReloadCatalogCoreAsync(bool raiseChanged, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }

        if (raiseChanged) PluginsChanged?.Invoke();
        return _plugins;
    }

    private async Task ReloadCatalogUnsafeAsync(CancellationToken ct)
    {
        var storedStates = (await _store.GetPluginStatesAsync(ct).ConfigureAwait(false))
            .ToDictionary(s => s.PluginId, StringComparer.OrdinalIgnoreCase);

        var discovered = new List<InstalledPluginRecord>();
        if (Directory.Exists(_installer.PluginsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(_installer.PluginsRoot))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.')) continue;
                var manifestPath = Path.Combine(dir, PluginManifestValidator.ManifestFileName);
                if (!File.Exists(manifestPath)) continue;

                try
                {
                    var json = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct).ConfigureAwait(false);
                    var validation = PluginManifestValidator.ParseAndValidate(json, dir);
                    if (!validation.IsValid || validation.Manifest is null)
                    {
                        AppDiagnosticsLog.Warning("Plugins", $"Ignored invalid plugin in '{name}': {validation.ErrorMessage}");
                        continue;
                    }

                    var manifest = validation.Manifest;
                    storedStates.TryGetValue(manifest.Id, out var state);

                    // Detect permission escalation on upgrade: pause and require re-approval.
                    if (state is not null && state.IsEnabled)
                    {
                        var currentFingerprint = PluginManifestValidator.SerializePermissionsFingerprint(manifest.EffectivePermissions, manifest.Kind);
                        if (!string.Equals(state.GrantedPermissionsJson, currentFingerprint, StringComparison.Ordinal))
                        {
                            state = state with
                            {
                                IsEnabled = false,
                                InstalledVersion = manifest.Version,
                                HealthState = PluginHealthState.NeedsApproval,
                                LastError = "La nueva versión solicita permisos diferentes y requiere tu aprobación.",
                                UpdatedAtUtc = DateTimeOffset.UtcNow
                            };
                            await _store.SavePluginStateAsync(state, ct).ConfigureAwait(false);
                        }
                    }

                    var hash = PluginPackageInstaller.ComputeDirectoryManifestHash(dir);
                    discovered.Add(new InstalledPluginRecord(
                        manifest,
                        dir,
                        hash,
                        state,
                        validation.IsApiCompatible,
                        validation.ErrorMessage));
                }
                catch (Exception error)
                {
                    AppDiagnosticsLog.Warning("Plugins", $"Failed reading plugin directory '{name}'", error);
                }
            }
        }

        _plugins = discovered
            .OrderBy(p => p.Manifest.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        ApplyDeclarativeContributions();
    }

    public async Task<InstalledPluginRecord> InstallPackageAsync(string packagePath, CancellationToken ct = default)
    {
        var outcome = await _installer.InstallFromPackageAsync(packagePath, ct).ConfigureAwait(false);
        return await RegisterInstalledOutcomeAsync(outcome, ct).ConfigureAwait(false);
    }

    public async Task<InstalledPluginRecord> InstallFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var outcome = await _installer.InstallFromFolderAsync(folderPath, ct).ConfigureAwait(false);
        return await RegisterInstalledOutcomeAsync(outcome, ct).ConfigureAwait(false);
    }

    public async Task ApproveAndEnableAsync(string pluginId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plugin = FindPlugin(pluginId) ?? throw new InvalidOperationException("El plugin ya no está instalado.");
            if (!plugin.IsCompatible)
                throw new InvalidOperationException(plugin.CompatibilityError ?? "Este plugin no es compatible con esta versión de LaunchLess.");

            var fingerprint = PluginManifestValidator.SerializePermissionsFingerprint(plugin.Manifest.EffectivePermissions, plugin.Manifest.Kind);
            var next = new StoredPluginState(
                plugin.Id,
                IsEnabled: true,
                InstalledVersion: plugin.Manifest.Version,
                GrantedPermissionsJson: fingerprint,
                HealthState: PluginHealthState.Ready,
                ConsecutiveFailures: 0,
                LastError: null,
                UpdatedAtUtc: DateTimeOffset.UtcNow);
            await _store.SavePluginStateAsync(next, ct).ConfigureAwait(false);
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        PluginsChanged?.Invoke();
    }

    public async Task DisableAsync(string pluginId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await _store.GetPluginStateAsync(pluginId, ct).ConfigureAwait(false);
            var next = existing is null
                ? new StoredPluginState(pluginId, false, "", "{}", PluginHealthState.Disabled, 0, null, DateTimeOffset.UtcNow)
                : existing with { IsEnabled = false, HealthState = PluginHealthState.Disabled, UpdatedAtUtc = DateTimeOffset.UtcNow };
            await _store.SavePluginStateAsync(next, ct).ConfigureAwait(false);
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        PluginsChanged?.Invoke();
    }

    public async Task RetryFaultedPluginAsync(string pluginId, CancellationToken ct = default)
    {
        var changed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plugin = FindPlugin(pluginId) ?? throw new InvalidOperationException("El plugin ya no está instalado.");
            if (!plugin.IsCompatible)
                throw new InvalidOperationException(plugin.CompatibilityError ?? "Este plugin no es compatible con esta versión de LaunchLess.");

            var existing = await _store.GetPluginStateAsync(pluginId, ct).ConfigureAwait(false);
            if (existing is null || existing.HealthState != PluginHealthState.Faulted) return;

            // Clear the Faulted gate so the host attempts loading again, while keeping ConsecutiveFailures
            // intact until an actual runtime call succeeds (preventing infinite fault resets).
            var next = existing with
            {
                IsEnabled = true,
                HealthState = PluginHealthState.Ready,
                LastError = null,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await _store.SavePluginStateAsync(next, ct).ConfigureAwait(false);
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _gate.Release(); }
        if (changed) PluginsChanged?.Invoke();
    }

    public void TriggerInSessionSafeMode(IReadOnlyList<string> suspectPluginIds)
    {
        _sentinel.EnterInSessionSafeMode(suspectPluginIds);
        ApplyDeclarativeContributions();
        PluginsChanged?.Invoke();
    }

    public async Task ExitSafeModeAsync(bool disableSuspectsFirst = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disableSuspectsFirst && _sentinel.PreviousActivePluginIds.Count > 0)
            {
                foreach (var suspectId in _sentinel.PreviousActivePluginIds.ToArray())
                {
                    var existing = await _store.GetPluginStateAsync(suspectId, ct).ConfigureAwait(false);
                    if (existing is { IsEnabled: true })
                    {
                        var disabled = existing with
                        {
                            IsEnabled = false,
                            HealthState = PluginHealthState.Disabled,
                            UpdatedAtUtc = DateTimeOffset.UtcNow
                        };
                        await _store.SavePluginStateAsync(disabled, ct).ConfigureAwait(false);
                    }
                }
            }

            _sentinel.ResetSafeMode();
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        PluginsChanged?.Invoke();
    }

    public async Task UninstallAsync(string pluginId, CancellationToken ct = default)
    {
        await DisableAsync(pluginId, ct).ConfigureAwait(false);
        await CompleteUninstallFilesAndDataAsync(pluginId, ct).ConfigureAwait(false);
    }

    internal async Task CompleteUninstallFilesAndDataAsync(string pluginId, CancellationToken ct = default)
    {
        await _secrets.RemoveAllForPluginAsync(pluginId, ct).ConfigureAwait(false);
        await _store.DeletePluginDataAsync(pluginId, ct).ConfigureAwait(false);
        _installer.Uninstall(pluginId);
        var dataDir = PluginManifestValidator.ResolveContainedPath(Path.Combine(_profileDataRoot, "PluginData"), pluginId);
        if (dataDir is not null && Directory.Exists(dataDir))
        {
            try { Directory.Delete(dataDir, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("Plugins", $"Failed removing plugin data directory for {pluginId}", error);
            }
        }
        await ReloadCatalogAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordRuntimeSuccessAsync(string pluginId, CancellationToken ct = default)
    {
        var changed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _store.GetPluginStateAsync(pluginId, ct).ConfigureAwait(false);
            if (current is null || !current.IsEnabled
                || (current.ConsecutiveFailures == 0 && current.HealthState == PluginHealthState.Ready))
                return;
            var next = current with
            {
                HealthState = PluginHealthState.Ready,
                ConsecutiveFailures = 0,
                LastError = null,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await _store.SavePluginStateAsync(next, ct).ConfigureAwait(false);
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _gate.Release(); }
        if (changed) PluginsChanged?.Invoke();
    }

    public async Task RecordRuntimeFailureAsync(string pluginId, string errorMessage, bool fatal = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await _store.GetPluginStateAsync(pluginId, ct).ConfigureAwait(false);
            var failures = (existing?.ConsecutiveFailures ?? 0) + (fatal ? QuarantineFailureThreshold : 1);
            var quarantined = failures >= QuarantineFailureThreshold;
            var next = new StoredPluginState(
                pluginId,
                IsEnabled: !quarantined && (existing?.IsEnabled ?? false),
                InstalledVersion: existing?.InstalledVersion ?? "",
                GrantedPermissionsJson: existing?.GrantedPermissionsJson ?? "{}",
                HealthState: quarantined ? PluginHealthState.Quarantined : PluginHealthState.Faulted,
                ConsecutiveFailures: failures,
                LastError: AppDiagnosticsLog.Sanitize(errorMessage),
                UpdatedAtUtc: DateTimeOffset.UtcNow);
            await _store.SavePluginStateAsync(next, ct).ConfigureAwait(false);
            AppDiagnosticsLog.Error("Plugins", $"Plugin '{pluginId}' failure ({failures}/{QuarantineFailureThreshold}): {errorMessage}");
            await ReloadCatalogUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        PluginsChanged?.Invoke();
    }

    public Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(string pluginId, CancellationToken ct = default) =>
        _store.GetPluginSettingsAsync(pluginId, ct);

    public Task SaveSettingsAsync(string pluginId, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) =>
        _store.SavePluginSettingsAsync(pluginId, settings, ct);

    public InstalledPluginRecord? FindPlugin(string pluginId) =>
        _plugins.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<ResolvedPluginGameAction> GetDeclarativeGameActions(Game game) =>
        PluginDeclarativeLoader.ResolveGameActions(game, _declarative.GameActions);

    private async Task<InstalledPluginRecord> RegisterInstalledOutcomeAsync(PluginInstallOutcome outcome, CancellationToken ct)
    {
        var existing = await _store.GetPluginStateAsync(outcome.Manifest.Id, ct).ConfigureAwait(false);
        var fingerprint = PluginManifestValidator.SerializePermissionsFingerprint(outcome.Manifest.EffectivePermissions, outcome.Manifest.Kind);
        var keepEnabled = outcome.WasUpgrade && existing?.IsEnabled == true
            && string.Equals(existing.GrantedPermissionsJson, fingerprint, StringComparison.Ordinal);

        var preservedGranted = keepEnabled || (outcome.WasUpgrade && existing is not null)
            ? existing!.GrantedPermissionsJson
            : "{}";

        var nextState = new StoredPluginState(
            outcome.Manifest.Id,
            IsEnabled: keepEnabled,
            InstalledVersion: outcome.Manifest.Version,
            GrantedPermissionsJson: preservedGranted,
            HealthState: keepEnabled ? PluginHealthState.Ready : (outcome.WasUpgrade && existing?.IsEnabled == true ? PluginHealthState.NeedsApproval : PluginHealthState.Disabled),
            ConsecutiveFailures: 0,
            LastError: null,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        await _store.SavePluginStateAsync(nextState, ct).ConfigureAwait(false);
        await ReloadCatalogAsync(ct).ConfigureAwait(false);
        return FindPlugin(outcome.Manifest.Id)
            ?? throw new InvalidOperationException("El plugin instalado no pudo cargarse en el catálogo.");
    }

    private void ApplyDeclarativeContributions()
    {
        var enabled = _plugins.Where(p => p.IsEnabled).ToArray();
        _declarative = PluginDeclarativeLoader.LoadEnabled(enabled);

        AppearanceThemeCatalog.SetPluginThemes(_declarative.Themes);
        NewsFeedCatalog.SetPluginSources(_declarative.NewsFeeds);
        EmulationSystemCatalog.SetPluginSystems(_declarative.EmulationSystems);
        LocalizationService.SetPluginTranslations(_declarative.Localizations);
    }

    private IReadOnlyList<string> BuildDiagnosticSummary() =>
        _plugins.Select(p => $"{p.Id} v{p.Manifest.Version} ({p.Manifest.Kind}, api {p.Manifest.ApiVersion}, {p.EffectiveHealth})").ToArray();
}
