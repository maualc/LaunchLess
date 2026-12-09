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

    private static readonly (string Label, string Url)[] ConsoleStorefronts =
    [
        ("Steam", "https://store.steampowered.com/"),
        ("Epic Games", "https://store.epicgames.com/"),
        ("GOG", "https://www.gog.com/"),
        ("Humble", "https://www.humblebundle.com/store"),
        ("itch.io", "https://itch.io/"),
        ("IsThereAnyDeal", "https://isthereanydeal.com/")
    ];

    private string? _activeDownloadSummary;
    private int _offersSubTab;
    private string _browserUrl = "https://store.steampowered.com/";
    private string? _selectedEmulationSystem;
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

    private void OnDownloadsChanged()
    {
        _ = RefreshDownloadsCacheAsync();
    }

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
            _ = browser.DisposeAsync();
        }
        if (_steamChatView is { } chat)
        {
            _steamChatView = null;
            _ = chat.DisposeAsync();
        }
    }

    private void OpenOffersSubTab(int subTab)
    {
        _offersSubTab = Math.Clamp(subTab, 0, 2);
        if (ActiveSection != ConsoleSection.Offers)
            NavigateToSection((int)ConsoleSection.Offers);
        else
            RenderActiveSection();
    }

    private void OpenUrlInEmbeddedBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _browserUrl = url.Trim();
        _offersSubTab = 1;
        if (ActiveSection != ConsoleSection.Offers)
            NavigateToSection((int)ConsoleSection.Offers);
        else
            RenderActiveSection();
        _embeddedBrowserView?.Navigate(_browserUrl);
    }

    private IReadOnlyList<Game> GetEmulatedGamesForSelectedSystem()
    {
        var emulated = _games.Where(IsEmulatedGame);
        if (!string.IsNullOrWhiteSpace(_selectedEmulationSystem))
            emulated = emulated.Where(g => string.Equals(g.Platform, _selectedEmulationSystem, StringComparison.OrdinalIgnoreCase));
        return emulated.ToArray();
    }

    private async Task TriggerSyncAllAsync()
    {
        if (_syncInProgress || _closed) return;
        _syncInProgress = true;
        _syncStatusText = "Synchronizing connected stores, achievements, and friends…";
        Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Connections) RenderActiveSection(); });
        try
        {
            if (_coreServices?.SyncCoordinator is { } coord)
            {
                await coord.SyncNowAsync(_lifetime.Token);
                _syncStatusText = $"Synced at {DateTime.Now:HH:mm:ss}.";
            }
            else
            {
                _syncStatusText = "Core SyncCoordinator is not attached in this standalone preview.";
            }
            await ReloadLibraryAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _syncStatusText = $"Sync warning: {ex.Message}";
        }
        finally
        {
            _syncInProgress = false;
            _connectionsProbed = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed && ActiveSection == ConsoleSection.Connections)
                    RenderActiveSection();
            });
        }
    }

    // -------------------------------------------------------------------------
    // 1. TROPHIES CABINET
    // -------------------------------------------------------------------------
    private Control BuildTrophiesView()
    {
        _ = ProbeRetroAchievementsStatusAsync();

        var palette = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
        var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");

        var totalGamesWithTrophies = _achievementSummaries.Count(kv => kv.Value.Total > 0);
        var platinumCount = _achievementSummaries.Count(kv => kv.Value.Total > 0 && kv.Value.Unlocked >= kv.Value.Total);
        var (gold, silver, bronze) = ClassifyTrophyGrades(_consoleTrophies.Select(t => t.Achievement));
        var unlockedTotal = _consoleTrophies.Count(t => t.Achievement.IsUnlocked);

        var syncBtn = new Button
        {
            Content = _trophiesSyncing ? "Syncing…" : "⟳ Sync Achievements",
            Classes = { "accent" },
            IsEnabled = !_trophiesSyncing,
            Padding = new Thickness(16, 8)
        };
        syncBtn.Click += async (_, _) => await SyncTrophiesAsync();

        var raBadgeText = _raConfigured
            ? (_raHardcoreEnabled ? "🏆 RetroAchievements · HARDCORE" : "🏆 RetroAchievements · Softcore")
            : "🏆 RetroAchievements · Not configured";
        var raBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 6),
            Background = raisedBrush,
            BorderBrush = _raHardcoreEnabled ? new SolidColorBrush(Color.Parse("#D99B26")) : lineBrush,
            BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = raBadgeText, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = textBrush }
        };

        var gradeStrip = new WrapPanel { ItemSpacing = 12, LineSpacing = 10 };
        gradeStrip.Children.Add(BuildTrophyStatCard("🏆 Platinum", platinumCount.ToString(CultureInfo.InvariantCulture), "100% completed games", "#5B8DEF"));
        gradeStrip.Children.Add(BuildTrophyStatCard("🥇 Gold", gold.ToString(CultureInfo.InvariantCulture), "Rare (<10%) unlocked", "#D9A436"));
        gradeStrip.Children.Add(BuildTrophyStatCard("🥈 Silver", silver.ToString(CultureInfo.InvariantCulture), "Uncommon (10–30%)", "#9AA4B2"));
        gradeStrip.Children.Add(BuildTrophyStatCard("🥉 Bronze", bronze.ToString(CultureInfo.InvariantCulture), "Standard unlocked", "#C47D44"));
        gradeStrip.Children.Add(BuildTrophyStatCard("🎯 Total Unlocked", unlockedTotal.ToString(CultureInfo.InvariantCulture), $"Across {totalGamesWithTrophies} game(s)", "#3DA372"));

        var gameLookup = _games.ToDictionary(g => g.Id, g => g);

        // Games with achievements progress list
        var gamesGrid = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        var gamesWithProgress = _achievementSummaries
            .Where(kv => kv.Value.Total > 0 && gameLookup.ContainsKey(kv.Key))
            .OrderByDescending(kv => kv.Value.Percent)
            .ThenByDescending(kv => kv.Value.Unlocked)
            .Take(16)
            .ToArray();
        foreach (var kv in gamesWithProgress)
        {
            var g = gameLookup[kv.Key];
            var sum = kv.Value;
            var pct = sum.Total > 0 ? Math.Clamp(sum.Unlocked * 100.0 / sum.Total, 0, 100) : 0;
            var gameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
            gameRow.Children.Add(CreateCoverControl(g, 48, 66));
            var infoStack = new StackPanel
            {
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = g.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{sum.Unlocked} / {sum.Total} unlocked · {pct:0}%", FontSize = 12, Foreground = mutedBrush },
                    new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, Height = 5, Foreground = accentBrush, Background = raisedBrush }
                }
            };
            Grid.SetColumn(infoStack, 1);
            gameRow.Children.Add(infoStack);
            var gameCard = new Border
            {
                Width = 310,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10),
                Background = surfaceBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = gameRow
            };
            var capturedGame = g;
            gameCard.PointerPressed += (_, _) => OpenGamePage(capturedGame);
            gamesGrid.Children.Add(gameCard);
        }

        var rarest = _consoleTrophies
            .Where(t => t.Achievement.IsUnlocked)
            .OrderBy(t => t.Achievement.RarityPercent ?? 100.0)
            .ThenByDescending(t => t.Achievement.UnlockedAtUtc ?? DateTimeOffset.MinValue)
            .Take(16)
            .ToArray();

        var rarestGrid = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        foreach (var entry in rarest)
        {
            gameLookup.TryGetValue(entry.GameId, out var g);
            var ach = entry.Achievement;
            var iconGrid = new Grid();
            var fallbackIcon = new TextBlock
            {
                Text = "🏆",
                FontSize = 20,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var iconImg = new Image { Stretch = Stretch.UniformToFill };
            iconGrid.Children.Add(fallbackIcon);
            iconGrid.Children.Add(iconImg);
            var iconCandidates = BuildAchievementIconCandidates(ach);
            if (iconCandidates.Count > 0)
            {
                AvaloniaArtworkCache.LoadIntoImage(iconImg, iconCandidates, 64, loaded =>
                {
                    if (loaded) fallbackIcon.IsVisible = false;
                }, _lifetime.Token);
            }

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
            rowGrid.Children.Add(new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Background = raisedBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = iconGrid
            });
            var textStack = new StackPanel
            {
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = ach.Name, FontWeight = FontWeight.SemiBold, FontSize = 14, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock
                    {
                        Text = $"{g?.Title ?? "Library"} · {(ach.RarityPercent is { } r ? $"{r:0.#}% rarity" : "Unlocked")}",
                        FontSize = 12,
                        Foreground = accentBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = ach.Description ?? "",
                        FontSize = 12,
                        Foreground = mutedBrush,
                        MaxLines = 2,
                        TextWrapping = TextWrapping.Wrap,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            var card = new Border
            {
                Width = 360,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10),
                Background = surfaceBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = rowGrid
            };
            if (g is not null)
            {
                var captured = g;
                card.PointerPressed += (_, _) => OpenGamePage(captured);
            }
            rarestGrid.Children.Add(card);
        }

        if (rarest.Length == 0)
        {
            rarestGrid.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "No unlocked achievements cached yet. Press Sync Achievements or connect Steam, Epic, GOG, or RetroAchievements.", Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap }
            });
        }

        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(0, 0, 0, 24) };
        stack.Children.Add(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 12,
            Children =
            {
                new TextBlock { Text = "Achievements", Classes = { "h1" }, Foreground = textBrush, VerticalAlignment = VerticalAlignment.Center },
                new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Child = raBadge },
                new Border { [Grid.ColumnProperty] = 2, VerticalAlignment = VerticalAlignment.Center, Child = syncBtn }
            }
        });
        if (!string.IsNullOrWhiteSpace(_trophiesStatusText))
            stack.Children.Add(new TextBlock { Text = _trophiesStatusText, FontSize = 13, Foreground = mutedBrush });
        stack.Children.Add(gradeStrip);
        if (gamesWithProgress.Length > 0)
        {
            stack.Children.Add(new TextBlock { Text = "Games with achievements", Classes = { "h2" }, Foreground = textBrush, Margin = new Thickness(0, 6, 0, 0) });
            stack.Children.Add(gamesGrid);
        }
        stack.Children.Add(new TextBlock { Text = "Rarest unlocked achievements", Classes = { "h2" }, Foreground = textBrush, Margin = new Thickness(0, 6, 0, 0) });
        stack.Children.Add(rarestGrid);

        return new ScrollViewer { Content = stack };
    }

    private IReadOnlyList<string> BuildAchievementIconCandidates(GameAchievement a)
    {
        var list = new List<string>();
        var url = a.IconUrl;
        if (!string.IsNullOrWhiteSpace(url))
        {
            var cached = _coreServices?.AchievementIcons.GetCachedPath(url);
            if (!string.IsNullOrWhiteSpace(cached)) list.Add(cached);
            list.Add(url);
        }
        return list;
    }

    private static Border BuildTrophyStatCard(string title, string value, string subtitle, string accentHex)
    {
        var palette = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        return new Border
        {
            Width = 215,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 12),
            Background = surfaceBrush,
            BorderBrush = new SolidColorBrush(Color.Parse(accentHex)),
            BorderThickness = new Thickness(1.5),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 13, Foreground = mutedBrush },
                    new TextBlock { Text = value, FontSize = 28, FontWeight = FontWeight.Bold, Foreground = textBrush },
                    new TextBlock { Text = subtitle, FontSize = 11, Foreground = mutedBrush }
                }
            }
        };
    }

    private async Task ProbeRetroAchievementsStatusAsync()
    {
        try
        {
            var prefs = await _store.GetAllPreferencesAsync(_lifetime.Token);
            var hardcore = string.Equals(prefs.GetValueOrDefault("ra.hardcore"), "true", StringComparison.OrdinalIgnoreCase);
            var configured = !string.IsNullOrWhiteSpace(prefs.GetValueOrDefault("ra.username"));
            if (_coreServices?.RetroAchievements is { } ra)
            {
                if (!configured) configured = await ra.GetSavedAccountAsync(_lifetime.Token) is not null;
                if (!hardcore) hardcore = string.Equals(await ra.GetPreferredModeAsync(_lifetime.Token), "hardcore", StringComparison.OrdinalIgnoreCase);
            }
            if (hardcore != _raHardcoreEnabled || configured != _raConfigured)
            {
                _raHardcoreEnabled = hardcore;
                _raConfigured = configured;
                Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Trophies) RenderActiveSection(); });
            }
        }
        catch { }
    }

    private async Task SyncTrophiesAsync()
    {
        if (_trophiesSyncing || _closed) return;
        _trophiesSyncing = true;
        _trophiesStatusText = "Syncing Steam, Epic, GOG & RetroAchievements…";
        RenderActiveSection();
        try
        {
            if (_coreServices?.AchievementSync is { } sync)
            {
                var copies = _games.SelectMany(g => g.SourceCopies).Where(c => !c.IsRetired).ToArray();
                var summary = await sync.SyncAllAsync(copies, ct: _lifetime.Token, forceRefresh: true);
                _trophiesStatusText = $"Synced {summary.Updated} game(s), {summary.Cached} cached, {summary.Failed} failed.";
            }
            else if (_coreServices?.SyncCoordinator is { } coord)
            {
                await coord.SyncDomainAsync(CoreSyncDomain.Achievements, force: true, ct: _lifetime.Token);
                _trophiesStatusText = "Achievement sync completed.";
            }
            else
            {
                _trophiesStatusText = "Achievement sync service is not attached.";
            }
            await ReloadLibraryAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trophiesStatusText = $"Achievement sync warning: {ex.Message}";
        }
        finally
        {
            _trophiesSyncing = false;
            Dispatcher.UIThread.Post(() => { if (!_closed && ActiveSection == ConsoleSection.Trophies) RenderActiveSection(); });
        }
    }

    // -------------------------------------------------------------------------
    // 2. OFFERS, EMBEDDED STOREFRONTS (CEF OSR) & STEAM CHAT (CEF OSR)
    // -------------------------------------------------------------------------
    private Control BuildOffersView()
    {
        var subTabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var subTabs = new[] { "🏷 Offers & Deals", "🌐 Storefronts & Browser (CEF)", "💬 Steam Chat (CEF)" };
        for (var i = 0; i < subTabs.Length; i++)
        {
            var idx = i;
            var btn = new Button { Content = subTabs[i], Padding = new Thickness(14, 8), FontSize = 13 };
            btn.Classes.Set("accent", _offersSubTab == idx);
            btn.Click += (_, _) =>
            {
                _offersSubTab = idx;
                _uiSounds.Play(UiSound.Section);
                RenderActiveSection();
            };
            subTabBar.Children.Add(btn);
        }

        var fullOffersBtn = new Button { Content = "Full Offers Window", Padding = new Thickness(12, 8), FontSize = 13 };
        fullOffersBtn.Click += (_, _) => OpenOffersRequested?.Invoke();

        var topRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children =
            {
                subTabBar,
                new Border { [Grid.ColumnProperty] = 1, Child = fullOffersBtn }
            }
        };

        Control body = _offersSubTab switch
        {
            1 => BuildEmbeddedStorefrontBrowserTab(),
            2 => BuildSteamChatTab(),
            _ => BuildOffersDealsTab()
        };

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 14 };
        Grid.SetRow(topRow, 0);
        Grid.SetRow(body, 1);
        layout.Children.Add(topRow);
        layout.Children.Add(body);
        return layout;
    }

    private Control BuildOffersDealsTab()
    {
        var stack = new StackPanel { Spacing = 16 };

        if (_trackedOffers.Count > 0)
        {
            stack.Children.Add(new TextBlock { Text = $"Price Watch Wishlist ({_trackedOffers.Count})", Classes = { "h2" } });
            var wishGrid = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
            foreach (var item in _trackedOffers.Take(12))
            {
                var currentPrice = item.TargetPrice?.ToDisplayString() ?? "Tracking best price";
                var target = item.NotificationsEnabled ? "Price alerts ON" : "Price alerts paused";
                var card = new Border
                {
                    Width = 280,
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(14, 12),
                    Background = new SolidColorBrush(Color.FromArgb(205, 22, 26, 36)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(90, 90, 175, 130)),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Spacing = 5,
                        Children =
                        {
                            new TextBlock { Text = item.Title, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = $"{item.Store} · {currentPrice}", FontSize = 13, Foreground = new SolidColorBrush(Color.Parse("#7EE0A5")) },
                            new TextBlock { Text = target, FontSize = 12, Opacity = 0.75 }
                        }
                    }
                };
                var url = item.Presentation?.Url;
                card.PointerPressed += (_, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(url)) OpenUrlInEmbeddedBrowser(url);
                    else OpenOffersSubTab(1);
                };
                wishGrid.Children.Add(card);
            }
            stack.Children.Add(wishGrid);
        }

        stack.Children.Add(new TextBlock { Text = $"Featured Offers & Giveaways ({_cachedOffers.Count})", Classes = { "h2" } });
        var offerGrid = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        foreach (var offer in _cachedOffers.Take(32))
        {
            var priceText = offer.Kind == GameOfferKind.Giveaway
                ? "FREE"
                : (offer.CurrentPrice?.ToDisplayString() ?? "View deal");
            var discText = offer.DiscountPercent is > 0 ? $" -{offer.DiscountPercent}%" : "";

            var thumbBorder = new Border
            {
                Width = 248,
                Height = 112,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.Parse("#1C2232"))
            };
            var thumbImage = new Image { Stretch = Stretch.UniformToFill };
            thumbBorder.Child = thumbImage;
            if (!string.IsNullOrWhiteSpace(offer.ImageUrl))
                _ = LoadRemoteThumbnailAsync(offer.ImageUrl, thumbImage);

            var card = new Border
            {
                Width = 270,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10),
                Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(85, 110, 130, 175)),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 7,
                    Children =
                    {
                        thumbBorder,
                        new TextBlock { Text = offer.Title, FontWeight = FontWeight.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock
                        {
                            Text = $"{offer.Store} · {priceText}{discText}",
                            FontSize = 12,
                            Foreground = new SolidColorBrush(offer.Kind == GameOfferKind.Giveaway ? Color.Parse("#7EE0A5") : Color.Parse("#7AA2F7"))
                        }
                    }
                }
            };
            var url = offer.Url;
            card.PointerPressed += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(url)) OpenUrlInEmbeddedBrowser(url);
                else OpenOffersSubTab(1);
            };
            offerGrid.Children.Add(card);
        }

        if (_cachedOffers.Count == 0)
        {
            offerGrid.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(20),
                Child = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = "No cached deals yet. Open the embedded Storefronts tab to browse Steam, Epic, GOG, Humble & itch.io right inside Console Mode.", TextWrapping = TextWrapping.Wrap },
                        CreateActionButton("Open Storefronts Browser (CEF)", () => OpenOffersSubTab(1), accent: true)
                    }
                }
            });
        }
        stack.Children.Add(offerGrid);

        return new ScrollViewer { Content = stack };
    }

    private Control BuildEmbeddedStorefrontBrowserTab()
    {
        var webView = EnsureEmbeddedBrowserView();
        var urlBox = new TextBox { Text = webView.CurrentUrl, PlaceholderText = "https://store.steampowered.com/", MinWidth = 300 };
        var goBtn = new Button { Content = "Go", Classes = { "accent" }, Padding = new Thickness(12, 6) };
        void NavigateFromBox()
        {
            var raw = urlBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(raw)) return;
            _browserUrl = raw;
            webView.Navigate(raw);
        }
        goBtn.Click += (_, _) => NavigateFromBox();
        urlBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NavigateFromBox(); e.Handled = true; } };

        var backBtn = new Button { Content = "◀", Padding = new Thickness(10, 6) };
        backBtn.Click += (_, _) => webView.GoBack();
        var fwdBtn = new Button { Content = "▶", Padding = new Thickness(10, 6) };
        fwdBtn.Click += (_, _) => webView.GoForward();
        var reloadBtn = new Button { Content = "⟳", Padding = new Thickness(10, 6) };
        reloadBtn.Click += (_, _) => webView.Reload();
        var oskBtn = new Button { Content = "⌨ Keyboard", Padding = new Thickness(12, 6) };
        oskBtn.Click += (_, _) => OpenVirtualKeyboardForWebView(webView, "Type into Storefront Browser");
        var pointerHint = new TextBlock
        {
            Text = "Right Stick moves Virtual Pointer · A clicks · RT/LT scrolls · Y types",
            FontSize = 11,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center
        };

        var shortcuts = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var (label, url) in ConsoleStorefronts)
        {
            var targetUrl = url;
            var chip = new Button { Content = label, Padding = new Thickness(10, 5), FontSize = 12 };
            chip.Click += (_, _) =>
            {
                _browserUrl = targetUrl;
                urlBox.Text = targetUrl;
                webView.Navigate(targetUrl);
            };
            shortcuts.Children.Add(chip);
        }

        if (webView.Parent is Panel oldPanel) oldPanel.Children.Remove(webView);
        else if (webView.Parent is ContentControl oldCc) oldCc.Content = null;
        else if (webView.Parent is Decorator oldDec) oldDec.Child = null;

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                backBtn,
                new Border { [Grid.ColumnProperty] = 1, Child = fwdBtn },
                new Border { [Grid.ColumnProperty] = 2, Child = reloadBtn },
                new Border { [Grid.ColumnProperty] = 3, Child = urlBox },
                new Border { [Grid.ColumnProperty] = 4, Child = goBtn },
                new Border { [Grid.ColumnProperty] = 5, Child = oskBtn }
            }
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 8 };
        Grid.SetRow(toolbar, 0);
        Grid.SetRow(shortcuts, 1);
        var host = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 120, 145, 190)),
            BorderThickness = new Thickness(1),
            Child = webView
        };
        Grid.SetRow(host, 2);
        Grid.SetRow(pointerHint, 3);
        grid.Children.Add(toolbar);
        grid.Children.Add(shortcuts);
        grid.Children.Add(host);
        grid.Children.Add(pointerHint);
        return grid;
    }

    private Control BuildSteamChatTab()
    {
        var chatView = EnsureSteamChatView();
        if (chatView.Parent is Panel oldPanel) oldPanel.Children.Remove(chatView);
        else if (chatView.Parent is ContentControl oldCc) oldCc.Content = null;
        else if (chatView.Parent is Decorator oldDec) oldDec.Child = null;

        var oskBtn = new Button { Content = "⌨ Type Message", Classes = { "accent" }, Padding = new Thickness(12, 6) };
        oskBtn.Click += (_, _) => OpenVirtualKeyboardForWebView(chatView, "Type Steam Chat message");
        var reloadBtn = new Button { Content = "⟳ Reload Chat", Padding = new Thickness(12, 6) };
        reloadBtn.Click += (_, _) => chatView.Reload();

        var friendPanel = new StackPanel { Spacing = 8 };
        friendPanel.Children.Add(new TextBlock { Text = "Live Friends", FontSize = 16, FontWeight = FontWeight.Bold });
        if (_coreServices?.Friends is { } friends && friends.Friends.Count > 0)
        {
            friendPanel.Children.Add(new TextBlock
            {
                Text = $"{friends.PlayingCount} in-game · {friends.OnlineCount} online · {friends.TotalCount} total",
                FontSize = 12,
                Opacity = 0.78
            });
            foreach (var f in friends.PlayingFriends.Concat(friends.OnlineFriends).Take(14))
            {
                var detail = !string.IsNullOrWhiteSpace(f.GameTitle) ? $"Playing {f.GameTitle}" : f.ActivityText;
                friendPanel.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7),
                    Background = new SolidColorBrush(Color.FromArgb(180, 22, 26, 36)),
                    Child = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = f.Name, FontWeight = FontWeight.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock
                            {
                                Text = string.IsNullOrWhiteSpace(detail) ? f.Availability.ToString() : detail,
                                FontSize = 11,
                                Foreground = new SolidColorBrush(f.IsPlaying ? Color.Parse("#7EE0A5") : Color.Parse("#7AA2F7")),
                                TextTrimming = TextTrimming.CharacterEllipsis
                            }
                        }
                    }
                });
            }
        }
        else
        {
            friendPanel.Children.Add(new TextBlock
            {
                Text = "Sign in to Steam Chat on the right or connect Steam/Epic/GOG in Connections.",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Steam Chat (CEF OSR)", FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                oskBtn,
                reloadBtn
            }
        };

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*"), ColumnSpacing = 12 };
        var leftCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(195, 16, 20, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 100, 120, 160)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Child = new ScrollViewer { Content = friendPanel }
        };
        var rightCard = new Border
        {
            [Grid.ColumnProperty] = 1,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 120, 145, 190)),
            BorderThickness = new Thickness(1),
            Child = chatView
        };
        split.Children.Add(leftCard);
        split.Children.Add(rightCard);

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 10 };
        Grid.SetRow(topBar, 0);
        Grid.SetRow(split, 1);
        grid.Children.Add(topBar);
        grid.Children.Add(split);
        return grid;
    }

    private LinuxWebViewControl EnsureEmbeddedBrowserView()
    {
        if (_embeddedBrowserView is not null) return _embeddedBrowserView;
        var runtime = _coreServices?.CefRuntime ?? new CefOffscreenRuntime(_paths);
        _embeddedBrowserView = new LinuxWebViewControl(runtime, _paths, "console-storefronts", _browserUrl);
        return _embeddedBrowserView;
    }

    private LinuxWebViewControl EnsureSteamChatView()
    {
        if (_steamChatView is not null) return _steamChatView;
        var runtime = _coreServices?.CefRuntime ?? new CefOffscreenRuntime(_paths);
        _steamChatView = new LinuxWebViewControl(runtime, _paths, "steam-chat", SteamChatUrl);
        return _steamChatView;
    }

    // -------------------------------------------------------------------------
    // 3. EMULATION CAROUSEL
    // -------------------------------------------------------------------------
    private Control BuildEmulationView()
    {
        var allEmulated = _games.Where(IsEmulatedGame).ToArray();
        var systems = allEmulated
            .GroupBy(g => string.IsNullOrWhiteSpace(g.Platform) ? "Retro" : g.Platform, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(grp => grp.Count())
            .ThenBy(grp => grp.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(grp => (System: grp.Key, Count: grp.Count()))
            .ToArray();

        var systemStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var allBtn = new Button { Content = $"All Systems ({allEmulated.Length})", Padding = new Thickness(14, 9), FontSize = 13 };
        allBtn.Classes.Set("accent", string.IsNullOrWhiteSpace(_selectedEmulationSystem));
        allBtn.Click += (_, _) =>
        {
            _selectedEmulationSystem = null;
            _selectedIndex = 0;
            _uiSounds.Play(UiSound.Navigate);
            RenderActiveSection();
        };
        systemStrip.Children.Add(allBtn);

        foreach (var (sys, count) in systems)
        {
            var captured = sys;
            var btn = new Button { Content = $"🕹 {sys} ({count})", Padding = new Thickness(14, 9), FontSize = 13 };
            btn.Classes.Set("accent", string.Equals(_selectedEmulationSystem, sys, StringComparison.OrdinalIgnoreCase));
            btn.Click += (_, _) =>
            {
                _selectedEmulationSystem = captured;
                _selectedIndex = 0;
                _uiSounds.Play(UiSound.Navigate);
                RenderActiveSection();
            };
            systemStrip.Children.Add(btn);
        }

        var roms = GetEmulatedGamesForSelectedSystem();
        var romGrid = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        for (var i = 0; i < roms.Count; i++)
        {
            var rom = roms[i];
            var idx = i;
            var isFocused = idx == _selectedIndex;
            var hasRa = _achievementSummaries.TryGetValue(rom.Id, out var ra) && ra.Total > 0;
            var raLine = hasRa ? $"🏆 RA {ra.Unlocked}/{ra.Total} ({ra.Percent:0}%)" : "RetroArch / Emulator";

            var playBtn = new Button { Content = "▶ Play", Classes = { "accent" }, Padding = new Thickness(10, 5), FontSize = 12 };
            playBtn.Click += (_, _) => InvokePlayGame(rom);
            var infoBtn = new Button { Content = "Details", Padding = new Thickness(10, 5), FontSize = 12 };
            infoBtn.Click += (_, _) => OpenGamePage(rom);

            var card = new Border
            {
                Width = 196,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10),
                Background = new SolidColorBrush(isFocused ? Color.FromArgb(230, 30, 42, 66) : Color.FromArgb(200, 20, 24, 34)),
                BorderBrush = new SolidColorBrush(isFocused ? Color.Parse("#7AA2F7") : Color.FromArgb(85, 85, 100, 130)),
                BorderThickness = new Thickness(isFocused ? 2.4 : 1),
                Child = new StackPanel
                {
                    Spacing = 7,
                    Children =
                    {
                        CreateCoverControl(rom, 174, 178),
                        new TextBlock { Text = rom.Title, FontWeight = FontWeight.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{rom.Platform} · {raLine}", FontSize = 11, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { playBtn, infoBtn } }
                    }
                }
            };
            card.PointerPressed += (_, args) =>
            {
                _selectedIndex = idx;
                _selectedGame = rom;
                UpdateHeroBackdropForSelectedGame();
                if (args.ClickCount >= 2) InvokePlayGame(rom);
            };
            romGrid.Children.Add(card);
        }

        if (roms.Count == 0)
        {
            romGrid.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "No emulated ROMs detected yet. Configure ROM folders in Desktop → Emulation to populate the console carousel.", Opacity = 0.8 }
            });
        }

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = $"Emulation Carousel ({roms.Count} ROMs)", Classes = { "h1" } },
                    new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = systemStrip
                    },
                    romGrid
                }
            }
        };
    }

    // -------------------------------------------------------------------------
    // 4. CONNECTIONS & LIVE SYNC
    // -------------------------------------------------------------------------
    private Control BuildConnectionsView()
    {
        if (!_connectionsProbed)
            _ = ProbeConnectionsStatusAsync();

        var syncBtn = new Button
        {
            Content = _syncInProgress ? "Syncing…" : "⟳ Sync Now",
            Classes = { "accent" },
            IsEnabled = !_syncInProgress,
            Padding = new Thickness(16, 8)
        };
        syncBtn.Click += async (_, _) => await TriggerSyncAllAsync();

        var manageBtn = new Button { Content = "Open Connections Manager", Padding = new Thickness(14, 8) };
        manageBtn.Click += (_, _) => OpenConnectionsRequested?.Invoke();

        var providers = new (string Key, string Name, string LoginUrl)[]
        {
            ("Steam", "Steam (Web API + Local + Family)", "https://steamcommunity.com/login/home/"),
            ("Epic", "Epic Games", "https://www.epicgames.com/id/login"),
            ("GOG", "GOG Galaxy", "https://www.gog.com/"),
            ("Xbox", "Xbox / Game Pass", "https://www.xbox.com/"),
            ("EA", "EA App", "https://www.ea.com/"),
            ("Ubisoft", "Ubisoft Connect", "https://connect.ubisoft.com/"),
            ("BattleNet", "Battle.net", "https://account.battle.net/"),
            ("Rockstar", "Rockstar Games", "https://socialclub.rockstargames.com/"),
            ("RetroAchievements", "RetroAchievements", "https://retroachievements.org/"),
            ("IGDB", "IGDB Metadata", "https://www.igdb.com/")
        };

        var grid = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        foreach (var (key, name, loginUrl) in providers)
        {
            var status = _connectionStatuses.GetValueOrDefault(key) ?? "Checking status…";
            var connected = status.StartsWith("Connected", StringComparison.OrdinalIgnoreCase)
                || status.StartsWith("Configured", StringComparison.OrdinalIgnoreCase);

            var cefLoginBtn = new Button { Content = "CEF Sign-In / Web", Padding = new Thickness(10, 5), FontSize = 12 };
            var targetUrl = loginUrl;
            cefLoginBtn.Click += (_, _) => OpenUrlInEmbeddedBrowser(targetUrl);

            var openMgrBtn = new Button { Content = "Configure", Padding = new Thickness(10, 5), FontSize = 12 };
            openMgrBtn.Click += (_, _) => OpenConnectionsRequested?.Invoke();

            grid.Children.Add(new Border
            {
                Width = 310,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 12),
                Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
                BorderBrush = new SolidColorBrush(connected ? Color.Parse("#4EA87E") : Color.FromArgb(85, 100, 118, 150)),
                BorderThickness = new Thickness(1.3),
                Child = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = name, FontWeight = FontWeight.Bold, FontSize = 14 },
                        new TextBlock
                        {
                            Text = status,
                            FontSize = 12,
                            Foreground = new SolidColorBrush(connected ? Color.Parse("#7EE0A5") : Color.Parse("#A6B3CC")),
                            TextWrapping = TextWrapping.Wrap
                        },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { openMgrBtn, cefLoginBtn } }
                    }
                }
            });
        }

        var stack = new StackPanel { Spacing = 16 };
        stack.Children.Add(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 10,
            Children =
            {
                new TextBlock { Text = "Store & Service Connections", Classes = { "h1" }, VerticalAlignment = VerticalAlignment.Center },
                new Border { [Grid.ColumnProperty] = 1, Child = manageBtn },
                new Border { [Grid.ColumnProperty] = 2, Child = syncBtn }
            }
        });
        if (!string.IsNullOrWhiteSpace(_syncStatusText))
            stack.Children.Add(new TextBlock { Text = _syncStatusText, FontSize = 13, Opacity = 0.85 });
        stack.Children.Add(grid);

        return new ScrollViewer { Content = stack };
    }

    private async Task ProbeConnectionsStatusAsync()
    {
        if (_connectionsProbed || _closed) return;
        _connectionsProbed = true;
        try
        {
            var ct = _lifetime.Token;
            var prefs = await _store.GetAllPreferencesAsync(ct);

            var steamCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Steam"));
            var epicCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Epic"));
            var gogCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "GOG"));
            var xboxCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Xbox"));
            var eaCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "EA"));
            var ubiCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Ubisoft"));
            var bnetCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "BattleNet"));
            var rstarCount = _games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Rockstar"));

            var steamConfigured = _coreServices?.SteamCredentials is { } sc && !string.IsNullOrWhiteSpace(await sc.GetConnectedSteamIdAsync(ct));
            var raConfigured = _coreServices?.RetroAchievements is { } ra && await ra.GetSavedAccountAsync(ct) is not null;
            var igdbConfigured = _coreServices?.IgdbEnrichment is { } igdb && await igdb.IsConfiguredAsync(ct);

            _connectionStatuses["Steam"] = steamConfigured || steamCount > 0 ? $"Connected · {steamCount} game(s)" : "Not connected";
            _connectionStatuses["Epic"] = epicCount > 0 || !string.IsNullOrWhiteSpace(prefs.GetValueOrDefault("epic.accountId"))
                ? $"Connected · {epicCount} game(s)" : "Not connected";
            _connectionStatuses["GOG"] = gogCount > 0 || !string.IsNullOrWhiteSpace(prefs.GetValueOrDefault("gog.userId"))
                ? $"Connected · {gogCount} game(s)" : "Not connected";
            _connectionStatuses["Xbox"] = xboxCount > 0 || !string.IsNullOrWhiteSpace(prefs.GetValueOrDefault("xbox.gamertag"))
                ? $"Connected · {xboxCount} game(s)" : "Not connected";
            _connectionStatuses["EA"] = eaCount > 0 ? $"Connected · {eaCount} game(s)" : "Sign in via CEF capture";
            _connectionStatuses["Ubisoft"] = ubiCount > 0 ? $"Connected · {ubiCount} game(s)" : "Sign in via CEF capture";
            _connectionStatuses["BattleNet"] = bnetCount > 0 ? $"Connected · {bnetCount} game(s)" : "Sign in via CEF capture";
            _connectionStatuses["Rockstar"] = rstarCount > 0 ? $"Connected · {rstarCount} game(s)" : "Sign in via CEF capture";
            _connectionStatuses["RetroAchievements"] = raConfigured ? "Configured · Active" : "Not configured";
            _connectionStatuses["IGDB"] = igdbConfigured ? "Configured · Enriching metadata" : "Not configured";

            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed && ActiveSection == ConsoleSection.Connections)
                    RenderActiveSection();
            });
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // 5. DOWNLOADS QUEUE
    // -------------------------------------------------------------------------
    private Control BuildDownloadsView()
    {
        if (!_downloadsLoaded && _downloads is not null)
            _ = RefreshDownloadsCacheAsync();

        var isQueuePaused = _downloads?.IsQueuePaused == true;
        var limitBps = _downloads?.MaxDownloadBytesPerSecond ?? 0;
        var limitText = limitBps > 0 ? $"{limitBps / (1024d * 1024d):0.#} MB/s cap" : "Unlimited speed";

        var toggleQueueBtn = new Button
        {
            Content = isQueuePaused ? "▶ Resume Queue" : "⏸ Pause Queue",
            Classes = { "accent" },
            IsEnabled = _downloads is not null,
            Padding = new Thickness(14, 8)
        };
        toggleQueueBtn.Click += async (_, _) =>
        {
            if (_downloads is null) return;
            await _downloads.SetQueuePausedAsync(!_downloads.IsQueuePaused, _lifetime.Token);
            await RefreshDownloadsCacheAsync();
        };

        var fullDownloadsBtn = new Button { Content = "Full Downloads Manager", Padding = new Thickness(14, 8) };
        fullDownloadsBtn.Click += (_, _) => OpenDownloadsRequested?.Invoke();

        var jobsStack = new StackPanel { Spacing = 10 };
        foreach (var job in _cachedDownloadJobs)
        {
            var jobId = job.Id;
            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
            if (job.CanPause)
            {
                actions.Children.Add(CreateAsyncButton("⏸ Pause", async () =>
                {
                    if (_downloads is not null) await _downloads.PauseAsync(jobId, _lifetime.Token);
                }));
            }
            if (job.CanResume)
            {
                actions.Children.Add(CreateAsyncButton("▶ Resume", async () =>
                {
                    if (_downloads is not null) await _downloads.ResumeAsync(jobId, _lifetime.Token);
                }, accent: true));
            }
            if (job.StateKind is DownloadJobState.Queued or DownloadJobState.Paused)
            {
                actions.Children.Add(CreateAsyncButton("⬆ Download Next", async () =>
                {
                    if (_downloads is not null) await _downloads.DownloadNextAsync(jobId, _lifetime.Token);
                }));
            }
            if (job.CanChangePriority)
            {
                var nextPriority = job.Priority switch
                {
                    DownloadPriority.Low => DownloadPriority.Normal,
                    DownloadPriority.Normal => DownloadPriority.High,
                    _ => DownloadPriority.Low
                };
                actions.Children.Add(CreateAsyncButton($"Priority: {job.PriorityLabel}", async () =>
                {
                    if (_downloads is not null) await _downloads.SetPriorityAsync(jobId, nextPriority, _lifetime.Token);
                }));
            }

            jobsStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 12),
                Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 110, 130, 175)),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                            Children =
                            {
                                new TextBlock { Text = job.Title, FontSize = 15, FontWeight = FontWeight.Bold },
                                new TextBlock
                                {
                                    [Grid.ColumnProperty] = 1,
                                    Text = $"{job.StateLabel} · {job.ProgressPercent:0.#}%{(string.IsNullOrEmpty(job.SpeedLabel) ? "" : $" · {job.SpeedLabel}")}",
                                    FontSize = 13,
                                    Opacity = 0.85
                                }
                            }
                        },
                        new ProgressBar { Minimum = 0, Maximum = 100, Value = job.ProgressPercent, Height = 8 },
                        actions
                    }
                }
            });
        }

        if (_cachedDownloadJobs.Count == 0)
        {
            jobsStack.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "Download queue is empty. Install any Epic, GOG, or itch.io game from the library to monitor progress here.", Opacity = 0.8 }
            });
        }

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "Downloads", Classes = { "h1" }, VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock { [Grid.ColumnProperty] = 1, Text = $"⚡ {limitText}", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 },
                            new Border { [Grid.ColumnProperty] = 2, Child = toggleQueueBtn },
                            new Border { [Grid.ColumnProperty] = 3, Child = fullDownloadsBtn }
                        }
                    },
                    jobsStack
                }
            }
        };
    }

    // -------------------------------------------------------------------------
    // 6. CAPTURES (SCREENSHOTS LIGHTBOX + INLINE VIDEO CLIP PLAYBACK)
    // -------------------------------------------------------------------------
    private Control BuildCapturesView()
    {
        var openFullBtn = new Button { Content = "Open Captures Manager", Padding = new Thickness(14, 8) };
        openFullBtn.Click += (_, _) => OpenCapturesRequested?.Invoke();

        var mediaFiles = new List<(string Path, bool IsVideo)>();
        foreach (var folder in LinuxCaptureFolders.Discover(new LinuxSteamInstallation(_paths)))
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
                        mediaFiles.Add((file, false));
                    else if (ext is ".mp4" or ".webm" or ".mkv" or ".mov")
                        mediaFiles.Add((file, true));
                    if (mediaFiles.Count >= 40) break;
                }
            }
            catch { }
            if (mediaFiles.Count >= 40) break;
        }

        var grid = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        foreach (var (filePath, isVideo) in mediaFiles)
        {
            var name = Path.GetFileName(filePath);
            Control preview;
            if (!isVideo && TryGetCachedBitmap(filePath, 260) is { } bmp)
            {
                preview = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            }
            else
            {
                preview = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = isVideo ? "🎬" : "🖼", FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = isVideo ? "Video Clip" : "Screenshot", FontSize = 12, Opacity = 0.78 }
                    }
                };
            }

            var capturedPath = filePath;
            var capturedVideo = isVideo;
            var card = new Border
            {
                Width = 232,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(85, 110, 130, 175)),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new Border
                        {
                            Width = 214,
                            Height = 124,
                            CornerRadius = new CornerRadius(8),
                            ClipToBounds = true,
                            Background = new SolidColorBrush(Color.Parse("#1A2030")),
                            Child = preview
                        },
                        new TextBlock { Text = name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                }
            };
            card.PointerPressed += (_, _) =>
            {
                if (capturedVideo) ShowVideoLightbox(name, capturedPath);
                else ShowImageLightbox(name, capturedPath);
            };
            grid.Children.Add(card);
        }

        if (mediaFiles.Count == 0)
        {
            grid.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "No screenshots or video clips found in your Screenshots/Videos/Steam capture folders yet.", Opacity = 0.8 }
            });
        }

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock { Text = $"Captures Gallery ({mediaFiles.Count})", Classes = { "h1" }, VerticalAlignment = VerticalAlignment.Center },
                            new Border { [Grid.ColumnProperty] = 1, Child = openFullBtn }
                        }
                    },
                    grid
                }
            }
        };
    }

    // -------------------------------------------------------------------------
    // 7. PROFILE & LOCAL PROFILE SWITCHER
    // -------------------------------------------------------------------------
    private Control BuildProfileView()
    {
        var profileName = _profiles.FirstOrDefault(p => p.Id == _activeProfileId)?.Name ?? "Player";
        var totalHours = (_profileData?.PlaytimeSeconds ?? _games.Sum(g => g.PlaytimeSeconds)) / 3600d;
        var initials = string.Concat(profileName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
        if (string.IsNullOrEmpty(initials)) initials = "P";

        var avatar = new Border
        {
            Width = 76,
            Height = 76,
            CornerRadius = new CornerRadius(38),
            Background = new SolidColorBrush(Color.Parse("#36538A")),
            Child = new TextBlock
            {
                Text = initials,
                FontSize = 28,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var headerCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 16),
            Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(95, 122, 162, 247)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 18,
                Children =
                {
                    avatar,
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 5,
                        Children =
                        {
                            new TextBlock { Text = profileName, FontSize = 26, FontWeight = FontWeight.Bold },
                            new TextBlock
                            {
                                Text = $"{_games.Count} games · {totalHours:0.1} h total · {(_recent7DaySeconds / 3600d):0.1} h last 7 days · 🔥 {_streakSummary.CurrentStreakDays}-day streak",
                                FontSize = 13,
                                Opacity = 0.85
                            }
                        }
                    }
                }
            }
        };

        var switcherPanel = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        foreach (var prof in _profiles)
        {
            var isActive = string.Equals(prof.Id, _activeProfileId, StringComparison.Ordinal);
            var targetId = prof.Id;
            var btn = new Button
            {
                Content = isActive ? $"✓ {prof.Name} (Active)" : $"Switch to {prof.Name}",
                Padding = new Thickness(16, 10),
                IsEnabled = !isActive
            };
            btn.Classes.Set("accent", isActive);
            btn.Click += async (_, _) => await SwitchConsoleProfileAsync(targetId);
            switcherPanel.Children.Add(btn);
        }

        if (_profiles.Count > 1)
        {
            var pickerBtn = new Button { Content = "Open Profile Picker…", Padding = new Thickness(16, 10) };
            pickerBtn.Click += async (_, _) =>
            {
                var picker = new StartupProfileWindow(_profiles, _activeProfileId ?? _profiles[0].Id);
                await picker.ShowDialog(this);
                if (picker.SelectedProfile is { } chosen && chosen.Id != _activeProfileId)
                    await SwitchConsoleProfileAsync(chosen.Id);
            };
            switcherPanel.Children.Add(pickerBtn);
        }

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 18,
                Children =
                {
                    new TextBlock { Text = "Profile & Analytics", Classes = { "h1" } },
                    headerCard,
                    new TextBlock { Text = "Local Profile Switcher", Classes = { "h2" } },
                    switcherPanel
                }
            }
        };
    }

    private async Task SwitchConsoleProfileAsync(string profileId)
    {
        try
        {
            if (_librarySession is not null)
            {
                await _librarySession.SwitchProfileAsync(profileId, _lifetime.Token);
                SwitchProfileRequested?.Invoke(profileId);
                await ReloadLibraryAsync();
            }
            else
            {
                SwitchProfileRequested?.Invoke(profileId);
            }
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // 8. FULL CONSOLE SETTINGS
    // -------------------------------------------------------------------------
    private Control BuildSettingsView()
    {
        if (!_displaysLoadStarted)
            _ = LoadDisplaysAsync();

        var stack = new StackPanel { Spacing = 18 };
        var desktopSettingsBtn = new Button { Content = "Open Full Desktop Settings", Padding = new Thickness(14, 8) };
        desktopSettingsBtn.Click += (_, _) => OpenSettingsRequested?.Invoke();

        stack.Children.Add(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new TextBlock { Text = "Console Settings", Classes = { "h1" }, VerticalAlignment = VerticalAlignment.Center },
                new Border { [Grid.ColumnProperty] = 1, Child = desktopSettingsBtn }
            }
        });

        // A. Audio (Ambient Music + UI Sounds)
        var musicEnabled = _musicSettings?.Enabled ?? true;
        var musicVol = _musicSettings?.Volume ?? 50;
        var musicToggle = new Button { Content = musicEnabled ? "🎵 Ambient Music: ON" : "🎵 Ambient Music: OFF", Padding = new Thickness(14, 8) };
        musicToggle.Classes.Set("accent", musicEnabled);
        musicToggle.Click += async (_, _) =>
        {
            var cur = _musicSettings ?? new ConsoleMusicSettings(true, AmbientMusicCatalog.Options[0], 50, false);
            _musicSettings = cur with { Enabled = !cur.Enabled };
            await SaveMusicSettingsAsync(_musicSettings);
            ApplyConsoleMusic();
            RenderActiveSection();
        };

        var musicVolSlider = new Slider { Minimum = 0, Maximum = 100, Value = musicVol, Width = 220, VerticalAlignment = VerticalAlignment.Center };
        musicVolSlider.PropertyChanged += async (_, args) =>
        {
            if (args.Property != RangeBase.ValueProperty || _musicSettings is null) return;
            _musicSettings = _musicSettings with { Volume = Math.Round(musicVolSlider.Value), Muted = false };
            ApplyConsoleMusic();
            await SaveMusicSettingsAsync(_musicSettings);
        };

        var trackWrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var track in AmbientMusicCatalog.Options)
        {
            var captured = track;
            var btn = new Button { Content = track.Title, Padding = new Thickness(10, 6), FontSize = 12 };
            btn.Classes.Set("accent", _musicSettings?.Track.Id == track.Id);
            btn.Click += async (_, _) =>
            {
                var cur = _musicSettings ?? new ConsoleMusicSettings(true, captured, 50, false);
                _musicSettings = cur with { Track = captured, Enabled = true };
                await SaveMusicSettingsAsync(_musicSettings);
                ApplyConsoleMusic();
                RenderActiveSection();
            };
            trackWrap.Children.Add(btn);
        }

        var uiSoundToggle = new Button { Content = _uiSounds.Enabled ? "🔊 UI Sounds (audio.ui): ON" : "🔇 UI Sounds: OFF", Padding = new Thickness(14, 8) };
        uiSoundToggle.Classes.Set("accent", _uiSounds.Enabled);
        uiSoundToggle.Click += async (_, _) =>
        {
            _uiSounds.Enabled = !_uiSounds.Enabled;
            await _store.SetPreferenceAsync("audio.ui.enabled", _uiSounds.Enabled ? "true" : "false", _lifetime.Token);
            if (_uiSounds.Enabled) _uiSounds.Play(UiSound.Confirm);
            RenderActiveSection();
        };

        stack.Children.Add(BuildSettingsGroup("Audio & UI Sounds",
            new WrapPanel { ItemSpacing = 12, LineSpacing = 8, Children = { musicToggle, new TextBlock { Text = "Music Vol:", VerticalAlignment = VerticalAlignment.Center }, musicVolSlider, uiSoundToggle } },
            trackWrap));

        // B. Background & Shading
        var bgStyles = new[]
        {
            (ConsoleBackgroundCatalogCore.ThemeDefaultStyle, "Theme Default"),
            (ConsoleBackgroundCatalogCore.DefaultStyle, "Black Stars"),
            (ConsoleBackgroundCatalogCore.MotifGradient, "Gradient"),
            (ConsoleBackgroundCatalogCore.MotifDots, "Dots"),
            (ConsoleBackgroundCatalogCore.MotifGrid, "Grid"),
            (ConsoleBackgroundCatalogCore.MotifWaves, "Waves"),
            (ConsoleBackgroundCatalogCore.MotifGlow, "Glow")
        };
        var bgWrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var (styleId, label) in bgStyles)
        {
            var captured = styleId;
            var btn = new Button { Content = label, Padding = new Thickness(12, 6), FontSize = 12 };
            btn.Classes.Set("accent", string.Equals(_backgroundStyle, styleId, StringComparison.OrdinalIgnoreCase));
            btn.Click += async (_, _) =>
            {
                _backgroundStyle = captured;
                await _store.SetPreferenceAsync(ConsoleBackgroundCatalogCore.PreferenceKey, captured, _lifetime.Token);
                await ApplyBackdropAsync(_lifetime.Token);
                RenderActiveSection();
            };
            bgWrap.Children.Add(btn);
        }
        var bgMediaInfo = new TextBlock
        {
            Text = $"Local image: {_backgroundLocalImage ?? "None"} · Local video: {_backgroundLocalVideo ?? "None"}",
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        };
        var clearBgBtn = new Button { Content = "Clear Custom Image/Video", Padding = new Thickness(12, 6), FontSize = 12 };
        clearBgBtn.Click += async (_, _) =>
        {
            _backgroundLocalImage = null;
            _backgroundLocalVideo = null;
            await _store.SetPreferenceAsync("controller.background.localImage", "", _lifetime.Token);
            await _store.SetPreferenceAsync("controller.background.localVideo", "", _lifetime.Token);
            await ApplyBackdropAsync(_lifetime.Token);
            RenderActiveSection();
        };
        stack.Children.Add(BuildSettingsGroup("Console Background", bgWrap, bgMediaInfo, clearBgBtn));

        // C. Display Profiles (LinuxDisplayProfileBackend)
        var displayStack = new StackPanel { Spacing = 8 };
        if (_cachedDisplays.Count == 0)
        {
            displayStack.Children.Add(new TextBlock { Text = "Detecting displays via Hyprland / KScreen / xrandr…", FontSize = 12, Opacity = 0.75 });
        }
        else
        {
            foreach (var disp in _cachedDisplays)
            {
                var captured = disp;
                var row = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
                row.Children.Add(new TextBlock
                {
                    Text = $"🖥 {disp.Name} ({disp.Width}×{disp.Height} @ {disp.RefreshRateHz:0.#}Hz{(disp.IsPrimary ? " · Primary" : "")})",
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = FontWeight.SemiBold
                });
                foreach (var (w, h, hz) in new[] { (1920, 1080, 60d), (1920, 1080, 120d), (2560, 1440, 60d), (3840, 2160, 60d) })
                {
                    var rw = w; var rh = h; var rhz = hz;
                    row.Children.Add(CreateAsyncButton($"{rw}×{rh}@{rhz:0}", async () =>
                    {
                        if (_coreServices?.DisplayProfiles is { } backend)
                            await backend.ApplyModeAsync(captured.Id, rw, rh, rhz, ct: _lifetime.Token);
                    }));
                }
                displayStack.Children.Add(row);
            }
        }
        stack.Children.Add(BuildSettingsGroup("Display Profiles", displayStack));

        // D. CEF Runtime Status & Installer
        var cefLoc = _coreServices?.CefRuntime.RuntimeLocation ?? CefRuntimeInstaller.Detect(_paths);
        var cefText = cefLoc is not null
            ? $"✅ CEF OSR Ready ({cefLoc.Source}, {cefLoc.Version ?? "detected"}) — {cefLoc.RootDirectory}"
            : "⚠ CEF OSR Runtime not installed yet (~140 MB verified component for Storefronts & Steam Chat).";
        var cefBtn = new Button
        {
            Content = _cefInstalling ? "Installing CEF…" : (cefLoc is not null ? "Re-verify CEF Runtime" : "Download & Install CEF Runtime"),
            Classes = { "accent" },
            IsEnabled = !_cefInstalling,
            Padding = new Thickness(14, 8)
        };
        cefBtn.Click += async (_, _) => await InstallCefFromConsoleSettingsAsync();
        var cefChildren = new List<Control> { new TextBlock { Text = cefText, TextWrapping = TextWrapping.Wrap, FontSize = 13 }, cefBtn };
        if (!string.IsNullOrWhiteSpace(_cefInstallStatus))
            cefChildren.Add(new TextBlock { Text = _cefInstallStatus, FontSize = 12, Opacity = 0.8 });
        stack.Children.Add(BuildSettingsGroup("Embedded Chromium (CEF OSR)", cefChildren.ToArray()));

        // E. Language & Theme
        var langWrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var lang in LocalizationService.Languages)
        {
            var code = lang.Code;
            var btn = new Button { Content = lang.NativeName, Padding = new Thickness(12, 6), FontSize = 12 };
            btn.Classes.Set("accent", string.Equals(LocalizationService.CurrentCode, code, StringComparison.OrdinalIgnoreCase));
            btn.Click += async (_, _) =>
            {
                LocalizationService.SetLanguage(code);
                await _store.SetPreferenceAsync("language", code, _lifetime.Token);
            };
            langWrap.Children.Add(btn);
        }

        var themeWrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var (surface, accent, label) in new[]
        {
            ("charcoal", "neutral", "Charcoal"),
            ("midnight", "ocean", "Midnight Ocean"),
            ("oled", "crimson", "OLED Crimson"),
            ("slate", "emerald", "Slate Emerald"),
            ("daylight", "ocean", "Daylight")
        })
        {
            var s = surface; var a = accent;
            var btn = new Button { Content = label, Padding = new Thickness(12, 6), FontSize = 12 };
            btn.Classes.Set("accent", string.Equals(AvaloniaAppearanceService.SurfacePalette, s, StringComparison.OrdinalIgnoreCase));
            btn.Click += async (_, _) =>
            {
                await AvaloniaAppearanceService.SetPaletteAsync(_store, s, a, _lifetime.Token);
                await ApplyBackdropAsync(_lifetime.Token);
                RenderActiveSection();
            };
            themeWrap.Children.Add(btn);
        }

        var accessWrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        var hcBtn = new Button { Content = _accessibility.HighContrast ? "High Contrast: ON" : "High Contrast: OFF", Padding = new Thickness(12, 6), FontSize = 12 };
        hcBtn.Classes.Set("accent", _accessibility.HighContrast);
        hcBtn.Click += async (_, _) =>
        {
            var next = !_accessibility.HighContrast;
            await _store.SetPreferenceAsync("desktop.accessibility.highContrast", next ? "true" : "false", _lifetime.Token);
            ApplyAccessibility(_accessibility with { HighContrast = next });
            RenderActiveSection();
        };
        var rmBtn = new Button { Content = _accessibility.ReducedMotion ? "Reduced Motion: ON" : "Reduced Motion: OFF", Padding = new Thickness(12, 6), FontSize = 12 };
        rmBtn.Classes.Set("accent", _accessibility.ReducedMotion);
        rmBtn.Click += async (_, _) =>
        {
            var next = !_accessibility.ReducedMotion;
            await _store.SetPreferenceAsync("controller.reducedMotion", next ? "true" : "false", _lifetime.Token);
            ApplyAccessibility(_accessibility with { ReducedMotion = next });
            RenderActiveSection();
        };
        accessWrap.Children.Add(hcBtn);
        accessWrap.Children.Add(rmBtn);

        stack.Children.Add(BuildSettingsGroup("Language, Theme & Accessibility", langWrap, themeWrap, accessWrap));

        // F. System Power Actions (with inline in-UI confirmation, never OS MessageBox)
        var powerWrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 8 };
        foreach (var (action, label) in new[]
        {
            (LinuxPowerAction.Suspend, "🌙 Suspend"),
            (LinuxPowerAction.Reboot, "⟳ Reboot"),
            (LinuxPowerAction.PowerOff, "⏻ Power Off")
        })
        {
            var captured = action;
            var isPending = _pendingPowerAction == captured;
            var btn = new Button
            {
                Content = isPending ? $"Confirm {label}" : label,
                Padding = new Thickness(14, 8)
            };
            btn.Classes.Set("accent", isPending);
            btn.Click += async (_, _) =>
            {
                if (_pendingPowerAction != captured)
                {
                    _pendingPowerAction = captured;
                    RenderActiveSection();
                    return;
                }
                _pendingPowerAction = null;
                try
                {
                    if (_quickControls is not null)
                        await _quickControls.PerformPowerActionAsync(captured, _lifetime.Token);
                }
                catch { }
                RenderActiveSection();
            };
            powerWrap.Children.Add(btn);
        }
        if (_pendingPowerAction is not null)
        {
            var cancelPower = new Button { Content = "Cancel", Padding = new Thickness(12, 8) };
            cancelPower.Click += (_, _) => { _pendingPowerAction = null; RenderActiveSection(); };
            powerWrap.Children.Add(cancelPower);
        }
        stack.Children.Add(BuildSettingsGroup("System Power", powerWrap));

        return new ScrollViewer { Content = stack };
    }

    private static Border BuildSettingsGroup(string title, params Control[] children)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold });
        foreach (var child in children) panel.Children.Add(child);
        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 14),
            Background = new SolidColorBrush(Color.FromArgb(200, 19, 23, 33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 100, 118, 150)),
            BorderThickness = new Thickness(1),
            Child = panel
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

    private async Task LoadRemoteThumbnailAsync(string url, Image target)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            var bytes = await _remoteMediaHttp.GetByteArrayAsync(uri, _lifetime.Token);
            if (_closed) return;
            using var ms = new MemoryStream(bytes);
            var bmp = Bitmap.DecodeToWidth(ms, 280);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed) target.Source = bmp;
                else bmp.Dispose();
            });
        }
        catch { }
    }

    private static Button CreateActionButton(string label, Action action, bool accent = false)
    {
        var btn = new Button { Content = label, Padding = new Thickness(12, 6), FontSize = 12 };
        if (accent) btn.Classes.Add("accent");
        btn.Click += (_, _) => action();
        return btn;
    }

    private static Button CreateAsyncButton(string label, Func<Task> action, bool accent = false)
    {
        var btn = new Button { Content = label, Padding = new Thickness(12, 6), FontSize = 12 };
        if (accent) btn.Classes.Add("accent");
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await action(); }
            catch { }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }
}
