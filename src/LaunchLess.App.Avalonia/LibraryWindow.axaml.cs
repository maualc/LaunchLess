using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed partial class LibraryWindow : Window
{
    private readonly LinuxGameLauncher _launcher = new();
    private readonly LinuxActivationRequest _startupRequest;
    private readonly CancellationTokenSource _closing = new();
    private readonly ListBox _gamesView;
    private readonly Button _play;
    private readonly TextBlock _status;
    private readonly ConsoleSearchPanel _consoleSearch;
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private SdlGamepadNavigation? _gamepad;
    private LinuxLibrarySession? _session;
    private LinuxGameCompatibility? _compatibility;
    private LinuxEmulatorDiscovery? _emulators;
    private LinuxSecretProtector? _secrets;
    private XdgPlatformPaths? _paths;
    private LinuxDownloadQueue? _downloads;
    internal AvaloniaCoreServices? _coreServices;
    private LinuxGameSession? _gameSession;
    private string? _activeLaunchId;
    private CompatibilityWindow? _compatibilityDialog;
    private QuickMenuWindow? _quickMenu;
    private VideoWindow? _videoDialog;
    private SaveBackupWindow? _saveBackupDialog;
    private CloudSaveWindow? _cloudSaveDialog;
    private ProfileWindow? _profileDialog;
    private UpdateWindow? _updateDialog;
    private InstallGameWindow? _installDialog;
    private GameEditorWindow? _gameEditor;
    private StoreConnectionWindow? _storeDialog;
    private LibraryEntry[] _entries = [];
    private bool _busy;
    private bool _closed;
    private bool _finishingBeforeClose;
    private bool _pendingInstallationRefresh;
    private bool _romRescanning;
    private bool _gamepadBaseline = true;
    private bool _deferStartupLoad;
    private bool _startupPrepared;
    private (double Width, double Height, double MinWidth, double MinHeight) _desktopBounds;

    public LibraryWindow() : this(new LinuxActivationRequest()) { }

    public LibraryWindow(LinuxActivationRequest startupRequest, bool skipCodePlugins = false, bool deferStartupLoad = false)
    {
        _startupRequest = startupRequest;
        _skipCodePlugins = skipCodePlugins;
        _deferStartupLoad = deferStartupLoad;
        AvaloniaXamlLoader.Load(this);
        _gamesView = Control<ListBox>("GamesList");
        _play = Control<Button>("PlayButton");
        _status = Control<TextBlock>("StatusText");
        _consoleSearch = Control<ConsoleSearchPanel>("ConsoleSearch");
        _consoleSearch.Closed += CloseConsoleSearch;
        _gamepadTimer.Tick += PollGamepad;
        Activated += (_, _) => _gamepadBaseline = true;
        InitializeAppearanceSurface();
        InitializeBlock4NotificationHost();
        InitializeWindowsDesktopLayout();
        InitializeDesktopGameDetailsHooks();
        InitializeGameHoverPreview();
        InitializeFriendHoverPreview();
        InitializeSortAndGroupControls();
        InitializeInlineEditControls();
        SetConsoleMode(startupRequest.ConsoleMode == true);
        UpdateSelection();
    }

    internal async Task PrepareForStartupAsync(
        LinuxLibrarySession session,
        XdgPlatformPaths paths,
        IReadOnlyDictionary<string, string> prefetchedPrefs,
        Action<string, double> reportProgress,
        CancellationToken ct)
    {
        _session = session;
        _paths = paths;
        _compatibility = new LinuxGameCompatibility(session.DataRoot, session.Steam, _launcher);
        _emulators = new LinuxEmulatorDiscovery(paths, _launcher);
        _secrets = new LinuxSecretProtector(paths);

        InitializePlatformAndOverlayHooks();

        reportProgress("Starting downloads and plugins…", 38);
        await OpenDownloadsAsync(session.Store);
        await OpenPluginsAsync();

        reportProgress("Loading local caches and friends…", 52);
        await OpenCoreServicesAsync(session, waitForInitialFriendsRefresh: true, prefetchedPreferences: prefetchedPrefs);
        await OpenDiscordPresenceAsync();
        await LoadConsoleMusicAsync();

        reportProgress("Applying appearance…", 64);
        await LoadProfileAppearanceAsync(ct);
        await ApplyAlignedBackgroundPreferencesAsync(session.Store, ct);
        if (_startupRequest.Game is { } game && string.IsNullOrEmpty(Control<TextBox>("SearchBox").Text))
            Control<TextBox>("SearchBox").Text = game;

        reportProgress("Loading library…", 74);
        await RefreshLibraryAsync();
        await RefreshSidebarFacetsAsync();
        await RefreshConnectivityAndPreferencesAsync();
        StartBlock4PlatformServices();

        reportProgress("Preloading library artwork…", 86);
        await PreloadInitialLibraryArtworkAsync(ct);
        _startupPrepared = true;
        reportProgress("Ready", 100);
    }

    private async Task PreloadInitialLibraryArtworkAsync(CancellationToken ct)
    {
        if (_entries.Length == 0) return;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMilliseconds(1500));

            var batch = new List<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();
            foreach (var entry in _entries.Take(30))
            {
                var covers = AvaloniaArtworkCache.GetCoverCandidates(entry.Game, entry.SteamAppId);
                if (covers.Count > 0) batch.Add((covers, AvaloniaArtworkCache.LibraryCoverDecodeWidth, false));
            }
            if (_entries[0].Game is { } firstGame)
            {
                var heroes = AvaloniaArtworkCache.GetHeroCandidates(firstGame);
                if (heroes.Count > 0) batch.Add((heroes, 1280, false));
                var logos = AvaloniaArtworkCache.GetLogoCandidates(firstGame);
                if (logos.Count > 0) batch.Add((logos, 520, true));
            }
            await AvaloniaArtworkCache.PreloadBatchAsync(batch, allowNetwork: false, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    internal void AbortDeferredStartup()
    {
        _closed = true;
        try { _closing.Cancel(); } catch { }
        try { _session?.Dispose(); } catch { }
        _session = null;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _gamepad ??= SdlGamepadNavigation.TryOpen();
        if (_gamepad is not null && !_gamepadTimer.IsEnabled && _activeConsoleShell is null)
            _gamepadTimer.Start();

        if (_startupPrepared)
        {
            SchedulePostRevealWarmups();
            if (!_closed && _activeConsoleShell is null && Classes.Contains("console") && !_consoleSearch.IsVisible)
                _gamesView.Focus();
            return;
        }

        if (_deferStartupLoad) return;

        await RunLibraryOperationAsync(async () =>
        {
            var paths = XdgPlatformPaths.Resolve();
            var session = await LinuxLibrarySession.OpenOrActivateAsync(paths, _startupRequest,
                request => Dispatcher.UIThread.Post(() => ApplyActivation(request)), _closing.Token);
            if (session is null)
            {
                Close();
                return;
            }
            if (_closed)
            {
                session.Dispose();
                return;
            }

            _session = session;
            _paths = paths;
            _compatibility = new LinuxGameCompatibility(session.DataRoot, session.Steam, _launcher);
            _emulators = new LinuxEmulatorDiscovery(paths, _launcher);
            _secrets = new LinuxSecretProtector(paths);
            await MigrateAlignedPreferencesAsync(session.Store, _closing.Token);
            var prefs = await session.Store.GetAllPreferencesAsync(_closing.Token);
            InitializePlatformAndOverlayHooks();
            await OpenDownloadsAsync(session.Store);
            await OpenPluginsAsync();
            await OpenCoreServicesAsync(session, waitForInitialFriendsRefresh: false, prefetchedPreferences: prefs);
            await OpenDiscordPresenceAsync();
            await LoadConsoleMusicAsync();
            await LoadProfileAppearanceAsync(_closing.Token);
            await ApplyAlignedBackgroundPreferencesAsync(session.Store, _closing.Token);
            if (_startupRequest.Game is { } game && string.IsNullOrEmpty(Control<TextBox>("SearchBox").Text))
                Control<TextBox>("SearchBox").Text = game;
            await RefreshLibraryAsync();
            await RefreshSidebarFacetsAsync();
            await RefreshConnectivityAndPreferencesAsync();
            StartBlock4PlatformServices();
            await CompletePendingConsoleStartupAsync();
            SchedulePostRevealWarmups();
            if (!_closed && _activeConsoleShell is null && Classes.Contains("console") && !_consoleSearch.IsVisible) _gamesView.Focus();
        });
    }

    private void SchedulePostRevealWarmups()
    {
        AvaloniaArtworkCache.ScheduleDiskCachePrune();
        // Warm local cache for favorite games' covers/heroes/logos AND initial Offers artwork in background after reveal (matching Windows).
        var favorites = _entries.Where(e => e.Game?.IsFavorite == true).Take(8).Select(e => e.Game!).ToArray();
        var coreServices = _coreServices;
        if (favorites.Length == 0 && coreServices is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, _closing.Token).ConfigureAwait(false);
                if (favorites.Length > 0)
                {
                    var items = new List<(IReadOnlyList<string>, int, bool)>();
                    foreach (var g in favorites)
                    {
                        items.Add((AvaloniaArtworkCache.GetCoverCandidates(g), AvaloniaArtworkCache.LibraryCoverDecodeWidth, false));
                        items.Add((AvaloniaArtworkCache.GetHeroCandidates(g), 1280, false));
                        items.Add((AvaloniaArtworkCache.GetLogoCandidates(g), 520, true));
                    }
                    await AvaloniaArtworkCache.PreloadBatchAsync(items, allowNetwork: true, _closing.Token).ConfigureAwait(false);
                }

                if (coreServices is not null && !_closing.IsCancellationRequested)
                {
                    var offersState = coreServices.CachedOffersState
                        ?? await coreServices.WarmOffersCacheAsync(ct: _closing.Token).ConfigureAwait(false);
                    if (offersState.Feed.Offers.Count > 0)
                    {
                        var offerBatch = AvaloniaCoreServices.CollectInitialOfferArtworkBatch(offersState, catalogPageSize: 50);
                        await AvaloniaArtworkCache.PreloadBatchAsync(offerBatch, allowNetwork: true, _closing.Token).ConfigureAwait(false);
                    }
                }
            }
            catch { }
        }, _closing.Token);
    }

    private async Task OpenCoreServicesAsync(
        LinuxLibrarySession session,
        bool waitForInitialFriendsRefresh = false,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        if (_platform is null || _secrets is null || _closed || _finishingBeforeClose) return;
        var core = new AvaloniaCoreServices(session, _platform, _secrets, _pluginManager, _pluginHost);
        core.AttachDownloadQueue(_downloads);
        core.SyncCoordinator.StatusChanged += OnSyncCoordinatorStatusChanged;
        core.SyncCoordinator.SyncCompleted += OnSyncCoordinatorCompleted;
        core.RomWatcher.DirtyFoldersChanged += OnRomFoldersDirty;
        core.Friends.Changed += OnDesktopFriendsChanged;
        core.LinuxPlayability.CompatibilityUpdated += OnLinuxPlayabilityUpdated;
        _coreServices = core;
        try
        {
            await core.StartAsync(_closing.Token, waitForInitialFriendsRefresh, prefetchedPreferences);
            core.Friends.SetActive(true);
            RefreshDesktopFriendsRail();
            UpdateSyncStatusBadge(core.SyncCoordinator.Status);
            ScheduleLinuxPlayabilityBatch();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Background core services startup warning.", ex);
        }
    }

    private async Task CloseCoreServicesAsync()
    {
        var core = _coreServices;
        _coreServices = null;
        if (core is null) return;
        core.SyncCoordinator.StatusChanged -= OnSyncCoordinatorStatusChanged;
        core.SyncCoordinator.SyncCompleted -= OnSyncCoordinatorCompleted;
        core.RomWatcher.DirtyFoldersChanged -= OnRomFoldersDirty;
        core.Friends.Changed -= OnDesktopFriendsChanged;
        core.LinuxPlayability.CompatibilityUpdated -= OnLinuxPlayabilityUpdated;
        try
        {
            await core.LaunchToolRunner.CompleteAllActiveSessionsAsync(runPostExit: false);
            await core.DisposeAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Core services shutdown error.", ex);
        }
    }

    private void OnSyncCoordinatorStatusChanged(CoreSyncCoordinatorStatus status) =>
        Dispatcher.UIThread.Post(() => UpdateSyncStatusBadge(status));

    private void OnSyncCoordinatorCompleted(CoreSyncCompletedEventArgs args)
    {
        if (!args.Succeeded || args.ItemsProcessed <= 0) return;
        if (args.Domain is CoreSyncDomain.Library or CoreSyncDomain.Metadata)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                if (_closed || _finishingBeforeClose || _gameSession is not null) return;
                if (_busy) _pendingInstallationRefresh = true;
                else await RunLibraryOperationAsync(RefreshLibraryAsync);
            });
        }
    }

    private void OnRomFoldersDirty() =>
        Dispatcher.UIThread.Post(async () => await RescanDirtyRomFoldersAsync());

    private async Task RescanDirtyRomFoldersAsync()
    {
        if (_closed || _finishingBeforeClose || _gameSession is not null || _romRescanning
            || _session is not { } session || _coreServices is not { } core)
            return;

        var dirtyIds = core.RomWatcher.DirtyFolderIds;
        if (dirtyIds.Count == 0) return;

        _romRescanning = true;
        try
        {
            var ct = _closing.Token;
            var allFolders = await session.Store.GetRomScanFoldersAsync(ct);
            var profiles = (await session.Store.GetEmulatorProfilesAsync(ct)).ToDictionary(p => p.Id);
            var scanner = new RomScannerService(session.Store, new RomHashCalculator());
            var totalChanged = 0;

            foreach (var folderId in dirtyIds)
            {
                core.RomWatcher.ClearDirty(folderId);
                var folder = allFolders.FirstOrDefault(f => f.Id == folderId && f.IsEnabled);
                if (folder is null || !Directory.Exists(folder.FolderPath)) continue;
                if (folder.EmulatorProfileId is not { } profileId || !profiles.TryGetValue(profileId, out var profile)) continue;

                var preview = await Task.Run(() => scanner.ScanFolderAsync(folder, profile, ct: ct), ct);
                var report = await session.Store.ImportScannedRomsAsync(folder, profile, preview.Candidates, markMissingInFolder: true, ct: ct);
                totalChanged += report.Added + report.Updated + report.Relocated + report.MarkedMissing;
            }

            if (totalChanged > 0 && !_closed)
            {
                await RefreshLibraryAsync();
                ShowToast($"ROM watcher updated {totalChanged} ROM(s).");
            }
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("RomWatcher", "Automatic ROM folder rescan failed.", ex);
        }
        finally
        {
            _romRescanning = false;
        }
    }

    internal void ApplyActivation(LinuxActivationRequest request)
    {
        if (_closed) return;
        if (request.ConsoleMode is { } mode)
        {
            if (IsDesktopApplicationLifetime) RequestConsoleModeState(mode);
            else SetConsoleMode(mode);
        }
        else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (request.Game is { } game) Control<TextBox>("SearchBox").Text = game;
        Activate();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && _closeToTrayEnabled && !_forceExitRequested && _gameSession is null)
        {
            e.Cancel = true;
            await MinimizeToTrayAsync();
            return;
        }
        if (e.Cancel || (_gameSession is null && _downloads is null && _pluginHost is null && _discordPresence is null && _coreServices is null)) return;
        e.Cancel = true;
        if (_finishingBeforeClose) return;
        _finishingBeforeClose = true;
        ClearEmbeddedSection();
        if (_gameSession is { } playing) await StopTrackingAsync(playing);
        _gameSession = null;
        if (_platform is { } platform) await platform.GameOverlay.UnregisterGlobalShortcutsAsync();
        if (_tray is { } tray) await tray.DisposeAsync();
        await CloseCoreServicesAsync();
        await CloseDiscordPresenceAsync();
        await CloseDownloadsAsync();
        await ClosePluginsAsync();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        ClearEmbeddedSection();
        _activeConsoleShell?.Close();
        _activeConsoleShell = null;
        DisposeAppearanceSurface();
        DisposeBlock4Resources();
        _toastTimer?.Stop();
        _audioFocusTimer?.Stop();
        _inlineNotesDebounceTimer?.Stop();
        _steamArtworkTimer?.Stop();
        _playabilityRefreshTimer?.Stop();
        _friendsRailDebounceTimer?.Stop();
        DisposeCoverLoadTokens();
        DisposeDesktopLocalMusic();
        DisposeGameHoverPreview();
        DisposeFriendHoverPreview();
        _detailLoadCts?.Cancel();
        _detailLoadCts?.Dispose();
        _detailLoadCts = null;
        DisposeDesktopMediaVideo();
        _detailCoverBitmap?.Dispose();
        _detailCoverBitmap = null;
        _detailHeroBitmap?.Dispose();
        _detailHeroBitmap = null;
        ClearGalleryBitmaps(null);
        _detailMediaHttp.Dispose();
        _ambientMusic.Dispose();
        _gamepadTimer.Stop();
        _gamepad?.Dispose();
        _closing.Cancel();
        _session?.Dispose();
        _closing.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (_consoleSearch.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                CloseConsoleSearch(null);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.F6)
        {
            ShowQuickMenu();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control)
        {
            ShowCommandPalette();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control
            && _bulkEditService?.CanUndo == true
            && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            SelectionUndoClicked(null, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && (_selectedGameIds.Count > 0 || _isSelectionModeActive))
        {
            ClearMultiSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11)
        {
            if (IsDesktopApplicationLifetime) RequestToggleConsoleMode();
            else SetConsoleMode(!Classes.Contains("console"));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Classes.Contains("console"))
        {
            SetConsoleMode(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _gamesView.IsKeyboardFocusWithin)
        {
            PlayGame();
            e.Handled = true;
        }
    }

    private async Task RefreshLibraryAsync()
    {
        if (_session is not { } session) return;
        var cancellation = _closing.Token;
        var discovery = Task.Run(() => DiscoverSteamGames(session.Steam), cancellation);
        var library = session.Store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, cancellation);
        var installed = session.Store.GetLinuxInstallationsAsync(cancellation);
        var collections = session.Store.GetSidebarCollectionsAsync(cancellation);
        var controller = session.Store.GetControllerPreferencesAsync(cancellation);
        var allPrefsTask = session.Store.GetAllPreferencesAsync(cancellation);
        await Task.WhenAll(library, discovery, installed, collections, controller, allPrefsTask);
        cancellation.ThrowIfCancellationRequested();

        var loadedGames = await library;
        var gameIds = loadedGames.Select(g => g.Id).ToArray();
        var snapshotsTask = gameIds.Length > 0
            ? session.Store.GetMetadataSnapshotsAsync(gameIds, cancellation)
            : Task.FromResult<IReadOnlyDictionary<long, GameMetadataSnapshot>>(new Dictionary<long, GameMetadataSnapshot>());
        var hltbTask = gameIds.Length > 0
            ? session.Store.GetHowLongToBeatMapAsync(gameIds, cancellation)
            : Task.FromResult<IReadOnlyDictionary<long, GameHowLongToBeat>>(new Dictionary<long, GameHowLongToBeat>());
        await Task.WhenAll(snapshotsTask, hltbTask);

        _metadataSnapshots = await snapshotsTask;
        _hltbByGameId = await hltbTask;

        var allPrefs = await allPrefsTask;
        LoadSidebarCategoryOrder(allPrefs.TryGetValue("library.sidebarOrder", out var sidebarOrderJson) ? sidebarOrderJson : null);
        var prefCopyMap = new Dictionary<long, string>();
        foreach (var kv in allPrefs)
        {
            if (kv.Key.StartsWith("game.preferredCopy.", StringComparison.Ordinal)
                && long.TryParse(kv.Key["game.preferredCopy.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid)
                && !string.IsNullOrWhiteSpace(kv.Value))
            {
                prefCopyMap[gid] = kv.Value;
            }
        }
        _preferredCopyByGameId = prefCopyMap;

        var steam = await discovery;
        var managed = await installed;
        _installedSteamIds = steam.Keys.ToHashSet(StringComparer.Ordinal);
        _installedCopyIds = managed.Values.Where(installation => File.Exists(installation.Executable)).Select(installation => installation.CopyId).ToHashSet();
        var loadedCollections = await collections;
        _sidebarCollections = loadedCollections;
        _collectionsById = loadedCollections.ToDictionary(collection => collection.Id, collection => collection.GameIds.ToHashSet());
        _controllerPreferences = await controller;

        var entries = new List<LibraryEntry>();
        foreach (var game in loadedGames)
        {
            prefCopyMap.TryGetValue(game.Id, out var preferredKey);
            bool IsPreferred(GameCopy copy) => !string.IsNullOrWhiteSpace(preferredKey)
                && (string.Equals(copy.StableId, preferredKey, StringComparison.Ordinal)
                    || string.Equals(copy.Id.ToString(CultureInfo.InvariantCulture), preferredKey, StringComparison.Ordinal));

            var orderedCopies = string.IsNullOrWhiteSpace(preferredKey)
                ? game.SourceCopies
                : game.SourceCopies.OrderByDescending(IsPreferred).ToArray();

            var localCopies = orderedCopies.Where(IsPlayableLocalCopy).ToArray();
            var local = localCopies.FirstOrDefault();
            foreach (var copy in localCopies) _installedCopyIds.Add(copy.Id);
            var supported = orderedCopies.Where(LinuxDownloadQueue.CanDownload).ToArray();
            var storeCopy = supported.FirstOrDefault(copy => IsPreferred(copy) && managed.ContainsKey(copy.Id))
                ?? supported.FirstOrDefault(copy => managed.ContainsKey(copy.Id))
                ?? supported.FirstOrDefault();
            LinuxManagedInstallation? receipt = null;
            if (local is null && storeCopy is not null && managed.TryGetValue(storeCopy.Id, out var saved))
            {
                receipt = saved;
                if (File.Exists(saved.Executable))
                    local = storeCopy with { LaunchTarget = saved.Executable, WorkingDirectory = saved.InstallPath, InstallState = "Installed" };
            }
            var installedOnSteam = orderedCopies.FirstOrDefault(copy =>
                copy is { IsRetired: false, Store: "Steam" } && steam.ContainsKey(copy.ExternalId));
            if (installedOnSteam is not null && steam.Remove(installedOnSteam.ExternalId, out var discovered))
            {
                entries.Add(discovered with { Key = "library-" + game.Id, Title = game.Title, LocalCopy = local, GameId = game.Id, Game = game });
            }
            else
            {
                var store = local?.Store ?? orderedCopies.FirstOrDefault()?.Store;
                var steamMediaId = orderedCopies.FirstOrDefault(copy => copy is { IsRetired: false, Store: "Steam" })?.ExternalId
                    ?? game.MediaSteamAppId;
                entries.Add(new("library-" + game.Id, game.Title, store is null ? game.Platform : GameCopy.StoreLabel(store),
                    local, null, null, game.Id, steamMediaId, storeCopy, receipt) { Game = game });
            }
        }

        entries.AddRange(steam.Values);
        _entries = entries.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        FilterGames();
        UpdateTrayRecentGames();
        StartBackgroundSteamArtworkLookup();
        ScheduleLinuxPlayabilityBatch();
        _status.Text = _entries.Length == 0 ? "Add a local game or install a game in Steam to get started."
            : $"{_visibleEntries.Length.ToString("N0", CultureInfo.CurrentCulture)} games";
    }

    private static Dictionary<string, LibraryEntry> DiscoverSteamGames(LinuxSteamInstallation scanner)
    {
        var result = new Dictionary<string, LibraryEntry>(StringComparer.Ordinal);
        foreach (var client in scanner.FindClients())
        {
            foreach (var game in scanner.ReadInstalledGames(client))
                result.TryAdd(game.AppId, new("steam-" + game.AppId, game.Title, "Steam", null, game.AppId, client.Distribution));
        }
        return result;
    }

    private static bool IsPlayableLocalCopy(GameCopy copy) =>
        !copy.IsRetired && Path.IsPathFullyQualified(copy.LaunchTarget) && File.Exists(copy.LaunchTarget)
        && (copy.Store == "Equipo" || copy.Store == "Emulador" && Path.IsPathFullyQualified(copy.ExternalId) && File.Exists(copy.ExternalId));

    private void FilterGames()
    {
        var search = Control<TextBox>("SearchBox").Text?.Trim();
        if (this.FindControl<Button>("ClearSearchButton") is { } clearBtn)
            clearBtn.IsVisible = !string.IsNullOrEmpty(search);
        var previous = (_gamesView.SelectedItem as LibraryEntry)?.Key;
        var matches = SortEntries(ApplySidebarFilter(FilterLibraryEntries(search)));
        _visibleEntries = matches;
        _gamesView.ItemsSource = matches;
        _gamesView.SelectedItem = matches.FirstOrDefault(entry => entry.Key == previous) ?? matches.FirstOrDefault();
        if (this.FindControl<TextBlock>("LibraryCountText") is { } countText)
            countText.Text = _entries.Length == matches.Length
                ? $" ({matches.Length:N0})"
                : $" ({matches.Length:N0} / {_entries.Length:N0})";
        RebuildRecentlyPlayedShelf();
        RebuildSidebarGamesTree();
        ApplyViewMode();
        UpdateSelection();
    }

    private void SetConsoleMode(bool enabled)
    {
        if (!enabled && _consoleSearch.IsVisible) CloseConsoleSearch(null);
        if (enabled && !Classes.Contains("console"))
        {
            _desktopLocalMusicPlayer?.Stop();
            CloseDesktopPopovers();
            _desktopBounds = (Width, Height, MinWidth, MinHeight);
            MinWidth = MinHeight = 0;
            Width = Height = double.NaN;
        }
        else if (!enabled && Classes.Contains("console"))
        {
            WindowState = WindowState.Normal;
            (Width, Height, MinWidth, MinHeight) = _desktopBounds;
        }
        Classes.Set("console", enabled);
        ApplyAppearanceToLibraryWindow(AvaloniaAppearanceService.Current, _activeBackgroundStyle, _activeBackgroundImage, _activeBackgroundShading, _activeSteamBackgroundVideo);
        UpdateConsoleMusic();
        WindowDecorations = enabled ? WindowDecorations.None : WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = enabled;
        ExtendClientAreaTitleBarHeightHint = enabled ? 0 : -1;
        global::Avalonia.Controls.Chrome.WindowDrawnDecorations.SetTitleBarDecorations(
            this,
            enabled
                ? global::Avalonia.Controls.Chrome.TitleBarDecorations.None
                : global::Avalonia.Controls.Chrome.TitleBarDecorations.Title
                  | global::Avalonia.Controls.Chrome.TitleBarDecorations.MinimizeButton
                  | global::Avalonia.Controls.Chrome.TitleBarDecorations.MaximizeButton
                  | global::Avalonia.Controls.Chrome.TitleBarDecorations.CloseButton);
        WindowState = enabled ? WindowState.FullScreen : WindowState.Normal;
        if (this.FindControl<TextBlock>("DesktopConsoleLabel") is { } consoleLabel)
            consoleLabel.Text = enabled ? Loc.T("UiDesktop", "DESKTOP MODE").ToUpperInvariant() : Loc.T("UiConsoleMode", "CONSOLE MODE").ToUpperInvariant();
        Control<Button>("FiltersButton").Content = _activeFilter is { } filter && filter.AppliesTo(enabled) ? filter.Name : Loc.T("UiFilters", "Filters");
        UpdateQuickFilterPillsUi();
        FilterGames();
        if (enabled) _gamesView.Focus();
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        var foreground = IsActive || _compatibilityDialog?.IsActive == true || _quickMenu?.IsActive == true
            || _videoDialog?.IsActive == true || _saveBackupDialog?.IsActive == true || _profileDialog?.IsActive == true
            || _updateDialog?.IsActive == true || _installDialog?.IsActive == true
            || _storeDialog?.IsActive == true || _cloudSaveDialog?.IsActive == true || _filterDialog?.IsActive == true || _gameEditor?.IsActive == true
            || _insightsDialog?.IsActive == true || _capturesDialog?.IsInteractionActive == true
            || _offersDialog?.IsActive == true || _pluginsDialog?.IsInteractionActive == true
            || _surpriseDialog?.IsActive == true || _externalImportDialog?.IsActive == true
            || _appearanceDialog?.IsActive == true || _metadataSourcesDialog?.IsActive == true
            || _gameGroupDialog?.IsActive == true;
        if (!foreground && _gameSession is null) return;
        var action = _gamepad?.Poll(_gamepadBaseline);
        _gamepadBaseline = false;
        if (action == GamepadNavigationAction.Overlay && _gameSession is not null && _gameOverlayDialog is null) ShowGameOverlayOrQuickMenu();
        else if (foreground && action is { } input) HandleGamepad(input);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_gameOverlayDialog is { } gameOverlay) { gameOverlay.HandleGamepad(action); return; }
        if (_appearanceDialog is { } appearance) { appearance.HandleGamepad(action); return; }
        if (_metadataSourcesDialog is { } metadataSources) { metadataSources.HandleGamepad(action); return; }
        if (_gameGroupDialog is { } gameGroups) { gameGroups.HandleGamepad(action); return; }
        if (_storeDialog is { } activeStore) { activeStore.HandleGamepad(action); return; }
        if (_externalImportDialog is { } externalImport) { externalImport.HandleGamepad(action); return; }
        if (_surpriseDialog is { } surprise) { surprise.HandleGamepad(action); return; }
        if (_pluginsDialog is { } plugins) { plugins.HandleGamepad(action); return; }
        if (_offersDialog is { } offers) { offers.HandleGamepad(action); return; }
        if (_capturesDialog is { } captures) { captures.HandleGamepad(action); return; }
        if (_insightsDialog is { } insights) { insights.HandleGamepad(action); return; }
        if (_installDialog is { } install) { install.HandleGamepad(action); return; }
        if (_cloudSaveDialog is { } cloud) { cloud.HandleGamepad(action); return; }
        if (_filterDialog is { } filters) { filters.HandleGamepad(action); return; }
        if (_gameEditor is { } edit) { edit.HandleGamepad(action); return; }
        if (_profileDialog is { } profiles)
        {
            profiles.HandleGamepad(action);
            return;
        }
        if (_updateDialog is { } updates)
        {
            updates.HandleGamepad(action);
            return;
        }
        if (_saveBackupDialog is { } backup)
        {
            backup.HandleGamepad(action);
            return;
        }
        if (_videoDialog is { } video)
        {
            if (action == GamepadNavigationAction.Back) video.Close();
            else if (action == GamepadNavigationAction.Play) video.TogglePause();
            return;
        }
        if (_quickMenu is { } menu)
        {
            menu.HandleGamepad(action);
            return;
        }
        if (_compatibilityDialog is { } dialog)
        {
            dialog.HandleGamepad(action);
            return;
        }
        if (_consoleSearch.IsVisible)
        {
            _consoleSearch.HandleGamepad(action);
            return;
        }
        if (action == GamepadNavigationAction.ToggleConsole)
        {
            if (IsDesktopApplicationLifetime) RequestToggleConsoleMode();
            else SetConsoleMode(!Classes.Contains("console"));
        }
        else if (Classes.Contains("console"))
        {
            var profileAvatar = Control<Button>("ActiveProfileButton");
            var profilesButton = Control<Button>("ProfilesButton");
            var toolbar = new[]
                {
                    profileAvatar, profilesButton, Control<Button>("QuickFiltersToggleButton"), Control<Button>("FiltersButton"),
                    Control<Button>("SurpriseButton"), Control<Button>("DownloadsButton"), Control<Button>("GogButton"),
                    Control<Button>("AmazonButton"), Control<Button>("QuickMenuButton"), Control<Button>("UpdatesButton"),
                    Control<Button>("ActivityButton"), Control<Button>("NewsButton"), Control<Button>("OffersButton"),
                    Control<Button>("PluginsButton"), Control<Button>("CapturesButton"), Control<Button>("ModeButton")
                }
                .Where(button => button.IsEffectivelyEnabled && button.IsEffectivelyVisible).ToArray();
            var toolbarFocus = Array.FindIndex(toolbar, button => button.IsFocused);
            if (toolbarFocus >= 0)
            {
                switch (action)
                {
                    case GamepadNavigationAction.Left: toolbar[Math.Max(0, toolbarFocus - 1)].Focus(); return;
                    case GamepadNavigationAction.Right: toolbar[Math.Min(toolbar.Length - 1, toolbarFocus + 1)].Focus(); return;
                    case GamepadNavigationAction.Down or GamepadNavigationAction.Back:
                        // The library tracks selection in a hidden list, so leave toolbar focus.
                        FocusManager?.Focus(null);
                        return;
                    case GamepadNavigationAction.Play:
                        // The avatar replaces the profile icon, but the controller still opens local profiles.
                        var command = toolbar[toolbarFocus] == profileAvatar ? profilesButton : toolbar[toolbarFocus];
                        if (command.IsEnabled) command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        return;
                }
            }
            var detailActions = new[]
                {
                    _play,
                    this.FindControl<Button>("InstallButton"),
                    this.FindControl<Button>("FavoriteButton"),
                    this.FindControl<Button>("UninstallButton"),
                    this.FindControl<Button>("EditGameButton"),
                    this.FindControl<Button>("SaveBackupButton"),
                    this.FindControl<Button>("CloudSavesButton"),
                    this.FindControl<Button>("CompatibilityButton"),
                    this.FindControl<Button>("MoreGameActionsButton")
                }
                .Where(button => button is not null && button.IsEnabled && button.IsVisible)
                .Cast<Button>()
                .ToArray();
            var focused = Array.FindIndex(detailActions, button => button.IsFocused);
            switch (action)
            {
                case GamepadNavigationAction.Back:
                    if (focused >= 0) _gamesView.Focus();
                    else SetConsoleMode(false);
                    break;
                case GamepadNavigationAction.Play:
                    if (focused >= 0) detailActions[focused].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else PlayGame();
                    break;
                case GamepadNavigationAction.Up:
                    if (focused >= 0) detailActions[Math.Max(0, focused - 1)].Focus();
                    else if (_gamesView.SelectedIndex <= 0) toolbar.FirstOrDefault()?.Focus();
                    else MoveSelection(-1);
                    break;
                case GamepadNavigationAction.Down:
                    if (focused >= 0) detailActions[Math.Min(detailActions.Length - 1, focused + 1)].Focus();
                    else MoveSelection(1);
                    break;
                case GamepadNavigationAction.Left:
                    _gamesView.Focus();
                    break;
                case GamepadNavigationAction.Right:
                    detailActions.FirstOrDefault()?.Focus();
                    break;
                case GamepadNavigationAction.Search:
                    OpenConsoleSearch();
                    break;
                case GamepadNavigationAction.QuickMenu:
                    ShowQuickMenu();
                    break;
            }
        }
    }

    private void MoveSelection(int change)
    {
        if (_gamesView.ItemCount == 0) return;
        var index = Math.Clamp(_gamesView.SelectedIndex + change, 0, _gamesView.ItemCount - 1);
        _gamesView.SelectedIndex = index;
        _gamesView.ScrollIntoView(index);
    }

    private void UpdateSelection()
    {
        var entry = _gamesView.SelectedItem as LibraryEntry;
        var titleBlock = Control<TextBlock>("GameTitle");
        titleBlock.Text = entry?.Title ?? Loc.T("UiNoGameSelected", "No game selected");
        titleBlock.IsVisible = true;
        Control<TextBlock>("GameSource").Text = entry?.Source;
        Control<TextBlock>("GameDetails").Text = entry switch
        {
            { SteamDistribution: SteamDistribution.Flatpak } => "Launch with Steam (Flatpak).",
            { SteamDistribution: SteamDistribution.Snap } => "Launch with Steam (Snap).",
            { SteamAppId: not null } => "Launch with Steam.",
            { ManagedInstallation: not null, LocalCopy: null } => "The executable is missing. Open Manage installation to repair it.",
            { ManagedInstallation: not null } => "Installed on this computer.",
            { LocalCopy: { Store: "Emulador" } rom } => LocalizationService.Format(
                "Emulador local · {0} · {1}", Path.GetFileNameWithoutExtension(rom.LaunchTarget), Path.GetFileName(rom.ExternalId)),
            { LocalCopy: not null } => "Launch on this computer using the selected compatibility settings.",
            { DownloadCopy: { } copy } => $"Available to download from {GameCopy.StoreLabel(copy.Store)}.",
            not null when HasWindowsOnlyCopy(entry) => "Installed on another OS (Windows path preserved; portable database untouched).",
            not null => "No supported local installation is available for this game.",
            _ => null
        };
        UpdateRichDetailPanel(entry);
        var install = Control<Button>("InstallButton");
        install.Content = entry?.ManagedInstallation is null ? Loc.T("UiInstall", "Install") : Loc.T("UiManageInstallation", "Manage installation");
        install.IsVisible = entry?.DownloadCopy is not null && entry.CanPlay;
        install.IsEnabled = !_busy && _downloads is not null && install.IsVisible;
        Control<Button>("DownloadsButton").IsEnabled = !_busy && _downloads is not null;
        Control<Button>("ProfilesButton").IsEnabled = !_busy && _session is not null && _gameSession is null;
        Control<Button>("ActivityButton").IsEnabled = !_busy && _session is not null;
        Control<Button>("NewsButton").IsEnabled = !_busy && _session is not null;
        Control<Button>("OffersButton").IsEnabled = !_busy && _session is not null;
        Control<Button>("SurpriseButton").IsEnabled = !_busy && _session is not null && _entries.Length > 0;
        Control<Button>("ExternalImportButton").IsEnabled = !_busy && _session is not null && _gameSession is null;
        Control<Button>("PluginsButton").IsEnabled = !_busy && _pluginManager is not null && _gameSession is null;
        Control<Button>("CapturesButton").IsEnabled = !_busy && _session is not null;
        Control<Button>("UpdatesButton").IsEnabled = !_busy && _session is not null && _gameSession is null;
        var compat = Control<Button>("CompatibilityButton");
        compat.IsVisible = entry is { SteamAppId: null, LocalCopy.StableId.Length: > 0 };
        compat.IsEnabled = !_busy && compat.IsVisible;
        Control<Button>("SaveBackupButton").IsEnabled = !_busy && _gameSession is null && entry is { CanPlay: true, GameId: > 0 };
        var cloud = Control<Button>("CloudSavesButton");
        cloud.IsVisible = entry is { Game: not null, LocalCopy.Store: "Emulador" }
            || entry is { Game: not null, LocalCopy.Store: "Epic" or "GOG",
                ManagedInstallation.TargetPlatform: DownloadTargetPlatform.LinuxProton };
        cloud.IsEnabled = cloud.IsVisible && !_busy && _gameSession is null;
        var favorite = Control<Button>("FavoriteButton");
        favorite.IsVisible = entry?.Game is not null;
        favorite.IsEnabled = favorite.IsVisible && !_busy;
        UpdateDetailFavoriteButtons(entry?.Game?.IsFavorite == true);
        var edit = Control<Button>("EditGameButton");
        edit.IsVisible = entry?.Game is not null;
        edit.IsEnabled = edit.IsVisible && !_busy && _gameSession is null;
    }

    private async void PlayGame()
    {
        if (_busy || _gameSession is not null || _gamesView.SelectedItem is not LibraryEntry { CanPlay: true } entry) return;
        _launchingGame = true;
        UpdateConsoleMusic();
        try { await RunLibraryOperationAsync(() => LaunchGameAsync(entry)); }
        finally
        {
            _launchingGame = false;
            UpdateConsoleMusic();
        }
    }

    private async Task LaunchGameAsync(LibraryEntry entry)
    {
        var cancellationToken = _closing.Token;
        var launchId = "launch-" + Guid.NewGuid().ToString("N")[..10];

        // Automatic pre-launch cloud save sync (with conflict dialog when needed)
        if (entry.Game is { } preGame && _session is { } preSession && _downloads is { } preDownloads)
        {
            var canProceed = await RunPreLaunchCloudSaveSyncAsync(preSession.Store, preDownloads, preGame, entry.LocalCopy, cancellationToken);
            if (!canProceed)
            {
                _status.Text = $"Launch cancelled for {entry.Title} (save conflict).";
                return;
            }
        }

        if (entry is { SteamDistribution: { } distribution, SteamAppId: { } id })
        {
            if (entry.Game is { } steamGame && _coreServices is { } steamCore)
            {
                var steamCopy = steamGame.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")
                    ?? entry.LocalCopy;
                if (steamCopy is not null)
                    await steamCore.LaunchToolRunner.RunPreLaunchAndCompanionsAsync(launchId, steamGame, steamCopy, cancellationToken);
            }
            _coreServices?.SyncCoordinator.NotifyGameStarted(launchId);
            using var process = Process.Start(_launcher.PrepareSteamLaunch(distribution, id))
                ?? throw new InvalidOperationException("Steam did not start.");
            _status.Text = $"Started {entry.Title}.";
            // Steam launches asynchronously through the client; resume background sync shortly after handoff.
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken); } catch { }
                _coreServices?.SyncCoordinator.NotifyGameStopped(launchId);
            });
        }
        else if (entry.LocalCopy is { } copy)
        {
            var command = await PrepareLocalLaunchAsync(copy, cancellationToken);

            // Run pre-launch and companion tools if configured for this game
            if (entry.Game is { } localGame && _coreServices is { } core)
            {
                var warnings = await core.LaunchToolRunner.RunPreLaunchAndCompanionsAsync(launchId, localGame, copy, cancellationToken);
                if (warnings.Count > 0)
                    AppDiagnosticsLog.Warning("LaunchTools", string.Join("; ", warnings));
            }

            LinuxGameSession session;
            try
            {
                session = entry.ManagedInstallation is not null
                    ? await _downloads!.LaunchManagedAsync(copy, command, cancellationToken)
                    : await LinuxGameSession.StartAsync(_session!.Store, copy, command, cancellationToken, _paths?.RuntimeDirectory);
            }
            catch
            {
                if (_coreServices is { } failCore)
                    await failCore.LaunchToolRunner.CompleteSessionAsync(launchId, runPostExit: false, CancellationToken.None);
                throw;
            }

            if (_closed)
            {
                await StopTrackingAsync(session);
                if (_coreServices is { } closedCore)
                    await closedCore.LaunchToolRunner.CompleteSessionAsync(launchId, runPostExit: false, CancellationToken.None);
                return;
            }
            _gameSession = session;
            _activeLaunchId = launchId;
            _coreServices?.SyncCoordinator.NotifyGameStarted(launchId);
            BeginDiscordActivity(entry);
            AttachPerformanceHud(entry.Title, DateTimeOffset.UtcNow);
            _status.Text = $"Started {entry.Title}.";
            _ = ShowSessionEndAsync(session, entry, launchId);
        }
    }

    private async Task<bool> RunPreLaunchCloudSaveSyncAsync(
        LibraryStore store,
        LinuxDownloadQueue downloads,
        Game game,
        GameCopy? copy,
        CancellationToken ct)
    {
        var cancelledByConflict = false;
        var snapshots = new GameSaveSnapshotService(store, _ => _gameSession is not null);
        var cloud = downloads.CreateCloudSaveSync(snapshots, _ => _gameSession is not null);
        var result = await cloud.RunAutomaticBeforeLaunchAsync(
            game,
            copy,
            resolveConflictAsync: async (conflictGame, comparison) =>
            {
                var choice = await ShowSaveConflictDialogAsync(conflictGame.Title, comparison);
                switch (choice)
                {
                    case SaveConflictResolution.KeepLocal:
                        return CloudSaveResolution.KeepLocalUpload;
                    case SaveConflictResolution.UseCloud:
                        return CloudSaveResolution.UseRemoteDownload;
                    case SaveConflictResolution.KeepBothSnapshot:
                        try { await snapshots.CreateAsync(conflictGame.Id, cancellationToken: ct); }
                        catch (Exception ex) { AppDiagnosticsLog.Warning("SaveSnapshot", "Could not create extra local snapshot before cloud sync.", ex); }
                        return CloudSaveResolution.UseRemoteDownload;
                    default:
                        cancelledByConflict = true;
                        return CloudSaveResolution.Skip;
                }
            },
            ct: ct);

        if (cancelledByConflict) return false;
        if (result is { Succeeded: true } && result.Direction != "None" && !_closed)
            ShowToast($"Cloud saves synced ({result.Direction}) for {game.Title}.");
        return true;
    }

    private async Task<SaveConflictResolution> ShowSaveConflictDialogAsync(string gameTitle, CloudSaveComparison comparison)
    {
        if (_closed) return SaveConflictResolution.Cancel;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_closed) return SaveConflictResolution.Cancel;
            var dialog = new GameSaveConflictWindow(
                gameTitle,
                comparison.Summary,
                comparison.Local.LatestModifiedUtc,
                comparison.Remote.LatestModifiedUtc);
            await dialog.ShowDialog(this);
            return dialog.Resolution;
        });
    }

    private async Task ShowSessionEndAsync(LinuxGameSession session, LibraryEntry entry, string launchId)
    {
        var title = entry.Title;
        LinuxGameSessionResult? result = null;
        try
        {
            result = await session.Completion;
            if (!_closed)
                _status.Text = result.State == "Failed" ? $"{title} exited during startup." : $"Finished {title}.";
        }
        catch (Exception error) { if (!_closed) RecordError("Game session", error); }
        finally
        {
            await StopTrackingAsync(session);
            if (ReferenceEquals(_gameSession, session))
            {
                _gameSession = null;
                _activeLaunchId = null;
                ClearDiscordActivity();
                DetachPerformanceHud();
            }

            if (_coreServices is { } core)
            {
                try { await core.LaunchToolRunner.CompleteSessionAsync(launchId, runPostExit: true, _closing.Token); }
                catch (Exception ex) { AppDiagnosticsLog.Warning("LaunchTools", "Post-exit launch tools warning.", ex); }
                core.SyncCoordinator.NotifyGameStopped(launchId);
            }

            if (!_closed && result is not null)
            {
                if (result.State == "Failed")
                    EnqueueWarning($"launch-failed:{title}", title, $"{title} exited during startup.");
                else
                    EnqueueSessionSummary(entry, result.DurationSeconds);
            }

            if (!_closed && entry.Game is { } finishedGame && _session is { } library)
            {
                await RunPostExitSaveAutomationAsync(library.Store, finishedGame);
            }

            if (!_closed)
            {
                UpdateConsoleMusic();
                UpdateSelection();
                UpdateTrayRecentGames();
            }
        }
    }

    private async Task RunPostExitSaveAutomationAsync(LibraryStore store, Game game)
    {
        try
        {
            var ct = _closing.Token;
            var snapshots = new GameSaveSnapshotService(store, _ => _gameSession is not null);
            try
            {
                var snap = await snapshots.CreateAfterSessionEndAsync(game.Id, ct);
                if (snap is not null && !_closed)
                    ShowToast($"Automatic save snapshot created for {game.Title}.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                AppDiagnosticsLog.Warning("SaveSnapshot", "Automatic post-exit save snapshot skipped.", ex);
            }

            if (_downloads is { } downloads)
            {
                var cloud = downloads.CreateCloudSaveSync(snapshots, _ => _gameSession is not null);
                var result = await cloud.RunAutomaticAfterSessionAsync(game, ct);
                if (result is { FinalState: CloudSaveComparisonState.Conflict })
                {
                    var comparison = await cloud.InspectAsync(game, null, ct);
                    var choice = await ShowSaveConflictDialogAsync(game.Title, comparison);
                    if (choice == SaveConflictResolution.KeepLocal)
                        await cloud.SyncWithResolutionAsync(game, CloudSaveResolution.KeepLocalUpload, null, "PostExitConflict", ct);
                    else if (choice == SaveConflictResolution.UseCloud)
                        await cloud.SyncWithResolutionAsync(game, CloudSaveResolution.UseRemoteDownload, null, "PostExitConflict", ct);
                    else if (choice == SaveConflictResolution.KeepBothSnapshot)
                    {
                        try { await snapshots.CreateAsync(game.Id, cancellationToken: ct); } catch { }
                        await cloud.SyncWithResolutionAsync(game, CloudSaveResolution.UseRemoteDownload, null, "PostExitConflict", ct);
                    }
                }
                else if (result is { Succeeded: true } && result.Direction != "None" && !_closed)
                {
                    ShowToast($"Cloud saves synced ({result.Direction}) for {game.Title}.");
                }
            }
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("CloudSaveSync", "Post-exit save automation skipped.", ex);
        }
    }

    private static async Task StopTrackingAsync(LinuxGameSession session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Game session", "Could not finalize game session", error); }
    }

    private async Task<ProcessStartInfo> PrepareLocalLaunchAsync(GameCopy copy, CancellationToken cancellationToken)
    {
        var store = _session!.Store;
        var configuration = copy.StableId is { Length: > 0 } id
            ? await store.GetLinuxRuntimeAsync(id, cancellationToken) : null;
        LaunchLess.Desktop.Models.Emulation.EmulatorProfile? emulatorProfile = null;
        string? systemKey = null;
        LaunchLess.Desktop.Models.Emulation.RomGameExtras? romExtras = null;
        if (copy.Store == "Emulador")
        {
            var resolved = await store.ResolveEmulatedCopyAsync(copy, cancellationToken);
            copy = resolved.Copy;
            emulatorProfile = resolved.Profile;
            systemKey = resolved.SystemKey;
            romExtras = await store.GetRomGameExtrasAsync(copy.Id, cancellationToken);

            var activePresetKey = LaunchLess.Desktop.Services.Emulation.EmulatorPresetCatalog
                .MatchPresetByExecutable(copy.LaunchTarget)?.PresetKey ?? emulatorProfile?.PresetKey;
            if (File.Exists(copy.ExternalId)
                && LaunchLess.Desktop.Services.Emulation.RomArchiveExtractorService.ShouldExtractBeforeLaunch(copy.ExternalId, activePresetKey))
            {
                var extractor = new LaunchLess.Desktop.Services.Emulation.RomArchiveExtractorService();
                var extracted = await extractor.ExtractPrimaryRomAsync(copy.ExternalId, systemKey, cancellationToken);
                copy = copy with { ExternalId = extracted.ExtractedFilePath };
            }
            if (emulatorProfile is not null)
            {
                try { await LaunchLess.Desktop.Services.Emulation.EmulatorSaveManagerService.RegisterEmulatorSaveTargetsForGameAsync(store, copy.GameId, emulatorProfile, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { AppDiagnosticsLog.Warning("LinuxLaunch", "Save target auto-registration skipped.", ex); }
            }
        }
        var allPrefs = await store.GetAllPreferencesAsync(cancellationToken);
        var defaultProton = allPrefs.GetValueOrDefault(LinuxGameCompatibility.DefaultProtonPreference);
        var hud = PerformanceHudSettings.FromPreferences(allPrefs);
        var globalDefaults = new LinuxGameRuntime(
            LinuxRuntimeKind.Auto, null, null,
            UseGameMode: string.Equals(allPrefs.GetValueOrDefault("linux.wrappers.gamemode"), "true", StringComparison.OrdinalIgnoreCase),
            UseMangoHud: string.Equals(allPrefs.GetValueOrDefault("linux.wrappers.mangohud"), "true", StringComparison.OrdinalIgnoreCase),
            UseGamescope: string.Equals(allPrefs.GetValueOrDefault("linux.wrappers.gamescope"), "true", StringComparison.OrdinalIgnoreCase),
            GamescopeArgs: allPrefs.GetValueOrDefault("linux.wrappers.gamescopeArgs") ?? "",
            PreferDedicatedGpu: string.Equals(allPrefs.GetValueOrDefault("linux.wrappers.dgpu"), "true", StringComparison.OrdinalIgnoreCase),
            EnvironmentOverrides: null);
        var startInfo = _compatibility!.PrepareLaunch(copy, configuration ?? new(), defaultProton, defaults: globalDefaults, hud: hud);

        // Apply per-game launch argument & environment overrides
        if (_coreServices is { } core && copy.GameId > 0)
        {
            var automation = await core.LaunchToolRunner.GetGameLaunchAutomationAsync(copy.GameId, cancellationToken);
            LinuxGameLaunchToolRunner.ApplyOverridesToStartInfo(startInfo, automation.Overrides);
        }

        if (copy.Store == "Emulador" && emulatorProfile is not null)
        {
            var layerDoc = await LaunchLess.Desktop.Services.Emulation.EmulatorLayeredConfigService.LoadAsync(store, cancellationToken);
            var resolvedLayers = LaunchLess.Desktop.Services.Emulation.EmulatorLayeredConfigService.Resolve(
                layerDoc,
                emulatorProfile.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                systemKey,
                copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(romExtras?.ShaderPresetPath)
                && string.IsNullOrWhiteSpace(resolvedLayers.Effective.ShaderPresetPath))
            {
                resolvedLayers = resolvedLayers with
                {
                    Effective = resolvedLayers.Effective with { ShaderPresetPath = romExtras.ShaderPresetPath }
                };
            }
            string? bezelCfg = null;
            if (!string.IsNullOrWhiteSpace(romExtras?.BezelPath) && File.Exists(romExtras.BezelPath))
            {
                var bezelDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "Bezels");
                bezelCfg = await LaunchLess.Desktop.Services.Emulation.RetroArchShaderCatalogService
                    .EnsureBezelOverlayCfgAsync(romExtras.BezelPath, bezelDir, cancellationToken);
            }
            var tempCfgDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "LayeredConfigs");
            var layeredArgs = LaunchLess.Desktop.Services.Emulation.EmulatorLayeredConfigService.ApplyToLaunchArguments(
                emulatorProfile, resolvedLayers, tempCfgDir, startInfo.ArgumentList.ToArray(), bezelCfg);
            startInfo.ArgumentList.Clear();
            foreach (var arg in layeredArgs) startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    private async void SaveBackupClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _gameSession is not null
            || _gamesView.SelectedItem is not LibraryEntry { CanPlay: true, GameId: { } id } entry) return;

        await RunLibraryOperationAsync(async () =>
        {
            string? prefix = null;
            if (entry is { SteamDistribution: null, LocalCopy: { StableId: { Length: > 0 } stableId } copy })
            {
                var configuration = await session.Store.GetLinuxRuntimeAsync(stableId, _closing.Token) ?? new LinuxGameRuntime();
                var kind = configuration.Kind == LinuxRuntimeKind.Auto ? LinuxGameCompatibility.DetectRuntime(copy.LaunchTarget) : configuration.Kind;
                if (kind == LinuxRuntimeKind.Proton) prefix = _compatibility!.ResolvePrefix(copy, configuration.WinePrefixPath);
            }
            if (_closed) return;

            using var tool = new LudusaviToolService(session.ProfileDataRoot, _ => _gameSession is not null, winePrefix: prefix);
            var snapshots = new GameSaveSnapshotService(session.Store, _ => _gameSession is not null);
            var dialog = new SaveBackupWindow(tool, id, entry.Title, session.Store, snapshots);
            _saveBackupDialog = dialog;
            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally
            {
                _saveBackupDialog = null;
                if (!_closed) _gamesView.Focus();
            }
        });
    }

    private async void CloudSavesClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library || _downloads is not { } downloads || _gameSession is not null
            || _gamesView.SelectedItem is not LibraryEntry { Game: { } game, LocalCopy: { } copy } entry) return;
        var isEmulated = copy.Store == "Emulador";
        var isProtonCloud = copy.Store is ("Epic" or "GOG")
            && entry.ManagedInstallation?.TargetPlatform == DownloadTargetPlatform.LinuxProton;
        if (!isEmulated && !isProtonCloud) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            string? prefix = null;
            if (!isEmulated && !string.IsNullOrWhiteSpace(copy.StableId))
            {
                var runtime = await library.Store.GetLinuxRuntimeAsync(copy.StableId, ct);
                prefix = _compatibility!.ResolvePrefix(copy, runtime?.WinePrefixPath);
            }
            else if (isEmulated)
            {
                var (_, profile, _) = await library.Store.ResolveEmulatedCopyAsync(copy, ct);
                if (profile is not null)
                    prefix = LaunchLess.Desktop.Services.Emulation.EmulatorSaveManagerService.DiscoverEmulatorSaveDirectories(profile).FirstOrDefault();
            }
            var snapshots = new GameSaveSnapshotService(library.Store, _ => _gameSession is not null);
            var cloud = downloads.CreateCloudSaveSync(snapshots, _ => _gameSession is not null);
            var config = await cloud.GetConfigAsync(game.Id, ct);
            if (isEmulated && string.IsNullOrWhiteSpace(config.LocalPathOverride) && !string.IsNullOrWhiteSpace(prefix))
                config = config with { LocalPathOverride = prefix };
            if (_closed) return;
            var dialog = new CloudSaveWindow(cloud, snapshots, game, copy, prefix, config);
            _cloudSaveDialog = dialog;
            _gamepadBaseline = true;
            try { await ShowOwnedDialogAsync(dialog); }
            finally { _cloudSaveDialog = null; if (!_closed) _gamesView.Focus(); }
        });
    }

    private async void ShowCompatibility()
    {
        if (_session is not { } session || _compatibility is not { } compatibility
            || _gamesView.SelectedItem is not LibraryEntry { SteamAppId: null, LocalCopy: { StableId: { Length: > 0 } id } copy }) return;

        await RunLibraryOperationAsync(async () =>
        {
            var current = await session.Store.GetLinuxRuntimeAsync(id, _closing.Token) ?? new LinuxGameRuntime();
            var runtimes = await Task.Run(compatibility.FindProtonInstallations, _closing.Token);
            if (_closed) return;
            var dialog = new CompatibilityWindow(current, runtimes, prefix => compatibility.ResolvePrefix(copy, prefix),
                new ProtonReleaseInstaller(session.DataRoot));
            _compatibilityDialog = dialog;
            _gamepadBaseline = true;
            try
            {
                if (await ShowOwnedDialogAsync<CompatibilitySelection?>(dialog) is { } updated && !_closed)
                {
                    await session.Store.SaveLinuxRuntimeAsync(id, updated.Runtime, _closing.Token);
                    if (updated.UpdateDefaultProton)
                        await session.Store.SetPreferenceAsync(LinuxGameCompatibility.DefaultProtonPreference,
                            updated.Runtime.ProtonRuntimeId ?? "", _closing.Token);
                }
            }
            finally { _compatibilityDialog = null; }
        });
    }

    private async void ShowVideo()
    {
        if (_session is not { } library || _gamesView.SelectedItem is not LibraryEntry entry) return;
        await RunLibraryOperationAsync(async () =>
        {
            var cancellationToken = _closing.Token;
            var media = entry.GameId is { } gameId ? await library.Store.GetGameMediaPageAsync(gameId, 0, 40, cancellationToken) : [];
            var source = media.Select(item => item.Asset).FirstOrDefault(asset =>
                (asset.Kind is GameMediaKind.Trailer or GameMediaKind.PersonalClip) && asset.LocalPath is { } path
                && Path.IsPathFullyQualified(path) && File.Exists(path) && IsVideoFile(path))?.LocalPath;
            if (source is null && entry.LocalCopy is { Store: "Emulador" } emuCopy)
            {
                var extras = await library.Store.GetRomGameExtrasAsync(emuCopy.Id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(extras?.VideoSnapPath) && File.Exists(extras.VideoSnapPath) && IsVideoFile(extras.VideoSnapPath))
                    source = extras.VideoSnapPath;
                else
                {
                    var links = await LaunchLess.Desktop.Services.Emulation.RetroScrapingReviewService.LoadLocalMediaLinksAsync(library.Store, cancellationToken);
                    if (links.TryGetValue(emuCopy.ExternalId, out var link)
                        && !string.IsNullOrWhiteSpace(link.LocalSnapMediaPath)
                        && File.Exists(link.LocalSnapMediaPath)
                        && IsVideoFile(link.LocalSnapMediaPath))
                        source = link.LocalSnapMediaPath;
                }
            }
            if (source is null && (entry.SteamAppId ?? entry.SteamMediaId) is { } appIdText
                && uint.TryParse(appIdText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedAppId)
                && parsedAppId > 0)
            {
                var policy = new MediaPolicyService(library.Store);
                await policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
                    MediaRequestTrigger.Manual, cancellationToken);
                await policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.Streaming,
                    MediaRequestTrigger.Manual, cancellationToken);
                using var trailers = new SteamStoreTrailerProvider();
                source = (await trailers.FindPlayableTrailersForAppAsync(parsedAppId, cancellationToken)).FirstOrDefault()?.PlayableUri.AbsoluteUri;
            }
            if (_closed) return;
            if (source is null)
            {
                _status.Text = "No playable video is available for this game.";
                return;
            }

            await PlayMediaSourceAsync(entry.Title, source);
        });
    }

    private static bool IsVideoFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".webm" or ".mkv" or ".mov";

    private void OpenConsoleSearch()
    {
        Control<Border>("LibraryHeader").IsEnabled = false;
        Control<Grid>("LibraryWorkspace").IsEnabled = false;
        _consoleSearch.Open(Control<TextBox>("SearchBox").Text ?? "");
    }

    private void CloseConsoleSearch(string? query)
    {
        _consoleSearch.IsVisible = false;
        Control<Border>("LibraryHeader").IsEnabled = true;
        Control<Grid>("LibraryWorkspace").IsEnabled = true;
        if (query is not null) Control<TextBox>("SearchBox").Text = query;
        _gamesView.Focus();
    }

    private async void ShowQuickMenu()
    {
        if (_quickMenu is not null || _closed) return;
        try
        {
            var inConsole = _activeConsoleShell is not null || Classes.Contains("console");
            var menu = new QuickMenuWindow(new LinuxQuickControls(_launcher), _session?.Store, _gameSession,
                _musicSettings, SetConsoleMusic, inConsole, _gamepad?.BatteryPercentage(),
                _discordEnabled, SetDiscordPresenceEnabled, _paths, _coreServices?.Platform.SessionRegistry, ApplyPerformanceHudLive);
            _quickMenu = menu;
            _gamepadBaseline = true;
            QuickMenuResult result;
            try { result = await ShowOwnedDialogAsync<QuickMenuResult>(menu); }
            finally
            {
                _quickMenu = null;
                if (!_closed)
                {
                    if (_activeConsoleShell is { IsVisible: true } shell) shell.Activate();
                    else _gamesView.Focus();
                }
            }
            if (_closed) return;
            if (result == QuickMenuResult.Exit || (result == QuickMenuResult.Desktop
                && Environment.GetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION") == "1"))
            {
                _activeConsoleShell?.Close();
                Close();
            }
            else if (result == QuickMenuResult.Desktop)
            {
                if (_activeConsoleShell is { } activeShell) activeShell.Close();
                else SetConsoleMode(false);
            }
            else if (result == QuickMenuResult.ChangeTheme)
            {
                await OpenQuickChangeThemeAsync();
            }
        }
        catch (Exception ex)
        {
            _quickMenu = null;
            AppDiagnosticsLog.Warning("Linux quick menu", "Failed to open quick menu.", ex);
        }
    }

    private async void AddGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a game executable",
                AllowMultiple = false
            });
            if (_closed || selected.Count == 0) return;
            if (selected[0].TryGetLocalPath() is not { } path)
                throw new InvalidOperationException("Choose a file on this computer.");

            var windowsGame = string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
            var title = windowsGame ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
            await session.Store.SaveGameAsync(new GameDraft(title, windowsGame ? "Windows" : "Linux",
                path, "", "", null, "", ""), cancellationToken: _closing.Token);
            await RefreshLibraryAsync();
        });
    }

    private async void EditGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library || _gameSession is not null
            || _gamesView.SelectedItem is not LibraryEntry { Game: { } game } entry) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var note = await library.Store.GetGameNoteAsync(game.Id, ct);
            if (_closed) return;
            var local = entry.LocalCopy is { Store: "Equipo" } copy ? copy : null;
            var emulated = entry.LocalCopy is { Store: "Emulador" } emuCopy ? emuCopy : null;
            var collections = _collectionsById.Where(collection => collection.Value.Contains(game.Id)).Select(collection => collection.Key).ToArray();
            var dialog = new GameEditorWindow(game, note, local, collections, library.Store, emulated);
            _gameEditor = dialog;
            _gamepadBaseline = true;
            try
            {
                if (await dialog.ShowDialog<GameDetailsUpdate?>(this) is not { } edit || _closed) return;
                await library.Store.SaveGameDetailsAsync(edit, ct);
                await RefreshLibraryAsync();
            }
            finally { _gameEditor = null; if (!_closed) _gamesView.Focus(); }
        });
    }

    private async void ImportRomsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _emulators is not { } emulators) return;
        await RunLibraryOperationAsync(async () =>
        {
            var cancellationToken = _closing.Token;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a ROM folder" });
            if (_closed || folders.Count == 0) return;
            var folderPath = folders[0].TryGetLocalPath() ?? throw new InvalidOperationException("Choose a folder on this computer.");
            var detected = await Task.Run(() => emulators.FindAsync(cancellationToken), cancellationToken);
            if (_closed) return;
            if (detected.Count == 0) throw new InvalidOperationException("No supported emulator was found on this computer.");

            var dialog = new EmulationImportWindow(detected, EmulationSystemCatalog.GuessSystemForFolder(folderPath)?.Key);
            if (await dialog.ShowDialog<RomImportSelection?>(this) is not { } selection || _closed) return;

            var known = await session.Store.GetRomScanFoldersAsync(cancellationToken);
            var conflicting = known.Any(folder => folder.SystemKey == selection.System.Key && folder.FolderPath != folderPath
                && string.Equals(folder.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase));
            if (conflicting) throw new InvalidOperationException("This library already has a ROM folder with the same spelling and different letter case.");

            var profile = selection.Emulator with { SystemKey = selection.System.Key };
            var profiles = await session.Store.GetEmulatorProfilesAsync(cancellationToken);
            profile = profiles.FirstOrDefault(existing => existing.IsEnabled && existing.ExecutablePath == profile.ExecutablePath
                && existing.SystemKey == profile.SystemKey && existing.ArgumentsTemplate == profile.ArgumentsTemplate)
                ?? await session.Store.SaveEmulatorProfileAsync(profile, cancellationToken);
            var folder = await session.Store.SaveRomScanFolderAsync(new RomScanFolder(0, folderPath, selection.System.Key,
                selection.System.RaConsoleId, profile.Id, selection.IncludeSubfolders, "", true, null), cancellationToken);

            var scanner = new RomScannerService(session.Store, new RomHashCalculator());
            var progress = new Progress<string>(message => { if (!_closed) _status.Text = message; });
            var preview = await Task.Run(() => scanner.ScanFolderAsync(folder, profile, progress: progress, ct: cancellationToken), cancellationToken);
            var report = await session.Store.ImportScannedRomsAsync(folder, profile, preview.Candidates, markMissingInFolder: false, ct: cancellationToken);
            if (_coreServices is { } core)
            {
                var updatedFolders = await session.Store.GetRomScanFoldersAsync(cancellationToken);
                core.RomWatcher.UpdateWatchedFolders(updatedFolders);
            }
            await RefreshLibraryAsync();
            _status.Text = $"Added {report.Added} ROMs and updated {report.Updated + report.Relocated}.";
        });
    }

    private async void EpicConnectionClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library || _downloads is not { } downloads) return;
        await RunLibraryOperationAsync(async () =>
        {
            var dialog = new EpicConnectionWindow(library.Store, downloads.EpicConnection);
            await ShowOwnedDialogAsync(dialog);
            if (dialog.Connected && !_closed && _coreServices is { } core) await core.NotifyAccountConnectedAsync("Epic", _closing.Token);
            if (!_closed) await RefreshLibraryAsync();
        });
    }

    private async void StoreConnectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string store } || _session is not { } library || _downloads is not { } downloads) return;
        await RunLibraryOperationAsync(async () =>
        {
            if (string.Equals(store, "GOG", StringComparison.OrdinalIgnoreCase) && _coreServices is { } gogCore)
            {
                await OpenGogEmbeddedLoginAsync(gogCore, downloads);
                return;
            }
            var dialog = new StoreConnectionWindow(store, library.Store, downloads);
            _storeDialog = dialog;
            _gamepadBaseline = true;
            try { await ShowOwnedDialogAsync(dialog); }
            finally { _storeDialog = null; if (!_closed) _gamesView.Focus(); }
            if (!_closed) await RefreshLibraryAsync();
        });
    }

    private async Task OpenGogEmbeddedLoginAsync(AvaloniaCoreServices core, LinuxDownloadQueue downloads)
    {
        var browser = EmbeddedBrowserWindow.CreateGogLogin(core, (callback, ct) => downloads.ConnectGogAsync(callback, ct));
        _gamepadBaseline = true;
        try { await ShowOwnedDialogAsync(browser); }
        finally { if (!_closed) _gamesView.Focus(); }
        if (browser.CapturedSession && !_closed)
        {
            await core.NotifyAccountConnectedAsync("GOG", _closing.Token);
            if (!_closed) await RefreshLibraryAsync();
        }
    }

    private async void ProfilesClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        if (UseEmbeddedDesktopSections)
        {
            OpenEmbeddedProfileDashboard();
            return;
        }
        await OpenProfileManagerModalAsync();
    }

    private async Task OpenProfileManagerModalAsync()
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var current = await session.Store.GetActiveLocalProfileIdAsync(ct);
            var available = await session.Store.GetLocalProfilesAsync(ct);
            var framePaths = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var p in available)
                framePaths[p.Id] = await SteamAvatarSyncCore.GetAvatarFramePathAsync(session.Store, p.Id, ct);
            if (_closed) return;
            var dialog = new ProfileWindow(available, current, session.Store.AppDataRoot, framePaths);
            _profileDialog = dialog;
            _gamepadBaseline = true;
            ProfileSelection? selection;
            try { selection = await dialog.ShowDialog<ProfileSelection?>(this); }
            finally
            {
                _profileDialog = null;
                if (!_closed) _gamesView.Focus();
            }
            if (selection is null || _closed) return;
            if (selection.CustomizeNew)
            {
                await OpenAppearanceWizardAsync(null, quickThemeOnly: false);
                return;
            }
            if (selection.EditProfileId is { } editId)
            {
                var target = available.FirstOrDefault(p => p.Id == editId);
                if (target is not null)
                    await OpenAppearanceWizardAsync(target, quickThemeOnly: false);
                return;
            }
            var next = selection.Id;
            if (selection.NewName is { } name) next = (await session.Store.CreateLocalProfileAsync(name, ct)).Id;
            if (next is null || next == current) return;
            await SwitchToProfileAsync(session, next, ct);
        });
    }

    private async Task OpenDownloadsAsync(LibraryStore store)
    {
        var downloads = new LinuxDownloadQueue(store, _secrets!, _paths!.RuntimeDirectory);
        downloads.InstallationChanged += DownloadInstalled;
        try { await downloads.InitializeAsync(_closing.Token); }
        catch { await downloads.DisposeAsync(); throw; }
        if (_closed || _finishingBeforeClose) await downloads.DisposeAsync();
        else
        {
            _downloads = downloads;
            _coreServices?.AttachDownloadQueue(downloads);
        }
    }

    private async Task CloseDownloadsAsync()
    {
        if (_downloads is not { } downloads) return;
        _downloads = null;
        downloads.InstallationChanged -= DownloadInstalled;
        try { await downloads.DisposeAsync(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Linux downloads", $"Queue shutdown error ({error.GetType().Name})."); }
    }

    private void DownloadInstalled() => Dispatcher.UIThread.Post(async () =>
    {
        if (_closed || _finishingBeforeClose) return;
        if (_notificationDownloadCompleteEnabled)
            EnqueueNotice("download-installed", Loc.T("UiDownloads", "Downloads"), Loc.T("UiDownloadCompletedMessage", "A game installation completed."));
        if (_busy) _pendingInstallationRefresh = true;
        else await RunLibraryOperationAsync(RefreshLibraryAsync);
    });

    private async void InstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_downloads is not { } downloads || _paths is not { } paths
            || _gamesView.SelectedItem is not LibraryEntry { DownloadCopy: { } copy } entry) return;
        await RunLibraryOperationAsync(async () =>
        {
            var folder = File.Exists("/.flatpak-info") ? Path.Combine(paths.DataHome, "launchless-games") : Path.Combine(paths.HomeDirectory, "Games", "LaunchLess");
            var dialog = new InstallGameWindow(entry.Title, folder, allowNative: copy.Store == "GOG", entry.ManagedInstallation,
                supportsDlc: copy.Store is "Epic" or "GOG");
            _installDialog = dialog;
            _gamepadBaseline = true;
            try
            {
                if (await ShowOwnedDialogAsync<InstallGameSelection?>(dialog) is not { } selected || _closed) return;
                await downloads.EnqueueAsync(copy, entry.Title, selected.Folder, selected.Platform, ct: _closing.Token,
                    operation: selected.Operation, language: selected.Language,
                    dlcSelectionMode: selected.DlcSelectionMode, selectedDlcIds: selected.SelectedDlcIds);
                _status.Text = $"Added {entry.Title} to Downloads.";
            }
            finally { _installDialog = null; if (!_closed) _gamesView.Focus(); }
        });
    }

    private void DownloadsClicked(object? sender, RoutedEventArgs e)
    {
        if (_downloads is not { } downloads) return;
        var dialog = new DownloadsWindow(downloads, _session?.Store) { EmbeddedHostWindow = this };
        EmbedSectionWindow("downloads", dialog,
            onActivate: () => dialog.ActivateEmbedded(),
            onCleanup: () => dialog.DeactivateEmbedded());
    }

    private async Task RunLibraryOperationAsync(Func<Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        Control<Button>("AddButton").IsEnabled = false;
        Control<Button>("ImportRomsButton").IsEnabled = false;
        Control<Button>("EpicButton").IsEnabled = false;
        Control<Button>("GogButton").IsEnabled = false;
        Control<Button>("AmazonButton").IsEnabled = false;
        Control<Button>("RefreshButton").IsEnabled = false;
        Control<Button>("FiltersButton").IsEnabled = false;
        UpdateSelection();
        try { await operation(); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) RecordError("Library", error); }
        finally
        {
            if (_pendingInstallationRefresh && !_closed && !_finishingBeforeClose)
            {
                _pendingInstallationRefresh = false;
                try { await RefreshLibraryAsync(); }
                catch (Exception error) { if (!_closed) RecordError("Library", error); }
            }
            _busy = false;
            if (!_closed)
            {
                Control<Button>("AddButton").IsEnabled = _session is not null;
                Control<Button>("ImportRomsButton").IsEnabled = _session is not null;
                Control<Button>("EpicButton").IsEnabled = _session is not null;
                Control<Button>("GogButton").IsEnabled = _session is not null;
                Control<Button>("AmazonButton").IsEnabled = _session is not null;
                Control<Button>("RefreshButton").IsEnabled = _session is not null;
                Control<Button>("FiltersButton").IsEnabled = _session is not null;
                UpdateSelection();
            }
        }
    }

    private void RecordError(string category, Exception error)
    {
        AppDiagnosticsLog.Warning(category, "", error);
        _status.Text = error.Message;
    }

    private T Control<T>(string name) where T : Control => this.FindControl<T>(name)!;

    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await TriggerManualSyncAsync();
    private void SearchChanged(object? sender, TextChangedEventArgs e) { if (_gamesView is not null) FilterGames(); }
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_gamesView is not null) UpdateSelection(); }
    private void ModeClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDesktopApplicationLifetime) RequestToggleConsoleMode();
        else SetConsoleMode(!Classes.Contains("console"));
    }
    private void ConsoleSearchClicked(object? sender, RoutedEventArgs e) => OpenConsoleSearch();
    private void QuickMenuClicked(object? sender, RoutedEventArgs e) => ShowQuickMenu();
    private void CompatibilityClicked(object? sender, RoutedEventArgs e) => ShowCompatibility();
    private void VideoClicked(object? sender, RoutedEventArgs e) => ShowVideo();
    private async void UpdatesClicked(object? sender, RoutedEventArgs e) => await OpenUpdatesDialogAsync();
    private void PlayClicked(object? sender, RoutedEventArgs e) => PlayGame();
    private void GameDoubleTapped(object? sender, TappedEventArgs e) => PlayGame();
}
