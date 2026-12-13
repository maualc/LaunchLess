using LaunchLess.Core.Services.Sync;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private CommandPaletteWindow? _commandPalette;
    private MetadataSourcesWindow? _metadataSourcesDialog;
    private GameGroupManagerWindow? _gameGroupDialog;
    private bool _steamChatOpen;

    private void ConnectionsClicked(object? sender, RoutedEventArgs e) => _ = ShowConnectionsAsync();
    private void BrowserClicked(object? sender, RoutedEventArgs e) => _ = OpenBrowserAsync();
    private void StorefrontsClicked(object? sender, RoutedEventArgs e) => _ = OpenStorefrontsAsync();
    private void SteamChatClicked(object? sender, RoutedEventArgs e) => _ = OpenSteamChatAsync();
    private void GameGroupsClicked(object? sender, RoutedEventArgs e) => _ = OpenGameGroupManagerAsync();
    private void ManageSelectedGameGroupClicked(object? sender, RoutedEventArgs e) =>
        _ = OpenGameGroupManagerAsync((_gamesView.SelectedItem as LibraryEntry)?.GameId);
    private void SyncNowClicked(object? sender, RoutedEventArgs e) => _ = TriggerManualSyncAsync();

    private Task OpenBrowserAsync(string? url = null)
    {
        if (_coreServices is not { } core || _closed)
        {
            ShowToast("Core browser services are still initializing.");
            return Task.CompletedTask;
        }
        try
        {
            var win = EmbeddedBrowserWindow.CreateBrowser(core, url);
            EmbedSectionWindow("more", win, onCleanup: () => win.DeactivateEmbedded());
        }
        catch (Exception ex)
        {
            RecordError("Browser", ex);
        }
        return Task.CompletedTask;
    }

    private Task OpenStorefrontsAsync(string? storefrontKey = null)
    {
        if (_coreServices is not { } core || _closed)
        {
            ShowToast("Core storefront services are still initializing.");
            return Task.CompletedTask;
        }
        try
        {
            var win = EmbeddedBrowserWindow.CreateStorefronts(core, storefrontKey);
            EmbedSectionWindow("stores", win, onCleanup: () => win.DeactivateEmbedded());
        }
        catch (Exception ex)
        {
            RecordError("Storefronts", ex);
        }
        return Task.CompletedTask;
    }

    private async Task OpenSteamChatAsync(string? friendDisplayName = null)
    {
        if (_steamChatOpen || _closed) return;
        if (_coreServices is not { } core)
        {
            ShowToast("Core browser services are still initializing.");
            return;
        }
        _steamChatOpen = true;
        try
        {
            var win = EmbeddedBrowserWindow.CreateSteamChat(core, friendDisplayName);
            await win.ShowDialog(this);
        }
        catch (Exception ex)
        {
            RecordError("Steam Chat", ex);
        }
        finally
        {
            _steamChatOpen = false;
        }
    }

    private async Task OpenGameGroupManagerAsync(long? focusGameId = null)
    {
        if (_session is not { } session || _closed || _gameGroupDialog is not null) return;
        var dialog = new GameGroupManagerWindow(session.Store, focusGameId);
        _gameGroupDialog = dialog;
        _gamepadBaseline = true;
        try
        {
            await dialog.ShowDialog(this);
            if (dialog.Changed && !_closed)
            {
                await RefreshLibraryAsync();
                await RefreshSidebarFacetsAsync();
            }
        }
        finally
        {
            _gameGroupDialog = null;
            if (!_closed) _gamesView.Focus();
        }
    }

    private async Task TriggerManualSyncAsync()
    {
        var banner = Control<StackPanel>("ManualSyncProgress");
        if (_closed || banner.IsVisible) return;
        var core = _coreServices;
        var completed = 0;
        var failures = 0;
        void RecordResult(CoreSyncCompletedEventArgs result)
        {
            Interlocked.Increment(ref completed);
            if (!result.Succeeded) Interlocked.Increment(ref failures);
        }
        Control<TextBlock>("ManualSyncLabel").Text = Loc.T("UiSyncRunning", "Syncing…");
        banner.IsVisible = true;
        if (core is not null) core.SyncCoordinator.SyncCompleted += RecordResult;
        try
        {
            if (core is not null) await core.SyncCoordinator.SyncNowAsync(_closing.Token);
            if (_closed) return;
            await RefreshLibraryAsync();
            await RefreshSidebarFacetsAsync();
            if (!_closed)
                ShowToast(core?.SyncCoordinator.Status.HasPendingManualRequest == true
                    ? Loc.T("UiSyncQueued", "Sync queued")
                    : failures > 0 ? $"{Loc.T("UiSyncError", "Sync failed")} ({failures}/{completed})"
                    : completed > 0 ? Loc.T("UiSyncDone", "Sync complete")
                    : Loc.T("UiSyncSkipped", "Sync did not run. Check connection and account."));
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                RecordError("Sync", ex);
                ShowToast(Loc.T("UiSyncError", "Sync failed"));
            }
        }
        finally
        {
            if (core is not null) core.SyncCoordinator.SyncCompleted -= RecordResult;
            banner.IsVisible = false;
        }
    }

    private async Task ShowConnectionsAsync()
    {
        if (_session is not { } session || _closed) return;
        var callbacks = new LinuxConnectionsCallbacks(
            RefreshSteamAsync: () => RunLibraryOperationAsync(RefreshLibraryAsync),
            OpenEpicAsync: async () =>
            {
                if (_downloads is not { } downloads || _closed) return;
                var dialog = new EpicConnectionWindow(session.Store, downloads.EpicConnection);
                await ShowOwnedDialogAsync(dialog);
                if (dialog.Connected && !_closed && _coreServices is { } core) await core.NotifyAccountConnectedAsync("Epic", _closing.Token);
                if (!_closed) await RefreshLibraryAsync();
            },
            OpenStoreAsync: async store =>
            {
                if (_downloads is not { } downloads || _closed) return;
                if (string.Equals(store, "GOG", StringComparison.OrdinalIgnoreCase) && _coreServices is { } gogCore)
                {
                    await OpenGogEmbeddedLoginAsync(gogCore, downloads);
                    return;
                }
                var dialog = new StoreConnectionWindow(store, session.Store, downloads);
                _storeDialog = dialog;
                _gamepadBaseline = true;
                try { await ShowOwnedDialogAsync(dialog); }
                finally { _storeDialog = null; }
                if (!_closed) await RefreshLibraryAsync();
            },
            DisconnectStoreAsync: async store =>
            {
                if (_downloads is not { } downloads || _closed) return;
                await downloads.DisconnectStoreAsync(store, _closing.Token);
                if (!_closed) await RefreshLibraryAsync();
            },
            OpenExternalImportAsync: () =>
            {
                var btn = Control<Button>("ExternalImportButton");
                if (btn.IsEnabled) btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return Task.CompletedTask;
            },
            OnLibraryChangedAsync: async () =>
            {
                if (!_closed) await RefreshLibraryAsync();
            });

        var dialog = new ConnectionsWindow(session.Store, _secrets, callbacks, null, null, null, _coreServices);
        if (UseEmbeddedDesktopSections)
        {
            dialog.EmbeddedHostWindow = this;
            EmbedSectionWindow("connections", dialog,
                onActivate: () => dialog.ActivateEmbedded(),
                onCleanup: () => dialog.DeactivateEmbedded());
            return;
        }
        await ShowOwnedDialogAsync(dialog);
    }

    private async Task ShowMetadataSourcesAsync()
    {
        if (_session is not { } session || _closed || _metadataSourcesDialog is not null) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        List<IGameMetadataProvider> providers = [];
        if (_coreServices is { } core)
        {
            providers.Add(core.IgdbProvider);
        }
        if (_secrets is { } protector)
        {
            var creds = new RetroScraperCredentialStore(session.Store, protector);
            providers.Add(new ScreenScraperMetadataProvider(http, creds));
            providers.Add(new TheGamesDbMetadataProvider(http, creds));
        }

        var dialog = new MetadataSourcesWindow(
            session.Store,
            providersOverride: providers,
            secrets: _secrets,
            imageStore: _coreServices?.MetadataImages);
        _metadataSourcesDialog = dialog;
        _gamepadBaseline = true;
        try
        {
            await dialog.ShowDialog(this);
            if (dialog.AppliedChanges && !_closed)
                await RefreshLibraryAsync();
        }
        finally { _metadataSourcesDialog = null; if (!_closed) _gamesView.Focus(); }
    }

    private Task ShowEmulationManagementAsync()
    {
        if (_session is not { } session || _closed) return Task.CompletedTask;
        var hub = new DesktopEmulationHubWindow(
            session.Store,
            secrets: _secrets,
            coreServices: _coreServices,
            onOpenGame: game =>
            {
                var match = _entries.FirstOrDefault(e => e.Game?.Id == game.Id);
                if (match is not null) OpenGameDetailView(match);
            },
            onScanRomsAsync: async () =>
            {
                var scanner = new LaunchLess.Desktop.Services.Emulation.RomScannerService(
                    session.Store,
                    new LaunchLess.Desktop.Services.Emulation.RomHashCalculator());
                var report = await scanner.ScanAndImportAllEnabledFoldersAsync(ct: _closing.Token);
                await RefreshLibraryAsync();
                await RefreshSidebarFacetsAsync();
                ShowToast($"ROM scan complete · {report.Added} added, {report.Updated} updated.");
            },
            onLibraryChangedAsync: async () =>
            {
                await RefreshLibraryAsync();
                await RefreshSidebarFacetsAsync();
            })
        {
            EmbeddedHostWindow = this
        };
        EmbedSectionWindow("emulation", hub,
            onActivate: () => hub.ActivateEmbedded(),
            onCleanup: () => hub.DeactivateEmbedded());
        return Task.CompletedTask;
    }

    private async void ShowCommandPalette()
    {
        if (_busy || _closed || _session is null || _commandPalette is not null) return;
        var entries = _entries.ToDictionary(entry => entry.Game?.Id ?? CreateDiscoveredSteamGame(entry).Id);
        var games = entries.Values.Select(entry => entry.Game ?? CreateDiscoveredSteamGame(entry)).ToArray();
        CommandPaletteAction[] actions =
        [
            new("sync-now", Loc.T("UiSyncNow", "Sync now"), "Run a manual sync across connected libraries, achievements, and offers", "sync, refresh, update, accounts", "LaunchLess", () => _ = TriggerManualSyncAsync()),
            new("integrated-browser", Loc.T("UiBrowser", "Integrated Browser"), "Open the built-in LaunchLess Chromium browser", "browser, web, cef, internet", "LaunchLess", () => _ = OpenBrowserAsync()),
            new("storefronts-hub", Loc.T("UiStorefronts", "Storefronts"), "Browse all 12 PC storefronts with isolated sign-in profiles", "storefronts, steam, epic, gog, xbox, ea, ubisoft, itch", "LaunchLess", () => _ = OpenStorefrontsAsync()),
            new("steam-chat", Loc.T("UiSteamChat", "Steam Chat"), "Open Steam Friends & Chat in the integrated browser", "steam, chat, friends, messages", "LaunchLess", () => _ = OpenSteamChatAsync()),
            new("game-groups", Loc.T("UiGameGroups", "Game groups & duplicates"), "Detect probable duplicate games across stores, merge/split copies, and set primary copy", "groups, duplicates, merge, split, copies", "LaunchLess", () => _ = OpenGameGroupManagerAsync()),
            ButtonCommand("DownloadsButton", Loc.T("UiDownloads", "Downloads"), "Manage installs, repairs and scheduled downloads", "queue, install, repair"),
            ButtonCommand("FiltersButton", Loc.T("UiFilters", "Library filters"), "Apply a saved library filter", "favorites, search"),
            ButtonCommand("SurpriseButton", Loc.T("UiSurpriseMe", "Surprise me"), "Pick a random game using pool and HLTB duration filters", "roulette, random, wheel, hltb"),
            ButtonCommand("ProfilesButton", Loc.T("UiProfiles", "Local profiles"), "Switch or create a local profile", "profile, user"),
            ButtonCommand("ActivityButton", Loc.T("UiActivity", "Profile activity"), "View playtime, streaks and your year in review", "profile, sessions, statistics"),
            ButtonCommand("NewsButton", Loc.T("UiNews", "Gaming news"), "Read the latest gaming headlines", "discovery, RSS, feeds"),
            new("news-feeds", "Manage news feeds (RSS)", "Add, remove, or toggle RSS gaming news feeds", "news, rss, feeds, sources", "LaunchLess", () => _ = OpenNewsAsync(startInFeedManager: true)),
            ButtonCommand("OffersButton", Loc.T("UiOffers", "Offers and wishlist"), "Browse store deals and track games", "discounts, free, stores"),
            ButtonCommand("PluginsButton", Loc.T("UiPlugins", "Plugins"), "Manage plugin packages and permissions", "extensions, .NET, safe mode"),
            ButtonCommand("ExternalImportButton", Loc.T("UiImportDiagnostics", "Import Heroic / Lutris & Diagnostics"), "Import installed games from Heroic or Lutris, or export sanitized diagnostics", "heroic, lutris, import, diagnostics, logs"),
            ButtonCommand("CapturesButton", Loc.T("UiCaptures", "Personal captures"), "Browse screenshots and play recorded clips", "screenshots, media, video"),
            ButtonCommand("ConnectionsButton", Loc.T("UiConnections", "Connections hub"), "Manage Steam, Epic, GOG, Amazon, itch.io, RetroAchievements and local launchers", "connections, steam, epic, gog, amazon, itch, retroachievements, battlenet, xbox, ea, ubisoft, rockstar"),
            ButtonCommand("EpicButton", "Epic Games", "Connect or sync an Epic account", "connections, library, accounts"),
            ButtonCommand("GogButton", "GOG", "Connect or sync a GOG account", "connections, library, accounts"),
            ButtonCommand("AmazonButton", "Amazon Games", "Connect or sync an Amazon account", "connections, library, accounts"),
            ButtonCommand("QuickMenuButton", Loc.T("UiQuickMenu", "Quick menu"), "Adjust Linux system controls", "audio, brightness, power"),
            new("change-theme", Loc.T("UiChangeTheme", "Change theme & background"), "Open the visual theme and Console backdrop picker", "theme, light, dark, backdrop, wallpaper", "LaunchLess", () => _ = OpenQuickChangeThemeAsync()),
            new("metadata-sources", Loc.T("UiMetadata", "Metadata sources & credentials"), "Order metadata providers, configure IGDB/ScreenScraper/TheGamesDB, and run metadata & artwork batches", "metadata, providers, priority, rules, igdb, screenscraper, artwork", "LaunchLess", () => _ = ShowMetadataSourcesAsync()),
            new("emulation-hub", Loc.T("UiEmulation", "Emulation, BIOS & save states"), "Verify BIOS, layered emulator settings, retro review and save states", "emulation, bios, duckstation, retroarch, states, roms", "LaunchLess", () => _ = ShowEmulationManagementAsync()),
            ButtonCommand("UpdatesButton", Loc.T("UiUpdates", "Updates"), "Check for a newer LaunchLess version", "release, update"),
            ButtonCommand("ModeButton", Classes.Contains("console") ? Loc.T("UiDesktop", "Switch to Desktop") : Loc.T("UiConsole", "Switch to Console"), "Change library mode", "fullscreen, desktop, console")
        ];
        var palette = new CommandPaletteWindow(games, actions, game => entries[game.Id].CanPlay);
        _commandPalette = palette;
        CommandPaletteResult? result;
        try { result = await palette.ShowDialog<CommandPaletteResult?>(this); }
        finally { _commandPalette = null; }
        if (_closed || result is null) return;
        if (result.Action is { } command)
        {
            command.Execute();
            return;
        }
        if (result.Game is not { } game || !entries.TryGetValue(game.Id, out var selected)) return;
        if (!_gamesView.Items.Contains(selected))
        {
            _activeFilter = null;
            _quickFilter = "all";
            _sidebarFilter = "all";
            Control<Button>("FiltersButton").Content = Loc.T("UiFilters", "Filters");
            Control<TextBox>("SearchBox").Text = "";
            UpdateQuickFilterPillsUi();
            FilterGames();
        }
        _gamesView.SelectedItem = selected;
        _gamesView.ScrollIntoView(selected);
        _gamesView.Focus();
    }

    private CommandPaletteAction ButtonCommand(string control, string title, string description, string keywords)
        => new(control, title, description, keywords, "LaunchLess", () =>
        {
            var button = Control<Button>(control);
            if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
}
