using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private enum LibraryViewMode { List, Grid, Table }
    private LibraryViewMode _viewMode = LibraryViewMode.List;
    private string _sidebarFilter = "all";
    private LibraryEntry[] _visibleEntries = [];
    private LinuxStatusNotifierTray? _tray;
    private LinuxPlatform? _platform;
    private LinuxQuickControls? _quickControls;
    private GameOverlayWindow? _gameOverlayDialog;
    private bool _closeToTrayEnabled;
    private bool _forceExitRequested;
    private bool _syncingMusicVolume;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _audioFocusTimer;
    private Bitmap? _detailCoverBitmap;

    private void ToggleSidebarClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Border>("DesktopSidebar") is { } sidebar)
            sidebar.IsVisible = !sidebar.IsVisible;
    }

    private void SidebarCategoryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _sidebarFilter = tag;
        FilterGames();
        ShowToast($"Filter: {tag}");
    }

    private LibraryEntry[] ApplySidebarFilter(LibraryEntry[] entries) => _sidebarFilter switch
    {
        "favorites" => entries.Where(e => e.Game?.IsFavorite == true).ToArray(),
        "installed" => entries.Where(e => e.CanPlay).ToArray(),
        "emulated" => entries.Where(e => e.LocalCopy?.Store == "Emulador").ToArray(),
        var s when s.StartsWith("store:", StringComparison.Ordinal) =>
            entries.Where(e => string.Equals(e.Source, s[6..], StringComparison.OrdinalIgnoreCase)).ToArray(),
        var c when c.StartsWith("collection:", StringComparison.Ordinal) && long.TryParse(c[11..], out var colId) =>
            _collectionsById.TryGetValue(colId, out var ids)
                ? entries.Where(e => e.GameId is { } gid && ids.Contains(gid)).ToArray()
                : entries,
        _ => entries
    };

    private async Task RefreshSidebarFacetsAsync()
    {
        if (_closed) return;
        if (this.FindControl<StackPanel>("SidebarStoresPanel") is { } storesPanel)
        {
            storesPanel.Children.Clear();
            foreach (var store in _entries.Select(e => e.Source).Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase))
            {
                var btn = new Button { Content = store, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "store:" + store };
                btn.Click += SidebarCategoryClicked;
                storesPanel.Children.Add(btn);
            }
        }
        if (_session is { } session && this.FindControl<StackPanel>("SidebarCollectionsPanel") is { } colPanel)
        {
            colPanel.Children.Clear();
            try
            {
                var collections = await session.Store.GetSidebarCollectionsAsync(_closing.Token);
                foreach (var col in collections)
                {
                    var btn = new Button { Content = col.Name, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "collection:" + col.Id };
                    btn.Click += SidebarCategoryClicked;
                    colPanel.Children.Add(btn);
                }
            }
            catch { }
        }
    }

    private void CycleViewModeClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = _viewMode switch
        {
            LibraryViewMode.List => LibraryViewMode.Grid,
            LibraryViewMode.Grid => LibraryViewMode.Table,
            _ => LibraryViewMode.List
        };
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        var modeBtn = this.FindControl<Button>("ViewModeButton");
        var gridScroll = this.FindControl<ScrollViewer>("CoverGridScroll");
        var tableContainer = this.FindControl<Grid>("TableViewContainer");

        if (modeBtn is not null)
            modeBtn.Content = _viewMode switch { LibraryViewMode.Grid => "View: Grid", LibraryViewMode.Table => "View: Table", _ => "View: List" };

        _gamesView.IsVisible = _viewMode == LibraryViewMode.List;
        if (gridScroll is not null) gridScroll.IsVisible = _viewMode == LibraryViewMode.Grid;
        if (tableContainer is not null) tableContainer.IsVisible = _viewMode == LibraryViewMode.Table;

        if (_viewMode == LibraryViewMode.Grid) RebuildCoverGrid();
        else if (_viewMode == LibraryViewMode.Table) RebuildTableView();
    }

    private void RebuildCoverGrid()
    {
        if (this.FindControl<ContentControl>("CoverGridHost") is not { } host) return;
        var panel = new JustifiedCoverPanel { TargetRowHeight = 210, ItemWidth = 148, ItemSpacing = 12 };
        foreach (var entry in _visibleEntries)
        {
            var card = new Border
            {
                Classes = { "card" },
                Padding = new Thickness(10),
                Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand)
            };
            var stack = new StackPanel { Spacing = 6 };
            var coverPath = entry.Game?.CoverPath;
            if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
            {
                try
                {
                    using var stream = File.OpenRead(coverPath);
                    stack.Children.Add(new Image { Source = Bitmap.DecodeToWidth(stream, 240), Height = 138, Stretch = Stretch.UniformToFill });
                }
                catch { }
            }
            stack.Children.Add(new TextBlock { Text = entry.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new TextBlock { Text = entry.Source, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis });
            card.Child = stack;
            var captured = entry;
            card.PointerEntered += (_, _) => ShowHoverPreview(captured);
            card.PointerExited += (_, _) => HideHoverPreview();
            card.PointerPressed += (_, _) =>
            {
                _gamesView.SelectedItem = captured;
                UpdateSelection();
            };
            panel.Children.Add(card);
        }
        host.Content = panel;
    }

    private void TableColumnsChanged(object? sender, RoutedEventArgs e)
    {
        if (_viewMode == LibraryViewMode.Table) RebuildTableView();
    }

    private void RebuildTableView()
    {
        if (this.FindControl<ListBox>("TableViewList") is not { } table) return;
        var showSource = this.FindControl<CheckBox>("ColSourceCheck")?.IsChecked != false;
        var showHours = this.FindControl<CheckBox>("ColHoursCheck")?.IsChecked != false;
        var showStatus = this.FindControl<CheckBox>("ColStatusCheck")?.IsChecked != false;
        var showOs = this.FindControl<CheckBox>("ColOsCheck")?.IsChecked != false;

        table.ItemsSource = _visibleEntries.Select(entry =>
        {
            var parts = new List<string> { entry.Title };
            if (showSource) parts.Add(entry.Source);
            if (showHours) parts.Add($"{(entry.Game?.PlaytimeSeconds ?? 0) / 3600d:0.1} h");
            if (showStatus) parts.Add(entry.Game?.CompletionStatus ?? "—");
            if (showOs) parts.Add(entry.CanPlay ? "Installed (Linux)" : (HasWindowsOnlyCopy(entry) ? "Other OS (Windows)" : "Not installed"));
            if (entry.Game?.IsFavorite == true) parts.Add("★");
            return string.Join("  |  ", parts);
        }).ToArray();
    }

    private void TableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedIndex >= 0 && lb.SelectedIndex < _visibleEntries.Length)
        {
            _gamesView.SelectedItem = _visibleEntries[lb.SelectedIndex];
            UpdateSelection();
        }
    }

    internal static bool HasWindowsOnlyCopy(LibraryEntry? entry) =>
        entry is { CanPlay: false, Game: { } game }
        && game.SourceCopies.Any(c => !c.IsRetired && !string.IsNullOrWhiteSpace(c.LaunchTarget)
            && c.LaunchTarget.Length >= 3 && char.IsLetter(c.LaunchTarget[0]) && c.LaunchTarget[1] == ':');

    private void UpdateRichDetailPanel(LibraryEntry? entry)
    {
        var coverFrame = this.FindControl<Border>("GameCoverFrame");
        var coverImage = this.FindControl<Image>("GameCoverImage");
        var metaSummary = this.FindControl<TextBlock>("GameMetaSummary");
        var descText = this.FindControl<TextBlock>("GameDescriptionText");
        var pcgwBtn = this.FindControl<Button>("PcGamingWikiButton");
        var uninstallBtn = this.FindControl<Button>("UninstallButton");

        if (coverImage is not null && coverFrame is not null)
        {
            coverImage.Source = null;
            _detailCoverBitmap?.Dispose();
            _detailCoverBitmap = null;
            var coverPath = entry?.Game?.CoverPath;
            if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
            {
                try
                {
                    using var stream = File.OpenRead(coverPath);
                    _detailCoverBitmap = Bitmap.DecodeToWidth(stream, 220);
                    coverImage.Source = _detailCoverBitmap;
                    coverFrame.IsVisible = true;
                }
                catch { coverFrame.IsVisible = false; }
            }
            else coverFrame.IsVisible = false;
        }

        if (metaSummary is not null)
        {
            if (entry?.Game is { } g)
            {
                var bits = new List<string>();
                if (g.PlaytimeSeconds > 0) bits.Add($"{g.PlaytimeSeconds / 3600d:0.1} h played");
                if (!string.IsNullOrWhiteSpace(g.CompletionStatus)) bits.Add(g.CompletionStatus);
                if (!string.IsNullOrWhiteSpace(g.Platform)) bits.Add(g.Platform);
                if (g.IsFavorite) bits.Add("★ Favorite");
                metaSummary.Text = string.Join(" · ", bits);
                metaSummary.IsVisible = bits.Count > 0;
            }
            else metaSummary.IsVisible = false;
        }

        if (descText is not null)
        {
            var tags = entry?.Game?.Tags?.Trim();
            var cols = entry?.Game?.Collections?.Trim();
            var summary = string.Join(" · ", new[] { string.IsNullOrWhiteSpace(tags) ? null : $"Tags: {tags}", string.IsNullOrWhiteSpace(cols) ? null : $"Collections: {cols}" }.Where(s => s is not null));
            descText.Text = summary;
            descText.IsVisible = !string.IsNullOrWhiteSpace(summary);
        }

        if (pcgwBtn is not null)
        {
            pcgwBtn.IsVisible = entry is not null;
            pcgwBtn.IsEnabled = !_busy && entry is not null;
        }

        if (uninstallBtn is not null)
        {
            uninstallBtn.IsVisible = entry?.ManagedInstallation is not null;
            uninstallBtn.IsEnabled = !_busy && _gameSession is null && uninstallBtn.IsVisible;
        }
    }

    private void ShowHoverPreview(LibraryEntry entry)
    {
        if (this.FindControl<Border>("HoverPreviewBanner") is not { } banner
            || this.FindControl<TextBlock>("HoverPreviewText") is not { } text)
            return;
        var hours = (entry.Game?.PlaytimeSeconds ?? 0) / 3600d;
        var status = entry.CanPlay ? "Ready to play" : (HasWindowsOnlyCopy(entry) ? "Installed on Windows" : "Not installed locally");
        text.Text = $"Preview: {entry.Title} · {entry.Source} · {hours:0.1} h · {status}";
        banner.IsVisible = true;
    }

    private void HideHoverPreview()
    {
        if (this.FindControl<Border>("HoverPreviewBanner") is { } banner)
            banner.IsVisible = false;
    }

    private async void PcGamingWikiClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry) return;
        var url = $"https://www.pcgamingwiki.com/w/index.php?search={Uri.EscapeDataString(entry.Title)}";
        if (!await XdgPortalClient.TryOpenUriAsync(url))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
        ShowToast($"Opened PCGamingWiki for {entry.Title}");
    }

    internal void ShowToast(string message)
    {
        if (_closed || this.FindControl<Border>("ToastBanner") is not { } banner
            || this.FindControl<TextBlock>("ToastBannerText") is not { } text)
            return;
        text.Text = message;
        banner.IsVisible = true;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Stop();
        _toastTimer.Tick -= HideToastTick;
        _toastTimer.Tick += HideToastTick;
        _toastTimer.Start();
    }

    private void HideToastTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        if (this.FindControl<Border>("ToastBanner") is { } banner)
            banner.IsVisible = false;
    }

    private async Task RefreshConnectivityAndPreferencesAsync()
    {
        if (_closed) return;
        if (_session is { } session)
        {
            var prefs = await session.Store.GetAllPreferencesAsync(_closing.Token);
            _closeToTrayEnabled = string.Equals(prefs.GetValueOrDefault("startup.closeToTray"), "true", StringComparison.OrdinalIgnoreCase);
            ApplyAccessibilityPreferences(prefs);
        }
        if (_quickControls is { } controls && this.FindControl<TextBlock>("ConnectivityBadge") is { } badge)
        {
            try
            {
                var state = await controls.GetConnectivityStateAsync(_closing.Token);
                if (!_closed) badge.Text = state == "Online" ? "● Online" : $"○ {state}";
            }
            catch
            {
                if (!_closed) badge.Text = "";
            }
        }
    }

    internal void ApplyAccessibilityPreferences(IReadOnlyDictionary<string, string> prefs)
    {
        var scaleText = prefs.GetValueOrDefault("desktop.accessibility.textScale")
            ?? prefs.GetValueOrDefault("console.accessibility.textScale");
        if (double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale)
            && double.IsFinite(scale))
        {
            var factor = scale > 3 ? scale / 100d : scale;
            if (factor is >= 0.8 and <= 1.8)
                FontSize = Math.Round(14 * factor, 1);
        }
        var reducedMotion = string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        Classes.Set("reduced-motion", reducedMotion);
    }

    private async Task MaybePromptStartupProfileAsync()
    {
        if (_closed || _session is not { } session || _paths is not { } paths) return;
        try
        {
            var prefs = await session.Store.GetAllPreferencesAsync(_closing.Token);
            if (!string.Equals(prefs.GetValueOrDefault("startup.profilePicker"), "true", StringComparison.OrdinalIgnoreCase))
                return;
            if (session.Store.Profiles is not { } directory) return;
            var profiles = await directory.GetProfilesAsync(_closing.Token);
            var activeId = await directory.GetActiveProfileIdAsync(_closing.Token);
            if (profiles.Count <= 1) return;
            var picker = new StartupProfileWindow(profiles, activeId);
            await picker.ShowDialog(this);
            if (picker.SelectedProfile is { } chosen && chosen.Id != activeId)
            {
                await session.SwitchProfileAsync(chosen.Id, _closing.Token);
                await RefreshLibraryAsync();
            }
        }
        catch { }
    }

    private void InitializePlatformAndOverlayHooks()
    {
        if (_paths is not { } paths) return;
        _platform ??= new LinuxPlatform(paths);
        _quickControls ??= new LinuxQuickControls(_launcher);
        _audioFocusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _audioFocusTimer.Tick -= AudioFocusTick;
        _audioFocusTimer.Tick += AudioFocusTick;
        _audioFocusTimer.Start();

        _ = _platform.GameOverlay.RegisterGlobalShortcutAsync(
            "toggle-overlay",
            "Toggle LaunchLess In-Game Overlay",
            "Shift+Tab",
            () => Dispatcher.UIThread.Post(ShowGameOverlayOrQuickMenu),
            _closing.Token);
    }

    private void AudioFocusTick(object? sender, EventArgs e)
    {
        if (_gameSession is not null)
            _ = RefreshGameAudioFocusAsync();
    }

    private async void ShowGameOverlayOrQuickMenu()
    {
        if (_closed) return;
        if (_gameSession is { } session && _session is { } library && _quickControls is { } controls)
        {
            if (_gameOverlayDialog is not null)
            {
                _gameOverlayDialog.Close();
                return;
            }
            var selectedGame = (_gamesView.SelectedItem as LibraryEntry)?.Game;
            var overlay = new GameOverlayWindow(library.Store, controls, selectedGame, session);
            _gameOverlayDialog = overlay;
            try { await overlay.ShowDialog(this); }
            finally { if (ReferenceEquals(_gameOverlayDialog, overlay)) _gameOverlayDialog = null; }
            return;
        }
        ShowQuickMenu();
    }

    private async void OpenConsoleShellClicked(object? sender, RoutedEventArgs e)
    {
        await OpenConsoleShellAsync();
    }

    private async Task OpenConsoleShellAsync()
    {
        if (_session is not { } session || _paths is not { } paths || _closed) return;
        var shell = new ConsoleMode.ConsoleShellWindow(session.Store, paths);
        shell.PlayGameRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            shell.ShowGameLaunchScene(game.Title, "Preparing Linux / Proton runtime…", game.CoverPath);
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            PlayGame();
            DispatcherTimer.RunOnce(() => shell.HideGameLaunchScene(), TimeSpan.FromSeconds(2));
        };
        shell.GameOptionsRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            CompatibilityClicked(null, new RoutedEventArgs());
        };
        shell.QuickMenuRequested += () => ShowGameOverlayOrQuickMenu();
        shell.OpenOffersRequested += () => OffersClicked(null, new RoutedEventArgs());
        shell.OpenDownloadsRequested += () => DownloadsClicked(null, new RoutedEventArgs());
        shell.OpenConnectionsRequested += () => ConnectionsClicked(null, new RoutedEventArgs());
        shell.OpenCapturesRequested += () => CapturesClicked(null, new RoutedEventArgs());
        shell.OpenSettingsRequested += () => SettingsClicked(null, new RoutedEventArgs());
        shell.SwitchProfileRequested += async profileId =>
        {
            try
            {
                await session.SwitchProfileAsync(profileId, _closing.Token);
                await RefreshLibraryAsync();
                await shell.ReloadLibraryAsync();
            }
            catch { }
        };
        await shell.ShowDialog(this);
    }

    private async void AddGameDialogClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _closed) return;
        var dialog = new AddGameWindow(session.Store, paths);
        await dialog.ShowDialog(this);
        if (dialog.Added && !_closed) await RefreshLibraryAsync();
    }

    private async void BulkEditClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var games = await session.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var dialog = new BulkEditWindow(session.Store, games);
        await dialog.ShowDialog(this);
        if (dialog.AppliedChanges && !_closed) await RefreshLibraryAsync();
    }

    private async void SettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _compatibility is not { } compat || _closed) return;
        var dialog = new SettingsWindow(session.Store, paths, compat, _downloads, _secrets);
        dialog.SettingsChanged += () =>
        {
            _ = RefreshLibraryAsync();
            _ = RefreshConnectivityAndPreferencesAsync();
            _ = LoadConsoleMusicAsync();
        };
        await dialog.ShowDialog(this);
    }

    private async void FriendsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var dialog = new FriendsAndAchievementsWindow(session.Store);
        await dialog.ShowDialog(this);
    }

    private void EmulationManagerClicked(object? sender, RoutedEventArgs e) => _ = ShowEmulationManagementAsync();
    private void MetadataSourcesClicked(object? sender, RoutedEventArgs e) => _ = ShowMetadataSourcesAsync();

    private async void YouTubeClicked(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        var initial = (_gamesView.SelectedItem as LibraryEntry)?.Title;
        var dialog = new YouTubeSearchWindow(initial is { Length: > 0 } t ? $"{t} trailer" : null);
        await dialog.ShowDialog(this);
    }

    private async void UninstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _downloads is not { } downloads || _paths is not { } paths) return;
        if (_gamesView.SelectedItem is not LibraryEntry { LocalCopy: { } copy } entry) return;
        var installs = await session.Store.GetLinuxInstallationsAsync();
        if (!installs.TryGetValue(copy.Id, out var installed))
        {
            _status.Text = "Only LaunchLess-managed store downloads can be uninstalled here.";
            return;
        }
        var dialog = new UninstallConfirmationWindow(entry.Title, installed.InstallPath, downloads, copy, paths);
        await dialog.ShowDialog(this);
        if (dialog.Uninstalled && !_closed) await RefreshLibraryAsync();
    }

    private async void MinimizeToTrayClicked(object? sender, RoutedEventArgs e)
    {
        await MinimizeToTrayAsync();
    }

    private async Task MinimizeToTrayAsync()
    {
        if (_tray is null)
        {
            _tray = new LinuxStatusNotifierTray();
            _tray.ActivateRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _tray?.SetMinimizedToTray(false);
                WindowState = WindowState.Normal;
                Show();
                Activate();
            });
            _tray.ConsoleModeRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _tray?.SetMinimizedToTray(false);
                SetConsoleMode(true);
                Show();
                Activate();
            });
            _tray.QuitRequested += () => Dispatcher.UIThread.Post(() =>
            {
                _forceExitRequested = true;
                Close();
            });
        }
        var registered = await _tray.TryRegisterAsync();
        _tray.SetMinimizedToTray(true);
        WindowState = WindowState.Minimized;
        if (registered) Hide();
        _status.Text = registered
            ? "Minimized to system tray (working set trimmed via malloc_trim)."
            : "Minimized (working set trimmed via malloc_trim).";
    }

    private void DesktopMusicToggleClicked(object? sender, RoutedEventArgs e)
    {
        var current = _musicSettings ?? ConsoleMusicSettings.FromPreferences(new Dictionary<string, string>());
        if (!_desktopMusicEnabled)
        {
            _desktopMusicEnabled = true;
            SetConsoleMusic(current with { Enabled = true, Muted = false });
        }
        else
        {
            SetConsoleMusic(current with { Muted = !current.Muted });
        }
        if (_session is { } session)
            _ = session.Store.SetPreferenceAsync("audio.desktop.enabled", _desktopMusicEnabled ? "true" : "false", _closing.Token);
    }

    private void DesktopMusicVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingMusicVolume) return;
        var current = _musicSettings ?? ConsoleMusicSettings.FromPreferences(new Dictionary<string, string>());
        SetConsoleMusic(current with { Volume = Math.Clamp(e.NewValue, 0, 100), Muted = e.NewValue <= 0.5 });
    }

    private void UpdateDesktopMusicBarUi()
    {
        if (this.FindControl<Button>("MusicToggleButton") is { } btn)
        {
            var playing = _desktopMusicEnabled && _musicSettings is { Enabled: true, Muted: false };
            btn.Content = playing ? $"♪ {_musicSettings?.Track.Id ?? "Playing"}" : "♪ Music";
        }
        if (this.FindControl<Slider>("DesktopMusicVolumeSlider") is { } slider && _musicSettings is { } m)
        {
            _syncingMusicVolume = true;
            try { slider.Value = m.Volume; }
            finally { _syncingMusicVolume = false; }
        }
    }
}
