using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private const string SteamChatUrl = "https://steamcommunity.com/chat/";

    private static readonly (string Key, string Label, string Url)[] ConsoleStorefronts =
    [
        ("Steam", "Steam", "https://store.steampowered.com/"),
        ("Epic", "Epic Games", "https://store.epicgames.com/"),
        ("GOG", "GOG", "https://www.gog.com/"),
        ("Xbox", "Xbox", "https://www.xbox.com/games"),
        ("PlayStation", "PlayStation", "https://store.playstation.com/"),
        ("BattleNet", "Battle.net", "https://shop.battle.net/"),
        ("EA", "EA", "https://www.ea.com/games"),
        ("Ubisoft", "Ubisoft", "https://store.ubisoft.com/"),
        ("Amazon", "Amazon Games", "https://gaming.amazon.com/"),
        ("Itch", "itch.io", "https://itch.io/"),
        ("Humble", "Humble", "https://www.humblebundle.com/store")
    ];

    private sealed class ConsoleBrowserTab
    {
        public string Title { get; set; } = "New Tab";
        public string Url { get; set; } = "https://www.google.com/";
    }

    private string? _activeDownloadSummary;
    private int _offersSubTab;
    private string _offersStoreFilter = "all";
    private bool _offersRefreshing;
    private string _activeStorefrontKey = "Steam";
    private string _storesUrl = "https://store.steampowered.com/";
    private readonly List<ConsoleBrowserTab> _browserTabs = [new() { Title = "Google", Url = "https://www.google.com/" }];
    private int _activeBrowserTabIndex;
    private string? _selectedEmulationSystem;
    private string _emulationSmartFilter = "all";
    private string _capturesTypeFilter = "all";
    private int _trophiesPageIndex;
    private string _trophiesSortMode = "percent";
    private string _perGameAchFilter = "all";
    private string _perGameAchSort = "name";
    private string _perGameAchSearch = "";
    private long? _perGameAchCopyId;
    private bool _downloadsHistoryExpanded;
    private string? _activeSettingsCategory;
    private bool _syncInProgress;
    private string _syncStatusText = "";
    private bool _trophiesSyncing;
    private string _trophiesStatusText = "";
    private bool _raHardcoreEnabled;
    private bool _raConfigured;
    private bool _downloadsLoaded;
    private IReadOnlyList<DownloadJob> _cachedDownloadJobs = [];
    private IReadOnlyList<DisplayOutputInfo> _cachedDisplays = [];
    private bool _displaysLoadStarted;
    private string _cefInstallStatus = "";
    private bool _cefInstalling;
    private LinuxPowerAction? _pendingPowerAction;
    private readonly Dictionary<string, string> _connectionStatuses = new(StringComparer.OrdinalIgnoreCase);
    private bool _connectionsProbed;

    private void OnDownloadsChanged() => _ = RefreshDownloadsCacheAsync();

    private async Task RefreshDownloadsCacheAsync()
    {
        if (_downloads is null || _closed) return;
        try
        {
            var jobs = await _downloads.GetJobsAsync(_lifetime.Token);
            if (_closed) return;
            _cachedDownloadJobs = jobs;
            _downloadsLoaded = true;
            var active = jobs.FirstOrDefault(j => j.StateKind == DownloadJobState.Downloading);
            var queued = jobs.Count(j => j.StateKind == DownloadJobState.Queued);
            _activeDownloadSummary = active is not null
                ? $"{active.Title} {active.ProgressPercent:0}%{(string.IsNullOrEmpty(active.SpeedLabel) ? "" : $" ({active.SpeedLabel})")}"
                : (queued > 0 ? $"{queued} queued" : null);

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                UpdateHeaderClockAndStatus();
                if (_idleScreen.IsVisible) _idleScreen.UpdateStatusPill(BuildIdleStatusPillText());
                if (ActiveSection == ConsoleSection.Downloads) RenderActiveSection();
            });
        }
        catch { }
    }

    private void DisposeEmbeddedWebViews()
    {
        if (_embeddedBrowserView is { } browser)
        {
            _embeddedBrowserView = null;
            try { _ = browser.DisposeAsync(); } catch { }
        }
        if (_storesWebView is { } stores)
        {
            _storesWebView = null;
            try { _ = stores.DisposeAsync(); } catch { }
        }
        if (_steamChatView is { } chat)
        {
            _steamChatView = null;
            try { _ = chat.DisposeAsync(); } catch { }
        }
    }

    private void OpenOffersSubTab(int subTab)
    {
        _offersSubTab = subTab;
        if (subTab == 1) NavigateToSection((int)ConsoleSection.Stores);
        else if (subTab == 2) OpenHomeUtilitySubPage(HomeUtilityKind.Friends);
        else NavigateToSection((int)ConsoleSection.Offers);
    }

    private void OpenUrlInEmbeddedBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var current = _browserTabs[Math.Clamp(_activeBrowserTabIndex, 0, _browserTabs.Count - 1)];
        current.Url = url;
        current.Title = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "Web";
        NavigateToSection((int)ConsoleSection.Browser);
        _embeddedBrowserView?.Navigate(url);
    }

    private async Task RefreshOffersFromConsoleAsync()
    {
        if (_offersRefreshing || _coreServices?.OffersCatalog is not { } catalog) return;
        _offersRefreshing = true;
        RenderActiveSection();
        try
        {
            var country = await _coreServices.GetPreferredOfferCountryAsync(_lifetime.Token);
            var res = await Task.Run(
                () => catalog.RefreshAsync(country, AvaloniaCoreServices.DefaultOfferStores, _lifetime.Token, forceRefresh: true),
                _lifetime.Token);
            _coreServices.UpdateCachedOffersFeed(country, res.Feed, _trackedOffers);
            _cachedOffers = res.Feed.Offers;
        }
        catch { }
        finally
        {
            _offersRefreshing = false;
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Offers) RenderActiveSection(); });
        }
    }

    private async Task TriggerSyncAllAsync()
    {
        if (_syncInProgress || _closed) return;
        _syncInProgress = true;
        _syncStatusText = "Syncing connected libraries…";
        ShowConsoleNotice(_syncStatusText);
        try
        {
            if (_coreServices?.SyncCoordinator is { } sync)
                await sync.SyncNowAsync(_lifetime.Token);
            await ReloadLibraryAsync();
            _syncStatusText = "Library sync complete.";
            ShowConsoleNotice(_syncStatusText);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _syncStatusText = $"Sync warning: {ex.Message}";
            ShowConsoleNotice(_syncStatusText);
        }
        finally
        {
            _syncInProgress = false;
            if (!_closed && ActiveSection == ConsoleSection.Connections)
                Dispatcher.UIThread.Post(RenderActiveSection);
        }
    }

    // ==================== 1. ACHIEVEMENTS / TROPHIES (Windows 2-col Page 1 + Rarest Mosaic + Per-Game Page) ====================

    private Control BuildTrophiesView()
    {
        _trophyRarestCards.Clear();
        _trophyGameCards.Clear();
        _trophyHeaderButtons.Clear();
        _trophyPagerButtons.Clear();

        var allGamesWithAch = _games
            .Where(g => _achievementSummaries.TryGetValue(g.Id, out var s) && s.Total > 0)
            .Select(g => (Game: g, Summary: _achievementSummaries[g.Id]))
            .ToArray();

        var sortedGames = _trophiesSortMode switch
        {
            "title" => allGamesWithAch.OrderBy(x => x.Game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            "store" => allGamesWithAch.OrderBy(x => x.Game.PrimaryStoreLabel, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(x => x.Summary.Percent).ToArray(),
            _ => allGamesWithAch.OrderByDescending(x => x.Summary.Percent).ThenByDescending(x => x.Summary.Unlocked).ThenBy(x => x.Game.Title).ToArray()
        };

        var totalUnlocked = allGamesWithAch.Sum(x => x.Summary.Unlocked);
        var totalAvailable = allGamesWithAch.Sum(x => x.Summary.Total);
        var platinums = allGamesWithAch.Count(x => x.Summary.Total > 0 && x.Summary.Unlocked >= x.Summary.Total);
        var unlockedTrophies = _consoleTrophies.Where(t => t.Achievement.IsUnlocked).ToArray();
        var goldCount = unlockedTrophies.Count(t => t.Achievement.RarityPercent is > 0 and < 10.0);
        var silverCount = unlockedTrophies.Count(t => t.Achievement.RarityPercent is >= 10.0 and < 30.0);
        var bronzeCount = Math.Max(0, totalUnlocked - goldCount - silverCount);

        var sortModes = new (string Id, string Label)[] { ("percent", "Sort: Completion"), ("title", "Sort: Title"), ("store", "Sort: Store") };
        var sortLabel = sortModes.FirstOrDefault(m => m.Id == _trophiesSortMode).Label ?? "Sort: Completion";

        Action syncAction = () => _ = SyncAllTrophiesFromConsoleAsync();
        var syncBtn = ConsoleThemeHelper.MakeConsoleButton(
            _trophiesSyncing ? "Syncing…" : "Sync Achievements",
            syncAction,
            primary: true,
            iconData: ConsoleThemeHelper.IconRefresh,
            minHeight: 44,
            fontSize: 15);
        syncBtn.IsEnabled = !_trophiesSyncing;

        Action sortAction = () =>
        {
            var idx = Array.FindIndex(sortModes, m => m.Id == _trophiesSortMode);
            _trophiesSortMode = sortModes[(idx + 1) % sortModes.Length].Id;
            _trophiesPageIndex = 0;
            RenderActiveSection();
        };
        var sortBtn = ConsoleThemeHelper.MakeConsoleButton(sortLabel, sortAction, iconData: ConsoleThemeHelper.IconSort, minHeight: 44, fontSize: 14);
        _trophyHeaderButtons.Add((sortBtn, sortAction));
        _trophyHeaderButtons.Add((syncBtn, syncAction));

        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 14),
            Children =
            {
                new StackPanel
                {
                    [DockPanel.DockProperty] = Dock.Right,
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Border
                        {
                            IsVisible = _raConfigured,
                            Background = ConsoleThemeHelper.RaisedBrush,
                            BorderBrush = _raHardcoreEnabled ? ConsoleThemeHelper.GoldBrush : ConsoleThemeHelper.LineBrush,
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(12, 6),
                            Child = new TextBlock
                            {
                                Text = _raHardcoreEnabled ? "RetroAchievements · Hardcore" : "RetroAchievements",
                                FontSize = 13,
                                FontWeight = FontWeight.SemiBold,
                                Foreground = _raHardcoreEnabled ? ConsoleThemeHelper.GoldBrush : ConsoleThemeHelper.TextBrush
                            }
                        },
                        sortBtn,
                        syncBtn
                    }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 14,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Children =
                    {
                        new TextBlock { Text = Loc.T("UiYourTrophies", "Your achievements"), FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                        new TextBlock
                        {
                            Text = string.IsNullOrWhiteSpace(_trophiesStatusText) ? "" : _trophiesStatusText,
                            FontSize = 15,
                            Foreground = ConsoleThemeHelper.MutedBrush,
                            Margin = new Thickness(0, 0, 0, 5)
                        }
                    }
                }
            }
        };

        // Pagination (Page 0: 8 games in 2x4 beside Left Overview; Page 1+: 12 games in 3x4)
        var page0Count = 8;
        var laterPageCount = 12;
        var totalPages = sortedGames.Length <= page0Count
            ? 1
            : 1 + (int)Math.Ceiling((sortedGames.Length - page0Count) / (double)laterPageCount);
        _trophyTotalPages = totalPages;
        _trophiesPageIndex = Math.Clamp(_trophiesPageIndex, 0, Math.Max(0, totalPages - 1));

        var pageGames = _trophiesPageIndex == 0
            ? sortedGames.Take(page0Count).ToArray()
            : sortedGames.Skip(page0Count + (_trophiesPageIndex - 1) * laterPageCount).Take(laterPageCount).ToArray();

        // Right/Main Games Grid
        var platinumBmp = GetPlatinumTrophyBitmap();
        var gamesGrid = new UniformGrid
        {
            Columns = _trophiesPageIndex == 0 ? 2 : 3,
            Rows = 4,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        foreach (var (game, summary) in pageGames)
        {
            var captured = game;
            var cardIndex = _trophyGameCards.Count;
            var isPlat = summary.Total > 0 && summary.Unlocked >= summary.Total;
            Control platBadge = platinumBmp is not null
                ? new Image
                {
                    Source = platinumBmp,
                    Width = Bounds.Width >= 1400 ? 64 : 52,
                    Height = Bounds.Width >= 1400 ? 78 : 64,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                }
                : ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 36, ConsoleThemeHelper.PlatinumBrush, 1.8);

            var cardContent = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("66,*,Auto"),
                ColumnSpacing = 12,
                Children =
                {
                    CreateCoverControl(captured, 66, 94),
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 1,
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 5,
                        Children =
                        {
                            new TextBlock { Text = captured.Title, FontSize = 18, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = captured.PrimaryStoreLabel, FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush },
                            new ProgressBar { Minimum = 0, Maximum = 100, Value = summary.Percent, Height = 5, Foreground = isPlat ? ConsoleThemeHelper.PlatinumBrush : ConsoleThemeHelper.AccentBrush, Background = ConsoleThemeHelper.RaisedBrush, Margin = new Thickness(0, 4, 0, 0) },
                            new TextBlock { Text = $"{summary.Unlocked} / {summary.Total}  ·  {summary.Percent:0}%", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush }
                        }
                    },
                    new Border
                    {
                        [Grid.ColumnProperty] = 2,
                        IsVisible = isPlat,
                        VerticalAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(4, 0, 2, 0),
                        Child = platBadge
                    }
                }
            };

            var gameCard = new Border
            {
                Margin = new Thickness(6),
                MinHeight = 172,
                Background = ConsoleThemeHelper.SurfaceBrush,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(14, 12),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = cardContent
            };
            Action openGameAch = () => OpenGameAchievementsPage(captured);
            gameCard.PointerEntered += (_, _) => { _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = cardIndex; UpdateTrophiesFocusVisuals(); };
            gameCard.PointerPressed += (_, e) => { _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = cardIndex; openGameAch(); e.Handled = true; };
            _trophyGameCards.Add((gameCard, openGameAch));
            gamesGrid.Children.Add(gameCard);
        }

        Control centerBody;
        if (_trophiesPageIndex == 0)
        {
            // Left Overview Column: big counter + 2x2 Grade Grid + 3x4 Rarest Mosaic (exact Windows layout!)
            var gradeGrid = new UniformGrid { Columns = 2 };
            void AddGrade(string label, string countText, IBrush color)
            {
                gradeGrid.Children.Add(new Border
                {
                    Margin = new Thickness(0, 0, 10, 10),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 12),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 26, color, 1.8),
                            new StackPanel
                            {
                                Spacing = 1,
                                Children =
                                {
                                    new TextBlock { Text = countText, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                                    new TextBlock { Text = label, FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            }
                        }
                    }
                });
            }

            AddGrade("Platinum (100%)", platinums.ToString(CultureInfo.InvariantCulture), ConsoleThemeHelper.PlatinumBrush);
            AddGrade("Gold (<10%)", goldCount.ToString(CultureInfo.InvariantCulture), ConsoleThemeHelper.GoldBrush);
            AddGrade("Silver (<30%)", silverCount.ToString(CultureInfo.InvariantCulture), ConsoleThemeHelper.SilverBrush);
            AddGrade("Bronze", bronzeCount.ToString(CultureInfo.InvariantCulture), ConsoleThemeHelper.BronzeBrush);

            var rarestGrid = new UniformGrid { Columns = 4 };
            var rarest = unlockedTrophies
                .Where(t => t.Achievement.RarityPercent is > 0)
                .OrderBy(t => t.Achievement.RarityPercent)
                .Take(12)
                .ToArray();
            foreach (var r in rarest)
            {
                var captured = r;
                var rareIdx = _trophyRarestCards.Count;
                var ach = captured.Achievement;
                var gameName = _games.FirstOrDefault(g => g.Id == captured.GameId)?.Title ?? "";
                var fallbackIcon = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 28, ConsoleThemeHelper.GoldBrush, 1.6);
                var iconImg = new Image { Stretch = Stretch.UniformToFill };
                var iconSources = BuildAchievementIconSources(ach.IconUrl);
                if (iconSources.Length > 0)
                    AvaloniaArtworkCache.LoadIntoImage(iconImg, iconSources, 112, ok => { if (ok) fallbackIcon.IsVisible = false; }, _lifetime.Token);
                var tile = new Border
                {
                    Margin = new Thickness(0, 0, 8, 8),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Spacing = 4,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children =
                        {
                            new Border
                            {
                                Width = 72,
                                Height = 72,
                                ClipToBounds = true,
                                Background = ConsoleThemeHelper.RaisedBrush,
                                Child = new Grid { Children = { fallbackIcon, iconImg } }
                            },
                            new TextBlock
                            {
                                Text = $"{ach.RarityPercent!.Value:0.0}%",
                                FontSize = 13,
                                FontWeight = FontWeight.SemiBold,
                                Foreground = ConsoleThemeHelper.TextBrush,
                                HorizontalAlignment = HorizontalAlignment.Center
                            }
                        }
                    }
                };
                ToolTip.SetTip(tile, string.IsNullOrWhiteSpace(gameName) ? ach.Name : $"{ach.Name} ({gameName})");
                Action openRare = () => ShowRareTrophyOverlay(captured);
                tile.PointerEntered += (_, _) => { _trophyFocusZone = TrophyFocusZone.Rarest; _trophyFocusIndex = rareIdx; UpdateTrophiesFocusVisuals(); };
                tile.PointerPressed += (_, e) => { _trophyFocusZone = TrophyFocusZone.Rarest; _trophyFocusIndex = rareIdx; openRare(); e.Handled = true; };
                _trophyRarestCards.Add((tile, openRare));
                rarestGrid.Children.Add(tile);
            }

            var leftOverview = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 0, 22, 0),
                Children =
                {
                    new TextBlock { Text = $"{totalUnlocked:N0} / {totalAvailable:N0}", FontSize = 30, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    gradeGrid,
                    new TextBlock { Text = "Rarest unlocked achievements", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, Margin = new Thickness(0, 4, 0, 0) },
                    rarest.Length > 0
                        ? rarestGrid
                        : ConsoleThemeHelper.MakeSectionSurface(new TextBlock { Text = "Sync your connected stores to display your rarest achievements.", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush, TextWrapping = TextWrapping.Wrap })
                }
            };

            var split = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,2*") };
            split.Children.Add(leftOverview);
            var rightHost = sortedGames.Length == 0
                ? (Control)ConsoleThemeHelper.MakeSectionSurface(new TextBlock { Text = "No games with achievements synced yet. Select Sync Achievements above.", FontSize = 18, Foreground = ConsoleThemeHelper.MutedBrush, TextWrapping = TextWrapping.Wrap })
                : gamesGrid;
            Grid.SetColumn(rightHost, 1);
            split.Children.Add(rightHost);
            centerBody = split;
        }
        else
        {
            centerBody = gamesGrid;
        }

        // Bottom-right pager (matches Windows _libraryPager)
        Action prevPageAction = () => { if (_trophiesPageIndex > 0) { _trophiesPageIndex--; _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = 0; RenderActiveSection(); } };
        Action nextPageAction = () => { if (_trophiesPageIndex + 1 < totalPages) { _trophiesPageIndex++; _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = 0; RenderActiveSection(); } };
        var prevPageBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconBack, "Previous page", prevPageAction, size: 42, iconSize: 16);
        prevPageBtn.IsEnabled = _trophiesPageIndex > 0;
        var nextPageBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconForward, "Next page", nextPageAction, size: 42, iconSize: 16);
        nextPageBtn.IsEnabled = _trophiesPageIndex + 1 < totalPages;
        if (totalPages > 1)
        {
            _trophyPagerButtons.Add((prevPageBtn, prevPageAction));
            _trophyPagerButtons.Add((nextPageBtn, nextPageAction));
        }

        var pager = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 12, 6, 0),
            IsVisible = totalPages > 1,
            Children =
            {
                prevPageBtn,
                new TextBlock { Text = $"{_trophiesPageIndex + 1} / {totalPages}", FontSize = 18, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center },
                nextPageBtn
            }
        };

        // Clamp focus zone/index cleanly and paint selector immediately!
        if (_trophyFocusZone == TrophyFocusZone.Games && _trophyGameCards.Count > 0)
            _trophyFocusIndex = Math.Clamp(_trophyFocusIndex, 0, _trophyGameCards.Count - 1);
        else if (_trophyFocusZone == TrophyFocusZone.Rarest && _trophyRarestCards.Count > 0)
            _trophyFocusIndex = Math.Clamp(_trophyFocusIndex, 0, _trophyRarestCards.Count - 1);
        else if (_trophyGameCards.Count > 0)
        {
            _trophyFocusZone = TrophyFocusZone.Games;
            _trophyFocusIndex = 0;
        }
        else if (_trophyHeaderButtons.Count > 0)
        {
            _trophyFocusZone = TrophyFocusZone.Header;
            _trophyFocusIndex = 0;
        }
        UpdateTrophiesFocusVisuals();

        // Prefetch adjacent trophy pages' game covers in the background so page flips are instant.
        if (totalPages > 1)
        {
            var upcoming = new List<Game>(laterPageCount * 2);
            if (_trophiesPageIndex + 1 < totalPages)
            {
                var nextSkip = _trophiesPageIndex == 0 ? page0Count : page0Count + _trophiesPageIndex * laterPageCount;
                upcoming.AddRange(sortedGames.Skip(nextSkip).Take(laterPageCount).Select(x => x.Game));
            }
            if (_trophiesPageIndex > 0)
            {
                var prevSkip = _trophiesPageIndex == 1 ? 0 : page0Count + (_trophiesPageIndex - 2) * laterPageCount;
                var prevTake = _trophiesPageIndex == 1 ? page0Count : laterPageCount;
                upcoming.AddRange(sortedGames.Skip(prevSkip).Take(prevTake).Select(x => x.Game));
            }
            if (upcoming.Count > 0)
                _libraryPrefetcher.ScheduleCovers(upcoming, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, allowNetwork: true, delayMs: 180);
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 4, 8, 24),
                Children = { header, centerBody, pager }
            }
        };
    }

    private Control BuildPerGameAchievementsView(Game game)
    {
        var availableCopies = game.SourceCopies
            .Where(c => !c.IsRetired && CoreAchievementProviders.SupportsStoreAchievements(c.Store))
            .ToArray();
        var activeCopy = availableCopies.FirstOrDefault(c => c.Id == _perGameAchCopyId)
            ?? ResolveAchievementCopy(game)
            ?? availableCopies.FirstOrDefault()
            ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired);
        if (activeCopy is not null)
            _perGameAchCopyId = activeCopy.Id;

        var backBtn = new Button
        {
            Content = Loc.T("UiBack", "Back"),
            FontSize = 17,
            FontWeight = FontWeight.Normal,
            Foreground = ConsoleThemeHelper.TextBrush,
            Background = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
            Padding = new Thickness(22, 9),
            MinWidth = 86,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        backBtn.Click += (_, _) =>
        {
            _uiSounds.Play(UiSound.Back);
            var returnToGame = _achievementsReturnToGamePage;
            _achievementsDetailGame = null;
            _achievementsReturnToGamePage = false;
            if (returnToGame && _selectedGame is not null)
                NavigateToSection((int)ConsoleSection.GamePage);
            else
            {
                UpdateHeroBackdropForSelectedGame();
                RenderActiveSection();
            }
        };

        var menuBtn = BuildConsoleTopIconButton(ConsoleThemeHelper.IconMenu, Loc.T("UiQuickMenu", "Quick Menu"), OpenConsoleQuickMenu);
        menuBtn.HorizontalAlignment = HorizontalAlignment.Right;

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 6, 0, 12),
            Children =
            {
                backBtn,
                new Border { [Grid.ColumnProperty] = 2, Child = menuBtn }
            }
        };

        // Game logo (with game title fallback, matching Windows ControllerWindow.GameDetails.cs)
        var titleFallback = new TextBlock
        {
            Text = game.Title,
            FontSize = 32,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var logoImg = new Image
        {
            MaxHeight = 76,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            IsVisible = false
        };
        var titleSlot = new Grid
        {
            Height = 76,
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 10),
            Children = { titleFallback, logoImg }
        };
        var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(game);
        var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(game, cachedLogoPath: cachedLogo);
        if (logoCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, logoCandidates, 680, ok =>
            {
                if (ok) { logoImg.IsVisible = true; titleFallback.IsVisible = false; }
            }, _lifetime.Token);
        }
        else if (_coreServices?.MediaGallery is { } logoGallery)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var found = await logoGallery.FindTitleLogoAsync(game, _lifetime.Token).ConfigureAwait(false);
                    if (_closed || string.IsNullOrWhiteSpace(found)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed || _achievementsDetailGame?.Id != game.Id || logoImg.IsVisible) return;
                        AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [found], 680, ok =>
                        {
                            if (ok) { logoImg.IsVisible = true; titleFallback.IsVisible = false; }
                        }, _lifetime.Token);
                    });
                }
                catch { }
            }, _lifetime.Token);
        }

        // Summary labels + trophy grade counters + slim progress bar + 4 square icon buttons (matching Windows AddTrophySummary)
        var unlockedCountText = new TextBlock
        {
            Text = "Loading…",
            FontSize = 23,
            FontWeight = FontWeight.Normal,
            Foreground = ConsoleThemeHelper.TextBrush
        };
        var percentText = new TextBlock
        {
            Text = "",
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var tiersHost = new WrapPanel
        {
            ItemSpacing = 28,
            LineSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(24, 0, 0, 0)
        };
        var summaryHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,3*"),
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new StackPanel { Children = { unlockedCountText, percentText } },
                new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Child = tiersHost }
            }
        };

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 4,
            Foreground = new SolidColorBrush(Color.Parse("#D8DCE3")),
            Background = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 32, 0)
        };

        Button MakeAchToolbarButton(string iconData, string tooltip, Action onClick, bool active = false)
        {
            var btn = new Button
            {
                Width = 56,
                Height = 56,
                Background = active ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)) : Brushes.Transparent,
                BorderBrush = active ? ConsoleThemeHelper.AccentBrush : new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = ConsoleThemeHelper.MakeIcon(iconData, 22, active ? ConsoleThemeHelper.AccentBrush : new SolidColorBrush(Color.Parse("#D0D4DC")), 1.6)
            };
            ToolTip.SetTip(btn, tooltip);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var searchToolbarBtn = MakeAchToolbarButton(
            ConsoleThemeHelper.IconSearch,
            string.IsNullOrWhiteSpace(_perGameAchSearch) ? "Search achievements" : $"Search: \"{_perGameAchSearch}\"",
            () =>
            {
                _virtualKeyboardCustomSubmit = txt => { _perGameAchSearch = txt.Trim(); RenderActiveSection(); };
                _virtualKeyboard.Open(_perGameAchSearch, $"Search {game.Title} achievements");
            },
            active: !string.IsNullOrWhiteSpace(_perGameAchSearch));

        var syncToolbarBtn = MakeAchToolbarButton(
            ConsoleThemeHelper.IconRefresh,
            "Sync achievements",
            () =>
            {
                if (_coreServices?.AchievementSync is not { } sync) return;
                var targetCopy = activeCopy ?? ResolveAchievementCopy(game);
                if (targetCopy is null) return;
                ShowConsoleNotice("Syncing achievements…");
                _ = Task.Run(async () =>
                {
                    try { await sync.SyncAsync(targetCopy, _lifetime.Token, forceRefresh: true).ConfigureAwait(false); }
                    catch { }
                    try
                    {
                        var copySummaries = await _store.GetAchievementCardSummariesAsync(_lifetime.Token).ConfigureAwait(false);
                        var consoleTrophies = await _store.GetConsoleTrophiesAsync(_lifetime.Token).ConfigureAwait(false);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_closed) return;
                            _achievementSummaries = BuildGameAchievementSummaries(_games, copySummaries);
                            _consoleTrophies = consoleTrophies;
                            if (_achievementsDetailGame?.Id == game.Id) RenderActiveSection();
                        });
                    }
                    catch { }
                }, _lifetime.Token);
            });

        var sortLabel = _perGameAchSort switch
        {
            "unlocked" => "Sort: Unlocked first",
            "rarity" => "Sort: Rarest first",
            _ => "Sort: Alphabetical"
        };
        var sortToolbarBtn = MakeAchToolbarButton(
            ConsoleThemeHelper.IconLibrary,
            sortLabel,
            () =>
            {
                _perGameAchSort = _perGameAchSort switch
                {
                    "name" => "unlocked",
                    "unlocked" => "rarity",
                    _ => "name"
                };
                var nextLabel = _perGameAchSort switch
                {
                    "unlocked" => "Sorted by: Unlocked first",
                    "rarity" => "Sorted by: Rarest first",
                    _ => "Sorted by: Alphabetical"
                };
                ShowConsoleNotice(nextLabel);
                RenderActiveSection();
            },
            active: _perGameAchSort != "name");

        var filterLabel = _perGameAchFilter switch
        {
            "unlocked" => "Filter: Unlocked only",
            "locked" => "Filter: Locked only",
            _ => "Filter: All achievements"
        };
        var filterToolbarBtn = MakeAchToolbarButton(
            ConsoleThemeHelper.IconFilter,
            filterLabel,
            () =>
            {
                _perGameAchFilter = _perGameAchFilter switch
                {
                    "all" => "unlocked",
                    "unlocked" => "locked",
                    _ => "all"
                };
                var nextLabel = _perGameAchFilter switch
                {
                    "unlocked" => "Filter: Unlocked",
                    "locked" => "Filter: Locked",
                    _ => "Filter: All"
                };
                ShowConsoleNotice(nextLabel);
                RenderActiveSection();
            },
            active: _perGameAchFilter != "all");

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { searchToolbarBtn, syncToolbarBtn, sortToolbarBtn, filterToolbarBtn }
        };

        var progressRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,3*"),
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                progressBar,
                new Border { [Grid.ColumnProperty] = 1, Child = toolbar }
            }
        };

        // Achievement copy row (matches Windows: trophy icon + "Achievement copy" / "Choose which store's achievements to show." + "Steam >")
        Border? copySelectorRow = null;
        if (activeCopy is not null)
        {
            var copyRowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 14,
                Children =
                {
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 22, ConsoleThemeHelper.TextBrush, 1.5),
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 1,
                        Spacing = 2,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { Text = LocalizationService.Translate("Copia de logros"), FontSize = 18.5, Foreground = ConsoleThemeHelper.TextBrush },
                            new TextBlock { Text = LocalizationService.Translate("Elige la tienda de la que se muestran los logros."), FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush }
                        }
                    },
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 2,
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { Text = activeCopy.DisplayLabel, FontSize = 15.5, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock { Text = "›", FontSize = 18, Foreground = ConsoleThemeHelper.MutedBrush, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                }
            };
            copySelectorRow = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(6, 10, 6, 12),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = availableCopies.Length > 1 ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
                Child = copyRowGrid
            };
            if (availableCopies.Length > 1)
            {
                copySelectorRow.PointerPressed += (_, e) =>
                {
                    var idx = Array.FindIndex(availableCopies, c => c.Id == activeCopy.Id);
                    var next = availableCopies[(idx + 1) % availableCopies.Length];
                    _perGameAchCopyId = next.Id;
                    _uiSounds.Play(UiSound.Navigate);
                    RenderActiveSection();
                    e.Handled = true;
                };
            }
        }

        var rowsHost = new StackPanel { Spacing = 0 };
        rowsHost.Children.Add(new TextBlock
        {
            Text = "Loading achievements…",
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            Margin = new Thickness(8, 18)
        });

        void PopulateTrophyTiers(IReadOnlyList<GameAchievement> all, double pct)
        {
            tiersHost.Children.Clear();
            var verified = all.Where(a => a.IsVerified).ToArray();
            var hasVerified = verified.Length > 0;
            var sourceList = hasVerified ? verified : all;
            foreach (var grade in new[] { "Platinum", "Gold", "Silver", "Bronze" })
            {
                int unlocked;
                int total;
                if (grade == "Platinum")
                {
                    total = sourceList.Count > 0 ? 1 : 0;
                    unlocked = total > 0 && pct >= 100 ? 1 : 0;
                }
                else
                {
                    var matching = sourceList.Where(a => ResolveTrophyGrade(a) == grade).ToArray();
                    unlocked = matching.Count(a => a.IsUnlocked);
                    total = matching.Length;
                }

                var tierStack = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 24, ResolveTrophyBrush(grade), 1.6),
                                new TextBlock { Text = $"{unlocked} / {total}", FontSize = 21, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center }
                            }
                        },
                        new TextBlock
                        {
                            Text = ResolveTrophyGradeLabel(grade),
                            FontSize = 12.5,
                            Foreground = ConsoleThemeHelper.MutedBrush
                        }
                    }
                };
                tiersHost.Children.Add(tierStack);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var (all, statusMessage) = await LoadAllAchievementsWithStatusForGameAsync(game, preferredCopy: activeCopy, _lifetime.Token).ConfigureAwait(false);
                var unlockedCount = all.Count(a => a.IsUnlocked);
                var pct = all.Count > 0 ? unlockedCount * 100.0 / all.Count : 0;
                IEnumerable<GameAchievement> query = all.Where(a =>
                    (_perGameAchFilter == "all" || (_perGameAchFilter == "unlocked" ? a.IsUnlocked : !a.IsUnlocked))
                    && (string.IsNullOrWhiteSpace(_perGameAchSearch)
                        || a.Name.Contains(_perGameAchSearch, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrWhiteSpace(a.Description) && a.Description.Contains(_perGameAchSearch, StringComparison.OrdinalIgnoreCase))));

                query = _perGameAchSort switch
                {
                    "unlocked" => query.OrderByDescending(a => a.IsUnlocked).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
                    "rarity" => query.OrderBy(a => a.RarityPercent ?? 101).ThenByDescending(a => a.IsUnlocked).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
                    _ => query.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                };
                var filtered = query.ToArray();

                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed || _achievementsDetailGame?.Id != game.Id) return;
                    if (all.Count > 0)
                        _achievementSummaries[game.Id] = (unlockedCount, all.Count, pct);

                    unlockedCountText.Text = all.Count > 0
                        ? $"{unlockedCount} of {all.Count} unlocked"
                        : (string.IsNullOrWhiteSpace(statusMessage) ? "No achievements synced yet" : statusMessage);
                    percentText.Text = all.Count > 0 ? $"{Math.Floor(pct):0} % complete" : "";
                    progressBar.Value = pct;
                    PopulateTrophyTiers(all, pct);
                    rowsHost.Children.Clear();
                    _perGameAchRows.Clear();
                    _perGameAchRowIndex = 0;

                    if (filtered.Length == 0)
                    {
                        rowsHost.Children.Add(new TextBlock
                        {
                            Text = all.Count == 0
                                ? (string.IsNullOrWhiteSpace(statusMessage) ? "No achievements synced yet for this game. Select Sync above." : statusMessage)
                                : "No achievements match this filter.",
                            FontSize = 16,
                            Foreground = ConsoleThemeHelper.MutedBrush,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(8, 20)
                        });
                        return;
                    }

                    var storeLabel = activeCopy?.DisplayLabel ?? game.PrimaryStoreLabel;
                    var lockedStatusBrush = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#8A8E98"));
                    var gradeTextBrush = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#D0D2DA"));
                    var iconBgBrush = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(140, 22, 24, 30));
                    var lockedTitleBrush = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#B4B8C2"));
                    var descBrush = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#E2E4EC"));
                    foreach (var a in filtered)
                    {
                        var captured = a;
                        var grade = ResolveTrophyGrade(captured);
                        var gradeBrush = ResolveTrophyBrush(grade);
                        var gradeSummary = FormatTrophyGradeSummary(captured);

                        var fallbackIcon = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 24, gradeBrush, 1.6);
                        var iconImg = new Image { Stretch = Stretch.UniformToFill, Opacity = captured.IsUnlocked ? 1.0 : 0.42 };
                        var iconSources = BuildAchievementIconSources(captured.IconUrl);

                        var statusRow = new WrapPanel { ItemSpacing = 12, LineSpacing = 2, Margin = new Thickness(0, 3, 0, 0) };
                        statusRow.Children.Add(new TextBlock
                        {
                            Text = captured.IsUnlocked ? LocalizationService.Translate("Conseguido") : LocalizationService.Translate("Bloqueado"),
                            FontSize = 13.5,
                            Foreground = captured.IsUnlocked ? ConsoleThemeHelper.MutedBrush : lockedStatusBrush
                        });
                        if (captured.IsUnlocked && captured.UnlockedAtUtc is { } unlockedAt)
                        {
                            statusRow.Children.Add(new TextBlock
                            {
                                Text = $"{LocalizationService.Translate("Conseguido")} {unlockedAt.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)}",
                                FontSize = 13.5,
                                Foreground = ConsoleThemeHelper.MutedBrush
                            });
                        }
                        else if (!captured.IsUnlocked && captured.ProgressValue is { } cur && captured.ProgressTarget is > 0)
                        {
                            statusRow.Children.Add(new TextBlock
                            {
                                Text = $"{cur:N0} / {captured.ProgressTarget.Value:N0}",
                                FontSize = 13.5,
                                Foreground = ConsoleThemeHelper.MutedBrush
                            });
                        }

                        var gradeCell = new StackPanel
                        {
                            [Grid.ColumnProperty] = 3,
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            IsVisible = grade.Length > 0 || gradeSummary.Length > 0
                        };
                        if (grade.Length > 0)
                            gradeCell.Children.Add(ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 20, gradeBrush, 1.5));
                        if (gradeSummary.Length > 0)
                        {
                            gradeCell.Children.Add(new TextBlock
                            {
                                Text = gradeSummary,
                                FontSize = 14,
                                Foreground = gradeTextBrush,
                                VerticalAlignment = VerticalAlignment.Center
                            });
                        }

                        var rowGrid = new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("56,2*,3*,Auto"),
                            ColumnSpacing = 18,
                            Children =
                            {
                                new Border
                                {
                                    Width = 48,
                                    Height = 48,
                                    CornerRadius = new CornerRadius(3),
                                    ClipToBounds = true,
                                    Background = iconBgBrush,
                                    VerticalAlignment = VerticalAlignment.Center,
                                    Child = new Grid { Children = { fallbackIcon, iconImg } }
                                },
                                new StackPanel
                                {
                                    [Grid.ColumnProperty] = 1,
                                    VerticalAlignment = VerticalAlignment.Center,
                                    Children =
                                    {
                                        new TextBlock
                                        {
                                            Text = captured.Name,
                                            FontSize = 19,
                                            FontWeight = FontWeight.SemiBold,
                                            Foreground = captured.IsUnlocked ? Brushes.White : lockedTitleBrush,
                                            TextWrapping = TextWrapping.Wrap
                                        },
                                        statusRow
                                    }
                                },
                                new TextBlock
                                {
                                    [Grid.ColumnProperty] = 2,
                                    Text = captured.Description ?? "",
                                    FontSize = 15.5,
                                    Foreground = descBrush,
                                    TextWrapping = TextWrapping.Wrap,
                                    VerticalAlignment = VerticalAlignment.Center
                                },
                                gradeCell
                            }
                        };

                        var rowSurface = new Border
                        {
                            Background = Brushes.Transparent,
                            BorderBrush = ConsoleRowFocusTintBrush,
                            BorderThickness = new Thickness(0, 0, 0, 1),
                            Padding = new Thickness(6, 12),
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Child = rowGrid
                        };
                        if (iconSources.Length > 0)
                        {
                            ConsoleViewportMediaLoader.AttachLazyImage(
                                iconImg,
                                rowSurface,
                                iconSources,
                                decodeWidth: 96,
                                onLoaded: ok => fallbackIcon.IsVisible = !ok,
                                lifetimeToken: _lifetime.Token);
                        }
                        var rowIdx = _perGameAchRows.Count;
                        Action openRow = () => ShowAchievementDetailOverlay(game.Title, captured, storeLabel);
                        rowSurface.PointerEntered += (_, _) => { _perGameAchRowIndex = rowIdx; UpdatePerGameAchFocusVisuals(); };
                        rowSurface.PointerPressed += (_, e) =>
                        {
                            _perGameAchRowIndex = rowIdx;
                            UpdatePerGameAchFocusVisuals();
                            openRow();
                            e.Handled = true;
                        };
                        _perGameAchRows.Add((rowSurface, openRow));
                        rowsHost.Children.Add(rowSurface);
                    }
                    UpdatePerGameAchFocusVisuals();
                });
            }
            catch { }
        }, _lifetime.Token);

        var headerStack = new StackPanel
        {
            Spacing = 0,
            Children = { topBar, titleSlot, summaryHeader, progressRow }
        };
        if (copySelectorRow is not null)
            headerStack.Children.Add(copySelectorRow);

        var listScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = rowsHost,
            Margin = new Thickness(0, 2, 0, 4)
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        Grid.SetRow(headerStack, 0);
        Grid.SetRow(listScroller, 1);
        root.Children.Add(headerStack);
        root.Children.Add(listScroller);
        return root;
    }

    private async Task SyncAllTrophiesFromConsoleAsync()
    {
        if (_trophiesSyncing || _coreServices?.AchievementSync is not { } sync) return;
        _trophiesSyncing = true;
        _trophiesStatusText = "Syncing achievements across connected stores…";
        RenderActiveSection();
        try
        {
            var targets = _games
                .Select(ResolveAchievementCopy)
                .Where(c => c is not null)
                .Cast<GameCopy>()
                .ToArray();
            var done = 0;
            foreach (var copy in targets)
            {
                if (_closed || _lifetime.IsCancellationRequested) break;
                try { await sync.SyncAsync(copy, _lifetime.Token, forceRefresh: true); }
                catch { }
                done++;
                if (done % 5 == 0 || done == targets.Length)
                {
                    _trophiesStatusText = $"Syncing achievements ({done} / {targets.Length})…";
                    Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Trophies) RenderActiveSection(); });
                }
            }
            await ReloadLibraryAsync();
            _trophiesStatusText = "Achievements updated.";
        }
        catch (Exception ex)
        {
            _trophiesStatusText = $"Sync warning: {ex.Message}";
        }
        finally
        {
            _trophiesSyncing = false;
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Trophies) RenderActiveSection(); });
        }
    }

    // ==================== 2. STORES (Dedicated Full-Bleed Storefront Browser matching Windows StorefrontBrowserView) ====================

    private TextBox? _storesUrlBox;
    private TextBox? _browserAddrBox;

    private static Button MakeCleanBrowserIconButton(string iconData, string tooltip, Action onClick, double size = 38, double iconSize = 18)
    {
        var btn = new Button
        {
            Classes = { "top-icon" },
            Width = size,
            Height = size,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(3),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = ConsoleThemeHelper.MakeNormalizedIcon(iconData, iconSize, ConsoleThemeHelper.TextBrush, 1.8)
        };
        ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Control BuildStoresView()
    {
        var webView = EnsureStoresWebView(_storesUrl);
        var urlBox = new TextBox
        {
            Text = _storesUrl,
            Height = 40,
            FontSize = 14,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2)
        };
        _storesUrlBox = urlBox;

        void NavigateUrl(string raw)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) return;
            var target = trimmed.Contains("://", StringComparison.Ordinal)
                ? trimmed
                : (trimmed.Contains('.') && !trimmed.Contains(' ') ? $"https://{trimmed}" : $"https://www.google.com/search?q={Uri.EscapeDataString(trimmed)}");
            _storesUrl = target;
            urlBox.Text = target;
            webView?.Navigate(target);
        }
        urlBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CloseBrowserOsk(); NavigateUrl(urlBox.Text ?? ""); e.Handled = true; } };
        Action openStoresOsk = () => OpenBrowserOskForAddressBar(urlBox, NavigateUrl);
        urlBox.Tag = openStoresOsk;
        urlBox.PointerPressed += (_, _) => openStoresOsk();
        urlBox.GotFocus += (_, _) => openStoresOsk();

        var navBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                MakeCleanBrowserIconButton(ConsoleThemeHelper.IconBack, "Back", () => webView?.GoBack()),
                MakeCleanBrowserIconButton(ConsoleThemeHelper.IconForward, "Forward", () => webView?.GoForward()),
                MakeCleanBrowserIconButton(ConsoleThemeHelper.IconRefresh, "Reload", () => webView?.Reload()),
                MakeCleanBrowserIconButton(ConsoleThemeHelper.IconHome, "Store home", () =>
                {
                    var match = ConsoleStorefronts.FirstOrDefault(s => s.Key == _activeStorefrontKey);
                    NavigateUrl(string.IsNullOrEmpty(match.Url) ? "https://store.steampowered.com/" : match.Url);
                }),
                MakeCleanBrowserIconButton(ConsoleThemeHelper.IconExternal, "Open in external browser", () =>
                {
                    if (Uri.TryCreate(_storesUrl, UriKind.Absolute, out var u)) _ = Launcher.LaunchUriAsync(u);
                })
            }
        };

        // Right-aligned brand logo switcher buttons matching Windows StorefrontBrowserView (Image 6)
        var brandLogos = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (key, label, url) in ConsoleStorefronts)
        {
            var ck = key;
            var curl = url;
            var active = string.Equals(_activeStorefrontKey, key, StringComparison.OrdinalIgnoreCase);
            var fg = active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush;
            var icon = StorefrontIconView.Create(key, 24, fg) ?? ConsoleThemeHelper.MakeNormalizedIcon(ConsoleThemeHelper.IconStores, 22, fg);
            var sBtn = new Button
            {
                Classes = { "top-icon" },
                Width = 42,
                Height = 40,
                Padding = new Thickness(6),
                Background = active ? ConsoleThemeHelper.SelectedBrush : Brushes.Transparent,
                BorderBrush = active ? ConsoleThemeHelper.AccentBrush : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, active ? 2 : 0),
                CornerRadius = new CornerRadius(2),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = icon
            };
            ToolTip.SetTip(sBtn, label);
            sBtn.Click += (_, _) =>
            {
                _activeStorefrontKey = ck;
                NavigateUrl(curl);
                RenderActiveSection();
            };
            brandLogos.Children.Add(sBtn);
        }

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                navBtns,
                new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Child = urlBox },
                new ScrollViewer
                {
                    [Grid.ColumnProperty] = 2,
                    MaxWidth = 520,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = brandLogos
                }
            }
        };

        var frame = new Border
        {
            Background = ConsoleThemeHelper.CanvasBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Child = (Control?)webView ?? BuildCefUnavailablePlaceholder()
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(topBar, 0);
        Grid.SetRow(frame, 1);
        root.Children.Add(topBar);
        root.Children.Add(frame);
        return root;
    }

    // ==================== 3. BROWSER (Dedicated Multi-Tab Console Browser matching Windows ControllerWindow.Browser.cs) ====================

    private Control BuildBrowserView()
    {
        _activeBrowserTabIndex = Math.Clamp(_activeBrowserTabIndex, 0, Math.Max(0, _browserTabs.Count - 1));
        var activeTab = _browserTabs[_activeBrowserTabIndex];
        var webView = EnsureEmbeddedWebView(activeTab.Url);

        // Row 0: Multi-Tab Strip (up to 8 tabs + New Tab)
        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < _browserTabs.Count; i++)
        {
            var idx = i;
            var tab = _browserTabs[i];
            var isCurrent = idx == _activeBrowserTabIndex;
            var tabTitle = tab.Title.Length > 20 ? tab.Title[..20] + "…" : tab.Title;

            var inner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = tabTitle, FontSize = 15, FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal, Foreground = isCurrent ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center }
                }
            };
            if (_browserTabs.Count > 1)
            {
                var closeTab = new Button
                {
                    Width = 26,
                    Height = 26,
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Content = ConsoleThemeHelper.MakeNormalizedIcon(ConsoleThemeHelper.IconClose, 12, ConsoleThemeHelper.MutedBrush, 1.8)
                };
                closeTab.Click += (_, e) =>
                {
                    e.Handled = true;
                    _browserTabs.RemoveAt(idx);
                    _activeBrowserTabIndex = Math.Clamp(_activeBrowserTabIndex, 0, _browserTabs.Count - 1);
                    webView?.Navigate(_browserTabs[_activeBrowserTabIndex].Url);
                    RenderActiveSection();
                };
                inner.Children.Add(closeTab);
            }

            var tabBtn = new Button
            {
                MinWidth = 110,
                Height = 38,
                Padding = new Thickness(12, 4),
                CornerRadius = new CornerRadius(0),
                Background = Brushes.Transparent,
                BorderBrush = isCurrent ? ConsoleThemeHelper.AccentBrush : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, isCurrent ? 2 : 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = inner
            };
            tabBtn.Click += (_, _) =>
            {
                _activeBrowserTabIndex = idx;
                webView?.Navigate(_browserTabs[idx].Url);
                RenderActiveSection();
            };
            tabStrip.Children.Add(tabBtn);
        }

        if (_browserTabs.Count < 8)
        {
            tabStrip.Children.Add(MakeCleanBrowserIconButton(ConsoleThemeHelper.IconPlus, "New tab", () =>
            {
                _browserTabs.Add(new ConsoleBrowserTab { Title = "Google", Url = "https://www.google.com/" });
                _activeBrowserTabIndex = _browserTabs.Count - 1;
                webView?.Navigate("https://www.google.com/");
                RenderActiveSection();
            }, size: 36, iconSize: 16));
        }

        // Row 1: Navigation Toolbar + Address Bar (auto-opens compact OSK on click, NO manual OSK button!)
        var addrBox = new TextBox
        {
            Text = activeTab.Url,
            Height = 38,
            FontSize = 14,
            VerticalContentAlignment = VerticalAlignment.Center,
            PlaceholderText = "Search Google or enter a web address",
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2)
        };
        _browserAddrBox = addrBox;

        void NavigateAddress(string raw)
        {
            var text = raw.Trim();
            if (string.IsNullOrWhiteSpace(text)) return;
            var target = text.Contains("://", StringComparison.Ordinal)
                ? text
                : (text.Contains('.') && !text.Contains(' ') ? $"https://{text}" : $"https://www.google.com/search?q={Uri.EscapeDataString(text)}");
            activeTab.Url = target;
            activeTab.Title = Uri.TryCreate(target, UriKind.Absolute, out var u) ? u.Host : text;
            addrBox.Text = target;
            webView?.Navigate(target);
            RenderActiveSection();
        }
        addrBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CloseBrowserOsk(); NavigateAddress(addrBox.Text ?? ""); e.Handled = true; } };
        Action openBrowserOsk = () => OpenBrowserOskForAddressBar(addrBox, NavigateAddress);
        addrBox.Tag = openBrowserOsk;
        addrBox.PointerPressed += (_, _) => openBrowserOsk();
        addrBox.GotFocus += (_, _) => openBrowserOsk();

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 4, 0, 8),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        MakeCleanBrowserIconButton(ConsoleThemeHelper.IconBack, "Back", () => webView?.GoBack()),
                        MakeCleanBrowserIconButton(ConsoleThemeHelper.IconForward, "Forward", () => webView?.GoForward()),
                        MakeCleanBrowserIconButton(ConsoleThemeHelper.IconRefresh, "Reload", () => webView?.Reload())
                    }
                },
                new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Child = addrBox }
            }
        };

        var frame = new Border
        {
            Background = ConsoleThemeHelper.CanvasBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Child = (Control?)webView ?? BuildCefUnavailablePlaceholder()
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        Grid.SetRow(tabStrip, 0);
        Grid.SetRow(toolbar, 1);
        Grid.SetRow(frame, 2);
        root.Children.Add(tabStrip);
        root.Children.Add(toolbar);
        root.Children.Add(frame);
        return root;
    }

    private LinuxWebViewControl? EnsureStoresWebView(string initialUrl)
    {
        if (_coreServices is null) return null;
        if (_storesWebView is null)
        {
            _storesWebView = new LinuxWebViewControl(_coreServices, "console-stores", initialUrl);
            _storesWebView.NavigationStateChanged += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.CurrentUrl))
                {
                    _storesUrl = e.CurrentUrl;
                    if (_storesUrlBox is { } box && !box.IsFocused)
                        box.Text = e.CurrentUrl;
                }
            };
            _storesWebView.EditableTextFieldFocusChanged += (_, focused) =>
            {
                if (ActiveSection != ConsoleSection.Stores) return;
                if (focused && _storesWebView is { } view) OpenBrowserOskForWebView(view);
                else if (!focused && _browserOskAddressBox is null) CloseBrowserOsk();
            };
        }
        else if (_storesWebView.Parent is Decorator dec)
        {
            dec.Child = null;
        }
        else if (_storesWebView.Parent is Panel panel)
        {
            panel.Children.Remove(_storesWebView);
        }
        return _storesWebView;
    }

    private LinuxWebViewControl? EnsureEmbeddedWebView(string initialUrl)
    {
        if (_coreServices is null) return null;
        if (_embeddedBrowserView is null)
        {
            _embeddedBrowserView = new LinuxWebViewControl(_coreServices, "console-browser", initialUrl);
            _embeddedBrowserView.NavigationStateChanged += (_, e) =>
            {
                if (_activeBrowserTabIndex >= 0 && _activeBrowserTabIndex < _browserTabs.Count)
                {
                    var tab = _browserTabs[_activeBrowserTabIndex];
                    if (!string.IsNullOrWhiteSpace(e.CurrentUrl))
                    {
                        tab.Url = e.CurrentUrl;
                        if (_browserAddrBox is { } box && !box.IsFocused)
                            box.Text = e.CurrentUrl;
                    }
                    if (!string.IsNullOrWhiteSpace(e.Title))
                        tab.Title = e.Title;
                }
            };
            _embeddedBrowserView.EditableTextFieldFocusChanged += (_, focused) =>
            {
                if (ActiveSection != ConsoleSection.Browser) return;
                if (focused && _embeddedBrowserView is { } view) OpenBrowserOskForWebView(view);
                else if (!focused && _browserOskAddressBox is null) CloseBrowserOsk();
            };
        }
        else if (_embeddedBrowserView.Parent is Decorator dec)
        {
            dec.Child = null;
        }
        else if (_embeddedBrowserView.Parent is Panel panel)
        {
            panel.Children.Remove(_embeddedBrowserView);
        }
        return _embeddedBrowserView;
    }

    private Control BuildCefUnavailablePlaceholder() => new StackPanel
    {
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        Spacing = 12,
        MaxWidth = 520,
        Children =
        {
            ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconBrowser, 42, ConsoleThemeHelper.MutedBrush),
            new TextBlock { Text = "Embedded browser runtime is not ready.", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, HorizontalAlignment = HorizontalAlignment.Center },
            new TextBlock { Text = "Install the CEF OSR runtime in Console Settings → Browser & CEF Runtime to browse storefronts directly inside Console Mode.", FontSize = 15, Foreground = ConsoleThemeHelper.MutedBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            ConsoleThemeHelper.MakeConsoleButton("Open Browser & CEF Settings", () => OpenConsoleSettingsCategory("cef"), primary: true, minHeight: 46, fontSize: 15)
        }
    };

    // ==================== 4. DOWNLOADS (Windows Hero Active + Grouped Queue + 4-Col History) ====================

    private Control BuildDownloadsView()
    {
        if (!_downloadsLoaded && _downloads is not null)
            _ = RefreshDownloadsCacheAsync();

        var jobs = _cachedDownloadJobs;
        var activeJobs = jobs.Where(j => j.StateKind == DownloadJobState.Downloading).ToArray();
        var queuedJobs = jobs.Where(j => j.StateKind is DownloadJobState.Queued or DownloadJobState.Paused).ToArray();
        var failedJobs = jobs.Where(j => j.StateKind is DownloadJobState.Failed or DownloadJobState.NeedsAccount or DownloadJobState.NeedsReview).ToArray();
        var historyJobs = jobs.Where(j => j.StateKind is DownloadJobState.Completed or DownloadJobState.Canceled).ToArray();

        var isQueuePaused = _downloads?.IsQueuePaused == true;
        var limitBps = _downloads?.MaxDownloadBytesPerSecond ?? 0;
        var speedLabel = limitBps > 0 ? $"{limitBps / (1024 * 1024)} MiB/s" : "Unlimited";

        // Windows 3-button 54px toolbar (Pause/Resume Queue, Speed Limit selector, Refresh)
        var toolbar = new WrapPanel
        {
            ItemSpacing = 10,
            LineSpacing = 10,
            Children =
            {
                ConsoleThemeHelper.MakeConsoleButton(
                    isQueuePaused ? "Resume Queue" : "Pause Queue",
                    () =>
                    {
                        if (_downloads is not null)
                        {
                            _ = _downloads.SetQueuePausedAsync(!isQueuePaused, _lifetime.Token);
                            RenderActiveSection();
                        }
                    },
                    primary: isQueuePaused,
                    iconData: isQueuePaused ? ConsoleThemeHelper.IconPlay : ConsoleThemeHelper.IconPause,
                    minHeight: 54,
                    fontSize: 16),
                ConsoleThemeHelper.MakeConsoleButton($"Speed limit: {speedLabel}", async () =>
                {
                    if (_downloads is null) return;
                    long[] steps = [0, 1L * 1024 * 1024, 5L * 1024 * 1024, 10L * 1024 * 1024, 25L * 1024 * 1024];
                    var idx = Array.FindIndex(steps, s => s == limitBps);
                    var next = steps[(idx + 1) % steps.Length];
                    await _downloads.SetMaxDownloadBytesPerSecondAsync(next, _lifetime.Token);
                    RenderActiveSection();
                }, iconData: ConsoleThemeHelper.IconDownloads, minHeight: 54, fontSize: 16),
                ConsoleThemeHelper.MakeConsoleButton("Refresh", () => _ = RefreshDownloadsCacheAsync(), iconData: ConsoleThemeHelper.IconRefresh, minHeight: 54, fontSize: 16)
            }
        };

        var body = new StackPanel
        {
            Spacing = 18,
            Margin = new Thickness(0, 4, 8, 28),
            Children =
            {
                new TextBlock { Text = Loc.T("UiDownloads", "Downloads"), FontSize = 34, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                toolbar,
                new TextBlock
                {
                    Text = $"{activeJobs.Length} active  ·  {queuedJobs.Length} queued  ·  {historyJobs.Length} completed",
                    FontSize = 16,
                    Foreground = ConsoleThemeHelper.MutedBrush
                }
            }
        };

        if (jobs.Count == 0)
        {
            body.Children.Add(ConsoleThemeHelper.MakeSectionSurface(new TextBlock
            {
                Text = "No active or queued downloads. Select any installable game from your Library to queue a download.",
                FontSize = 18,
                Foreground = ConsoleThemeHelper.MutedBrush,
                TextWrapping = TextWrapping.Wrap
            }));
        }

        if (activeJobs.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = $"Current activity  ·  {activeJobs.Length}", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
            foreach (var job in activeJobs)
                body.Children.Add(BuildConsoleDownloadCard(job, isHero: true));
        }

        if (queuedJobs.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = $"Up next  ·  {queuedJobs.Length}", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
            foreach (var job in queuedJobs)
                body.Children.Add(BuildConsoleDownloadCard(job, isHero: false));
        }

        if (failedJobs.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = $"Needs attention  ·  {failedJobs.Length}", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.ErrorBrush });
            foreach (var job in failedJobs)
                body.Children.Add(BuildConsoleDownloadCard(job, isHero: false));
        }

        if (historyJobs.Length > 0)
        {
            var histBtn = ConsoleThemeHelper.MakeConsoleButton(
                $"History ({historyJobs.Length})  {(_downloadsHistoryExpanded ? "▾" : "▸")}",
                () => { _downloadsHistoryExpanded = !_downloadsHistoryExpanded; RenderActiveSection(); },
                minHeight: 46, fontSize: 18);
            body.Children.Add(histBtn);

            if (_downloadsHistoryExpanded)
            {
                var histGrid = new UniformGrid { Columns = 4 };
                foreach (var job in historyJobs.Take(16))
                {
                    var captured = job;
                    var linkedGame = _games.FirstOrDefault(g => g.Title.Equals(captured.Title, StringComparison.OrdinalIgnoreCase));
                    var cover = linkedGame is not null
                        ? CreateCoverControl(linkedGame, 82, 120)
                        : new Border
                        {
                            Width = 82,
                            Height = 120,
                            Background = ConsoleThemeHelper.RaisedBrush,
                            Child = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconDownloads, 26, ConsoleThemeHelper.MutedBrush)
                        };
                    histGrid.Children.Add(new Border
                    {
                        Margin = new Thickness(0, 0, 12, 12),
                        Background = ConsoleThemeHelper.SurfaceBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(12),
                        Child = new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("82,*"),
                            ColumnSpacing = 12,
                            Children =
                            {
                                cover,
                                new StackPanel
                                {
                                    [Grid.ColumnProperty] = 1,
                                    VerticalAlignment = VerticalAlignment.Center,
                                    Spacing = 4,
                                    Children =
                                    {
                                        new TextBlock { Text = captured.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap },
                                        new TextBlock { Text = captured.Store, FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush },
                                        new TextBlock { Text = captured.StateKind.ToString(), FontSize = 13, Foreground = captured.StateKind == DownloadJobState.Completed ? ConsoleThemeHelper.SuccessBrush : ConsoleThemeHelper.MutedBrush }
                                    }
                                }
                            }
                        }
                    });
                }
                body.Children.Add(histGrid);
            }
        }

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
    }

    private Border BuildConsoleDownloadCard(DownloadJob job, bool isHero)
    {
        var captured = job;
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        if (_downloads is not null)
        {
            if (captured.StateKind == DownloadJobState.Downloading)
                actions.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Pause", () => _ = _downloads.PauseAsync(captured.Id, _lifetime.Token), iconData: ConsoleThemeHelper.IconPause, minHeight: 42, fontSize: 14));
            else if (captured.StateKind is DownloadJobState.Paused or DownloadJobState.Failed)
                actions.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Resume", () => _ = _downloads.ResumeAsync(captured.Id, _lifetime.Token), primary: true, iconData: ConsoleThemeHelper.IconPlay, minHeight: 42, fontSize: 14));

            if (captured.StateKind is DownloadJobState.Queued or DownloadJobState.Paused)
                actions.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Download next", () => _ = _downloads.DownloadNextAsync(captured.Id, _lifetime.Token), minHeight: 42, fontSize: 14));

            if (captured.StateKind is not DownloadJobState.Completed and not DownloadJobState.Canceled)
                actions.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Cancel", () => _ = _downloads.CancelAsync(captured.Id, _lifetime.Token), minHeight: 42, fontSize: 14));
        }

        var speedBit = string.IsNullOrWhiteSpace(captured.SpeedLabel) ? "" : $"  ·  {captured.SpeedLabel}";
        return ConsoleThemeHelper.MakeSectionSurface(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = captured.Title, FontSize = isHero ? 26 : 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                new TextBlock { Text = $"{captured.Store}  ·  {captured.StateKind}  ·  {captured.ProgressPercent:0}%{speedBit}", FontSize = isHero ? 17 : 15, Foreground = captured.StateKind == DownloadJobState.Failed ? ConsoleThemeHelper.ErrorBrush : ConsoleThemeHelper.MutedBrush },
                new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = captured.ProgressPercent,
                    Height = isHero ? 14 : 10,
                    Foreground = captured.StateKind == DownloadJobState.Failed ? ConsoleThemeHelper.ErrorBrush : ConsoleThemeHelper.AccentBrush,
                    Background = ConsoleThemeHelper.RaisedBrush
                },
                actions
            }
        }, new Thickness(20, 16));
    }

    // ==================== 5. MEDIA / CAPTURES (Windows 16:9 Grid + Filter Chips + Circular Play Badge + Lightbox Gallery) ====================

    private (string Path, string Name, bool IsVideo, DateTime Modified)[]? _cachedCapturesSnapshot;
    private long _cachedCapturesTicks;
    private bool _capturesScanInFlight;

    private void StartCapturesScanAsync(bool forceRefresh)
    {
        if (_closed || _capturesScanInFlight) return;
        if (!forceRefresh && _cachedCapturesSnapshot is not null && Environment.TickCount64 - _cachedCapturesTicks < 30_000)
            return;

        _capturesScanInFlight = true;
        var ct = _lifetime.Token;
        _ = Task.Run(() =>
        {
            var found = new List<(string Path, string Name, bool IsVideo, DateTime Modified)>();
            try
            {
                foreach (var folder in LinuxCaptureFolders.Discover(new LinuxSteamInstallation(_paths)))
                {
                    if (ct.IsCancellationRequested) return;
                    if (!Directory.Exists(folder)) continue;
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
                        {
                            if (ct.IsCancellationRequested) return;
                            var ext = Path.GetExtension(file).ToLowerInvariant();
                            var isImg = ext is ".png" or ".jpg" or ".jpeg" or ".webp";
                            var isVid = ext is ".mp4" or ".mkv" or ".webm";
                            if (!isImg && !isVid) continue;
                            found.Add((file, Path.GetFileNameWithoutExtension(file), isVid, File.GetLastWriteTime(file)));
                        }
                    }
                    catch { }
                }
            }
            catch { }

            var sorted = found.OrderByDescending(c => c.Modified).Take(80).ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                _capturesScanInFlight = false;
                if (_closed || ct.IsCancellationRequested) return;
                _cachedCapturesSnapshot = sorted;
                _cachedCapturesTicks = Environment.TickCount64;
                if (ActiveSection == ConsoleSection.Captures)
                    RenderActiveSection();
            });
        }, ct);
    }

    private Control BuildCapturesView()
    {
        var hasFreshCache = _cachedCapturesSnapshot is not null
            && Environment.TickCount64 - _cachedCapturesTicks < 30_000;
        if (!hasFreshCache)
            StartCapturesScanAsync(forceRefresh: false);

        var sorted = _cachedCapturesSnapshot ?? [];
        var filtered = sorted.Where(c => _capturesTypeFilter switch
        {
            "images" => !c.IsVideo,
            "videos" => c.IsVideo,
            _ => true
        }).ToArray();

        var imageGallery = filtered.Where(c => !c.IsVideo)
            .Select(c => (c.Name, c.Path, true))
            .ToArray();

        var chips = new WrapPanel
        {
            ItemSpacing = 10,
            LineSpacing = 8,
            Children =
            {
                ConsoleThemeHelper.MakeChipButton($"All ({sorted.Length})", _capturesTypeFilter == "all", () => { _capturesTypeFilter = "all"; RenderActiveSection(); }, fontSize: 16, minHeight: 46),
                ConsoleThemeHelper.MakeChipButton($"Screenshots ({sorted.Count(c => !c.IsVideo)})", _capturesTypeFilter == "images", () => { _capturesTypeFilter = "images"; RenderActiveSection(); }, fontSize: 16, minHeight: 46),
                ConsoleThemeHelper.MakeChipButton($"Clips ({sorted.Count(c => c.IsVideo)})", _capturesTypeFilter == "videos", () => { _capturesTypeFilter = "videos"; RenderActiveSection(); }, fontSize: 16, minHeight: 46)
            }
        };

        var clipBadgeBg = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(155, 0, 0, 0));
        var clipBadgeBorder = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(100, 255, 255, 255));
        var captionMetaBrush = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#CFCFD6"));
        var shadeBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(220, 0, 0, 0), 1)]
        };

        var grid = new WrapPanel { ItemSpacing = 16, LineSpacing = 16 };
        foreach (var item in filtered)
        {
            var captured = item;
            var surface = new Grid { Background = ConsoleThemeHelper.RaisedBrush };
            Image? lazyImg = null;
            if (!captured.IsVideo)
            {
                lazyImg = new Image { Stretch = Stretch.UniformToFill };
                surface.Children.Add(lazyImg);
            }
            else
            {
                // Centered 56x56 circular play badge (exact Windows PersonalCaptures clip style!)
                surface.Children.Add(new Border
                {
                    Width = 56,
                    Height = 56,
                    CornerRadius = new CornerRadius(28),
                    Background = clipBadgeBg,
                    BorderBrush = clipBadgeBorder,
                    BorderThickness = new Thickness(1.5),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconPlay, 22, Brushes.White, filled: true)
                });
            }

            // Bottom dark gradient shade with caption + timestamp
            surface.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = 76,
                Background = shadeBrush
            });
            surface.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 12, 9),
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = captured.Name, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = captured.Modified.ToString("g", CultureInfo.CurrentCulture), FontSize = 12, Foreground = captionMetaBrush }
                }
            });

            Action openCapture = () =>
            {
                if (captured.IsVideo)
                {
                    _lightboxGallery = [];
                    ShowVideoLightbox(captured.Name, captured.Path);
                }
                else
                {
                    var idx = Array.FindIndex(imageGallery, g => string.Equals(g.Path, captured.Path, StringComparison.OrdinalIgnoreCase));
                    OpenScreenshotGalleryLightbox(imageGallery, Math.Max(0, idx));
                }
            };
            var card = new Border
            {
                Tag = openCapture,
                Width = 304,
                Height = 171,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = surface
            };
            if (lazyImg is not null)
            {
                ConsoleViewportMediaLoader.AttachLazyImage(
                    lazyImg,
                    card,
                    [captured.Path],
                    decodeWidth: AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth,
                    lifetimeToken: _lifetime.Token);
            }
            card.PointerEntered += (_, _) => ApplySpatialFocus(card);
            card.PointerPressed += (_, e) => { openCapture(); e.Handled = true; };
            grid.Children.Add(card);
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(0, 4, 8, 28),
                Children =
                {
                    new DockPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                [DockPanel.DockProperty] = Dock.Right,
                                Child = ConsoleThemeHelper.MakeConsoleButton("Rescan folders", () => StartCapturesScanAsync(forceRefresh: true), iconData: ConsoleThemeHelper.IconRefresh, minHeight: 46, fontSize: 15)
                            },
                            new StackPanel
                            {
                                Spacing = 2,
                                Children =
                                {
                                    new TextBlock { Text = Loc.T("UiMedia", "Media"), FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                                    new TextBlock
                                    {
                                        Text = _cachedCapturesSnapshot is null && _capturesScanInFlight
                                            ? "Scanning Steam & local capture folders…"
                                            : $"{filtered.Length} captures in your Steam & local capture folders",
                                        FontSize = 16,
                                        Foreground = ConsoleThemeHelper.MutedBrush
                                    }
                                }
                            }
                        }
                    },
                    chips,
                    filtered.Length == 0
                        ? ConsoleThemeHelper.MakeSectionSurface(new TextBlock
                        {
                            Text = _cachedCapturesSnapshot is null && _capturesScanInFlight
                                ? "Scanning capture folders in background…"
                                : "No screenshots or video clips found yet.",
                            FontSize = 18,
                            Foreground = ConsoleThemeHelper.MutedBrush
                        })
                        : grid
                }
            }
        };
    }

    // ==================== 6. CONNECTIONS (Windows Centered Single-Column Rows + In-Console Options & Controller Auth Browser) ====================

    private Border? _connectionOptionsOverlay;
    private StackPanel? _connectionOptionsHost;
    private Border? _connectionAuthOverlay;
    private Grid? _connectionAuthWebHost;
    private TextBlock? _connectionAuthTitle;
    private TextBlock? _connectionAuthStatus;
    private Button? _connectionAuthCaptureBtn;
    private LinuxWebViewControl? _connectionAuthWebView;
    private string? _connectionAuthProvider;
    private bool _connectionAuthCapturing;

    private Control BuildConsoleConnectionOptionsOverlay()
    {
        _connectionOptionsHost = new StackPanel { Spacing = 10 };
        var card = new Border
        {
            Width = 460,
            Background = ConsoleThemeHelper.SurfaceBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(24, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _connectionOptionsHost
        };
        _connectionOptionsOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(200, 8, 10, 14)),
            IsVisible = false,
            Child = card
        };
        _connectionOptionsOverlay.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _connectionOptionsOverlay))
            {
                CloseConsoleConnectionOptionsOverlay();
                e.Handled = true;
            }
        };
        return _connectionOptionsOverlay;
    }

    private void CloseConsoleConnectionOptionsOverlay()
    {
        if (_connectionOptionsOverlay is not null)
            _connectionOptionsOverlay.IsVisible = false;
    }

    private void ShowConsoleConnectionOptionsOverlay(string provider, string label, string signInUrl, bool connected, int gameCount)
    {
        if (_connectionOptionsOverlay is null || _connectionOptionsHost is null) return;
        _connectionOptionsHost.Children.Clear();
        _connectionOptionsHost.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(0, 0, 0, 6)
        });

        Button? firstBtn = null;
        if (connected)
        {
            var syncBtn = ConsoleThemeHelper.MakeConsoleButton("Sync now", () =>
            {
                CloseConsoleConnectionOptionsOverlay();
                _ = TriggerSyncProviderAsync(provider, label);
            }, primary: true, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 50, fontSize: 16);
            firstBtn ??= syncBtn;
            _connectionOptionsHost.Children.Add(syncBtn);
        }

        var signInBtn = ConsoleThemeHelper.MakeConsoleButton(connected ? "Change account" : "Sign in", () =>
        {
            CloseConsoleConnectionOptionsOverlay();
            OpenConsoleConnectionAuthOverlay(provider, label, signInUrl);
        }, primary: !connected, iconData: ConsoleThemeHelper.IconBrowser, minHeight: 50, fontSize: 16);
        firstBtn ??= signInBtn;
        _connectionOptionsHost.Children.Add(signInBtn);

        if (connected)
        {
            var disconnectBtn = ConsoleThemeHelper.MakeConsoleButton("Disconnect", () =>
            {
                CloseConsoleConnectionOptionsOverlay();
                _ = DisconnectConsoleProviderAsync(provider, label);
            }, minHeight: 50, fontSize: 16);
            _connectionOptionsHost.Children.Add(disconnectBtn);
        }

        if (gameCount > 0)
        {
            var removeBtn = ConsoleThemeHelper.MakeConsoleButton($"Remove {gameCount} imported game(s)", () =>
            {
                CloseConsoleConnectionOptionsOverlay();
                _ = RemoveConsoleProviderGamesAsync(provider, label);
            }, minHeight: 50, fontSize: 16);
            _connectionOptionsHost.Children.Add(removeBtn);
        }

        var closeBtn = ConsoleThemeHelper.MakeConsoleButton(Loc.T("UiClose", "Close"), CloseConsoleConnectionOptionsOverlay, minHeight: 46, fontSize: 15);
        _connectionOptionsHost.Children.Add(closeBtn);

        _connectionOptionsOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() => firstBtn?.Focus(), DispatcherPriority.Loaded);
    }

    private Control BuildConsoleConnectionAuthOverlay()
    {
        _connectionAuthTitle = new TextBlock
        {
            Text = "Sign in",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _connectionAuthStatus = new TextBlock
        {
            Text = "Use the left stick to move the cursor, A to click, and Keyboard to type.",
            FontSize = 13.5,
            Foreground = ConsoleThemeHelper.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _connectionAuthCaptureBtn = ConsoleThemeHelper.MakeConsoleButton("Capture & Connect", () => _ = CaptureConsoleAuthSessionAsync(), primary: true, minHeight: 42, fontSize: 14);
        var oskBtn = ConsoleThemeHelper.MakeConsoleButton("Keyboard", () =>
        {
            if (_connectionAuthWebView is not null)
                OpenBrowserOskForWebView(_connectionAuthWebView);
        }, iconData: ConsoleThemeHelper.IconKeyboard, minHeight: 42, fontSize: 14);
        var closeBtn = ConsoleThemeHelper.MakeConsoleButton(Loc.T("UiClose", "Close"), CloseConsoleConnectionAuthOverlay, iconData: ConsoleThemeHelper.IconClose, minHeight: 42, fontSize: 14);

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _connectionAuthTitle, _connectionAuthStatus }
                },
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _connectionAuthCaptureBtn, oskBtn, closeBtn }
                }
            }
        };

        _connectionAuthWebHost = new Grid { ClipToBounds = true };
        var frame = new Border
        {
            Margin = new Thickness(32, 24),
            Background = ConsoleThemeHelper.SurfaceBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Children =
                {
                    header,
                    new Border
                    {
                        [Grid.RowProperty] = 1,
                        Background = ConsoleThemeHelper.CanvasBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        ClipToBounds = true,
                        Child = _connectionAuthWebHost
                    }
                }
            }
        };

        _connectionAuthOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(225, 6, 8, 12)),
            IsVisible = false,
            Child = frame
        };
        return _connectionAuthOverlay;
    }

    private void OpenConsoleConnectionAuthOverlay(string provider, string label, string signInUrl)
    {
        if (_coreServices is not { } core || _connectionAuthOverlay is null || _connectionAuthWebHost is null)
        {
            OpenUrlInEmbeddedBrowser(signInUrl);
            return;
        }

        DisposeConsoleAuthWebView();
        _connectionAuthProvider = provider;
        _connectionAuthCapturing = false;

        var profile = CefStorefrontWebCapture.FindProfile(provider);
        var profileKey = profile?.ProfileKey ?? $"storefront-{provider.ToLowerInvariant()}";
        var targetUrl = provider.Equals("GOG", StringComparison.OrdinalIgnoreCase)
            ? LinuxDownloadQueue.GogLoginUri.AbsoluteUri
            : profile?.LoginUri.AbsoluteUri ?? signInUrl;

        Func<Uri, bool>? navFilter = CefStorefrontWebCapture.Supports(provider)
            || provider.Equals("GOG", StringComparison.OrdinalIgnoreCase)
            ? CefStorefrontWebCapture.CreateNavigationFilter(provider)
            : null;

        if (_connectionAuthTitle is not null) _connectionAuthTitle.Text = $"{label} Sign-In";
        if (_connectionAuthStatus is not null)
        {
            _connectionAuthStatus.Text = provider.Equals("GOG", StringComparison.OrdinalIgnoreCase)
                ? "Sign in to GOG below with your controller. LaunchLess connects automatically when sign-in completes."
                : $"Sign in to {label} below with your controller, then press 'Capture & Connect'.";
        }
        if (_connectionAuthCaptureBtn is not null)
        {
            _connectionAuthCaptureBtn.IsVisible = CefStorefrontWebCapture.Supports(provider);
            _connectionAuthCaptureBtn.IsEnabled = true;
        }

        var webView = new LinuxWebViewControl(core, profileKey, targetUrl, navFilter);
        webView.NavigationStateChanged += (_, e) =>
        {
            if (_connectionAuthCapturing || _connectionAuthOverlay is not { IsVisible: true }) return;
            if (string.Equals(_connectionAuthProvider, "GOG", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(e.CurrentUrl, UriKind.Absolute, out var callbackUri)
                && LaunchLess.Desktop.Services.Downloads.GogAuthorization.TryGetCode(callbackUri, out string _))
            {
                _ = CompleteConsoleGogOAuthAsync(callbackUri);
            }
        };

        _connectionAuthWebView = webView;
        _connectionAuthWebHost.Children.Clear();
        _connectionAuthWebHost.Children.Add(webView);
        _connectionAuthOverlay.IsVisible = true;
        if (_gamepad is { ConnectedControllerCount: > 0 })
            _virtualPointer.ShowCentered(Bounds.Size);
    }

    private void CloseConsoleConnectionAuthOverlay()
    {
        if (_connectionAuthOverlay is not null)
            _connectionAuthOverlay.IsVisible = false;
        DisposeConsoleAuthWebView();
        _connectionAuthProvider = null;
        _connectionAuthCapturing = false;
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores))
            _virtualPointer.Hide();
    }

    private void DisposeConsoleAuthWebView()
    {
        if (_connectionAuthWebView is { } wv)
        {
            _connectionAuthWebView = null;
            _connectionAuthWebHost?.Children.Clear();
            _ = wv.DisposeAsync();
        }
    }

    private async Task CompleteConsoleGogOAuthAsync(Uri callbackUri)
    {
        if (_connectionAuthCapturing || _coreServices is not { } core) return;
        if (_downloads is null)
        {
            if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = "GOG download service is not ready yet.";
            return;
        }
        _connectionAuthCapturing = true;
        if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = "Connecting GOG account and syncing library…";
        try
        {
            var report = await _downloads.ConnectGogAsync(callbackUri, _lifetime.Token);
            await core.NotifyAccountConnectedAsync("GOG", _lifetime.Token);
            _syncStatusText = $"GOG connected · {report.Total} game(s) ({report.Added} new).";
            CloseConsoleConnectionAuthOverlay();
            _connectionsProbed = false;
            await ReloadLibraryAsync();
            RenderActiveSection();
        }
        catch (Exception ex)
        {
            if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = $"GOG sign-in failed: {ex.Message}";
            _connectionAuthCapturing = false;
        }
    }

    private async Task CaptureConsoleAuthSessionAsync()
    {
        if (_connectionAuthCapturing || _coreServices is not { } core || _connectionAuthWebView?.Session is not { } session || string.IsNullOrWhiteSpace(_connectionAuthProvider))
            return;
        var provider = _connectionAuthProvider;
        _connectionAuthCapturing = true;
        if (_connectionAuthCaptureBtn is not null) _connectionAuthCaptureBtn.IsEnabled = false;
        if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = $"Capturing {provider} session and importing library…";

        try
        {
            if (provider.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            {
                var steamSession = await core.StorefrontWebCapture.CaptureSteamWebSessionAsync(session, _lifetime.Token);
                if (steamSession is null)
                {
                    if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = "No active Steam session found yet. Complete sign-in first.";
                    return;
                }
                await core.SteamCredentials.SaveWebSessionAsync(steamSession, _lifetime.Token);
                await core.NotifyAccountConnectedAsync("Steam", _lifetime.Token);
                _syncStatusText = "Steam web session connected.";
            }
            else
            {
                var report = await core.StorefrontWebCapture.CaptureAndImportStorefrontAsync(
                    provider,
                    session,
                    interactive: true,
                    progress: null,
                    _lifetime.Token);
                await core.NotifyAccountConnectedAsync(provider, _lifetime.Token);
                _syncStatusText = $"{provider} connected · {report.Total} game(s) ({report.Added} new).";
            }

            CloseConsoleConnectionAuthOverlay();
            _connectionsProbed = false;
            await ReloadLibraryAsync();
            RenderActiveSection();
        }
        catch (Exception ex)
        {
            if (_connectionAuthStatus is not null) _connectionAuthStatus.Text = $"Capture failed: {ex.Message}";
        }
        finally
        {
            _connectionAuthCapturing = false;
            if (_connectionAuthCaptureBtn is not null && _connectionAuthOverlay is { IsVisible: true })
                _connectionAuthCaptureBtn.IsEnabled = true;
        }
    }

    private async Task TriggerSyncProviderAsync(string provider, string label)
    {
        if (_coreServices is not { } core || _syncInProgress) return;
        _syncInProgress = true;
        _syncStatusText = $"Syncing {label}…";
        RenderActiveSection();
        try
        {
            await core.SyncCoordinator.SyncDomainAsync(CoreSyncDomain.Library, force: true, providerFilter: provider, _lifetime.Token);
            _syncStatusText = $"{label} synced.";
            _connectionsProbed = false;
            await ReloadLibraryAsync();
        }
        catch (Exception ex) { _syncStatusText = $"{label} sync failed: {ex.Message}"; }
        finally
        {
            _syncInProgress = false;
            RenderActiveSection();
        }
    }

    private async Task DisconnectConsoleProviderAsync(string provider, string label)
    {
        if (_coreServices is not { } core) return;
        try
        {
            if (CefStorefrontWebCapture.Supports(provider))
                await core.StorefrontWebCapture.DisconnectStorefrontAsync(provider, core.CefRuntime);
            _syncStatusText = $"Disconnected {label}.";
            _connectionsProbed = false;
            RenderActiveSection();
        }
        catch (Exception ex) { _syncStatusText = $"Could not disconnect {label}: {ex.Message}"; RenderActiveSection(); }
    }

    private async Task RemoveConsoleProviderGamesAsync(string provider, string label)
    {
        try
        {
            var removed = await _store.RetireImportedProviderCopiesAsync(provider, _lifetime.Token);
            _syncStatusText = $"Removed {removed} imported {label} game(s).";
            _connectionsProbed = false;
            await ReloadLibraryAsync();
            RenderActiveSection();
        }
        catch (Exception ex) { _syncStatusText = $"Could not remove {label} games: {ex.Message}"; RenderActiveSection(); }
    }

    internal static bool MatchesConnectionStore(string? store, string providerKey)
    {
        if (string.IsNullOrWhiteSpace(store)) return false;
        var s = store.Trim();
        return providerKey.ToUpperInvariant() switch
        {
            "STEAM" => s.Equals("Steam", StringComparison.OrdinalIgnoreCase),
            "EPIC" => s.Equals("Epic", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Epic Games", StringComparison.OrdinalIgnoreCase),
            "GOG" => s.Equals("GOG", StringComparison.OrdinalIgnoreCase)
                || s.Equals("GOG.com", StringComparison.OrdinalIgnoreCase),
            "AMAZON" => s.Equals("Amazon", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Amazon Games", StringComparison.OrdinalIgnoreCase),
            "BATTLENET" => s.Equals("Battle.net", StringComparison.OrdinalIgnoreCase)
                || s.Equals("BattleNet", StringComparison.OrdinalIgnoreCase),
            "XBOX" => s.Equals("Xbox", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Xbox Game Pass", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Microsoft Store", StringComparison.OrdinalIgnoreCase),
            "EA" => s.Equals("EA", StringComparison.OrdinalIgnoreCase)
                || s.Equals("EA App", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Origin", StringComparison.OrdinalIgnoreCase),
            "UBISOFT" => s.Equals("Ubisoft", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Ubisoft Connect", StringComparison.OrdinalIgnoreCase),
            "ROCKSTAR" => s.Equals("Rockstar", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Rockstar Games", StringComparison.OrdinalIgnoreCase),
            "ITCH" => s.Equals("itch.io", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Itch", StringComparison.OrdinalIgnoreCase),
            _ => s.Equals(providerKey, StringComparison.OrdinalIgnoreCase)
        };
    }

    private Control BuildConnectionsView()
    {
        if (!_connectionsProbed)
            _ = ProbeConnectionStatusesAsync();

        var platforms = new (string Key, string Label, string SignInUrl)[]
        {
            ("Steam", "Steam", "https://steamcommunity.com/login/home/"),
            ("Epic", "Epic Games", "https://www.epicgames.com/id/login"),
            ("GOG", "GOG", LinuxDownloadQueue.GogLoginUri.AbsoluteUri),
            ("Amazon", "Amazon Games", "https://gaming.amazon.com/"),
            ("BattleNet", "Battle.net", "https://account.battle.net/"),
            ("Xbox", "Xbox", "https://www.xbox.com/"),
            ("EA", "EA", "https://myaccount.ea.com/cp-ui/aboutme/index"),
            ("Ubisoft", "Ubisoft Connect", CefStorefrontWebCapture.FindProfile("Ubisoft")?.LoginUri.AbsoluteUri ?? "https://connect.ubisoft.com/"),
            ("Rockstar", "Rockstar Games", "https://socialclub.rockstargames.com/"),
            ("Itch", "itch.io", "https://itch.io/login")
        };

        var contentWidth = Math.Max(480, Math.Min(1280, (Bounds.Width > 0 ? Bounds.Width : 1280) - 104));
        var rows = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (key, label, signInUrl) in platforms)
        {
            var ck = key;
            var clabel = label;
            var curl = signInUrl;
            var gameCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && MatchesConnectionStore(c.Store, ck)));
            var connected = _connectionStatuses.TryGetValue(ck, out var statusText) && statusText.Contains("Connected", StringComparison.OrdinalIgnoreCase)
                || gameCount > 0;
            var pillText = connected ? "Connected" : "Not configured";
            var pillFg = connected ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.MutedBrush;

            var logoBox = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(8),
                Background = ConsoleThemeHelper.RaisedBrush,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                Child = StorefrontIconView.Create(ck, 26, ConsoleThemeHelper.TextBrush) ?? ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconConnections, 22)
            };

            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 4,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = label, FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center },
                            ConsoleThemeHelper.MakeStatusPill(pillText, pillFg)
                        }
                    },
                    new TextBlock
                    {
                        Text = gameCount > 0 ? $"{gameCount} games imported{(string.IsNullOrWhiteSpace(statusText) ? "" : $"  ·  {statusText}")}" : (statusText ?? "Sign in or configure to import your games"),
                        FontSize = 15,
                        Foreground = ConsoleThemeHelper.MutedBrush
                    }
                }
            };

            var primaryBtn = ConsoleThemeHelper.MakeConsoleButton(connected ? "Sync" : "Connect", () =>
            {
                if (connected) _ = TriggerSyncProviderAsync(ck, clabel);
                else OpenConsoleConnectionAuthOverlay(ck, clabel, curl);
            }, primary: connected, minHeight: 48, fontSize: 15);
            primaryBtn.MinWidth = 140;

            var optionsBtn = ConsoleThemeHelper.MakeConsoleButton("···", () =>
                ShowConsoleConnectionOptionsOverlay(ck, clabel, curl, connected, gameCount), minHeight: 48, fontSize: 16);
            optionsBtn.MinWidth = 54;
            ToolTip.SetTip(optionsBtn, $"{clabel} options");

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { primaryBtn, optionsBtn }
            };

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 16,
                Children =
                {
                    logoBox,
                    new Border { [Grid.ColumnProperty] = 1, Child = info },
                    new Border { [Grid.ColumnProperty] = 2, Child = actions }
                }
            };

            rows.Children.Add(ConsoleThemeHelper.MakeSectionSurface(rowGrid, new Thickness(18, 14), cornerRadius: 10));
        }

        // Emulation / RetroAchievements section (matching Windows ControllerWindow.Connections.cs)
        var raCard = ConsoleThemeHelper.MakeSectionSurface(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 16,
            Children =
            {
                new Border
                {
                    Width = 46,
                    Height = 46,
                    CornerRadius = new CornerRadius(8),
                    Background = ConsoleThemeHelper.RaisedBrush,
                    Child = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconEmulation, 24, ConsoleThemeHelper.GoldBrush)
                },
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock { Text = "Emulation & RetroAchievements", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                        new TextBlock { Text = _raConfigured ? "RetroAchievements connected · Browse retro systems & ROMs" : "Manage retro consoles, ROM folders & RetroAchievements", FontSize = 15, Foreground = ConsoleThemeHelper.MutedBrush }
                    }
                },
                new Border
                {
                    [Grid.ColumnProperty] = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = ConsoleThemeHelper.MakeConsoleButton("Open Consoles & Emulation", () =>
                    {
                        _libraryQuickFilter = "emulated";
                        NavigateToSection(ConsoleSection.Library);
                    }, minHeight: 48, fontSize: 15)
                }
            }
        }, new Thickness(18, 14), cornerRadius: 10);

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(0, 4, 8, 32),
                Width = contentWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new DockPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                [DockPanel.DockProperty] = Dock.Right,
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = ConsoleThemeHelper.MakeConsoleButton(_syncInProgress ? "Syncing…" : "Sync All", () => _ = TriggerSyncAllAsync(), primary: true, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 48, fontSize: 16)
                            },
                            new StackPanel
                            {
                                Spacing = 3,
                                Children =
                                {
                                    new TextBlock { Text = Loc.T("UiConnections", "Connections"), FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                                    new TextBlock { Text = string.IsNullOrWhiteSpace(_syncStatusText) ? "Connect your libraries to collect games, hours, friends and achievements." : _syncStatusText, FontSize = 16, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            }
                        }
                    },
                    new TextBlock { Text = "Platforms", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                    rows,
                    new TextBlock { Text = "Emulation", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush, Margin = new Thickness(0, 8, 0, 0) },
                    raCard
                }
            }
        };
    }

    private async Task ProbeConnectionStatusesAsync()
    {
        if (_connectionsProbed) return;
        _connectionsProbed = true;
        try
        {
            var steamId = await _store.GetPreferenceAsync("steam.id", _lifetime.Token);
            if (!string.IsNullOrWhiteSpace(steamId)) _connectionStatuses["Steam"] = $"Connected ({steamId})";
            if (_downloads is not null)
            {
                if (await _downloads.TryGetGogAccessTokenAsync(_lifetime.Token) is not null)
                    _connectionStatuses["GOG"] = "Connected";
            }
            if (_coreServices is not null)
            {
                var raUser = await _store.GetPreferenceAsync("ra.username", _lifetime.Token);
                _raConfigured = !string.IsNullOrWhiteSpace(raUser);
                var raHardcore = await _store.GetPreferenceAsync("ra.hardcore", _lifetime.Token);
                _raHardcoreEnabled = string.Equals(raHardcore, "true", StringComparison.OrdinalIgnoreCase);
            }
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Connections) RenderActiveSection(); });
        }
        catch { }
    }

    // ==================== 7. PROFILE (Windows 2-Column Split: Left Identity + Right Analytics Dashboard) ====================

    private Control BuildProfileView()
    {
        var activeProfile = _profiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.Ordinal))
            ?? _profiles.FirstOrDefault();
        var displayName = activeProfile?.Name ?? "Player";
        var initials = string.Concat(displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => char.ToUpperInvariant(s[0])));
        if (string.IsNullOrEmpty(initials)) initials = "P";

        // Left Identity Column (220px, right LineBrush divider — matches Windows ControllerWindow.Profile.cs!)
        var initialsText = new TextBlock
        {
            Text = initials,
            FontSize = 36,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.AccentTextBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarBox = new Border
        {
            Width = 104,
            Height = 104,
            CornerRadius = new CornerRadius(52),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = initialsText
        };
        var resolvedAvatarPath = !string.IsNullOrWhiteSpace(activeProfile?.AvatarPath)
            ? (Path.IsPathRooted(activeProfile.AvatarPath)
                ? activeProfile.AvatarPath
                : Path.Combine(_store.AppDataRoot, activeProfile.AvatarPath))
            : null;
        if (!string.IsNullOrWhiteSpace(resolvedAvatarPath) && File.Exists(resolvedAvatarPath))
        {
            var crop = LaunchLess.Desktop.Presentation.AvatarCropMetadata.LoadSidecar(resolvedAvatarPath);
            var gifEllipse = new global::Avalonia.Controls.Shapes.Ellipse { Width = 104, Height = 104 };
            if (AvaloniaAnimatedGif.Attach(gifEllipse, resolvedAvatarPath, 180, crop))
            {
                avatarBox.Child = gifEllipse;
            }
            else
            {
                var aImg = new Image { Stretch = Stretch.UniformToFill };
                AvaloniaArtworkCache.LoadIntoImage(aImg, [resolvedAvatarPath], 180, null, _lifetime.Token);
                avatarBox.Child = aImg;
            }
        }

        var profileActions = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        profileActions.Children.Add(ConsoleThemeHelper.MakeConsoleButton(
            Loc.T("ConsoleEditProfile", "Edit profile"),
            () => _ = OpenConsoleProfileEditorAsync(quickThemeOnly: false),
            primary: true,
            iconData: ConsoleThemeHelper.IconEdit,
            minHeight: 42,
            fontSize: 14));
        profileActions.Children.Add(ConsoleThemeHelper.MakeConsoleButton(
            Loc.T("ConsoleWizardLookStep", "Look & theme"),
            () => _ = OpenConsoleProfileEditorAsync(quickThemeOnly: true),
            iconData: ConsoleThemeHelper.IconPalette,
            minHeight: 42,
            fontSize: 14));
        profileActions.Children.Add(ConsoleThemeHelper.MakeConsoleButton(
            Loc.T("ConsoleCreateProfile", "New profile"),
            () => _ = OpenConsoleProfileEditorAsync(quickThemeOnly: false, createNew: true),
            iconData: ConsoleThemeHelper.IconProfile,
            minHeight: 40,
            fontSize: 13.5));

        var profileSwitcher = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        if (_profiles.Count > 1)
        {
            profileSwitcher.Children.Add(new TextBlock { Text = "SWITCH PROFILE", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush });
            foreach (var prof in _profiles)
            {
                var cp = prof;
                var isCur = string.Equals(cp.Id, activeProfile?.Id, StringComparison.Ordinal);
                profileSwitcher.Children.Add(ConsoleThemeHelper.MakeChipButton(cp.Name, isCur, () =>
                {
                    if (!isCur) SwitchProfileRequested?.Invoke(cp.Id);
                }, fontSize: 14, minHeight: 40));
            }
        }

        var leftIdentity = new Border
        {
            Width = 228,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(0, 8, 22, 12),
            Margin = new Thickness(0, 0, 24, 0),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    avatarBox,
                    new TextBlock { Text = displayName, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center },
                    new TextBlock { Text = $"{_games.Count} games in library", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush, HorizontalAlignment = HorizontalAlignment.Center },
                    profileActions,
                    profileSwitcher
                }
            }
        };

        // Right Dashboard Column: 2x3 Metrics + Most Played / Recently Played + Achievements Breakdown
        var totalPlaySeconds = _games.Sum(g => g.PlaytimeSeconds);
        var totalUnlocked = _achievementSummaries.Values.Sum(v => v.Unlocked);
        var totalAch = _achievementSummaries.Values.Sum(v => v.Total);
        var perfected = _achievementSummaries.Values.Count(v => v.Total > 0 && v.Unlocked >= v.Total);

        var metricsGrid = new UniformGrid { Columns = 3 };
        void AddMetric(string label, string value)
        {
            metricsGrid.Children.Add(new Border
            {
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Padding = new Thickness(16, 14),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = label.ToUpperInvariant(), FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                        new TextBlock { Text = value, FontSize = 25, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                    }
                }
            });
        }
        AddMetric("Total library time", Game.FormatDuration(totalPlaySeconds));
        AddMetric("Last 7 days", Game.FormatDuration(_recent7DaySeconds));
        AddMetric("Current streak", $"{_streakSummary.CurrentStreakDays} days");
        AddMetric("Games", _games.Count.ToString(CultureInfo.InvariantCulture));
        AddMetric("Achievements", totalAch > 0 ? $"{totalUnlocked} / {totalAch}" : "0");
        AddMetric("100% Completed", perfected.ToString(CultureInfo.InvariantCulture));

        Control BuildMiniGameList(string title, IEnumerable<Game> games)
        {
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var g in games.Take(5))
            {
                var cg = g;
                var row = new Border
                {
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 6),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("36,*,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            CreateCoverControl(cg, 36, 48),
                            new StackPanel
                            {
                                [Grid.ColumnProperty] = 1,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children =
                                {
                                    new TextBlock { Text = cg.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = cg.PrimaryStoreLabel, FontSize = 12, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            },
                            new TextBlock { [Grid.ColumnProperty] = 2, Text = cg.PlaytimeSeconds > 0 ? Game.FormatDuration(cg.PlaytimeSeconds) : "0 h", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                row.PointerPressed += (_, _) => OpenGamePage(cg);
                stack.Children.Add(row);
            }
            return ConsoleThemeHelper.MakeSectionSurface(stack, new Thickness(16, 14), cornerRadius: 10);
        }

        var sideBySide = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16 };
        sideBySide.Children.Add(BuildMiniGameList("Most played", _games.Where(g => g.PlaytimeSeconds > 0).OrderByDescending(g => g.PlaytimeSeconds)));
        var recCol = BuildMiniGameList("Recently played", _games.Where(g => g.LastPlayedAtUtc.HasValue).OrderByDescending(g => g.LastPlayedAtUtc));
        Grid.SetColumn(recCol, 1);
        sideBySide.Children.Add(recCol);

        var overallPct = totalAch > 0 ? totalUnlocked * 100.0 / totalAch : 0;
        var achCard = ConsoleThemeHelper.MakeSectionSurface(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new TextBlock { [DockPanel.DockProperty] = Dock.Right, Text = $"{overallPct:0.0}%", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.AccentBrush },
                        new TextBlock { Text = "Achievements overview", FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                    }
                },
                new ProgressBar { Minimum = 0, Maximum = 100, Value = overallPct, Height = 8, Foreground = ConsoleThemeHelper.AccentBrush, Background = ConsoleThemeHelper.RaisedBrush }
            }
        }, new Thickness(16, 14), cornerRadius: 10);

        var rightDash = new StackPanel
        {
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = Loc.T("UiProfile", "Profile"), FontSize = 30, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                ConsoleThemeHelper.MakeSectionSurface(metricsGrid, new Thickness(0), cornerRadius: 10),
                sideBySide,
                achCard
            }
        };

        var splitGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        splitGrid.Children.Add(leftIdentity);
        Grid.SetColumn(rightDash, 1);
        splitGrid.Children.Add(rightDash);

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Margin = new Thickness(0, 4, 8, 28), Child = splitGrid }
        };
    }

    // ==================== 8. EMULATION (Windows 6 Smart Chips + 276x124 System Carousel + Theme ROM Grid) ====================

    private IReadOnlyList<Game> GetEmulatedGamesForSelectedSystem()
    {
        IEnumerable<Game> seq = _games.Where(IsEmulatedGame);
        if (!string.IsNullOrWhiteSpace(_selectedEmulationSystem))
            seq = seq.Where(g => string.Equals(g.Platform, _selectedEmulationSystem, StringComparison.OrdinalIgnoreCase));
        seq = _emulationSmartFilter switch
        {
            "recent" => seq.Where(g => g.LastPlayedAtUtc.HasValue).OrderByDescending(g => g.LastPlayedAtUtc),
            "ra" => seq.Where(g => _achievementSummaries.TryGetValue(g.Id, out var s) && s.Total > 0),
            "short" => seq.Where(g => _hltbMap.TryGetValue(g.Id, out var h) && h.MainStoryMinutes is > 0 and <= 360),
            "unplayed" => seq.Where(g => g.PlaytimeSeconds <= 0 && !g.LastPlayedAtUtc.HasValue),
            _ => seq.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
        };
        return seq.ToArray();
    }

    private Control BuildEmulationView()
    {
        var allRoms = _games.Where(IsEmulatedGame).ToArray();
        var systems = allRoms.GroupBy(g => string.IsNullOrWhiteSpace(g.Platform) ? "Retro" : g.Platform)
            .OrderByDescending(g => g.Count())
            .ToArray();
        var visible = GetEmulatedGamesForSelectedSystem();

        // 6 Windows smart filter chips
        var filterChips = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var (key, label) in new[]
        {
            ("all", "All"),
            ("recent", "Recent retro"),
            ("ra", "With RetroAchievements"),
            ("short", "Short <6h"),
            ("unplayed", "Unplayed")
        })
        {
            var ck = key;
            filterChips.Children.Add(ConsoleThemeHelper.MakeChipButton(label, _emulationSmartFilter == key, () =>
            {
                _emulationSmartFilter = ck;
                RenderActiveSection();
            }, fontSize: 14, minHeight: 42));
        }

        // Horizontal 276x124 System Card Carousel (matching Windows ControllerWindow.Emulation.cs)
        var sysRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        void AddSystemCard(string? sysKey, string name, int count, int raCount)
        {
            var active = string.Equals(_selectedEmulationSystem, sysKey, StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                Width = 264,
                Height = 116,
                CornerRadius = new CornerRadius(0),
                Background = active ? ConsoleThemeHelper.SelectedBrush : ConsoleThemeHelper.SurfaceBrush,
                BorderBrush = active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(active ? 2 : 1),
                Padding = new Thickness(16, 12),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 6,
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconEmulation, 22, active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush),
                                new TextBlock { Text = name, FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }
                            }
                        },
                        new TextBlock { Text = $"{count} games{(raCount > 0 ? $"  ·  {raCount} RA" : "")}", FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush },
                        ConsoleThemeHelper.MakeStatusPill("Ready", ConsoleThemeHelper.SuccessBrush)
                    }
                }
            };
            card.PointerPressed += (_, _) =>
            {
                _selectedEmulationSystem = sysKey;
                RenderActiveSection();
            };
            sysRow.Children.Add(card);
        }

        AddSystemCard(null, "All systems", allRoms.Length, allRoms.Count(g => _achievementSummaries.ContainsKey(g.Id)));
        foreach (var grp in systems)
            AddSystemCard(grp.Key, grp.Key, grp.Count(), grp.Count(g => _achievementSummaries.ContainsKey(g.Id)));

        var romGrid = new JustifiedCoverPanel { ItemWidth = 186, TargetRowHeight = 316, ItemSpacing = 14 };
        for (var i = 0; i < visible.Count; i++)
            romGrid.Children.Add(BuildGameTile(visible[i], i == _selectedIndex, i));

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 18,
                Margin = new Thickness(0, 4, 8, 28),
                Children =
                {
                    new DockPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                [DockPanel.DockProperty] = Dock.Right,
                                Child = ConsoleThemeHelper.MakeConsoleButton("Rescan ROMs", () => _ = TriggerSyncAllAsync(), iconData: ConsoleThemeHelper.IconRefresh, minHeight: 46, fontSize: 15)
                            },
                            new StackPanel
                            {
                                Spacing = 2,
                                Children =
                                {
                                    new TextBlock { Text = Loc.T("UiEmulation", "Emulation"), FontSize = 34, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                                    new TextBlock { Text = $"{allRoms.Length} emulated games across {systems.Length} systems", FontSize = 16, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            }
                        }
                    },
                    filterChips,
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = sysRow },
                    visible.Count == 0
                        ? ConsoleThemeHelper.MakeSectionSurface(new TextBlock { Text = "No emulated ROMs match the current filter.", FontSize = 18, Foreground = ConsoleThemeHelper.MutedBrush })
                        : romGrid
                }
            }
        };
    }

    // ==================== 9. CONSOLE SETTINGS (Windows Centered Drill-Down Category List + Big-Picture Option Rows) ====================

    private void OpenConsoleSettingsCategory(string category)
    {
        _activeSettingsCategory = category;
        if (ActiveSection != ConsoleSection.Settings)
            NavigateToSection((int)ConsoleSection.Settings);
        else
            RenderActiveSection();
    }

    private bool TryHandleSettingsBack()
    {
        if (ActiveSection != ConsoleSection.Settings || _activeSettingsCategory is null) return false;
        _activeSettingsCategory = null;
        RenderActiveSection();
        return true;
    }

    private Control BuildSettingsView()
    {
        if (_activeSettingsCategory is { } cat)
            return BuildSettingsSubPage(cat);

        var rows = new StackPanel { Spacing = 0 };
        void AddCategory(string id, string icon, string title, string desc, Action? customAction = null)
        {
            rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                icon, title, desc,
                ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconForward, 20, ConsoleThemeHelper.MutedBrush),
                customAction ?? (() => { _activeSettingsCategory = id; RenderActiveSection(); })));
        }

        AddCategory("accessibility", ConsoleThemeHelper.IconAccessibility, "Accessibility", "Text scale, high contrast and reduced motion.");
        AddCategory("connections", ConsoleThemeHelper.IconConnections, "Connections", "Manage connected storefronts and library sync.", () => NavigateToSection((int)ConsoleSection.Connections));
        AddCategory("display", ConsoleThemeHelper.IconDevice, "Display", "Detected monitors, resolution and refresh rate profiles.");
        AddCategory("personalization", ConsoleThemeHelper.IconPalette, "Personalization", "Theme presets, accent colors and Console animated backdrop.");
        AddCategory("audio", ConsoleThemeHelper.IconSound, "Audio & Music", "UI sound effects, ambient music and Quick Music.");
        AddCategory("cef", ConsoleThemeHelper.IconBrowser, "Browser & CEF Runtime", "Embedded Chromium runtime for Stores, Browser and Steam Chat.");
        AddCategory("power", ConsoleThemeHelper.IconPower, "System Power", "Sleep, restart, power off and return to Desktop.");
        AddCategory("general", ConsoleThemeHelper.IconSettings, "General & Language", "Interface language and advanced desktop settings.");

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                MaxWidth = 1220,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 8, 32),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiSettings", "Settings"), FontSize = 38, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, Margin = new Thickness(14, 0, 0, 8) },
                    rows
                }
            }
        };
    }

    private Control BuildSettingsSubPage(string category)
    {
        var backBtn = ConsoleThemeHelper.MakeConsoleButton("Back to Settings", () =>
        {
            _activeSettingsCategory = null;
            RenderActiveSection();
        }, iconData: ConsoleThemeHelper.IconBack, minHeight: 44, fontSize: 15);

        var title = category switch
        {
            "accessibility" => "Accessibility",
            "display" => "Display",
            "personalization" => "Personalization",
            "audio" => "Audio & Music",
            "cef" => "Browser & CEF Runtime",
            "power" => "System Power",
            _ => "General & Language"
        };

        var rows = new StackPanel { Spacing = 0 };

        switch (category)
        {
            case "accessibility":
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconAccessibility,
                    "High contrast",
                    "Increase border and text contrast across Console screens.",
                    ConsoleThemeHelper.MakeToggleCheckBadge(_accessibility.HighContrast),
                    async () =>
                    {
                        var next = !_accessibility.HighContrast;
                        await _store.SetPreferenceAsync("desktop.accessibility.highContrast", next ? "true" : "false", _lifetime.Token);
                        ApplyAccessibility(_accessibility with { HighContrast = next });
                        RenderActiveSection();
                    }));
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconActivity,
                    "Reduced motion",
                    "Disable rail spring animations, backdrop crossfades and auto-playing trailers.",
                    ConsoleThemeHelper.MakeToggleCheckBadge(_accessibility.ReducedMotion),
                    async () =>
                    {
                        var next = !_accessibility.ReducedMotion;
                        await _store.SetPreferenceAsync("controller.reducedMotion", next ? "true" : "false", _lifetime.Token);
                        ApplyAccessibility(_accessibility with { ReducedMotion = next });
                        RenderActiveSection();
                    }));
                double[] scales = [0.85, 1.0, 1.15, 1.3];
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconSettings,
                    "Text scale",
                    "Cycle UI font scale for couch or handheld viewing.",
                    ConsoleThemeHelper.MakeValueChevron($"{_accessibility.TextScale * 100:0}%"),
                    async () =>
                    {
                        var idx = Array.FindIndex(scales, s => Math.Abs(s - _accessibility.TextScale) < 0.05);
                        var next = scales[(idx + 1) % scales.Length];
                        await _store.SetPreferenceAsync("desktop.accessibility.textScale", (next * 100).ToString("0", CultureInfo.InvariantCulture), _lifetime.Token);
                        ApplyAccessibility(_accessibility with { TextScale = next });
                        RenderActiveSection();
                    }));
                break;

            case "display":
                if (!_displaysLoadStarted) _ = LoadDisplaysAsync();
                if (_cachedDisplays.Count == 0)
                {
                    rows.Children.Add(ConsoleThemeHelper.MakeSectionSurface(new TextBlock
                    {
                        Text = "Detecting connected displays…",
                        FontSize = 17,
                        Foreground = ConsoleThemeHelper.MutedBrush
                    }));
                }
                else
                {
                    foreach (var d in _cachedDisplays)
                    {
                        rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                            ConsoleThemeHelper.IconDevice,
                            d.Name,
                            $"{d.Width} × {d.Height} @ {d.RefreshRateHz:0.#} Hz{(d.IsPrimary ? "  ·  Primary" : "")}",
                            ConsoleThemeHelper.MakeStatusPill(d.HdrEnabled ? "HDR" : "SDR")));
                    }
                }
                break;

            case "personalization":
                var activeSurfaceKey = AvaloniaAppearanceService.Current.SurfaceKey;
                var activeThemeName = AppearanceThemeCatalog.All
                    .FirstOrDefault(t => string.Equals(t.Key, activeSurfaceKey, StringComparison.Ordinal))?.Name
                    ?? activeSurfaceKey;
                var activeBgName = !string.IsNullOrWhiteSpace(_backgroundLocalImage)
                    ? Path.GetFileName(_backgroundLocalImage)
                    : ConsoleBackgroundCatalogCore.IsWallpaperStyle(_backgroundStyle)
                        ? ConsoleBackgroundCatalogCore.WallpaperName(_backgroundStyle)
                        : ConsoleBackgroundCatalogCore.IsGeneratedMotif(_backgroundStyle)
                            ? LocalizationService.TranslateKey(ConsoleBackgroundCatalogCore.MotifResourceKey(_backgroundStyle))
                            : _backgroundStyle;

                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconPalette,
                    Loc.T("ConsoleWizardLookStep", "Look & theme"),
                    "Choose color palettes and wallpapers with live previews.",
                    ConsoleThemeHelper.MakeValueChevron($"{activeThemeName} · {activeBgName}"),
                    () => _ = OpenConsoleProfileEditorAsync(quickThemeOnly: true)));

                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconEdit,
                    Loc.T("ConsoleEditProfile", "Edit profile"),
                    "Edit profile name, avatar, Steam frames, theme palette and background.",
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconForward, 20, ConsoleThemeHelper.MutedBrush),
                    () => _ = OpenConsoleProfileEditorAsync(quickThemeOnly: false)));
                break;

            case "audio":
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconSound,
                    "UI navigation & confirmation sounds",
                    "Play audio cues when navigating tiles, opening panels and launching games.",
                    ConsoleThemeHelper.MakeToggleCheckBadge(_uiSounds.Enabled),
                    async () =>
                    {
                        _uiSounds.Enabled = !_uiSounds.Enabled;
                        await _store.SetPreferenceAsync("audio.ui.enabled", _uiSounds.Enabled ? "true" : "false", _lifetime.Token);
                        RenderActiveSection();
                    }));
                var musicEnabled = _musicSettings?.Enabled ?? true;
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconMusic,
                    "Console ambient music",
                    "Play subtle background music while browsing Console Mode.",
                    ConsoleThemeHelper.MakeToggleCheckBadge(musicEnabled),
                    async () =>
                    {
                        var cur = _musicSettings ?? new ConsoleMusicSettings(true, AmbientMusicCatalog.Resolve(null), 50, false);
                        _musicSettings = cur with { Enabled = !cur.Enabled };
                        ApplyConsoleMusic();
                        await SaveMusicSettingsAsync(_musicSettings);
                        RenderActiveSection();
                    }));
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconMusic,
                    "Open Quick Music player",
                    "Choose ambient themes, local music tracks and volume.",
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconForward, 20, ConsoleThemeHelper.MutedBrush),
                    OpenQuickMusic));
                break;

            case "cef":
                var detected = CefRuntimeInstaller.Detect(_paths);
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconBrowser,
                    "CEF OSR Embedded Browser Runtime",
                    detected is not null
                        ? $"Installed: {detected.Version} ({detected.RootDirectory})"
                        : (string.IsNullOrWhiteSpace(_cefInstallStatus) ? "Not installed. Install to enable integrated Stores & Browser." : _cefInstallStatus),
                    ConsoleThemeHelper.MakeConsoleButton(_cefInstalling ? "Installing…" : (detected is not null ? "Reinstall" : "Install CEF"), () => _ = InstallCefFromConsoleSettingsAsync(), primary: detected is null, minHeight: 44, fontSize: 15)));
                break;

            case "power":
                foreach (var (action, label, desc) in new[]
                {
                    (LinuxPowerAction.Suspend, "Sleep / Suspend", "Put the system into low-power sleep."),
                    (LinuxPowerAction.Reboot, "Restart", "Reboot the computer."),
                    (LinuxPowerAction.PowerOff, "Shut down", "Power off the computer.")
                })
                {
                    var captured = action;
                    var pending = _pendingPowerAction == captured;
                    rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                        ConsoleThemeHelper.IconPower,
                        pending ? $"Confirm: {label}" : label,
                        pending ? "Press again to confirm this system power action." : desc,
                        ConsoleThemeHelper.MakeStatusPill(pending ? "Confirm" : "Run", pending ? ConsoleThemeHelper.ErrorBrush : ConsoleThemeHelper.MutedBrush),
                        async () =>
                        {
                            if (_pendingPowerAction != captured) { _pendingPowerAction = captured; RenderActiveSection(); return; }
                            _pendingPowerAction = null;
                            try { if (_quickControls is not null) await _quickControls.PerformPowerActionAsync(captured, _lifetime.Token); }
                            catch { }
                            RenderActiveSection();
                        }));
                }
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconDesktop,
                    "Return to Desktop",
                    "Exit Console Mode and return to the Desktop Library window.",
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconForward, 20, ConsoleThemeHelper.MutedBrush),
                    RequestExitToDesktop));
                break;

            default:
                var langs = LocalizationService.Languages;
                var curLang = langs.FirstOrDefault(l => l.Code.Equals(LocalizationService.CurrentCode, StringComparison.OrdinalIgnoreCase))?.NativeName ?? LocalizationService.CurrentCode;
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconBrowser,
                    "Language",
                    "Cycle the display language used across LaunchLess.",
                    ConsoleThemeHelper.MakeValueChevron(curLang),
                    async () =>
                    {
                        var idx = langs.ToList().FindIndex(l => l.Code.Equals(LocalizationService.CurrentCode, StringComparison.OrdinalIgnoreCase));
                        var next = langs[(idx + 1) % langs.Count];
                        LocalizationService.SetLanguage(next.Code);
                        await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, next.Code, _lifetime.Token);
                        RenderActiveSection();
                    }));
                rows.Children.Add(ConsoleThemeHelper.MakeBigPictureSettingRow(
                    ConsoleThemeHelper.IconSettings,
                    "Advanced desktop settings",
                    "Open the full Desktop Settings view (Proton/umu, backups, plugins, speed test).",
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconExternal, 20, ConsoleThemeHelper.MutedBrush),
                    () => OpenSettingsRequested?.Invoke()));
                break;
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                MaxWidth = 1220,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 8, 32),
                Spacing = 12,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 16,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            backBtn,
                            new StackPanel
                            {
                                Children =
                                {
                                    new TextBlock { Text = $"Settings  /  {title}", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush },
                                    new TextBlock { Text = title, FontSize = 34, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush }
                                }
                            }
                        }
                    },
                    rows
                }
            }
        };
    }

    private async Task SaveMusicSettingsAsync(ConsoleMusicSettings settings)
    {
        try
        {
            foreach (var kv in settings.ToPreferences())
                await _store.SetPreferenceAsync(kv.Key, kv.Value, _lifetime.Token);
        }
        catch { }
    }

    private async Task LoadDisplaysAsync()
    {
        if (_displaysLoadStarted || _closed) return;
        _displaysLoadStarted = true;
        try
        {
            var backend = _coreServices?.DisplayProfiles ?? new LinuxDisplayProfileBackend(LinuxGameLauncher.CreateFor(_paths));
            var list = await backend.GetDisplaysAsync(_lifetime.Token);
            if (_closed) return;
            _cachedDisplays = list;
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Settings) RenderActiveSection(); });
        }
        catch { }
    }

    private async Task InstallCefFromConsoleSettingsAsync()
    {
        if (_cefInstalling || _closed) return;
        _cefInstalling = true;
        _cefInstallStatus = "Preparing CEF runtime installation…";
        RenderActiveSection();
        try
        {
            using var installer = new CefRuntimeInstaller(_paths);
            var progress = new Progress<CefInstallProgress>(p =>
            {
                _cefInstallStatus = $"{p.Stage}: {p.Message} ({p.ProgressFraction * 100:0}%)";
                Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Settings) RenderActiveSection(); });
            });
            var installed = await installer.InstallAsync(progress: progress, ct: _lifetime.Token);
            _cefInstallStatus = $"Installed CEF {installed.Version} at {installed.RootDirectory}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _cefInstallStatus = $"CEF installation error: {ex.Message}";
        }
        finally
        {
            _cefInstalling = false;
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Settings) RenderActiveSection(); });
        }
    }
}
