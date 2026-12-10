using System.Diagnostics;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.PluginSdk;

namespace LaunchLess.Core.Services.Plugins;

public sealed record CoreCombinedPluginGameAction(
    string PluginId,
    string PluginName,
    string ActionId,
    string Label,
    bool IsDeclarative,
    Uri? DeclarativeUri = null,
    bool ConfirmBeforeRun = false);

public sealed record CorePluginEmulatorSystem(
    string Key,
    string DisplayName,
    string ShortName,
    string? Family = null,
    string? Requirement = null,
    string? GuideMarkdown = null);

public sealed record CorePluginEmulatorEntry(
    string PluginId,
    string PluginName,
    string Name,
    Uri DownloadPage,
    IReadOnlyList<CorePluginEmulatorSystem> Systems,
    string Kind,
    string? AccentColorHex,
    string? LogoUrl,
    string? ConsoleLogoPath,
    string? Instructions = null,
    string? Requirement = null,
    Uri? DocumentationPage = null,
    Uri? CompatibilityPage = null,
    IReadOnlyList<string>? Formats = null)
{
    public string SystemsLabel => string.Join(" · ", Systems.Select(system => system.ShortName));
    public string FormatsLabel => Formats is { Count: > 0 } ? string.Join(" ", Formats) : "";
    public string? SummaryHint => !string.IsNullOrWhiteSpace(Requirement)
        ? Requirement
        : !string.IsNullOrWhiteSpace(Instructions) ? Instructions : null;
}

public sealed record CorePluginEmulatorCatalog(
    string PluginId,
    string PluginName,
    string? SectionTitle,
    IReadOnlyList<CorePluginEmulatorSystem> Systems,
    IReadOnlyList<CorePluginEmulatorEntry> Emulators);

public sealed record CorePluginRomSource(string Key, string Label);

public sealed record CorePluginRomProvider(
    string PluginId,
    string PluginName,
    string Title,
    string? Description,
    IReadOnlyList<CorePluginEmulatorSystem> Systems,
    string? SourceLabel,
    IReadOnlyList<CorePluginRomSource> Sources,
    IReadOnlyList<string> QuickSuggestions);

public sealed record CorePluginRomEntry(
    string PluginId,
    string Id,
    string Title,
    string SystemKey,
    string SystemName,
    string FileName,
    string Details,
    string? ScreenshotUrl,
    Uri? SourceUri,
    string? DownloadToken,
    string? SourceName = null,
    string? Format = null,
    string? Region = null,
    string? SizeLabel = null,
    string? Description = null,
    bool CanDownload = true);

public sealed record CorePluginRomSearchPage(
    bool Succeeded,
    IReadOnlyList<CorePluginRomEntry> Items,
    int CurrentPage,
    int TotalPages,
    string? ErrorMessage = null);

/// <summary>
/// Cross-platform plugin runtime coordinator integrating the out-of-process <see cref="PluginHostClient"/>
/// and <see cref="PluginManagerService"/> across all 10 runtime plugin capabilities:
/// metadata, offers, achievements, friends, libraries, lifecycle hooks, game actions,
/// emulator catalogs, ROM catalogs/downloads, and crash/safe-mode handling.
/// </summary>
public sealed class CrossPlatformPluginRuntimeCoordinator : IAsyncDisposable
{
    private const long MaximumPluginRomBytes = 64L * 1024 * 1024;

    private readonly LibraryStore _store;
    private readonly string _profileDataRoot;
    private readonly PluginManagerService _manager;
    private readonly PluginHostClient _host;
    private readonly InAppNotificationCenter? _notifications;
    private readonly IShellIntegration? _shell;
    private readonly Action<string, string>? _onSafeModeNotification;
    private bool _disposed;

    public CrossPlatformPluginRuntimeCoordinator(
        LibraryStore store,
        string pluginsRoot,
        string profileDataRoot,
        string appVersion,
        ISecretProtector secretProtector,
        InAppNotificationCenter? notifications = null,
        IShellIntegration? shell = null,
        Action<string, string>? onSafeModeNotification = null,
        string? hostExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginsRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDataRoot);
        ArgumentNullException.ThrowIfNull(secretProtector);

        _store = store;
        _profileDataRoot = Path.GetFullPath(profileDataRoot);
        _notifications = notifications;
        _shell = shell;
        _onSafeModeNotification = onSafeModeNotification;
        _manager = new PluginManagerService(store, pluginsRoot, _profileDataRoot, secretProtector);
        _host = new PluginHostClient(_manager, store, _profileDataRoot, appVersion, notifications, hostExecutablePath);
        _manager.PluginsChanged += OnPluginsChanged;
        _host.HostCrashed += OnHostCrashed;
    }

    public PluginManagerService Manager => _manager;
    internal PluginHostClient Host => _host;
    public bool IsHostRunning => _host.IsRunning;
    public int? HostProcessId => _host.HostProcessId;
    public bool IsSafeModeActive => _manager.IsSafeModeActive;
    public bool HasCodeActionPlugins => _host.LoadedPlugins.Any(p => p.Interfaces.Contains("actions"));
    public bool HasEmulatorCatalogProviders => _host.LoadedPlugins.Any(p => p.Interfaces.Contains("emulation.directory"));
    public bool HasRomCatalogProviders => _host.LoadedPlugins.Any(p => p.Interfaces.Contains("emulation.roms"));

    public event Action? ProvidersChanged;
    public event Action<PluginHostCrashInfo>? HostCrashed;
    public event Action<string, string>? SafeModeNotificationRaised;

    public async Task InitializeAsync(bool forceNoPlugins = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _manager.InitializeAsync(forceNoPlugins, ct).ConfigureAwait(false);

        if (_manager.IsSafeModeActive)
        {
            const string title = "Modo seguro de plugins activo";
            const string body = "Se omitieron los plugins de código tras un cierre inesperado o inicio con --no-plugins.";
            _notifications?.Enqueue(new InAppNotification(
                "plugins:safe-mode",
                InAppNotificationKind.Warning,
                title,
                body), DateTimeOffset.UtcNow);
            NotifySafeMode(title, body);
        }
        else
        {
            await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);
        }

        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public void MarkStartupCompleted() => _manager.MarkStartupCompleted();

    public async Task SyncRuntimeAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);
        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public async Task ReloadPluginAsync(string pluginId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _host.ReloadPluginAsync(pluginId, ct).ConfigureAwait(false);
        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public async Task RetryFaultedPluginAsync(string pluginId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _manager.RetryFaultedPluginAsync(pluginId, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    public async Task UninstallPluginAsync(string pluginId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var wasDotNet = _manager.FindPlugin(pluginId)?.Manifest.Kind == PluginKind.DotNet;
        await _manager.DisableAsync(pluginId, ct).ConfigureAwait(false);
        if (wasDotNet)
            await _host.ForceReleasePluginAssembliesAsync(ct).ConfigureAwait(false);
        else
            await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);

        await _manager.CompleteUninstallFilesAndDataAsync(pluginId, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    public async Task ExitSafeModeAsync(bool disableSuspectsFirst, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _host.ResetCrashCounter();
        await _manager.ExitSafeModeAsync(disableSuspectsFirst, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    // 1. Metadata providers
    public IReadOnlyList<IGameMetadataProvider> GetMetadataProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("metadata"))
            .Select(p => (IGameMetadataProvider)new CorePluginMetadataProviderAdapter(p.PluginId, p.MetadataProviderName ?? p.PluginName, _host))
            .ToArray();

    // 2. Offers providers
    public IReadOnlyList<IGameOffersProvider> GetOffersProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("offers"))
            .Select(p => (IGameOffersProvider)new CorePluginOffersProviderAdapter(p.PluginId, p.OffersProviderName ?? p.PluginName, _host))
            .ToArray();

    // 3. Achievement providers
    public IReadOnlyList<ICorePluginAchievementProvider> GetAchievementProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("achievements"))
            .Select(p => (ICorePluginAchievementProvider)new CorePluginAchievementProviderAdapter(p.PluginId, p.AchievementProviderName ?? p.PluginName, _host))
            .ToArray();

    // 4. Friend sources
    public IReadOnlyList<ICorePluginFriendSource> GetFriendSources() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("friends"))
            .Select(p => (ICorePluginFriendSource)new CorePluginFriendSourceAdapter(p.PluginId, p.FriendProviderName ?? p.PluginName, _host))
            .ToArray();

    // 5. Library providers
    public IReadOnlyList<ConnectionProviderDefinition> GetLibraryProviderDefinitions() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("library"))
            .Where(p => _manager.FindPlugin(p.PluginId)?.Manifest.EffectivePermissions.AllowsCopyWrite == true)
            .Select(p => new ConnectionProviderDefinition(
                $"plugin:{p.PluginId}",
                p.LibraryProviderName ?? p.PluginName,
                "plugin",
                StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalLaunch | StorefrontCapability.LocalPlaytime))
            .ToArray();

    public bool HasLibraryProvider(string pluginId) =>
        _host.LoadedPlugins.Any(p => string.Equals(p.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) && p.Interfaces.Contains("library"))
        && _manager.FindPlugin(pluginId)?.Manifest.EffectivePermissions.AllowsCopyWrite == true;

    public async Task<PluginLibraryImportReport> SyncLibraryProviderAsync(string pluginId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = _manager.FindPlugin(pluginId)
            ?? throw new InvalidOperationException("El plugin no está instalado.");
        if (!record.IsEnabled)
            throw new InvalidOperationException("Activa el plugin antes de sincronizar su biblioteca.");
        if (!record.Manifest.EffectivePermissions.AllowsCopyWrite)
            throw new UnauthorizedAccessException("El plugin no tiene permiso de escritura de copias (writeCopies).");

        var snapshot = await _host.InvokePluginAsync<PluginLibrarySnapshot>(
            pluginId, "library.read", null, isProviderCall: true, ct).ConfigureAwait(false);
        if (snapshot is null)
            throw new InvalidOperationException("El plugin no devolvió datos de biblioteca.");

        return await _store.ImportPluginLibraryAsync(pluginId, snapshot, ct).ConfigureAwait(false);
    }

    // 6. Game lifecycle hooks
    public Task NotifyGameLaunchingAsync(GameLaunchSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return NotifyGameLaunchingAsync(
            snapshot.LaunchId,
            snapshot.GameId,
            snapshot.GameCopyId,
            snapshot.GameTitle,
            snapshot.Store,
            snapshot.Process?.ExecutablePath,
            snapshot.Process?.ProcessId,
            snapshot.UpdatedAtUtc,
            ct);
    }

    public Task NotifyGameLaunchingAsync(
        string launchId,
        long gameId,
        long gameCopyId,
        string gameTitle,
        string? store,
        string? executablePath,
        int? processId,
        DateTimeOffset? occurredAtUtc = null,
        CancellationToken ct = default)
    {
        if (_disposed || !_host.IsRunning) return Task.CompletedTask;
        var evt = new PluginGameEvent(
            launchId,
            gameId,
            gameCopyId,
            gameTitle,
            store,
            executablePath,
            processId,
            occurredAtUtc ?? DateTimeOffset.UtcNow);
        return DispatchLifecycleAsync("lifecycle.launching", "preLaunch", evt, ct);
    }

    public Task NotifyGameObservedAsync(GameLaunchSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return NotifyGameObservedAsync(
            snapshot.LaunchId,
            snapshot.GameId,
            snapshot.GameCopyId,
            snapshot.GameTitle,
            snapshot.Store,
            snapshot.Process?.ExecutablePath,
            snapshot.Process?.ProcessId,
            snapshot.UpdatedAtUtc,
            ct);
    }

    public Task NotifyGameObservedAsync(
        string launchId,
        long gameId,
        long gameCopyId,
        string gameTitle,
        string? store,
        string? executablePath,
        int? processId,
        DateTimeOffset? occurredAtUtc = null,
        CancellationToken ct = default)
    {
        if (_disposed || !_host.IsRunning) return Task.CompletedTask;
        var evt = new PluginGameEvent(
            launchId,
            gameId,
            gameCopyId,
            gameTitle,
            store,
            executablePath,
            processId,
            occurredAtUtc ?? DateTimeOffset.UtcNow);
        return DispatchLifecycleAsync("lifecycle.observed", "observe", evt, ct);
    }

    public Task NotifyGameSessionCompletedAsync(GameSessionSummary summary, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (_disposed || !_host.IsRunning) return Task.CompletedTask;
        var evt = new PluginSessionCompletedEvent(
            summary.LaunchId,
            summary.GameId,
            summary.GameTitle,
            summary.DurationSeconds,
            summary.TotalPlaytimeSeconds,
            summary.Persisted,
            DateTimeOffset.UtcNow);
        return DispatchLifecycleAsync("lifecycle.sessionCompleted", "postSession", evt, ct);
    }

    // 7. Declarative + code Game Actions
    public async Task<IReadOnlyList<CoreCombinedPluginGameAction>> GetGameActionsAsync(Game game, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var results = new List<CoreCombinedPluginGameAction>();
        foreach (var decl in _manager.GetDeclarativeGameActions(game))
        {
            results.Add(new CoreCombinedPluginGameAction(
                decl.PluginId,
                decl.PluginName,
                decl.ActionId,
                decl.Label,
                IsDeclarative: true,
                DeclarativeUri: decl.TargetUri));
        }

        var gameDto = PluginHostClient.ToPluginGameInfo(game);
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("actions")))
        {
            var actions = await _host.InvokePluginAsync<PluginGameAction[]>(
                loaded.PluginId, "actions.list", gameDto, isProviderCall: false, ct).ConfigureAwait(false);
            if (actions is null) continue;
            foreach (var act in actions)
            {
                if (string.IsNullOrWhiteSpace(act.ActionId) || string.IsNullOrWhiteSpace(act.Label)) continue;
                results.Add(new CoreCombinedPluginGameAction(
                    loaded.PluginId,
                    loaded.PluginName,
                    act.ActionId,
                    act.Label,
                    IsDeclarative: false,
                    ConfirmBeforeRun: act.ConfirmBeforeRun));
            }
        }

        return results;
    }

    public async Task<PluginActionResult> ExecuteGameActionAsync(
        CoreCombinedPluginGameAction action,
        Game game,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(game);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (action.IsDeclarative)
        {
            if (action.DeclarativeUri is null || action.DeclarativeUri.Scheme != Uri.UriSchemeHttps)
                return new PluginActionResult(false, "La acción declarativa no tiene una URL HTTPS válida.");
            await OpenHttpsUriAsync(action.DeclarativeUri, ct).ConfigureAwait(false);
            return new PluginActionResult(true, null, action.DeclarativeUri.AbsoluteUri);
        }

        var result = await _host.InvokePluginAsync<PluginActionResult>(
            action.PluginId,
            "actions.execute",
            new { actionId = action.ActionId, game = PluginHostClient.ToPluginGameInfo(game) },
            isProviderCall: false,
            ct).ConfigureAwait(false);

        if (result is { Succeeded: true, OpenUrl: { Length: > 0 } url }
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps)
        {
            await OpenHttpsUriAsync(uri, ct).ConfigureAwait(false);
        }

        return result ?? new PluginActionResult(false, "El plugin no devolvió respuesta.");
    }

    // 8. Emulator catalog providers
    public async Task<IReadOnlyList<CorePluginEmulatorCatalog>> GetEmulatorCatalogsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var results = new List<CorePluginEmulatorCatalog>();
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("emulation.directory")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.IsEnabled) continue;

            var raw = await _host.InvokePluginAsync<PluginEmulatorCatalog>(
                loaded.PluginId, "emulation.catalog", null, isProviderCall: true, ct).ConfigureAwait(false);
            if (raw is null || raw.Emulators is null || raw.Emulators.Count == 0) continue;

            var systems = (raw.Systems ?? [])
                .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Key) && !string.IsNullOrWhiteSpace(s.DisplayName))
                .DistinctBy(s => s.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(s => new CorePluginEmulatorSystem(
                    s.Key.Trim().ToLowerInvariant(),
                    s.DisplayName.Trim(),
                    string.IsNullOrWhiteSpace(s.ShortName) ? s.DisplayName.Trim() : s.ShortName.Trim(),
                    string.IsNullOrWhiteSpace(s.Family) ? null : s.Family.Trim(),
                    string.IsNullOrWhiteSpace(s.Requirement) ? null : s.Requirement.Trim(),
                    string.IsNullOrWhiteSpace(s.GuideMarkdown) ? null : s.GuideMarkdown.Trim()))
                .ToArray();
            var systemsByKey = systems.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

            var entries = new List<CorePluginEmulatorEntry>();
            foreach (var emu in raw.Emulators)
            {
                if (emu is null || string.IsNullOrWhiteSpace(emu.Name)) continue;
                if (!TryParseHttpsUri(emu.DownloadUrl, out var downloadUri)) continue;

                var mappedSystems = (emu.SystemKeys ?? [])
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .Select(k => systemsByKey.GetValueOrDefault(k.Trim()))
                    .OfType<CorePluginEmulatorSystem>()
                    .ToArray();
                if (mappedSystems.Length == 0) continue;

                var logoUrl = TryParseHttpsUri(emu.LogoUrl, out var logoUri) ? logoUri.AbsoluteUri : null;
                var docUri = TryParseHttpsUri(emu.DocumentationUrl, out var parsedDoc) ? parsedDoc : null;
                var compatUri = TryParseHttpsUri(emu.CompatibilityUrl, out var parsedCompat) ? parsedCompat : null;

                string? consoleLogoPath = null;
                if (!string.IsNullOrWhiteSpace(emu.ConsoleLogoRelativePath))
                {
                    var candidatePath = PluginManifestValidator.ResolveContainedPath(
                        record.InstallDirectory, emu.ConsoleLogoRelativePath);
                    if (candidatePath is not null && File.Exists(candidatePath))
                        consoleLogoPath = candidatePath;
                }

                var kind = emu.Kind is "CoreFrontend" or "Experimental" or "ExperimentalCompatibilityLayer"
                    ? emu.Kind
                    : "Standalone";

                var formats = (emu.Formats ?? [])
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(f => f.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                entries.Add(new CorePluginEmulatorEntry(
                    loaded.PluginId,
                    loaded.EmulatorCatalogProviderName ?? loaded.PluginName,
                    emu.Name.Trim(),
                    downloadUri,
                    mappedSystems,
                    kind,
                    emu.AccentColorHex,
                    logoUrl,
                    consoleLogoPath,
                    string.IsNullOrWhiteSpace(emu.Instructions) ? null : emu.Instructions.Trim(),
                    string.IsNullOrWhiteSpace(emu.Requirement) ? null : emu.Requirement.Trim(),
                    docUri,
                    compatUri,
                    formats.Length == 0 ? null : formats));
            }

            if (entries.Count > 0)
            {
                results.Add(new CorePluginEmulatorCatalog(
                    loaded.PluginId,
                    loaded.EmulatorCatalogProviderName ?? loaded.PluginName,
                    string.IsNullOrWhiteSpace(raw.SectionTitle) ? null : raw.SectionTitle.Trim(),
                    systems,
                    entries));
            }
        }

        return results;
    }

    // 9. ROM catalog & download providers
    public Task<IReadOnlyList<CorePluginRomProvider>> GetRomCatalogProvidersAsync(CancellationToken ct = default) =>
        GetRomCatalogsAsync(ct);

    public async Task<IReadOnlyList<CorePluginRomProvider>> GetRomCatalogsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var results = new List<CorePluginRomProvider>();
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("emulation.roms")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.IsEnabled) continue;

            var info = await _host.InvokePluginAsync<PluginRomCatalogInfo>(
                loaded.PluginId, "roms.info", null, isProviderCall: true, ct).ConfigureAwait(false);
            if (info is null) continue;

            var systems = (info.Systems ?? [])
                .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Key) && !string.IsNullOrWhiteSpace(s.DisplayName))
                .DistinctBy(s => s.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(s => new CorePluginEmulatorSystem(
                    s.Key.Trim().ToLowerInvariant(),
                    s.DisplayName.Trim(),
                    string.IsNullOrWhiteSpace(s.ShortName) ? s.DisplayName.Trim() : s.ShortName.Trim()))
                .ToArray();

            var sources = (info.Sources ?? [])
                .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Key) && !string.IsNullOrWhiteSpace(s.Label))
                .DistinctBy(s => s.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(s => new CorePluginRomSource(s.Key.Trim(), s.Label.Trim()))
                .ToArray();

            var suggestions = (info.QuickSuggestions ?? [])
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToArray();

            results.Add(new CorePluginRomProvider(
                loaded.PluginId,
                loaded.RomCatalogProviderName ?? loaded.PluginName,
                string.IsNullOrWhiteSpace(info.Title) ? (loaded.RomCatalogProviderName ?? loaded.PluginName) : info.Title.Trim(),
                string.IsNullOrWhiteSpace(info.Description) ? null : info.Description.Trim(),
                systems,
                string.IsNullOrWhiteSpace(info.SourceLabel) ? null : info.SourceLabel.Trim(),
                sources,
                suggestions));
        }

        return results;
    }

    public async Task<CorePluginRomSearchPage> SearchRomsAsync(
        string pluginId,
        string query,
        string? systemKey,
        int page,
        string? sourceKey = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var raw = await _host.InvokePluginAsync<PluginRomSearchPage>(
            pluginId,
            "roms.search",
            new PluginRomSearchQuery(
                query ?? "",
                string.IsNullOrWhiteSpace(systemKey) ? null : systemKey.Trim(),
                Math.Max(1, page),
                string.IsNullOrWhiteSpace(sourceKey) ? null : sourceKey.Trim()),
            isProviderCall: true,
            ct).ConfigureAwait(false);

        if (raw is null || !raw.Succeeded)
        {
            return new CorePluginRomSearchPage(
                false,
                [],
                1,
                1,
                raw?.ErrorMessage ?? LocalizationService.TranslateKey("DesktopPluginRomSearchFailed"));
        }

        var items = new List<CorePluginRomEntry>();
        foreach (var entry in raw.Items ?? [])
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Title)
                || string.IsNullOrWhiteSpace(entry.SystemKey))
                continue;

            var canDownload = entry.CanDownload;
            var safeFileName = string.IsNullOrWhiteSpace(entry.FileName) ? "" : Path.GetFileName(entry.FileName.Trim());
            if (canDownload)
            {
                if (string.IsNullOrWhiteSpace(safeFileName)
                    || safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || string.IsNullOrWhiteSpace(Path.GetExtension(safeFileName)))
                    continue;
            }

            var screenshotUrl = TryParseHttpsUri(entry.ScreenshotUrl, out var shotUri) ? shotUri.AbsoluteUri : null;
            var sourceUri = TryParseHttpsUri(entry.SourceUrl, out var srcUri) ? srcUri : null;
            if (!canDownload && sourceUri is null)
                continue;

            var details = !string.IsNullOrWhiteSpace(entry.Details)
                ? entry.Details.Trim()
                : string.Join(" · ", new[] { entry.SystemName, entry.SourceName, entry.Format, entry.Region, entry.SizeLabel, entry.Developer, entry.License }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));

            items.Add(new CorePluginRomEntry(
                pluginId,
                entry.Id.Trim(),
                entry.Title.Trim(),
                entry.SystemKey.Trim().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(entry.SystemName) ? entry.SystemKey.Trim() : entry.SystemName.Trim(),
                safeFileName,
                details,
                screenshotUrl,
                sourceUri,
                entry.DownloadToken,
                string.IsNullOrWhiteSpace(entry.SourceName) ? null : entry.SourceName.Trim(),
                string.IsNullOrWhiteSpace(entry.Format) ? null : entry.Format.Trim(),
                string.IsNullOrWhiteSpace(entry.Region) ? null : entry.Region.Trim(),
                string.IsNullOrWhiteSpace(entry.SizeLabel) ? null : entry.SizeLabel.Trim(),
                string.IsNullOrWhiteSpace(entry.Description) ? null : entry.Description.Trim(),
                canDownload));
        }

        return new CorePluginRomSearchPage(
            true,
            items,
            Math.Max(1, raw.CurrentPage),
            Math.Max(1, raw.TotalPages));
    }

    public async Task DownloadRomAsync(
        CorePluginRomEntry entry,
        string destinationPath,
        bool overwrite,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ObjectDisposedException.ThrowIf(_disposed, this);

        destinationPath = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destinationPath), Path.GetExtension(entry.FileName), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomWrongExtension"));
        if (!overwrite && File.Exists(destinationPath))
            throw new IOException(LocalizationService.TranslateKey("DesktopPluginRomFileExists"));

        var result = await _host.InvokePluginAsync<PluginRomDownloadResult>(
            entry.PluginId,
            "roms.download",
            new PluginRomDownloadRequest(entry.Id, entry.FileName, entry.DownloadToken),
            isProviderCall: true,
            ct,
            timeoutOverride: TimeSpan.FromSeconds(60)).ConfigureAwait(false);

        if (result is null || !result.Succeeded || string.IsNullOrWhiteSpace(result.StagedRelativePath))
            throw new IOException(result?.ErrorMessage ?? LocalizationService.TranslateKey("DesktopPluginRomDownloadFailed"));

        var dataRoot = AppDataPaths.PluginDataRootFor(_profileDataRoot, entry.PluginId);
        var stagedPath = PluginManifestValidator.ResolveContainedPath(dataRoot, result.StagedRelativePath);
        if (stagedPath is null
            || !File.Exists(stagedPath)
            || (File.GetAttributes(stagedPath) & FileAttributes.ReparsePoint) != 0
            || new FileInfo(stagedPath).LinkTarget is not null)
        {
            throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomInvalidFile"));
        }

        try
        {
            var info = new FileInfo(stagedPath);
            if (info.Length is <= 0 or > MaximumPluginRomBytes)
                throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomInvalidFile"));

            ct.ThrowIfCancellationRequested();
            var targetDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
                Directory.CreateDirectory(targetDir);

            File.Move(stagedPath, destinationPath, overwrite);
        }
        finally
        {
            try
            {
                if (File.Exists(stagedPath)) File.Delete(stagedPath);
            }
            catch (Exception cleanupError)
            {
                AppDiagnosticsLog.Warning("Plugins", "Failed cleaning staged plugin ROM", cleanupError);
            }
        }
    }

    // 10. HostCrashed forwarding and safe-mode notification callback
    private void OnHostCrashed(PluginHostCrashInfo info)
    {
        var title = LocalizationService.TranslateKey(info.CircuitBreakerTripped
            ? "PluginsHostSafeModeNotifTitle"
            : "PluginsHostRecoveredNotifTitle");
        var body = info.CircuitBreakerTripped
            ? LocalizationService.TranslateKey("PluginsHostSafeModeNotifBody")
            : !string.IsNullOrWhiteSpace(info.InFlightPluginId)
                ? LocalizationService.FormatKey("PluginsHostRecoveredInFlightBody", info.InFlightPluginId)
                : LocalizationService.TranslateKey("PluginsHostRecoveredGenericBody");

        _notifications?.Enqueue(new InAppNotification(
            $"plugins:host-crash:{DateTimeOffset.UtcNow.Ticks}",
            InAppNotificationKind.Warning,
            title,
            body), DateTimeOffset.UtcNow);

        if (info.CircuitBreakerTripped)
            NotifySafeMode(title, body);

        HostCrashed?.Invoke(info);
        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    private void NotifySafeMode(string title, string body)
    {
        try { _onSafeModeNotification?.Invoke(title, body); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Safe-mode notification callback failed", error); }

        try { SafeModeNotificationRaised?.Invoke(title, body); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "SafeModeNotificationRaised handler failed", error); }
    }

    private async Task DispatchLifecycleAsync(string method, string requiredHook, object payload, CancellationToken ct)
    {
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("lifecycle")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.Manifest.EffectivePermissions.LaunchHooks.Contains(requiredHook, StringComparer.Ordinal))
                continue;
            await _host.InvokeVoidPluginAsync(loaded.PluginId, method, payload, ct).ConfigureAwait(false);
        }
    }

    private async Task OpenHttpsUriAsync(Uri uri, CancellationToken ct)
    {
        if (_shell is not null)
        {
            await _shell.OpenPathOrUriAsync(uri.AbsoluteUri, ct).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            Process.Start(new ProcessStartInfo("xdg-open", uri.AbsoluteUri) { UseShellExecute = false });
        }
        else
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private void OnPluginsChanged()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try { await SyncRuntimeAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Failed syncing plugin host after catalog change", error); }
        });
    }

    private static bool TryParseHttpsUri(string? value, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _manager.PluginsChanged -= OnPluginsChanged;
        _host.HostCrashed -= OnHostCrashed;
        await _host.DisposeAsync().ConfigureAwait(false);
    }
}
