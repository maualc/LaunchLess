using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private CommandPaletteWindow? _commandPalette;
    private MetadataSourcesWindow? _metadataSourcesDialog;
    private EmulationManagementWindow? _emulationDialog;
    private ConnectionsWindow? _connectionsDialog;

    private void ConnectionsClicked(object? sender, RoutedEventArgs e) => _ = ShowConnectionsAsync();

    private async Task ShowConnectionsAsync()
    {
        if (_session is not { } session || _closed || _connectionsDialog is not null) return;
        var callbacks = new LinuxConnectionsCallbacks(
            RefreshSteamAsync: () => RunLibraryOperationAsync(RefreshLibraryAsync),
            OpenEpicAsync: async () =>
            {
                if (_downloads is not { } downloads || _closed) return;
                await new EpicConnectionWindow(session.Store, downloads.EpicConnection).ShowDialog(this);
                if (!_closed) await RefreshLibraryAsync();
            },
            OpenStoreAsync: async store =>
            {
                if (_downloads is not { } downloads || _closed) return;
                var dialog = new StoreConnectionWindow(store, session.Store, downloads);
                _storeDialog = dialog;
                _gamepadBaseline = true;
                try { await dialog.ShowDialog(this); }
                finally { _storeDialog = null; }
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

        var dialog = new ConnectionsWindow(session.Store, _secrets, callbacks);
        _connectionsDialog = dialog;
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally { _connectionsDialog = null; if (!_closed) _gamesView.Focus(); }
    }

    private async Task ShowMetadataSourcesAsync()
    {
        if (_session is not { } session || _closed || _metadataSourcesDialog is not null) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        List<IGameMetadataProvider> providers = [];
        if (_secrets is { } protector)
        {
            var creds = new RetroScraperCredentialStore(session.Store, protector);
            providers.Add(new ScreenScraperMetadataProvider(http, creds));
            providers.Add(new TheGamesDbMetadataProvider(http, creds));
        }

        var dialog = new MetadataSourcesWindow(session.Store, providersOverride: providers);
        _metadataSourcesDialog = dialog;
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally { _metadataSourcesDialog = null; if (!_closed) _gamesView.Focus(); }
    }

    private async Task ShowEmulationManagementAsync()
    {
        if (_session is not { } session || _closed || _emulationDialog is not null) return;
        var dialog = new EmulationManagementWindow(session.Store);
        _emulationDialog = dialog;
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally { _emulationDialog = null; if (!_closed) _gamesView.Focus(); }
    }

    private async void ShowCommandPalette()
    {
        if (_busy || _closed || _session is null || _commandPalette is not null) return;
        var entries = _entries.ToDictionary(entry => entry.Game?.Id ?? CreateDiscoveredSteamGame(entry).Id);
        var games = entries.Values.Select(entry => entry.Game ?? CreateDiscoveredSteamGame(entry)).ToArray();
        CommandPaletteAction[] actions =
        [
            ButtonCommand("DownloadsButton", "Downloads", "Manage installs, repairs and scheduled downloads", "queue, install, repair"),
            ButtonCommand("FiltersButton", "Library filters", "Apply a saved library filter", "favorites, search"),
            ButtonCommand("SurpriseButton", "Surprise me", "Pick a random game using pool and HLTB duration filters", "roulette, random, wheel, hltb"),
            ButtonCommand("ProfilesButton", "Local profiles", "Switch or create a local profile", "profile, user"),
            ButtonCommand("ActivityButton", "Profile activity", "View playtime, streaks and your year in review", "profile, sessions, statistics"),
            ButtonCommand("NewsButton", "Gaming news", "Read the latest gaming headlines", "discovery, RSS, feeds"),
            ButtonCommand("OffersButton", "Offers and wishlist", "Browse store deals and track games", "discounts, free, stores"),
            ButtonCommand("PluginsButton", "Plugins", "Manage plugin packages and permissions", "extensions, .NET, safe mode"),
            ButtonCommand("ExternalImportButton", "Import Heroic / Lutris & Diagnostics", "Import installed games from Heroic or Lutris, or export sanitized diagnostics", "heroic, lutris, import, diagnostics, logs"),
            ButtonCommand("CapturesButton", "Personal captures", "Browse screenshots and play recorded clips", "screenshots, media, video"),
            ButtonCommand("ConnectionsButton", "Connections hub (11 cards)", "Manage Steam, Epic, GOG, Amazon, itch.io, RetroAchievements and local launchers", "connections, steam, epic, gog, amazon, itch, retroachievements, battlenet, xbox, ea, ubisoft, rockstar"),
            ButtonCommand("EpicButton", "Epic Games", "Connect or sync an Epic account", "connections, library, accounts"),
            ButtonCommand("GogButton", "GOG", "Connect or sync a GOG account", "connections, library, accounts"),
            ButtonCommand("AmazonButton", "Amazon Games", "Connect or sync an Amazon account", "connections, library, accounts"),
            ButtonCommand("QuickMenuButton", "Quick menu", "Adjust Linux system controls", "audio, brightness, power"),
            new("change-theme", "Change theme & background", "Open the visual theme and Console backdrop picker", "theme, light, dark, backdrop, wallpaper", "LaunchLess", () => _ = OpenQuickChangeThemeAsync()),
            new("metadata-sources", "Metadata sources", "Order metadata providers per field for PC and Emulation", "metadata, providers, priority, rules, igdb, screenscraper", "LaunchLess", () => _ = ShowMetadataSourcesAsync()),
            new("emulation-hub", "Emulation, BIOS & save states", "Verify BIOS, layered emulator settings, retro review and save states", "emulation, bios, duckstation, retroarch, states, roms", "LaunchLess", () => _ = ShowEmulationManagementAsync()),
            ButtonCommand("UpdatesButton", "Updates", "Check for a newer LaunchLess version", "release, update"),
            ButtonCommand("ModeButton", Classes.Contains("console") ? "Switch to Desktop" : "Switch to Console", "Change library mode", "fullscreen, desktop, console")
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
            Control<Button>("FiltersButton").Content = "Filters";
            Control<TextBox>("SearchBox").Text = "";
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
