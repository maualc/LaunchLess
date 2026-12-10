using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// 1:1 Windows DesktopAchievementsWindow.xaml modal for viewing & syncing a game's achievements:
/// Header with SVG close button, Game Banner (76x104 cover + 24px title + playtime),
/// Summary + 5px progress bar + Sync button, Filter/Search/Sort/Global-Rarity toolbar,
/// and 48x48 icon achievement rows with unlock timestamps and rarity percentages.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class DesktopAchievementsModalWindow : Window
{
    private readonly LibraryStore _store;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly Game _game;
    private readonly GameCopy _copy;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly TextBlock _summaryCount;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _percentText;
    private readonly TextBlock _statusText;
    private readonly Button _syncButton;
    private readonly ToggleSwitch _globalStatsSwitch;
    private readonly ComboBox _filterBox;
    private readonly TextBox _searchBox;
    private readonly ComboBox _sortBox;
    private readonly StackPanel _rowsHost;

    private IReadOnlyList<GameAchievement> _achievements = [];
    private bool _syncing;
    private bool _closed;

    internal DesktopAchievementsModalWindow(
        LibraryStore store,
        AvaloniaCoreServices? coreServices,
        Game game,
        GameCopy copy,
        IReadOnlyList<GameAchievement> initialAchievements)
    {
        _store = store;
        _coreServices = coreServices;
        _game = game;
        _copy = copy;
        _achievements = initialAchievements;

        Title = $"{game.Title} — {Loc.T("UiAchievements", "Achievements")}";
        Width = 860;
        Height = 720;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        // Header
        var closeBtn = new Button
        {
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            IsCancel = true,
            Content = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.CloseCompact, 14, "TextBrush", 1.6)
        };
        ToolTip.SetTip(closeBtn, Loc.T("UiClose", "Close"));
        closeBtn.Click += (_, _) => Close();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new TextBlock { Text = Loc.T("UiAchievements", "Achievements"), FontSize = 19, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                closeBtn
            }
        };
        Grid.SetColumn(closeBtn, 1);

        // Game Banner Card (76x104 cover + 24px title + playtime)
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        var coverCands = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (coverCands.Count > 0)
            AvaloniaArtworkCache.LoadIntoImage(coverImg, coverCands, 160, null, _lifetime.Token);
        var coverBox = new Border
        {
            Width = 76,
            Height = 104,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 14, 0),
            Child = coverImg
        };
        coverBox[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var playtimeStr = game.PlaytimeSeconds > 0
            ? $"Played {Game.FormatDuration(game.PlaytimeSeconds)}"
            : $"{copy.Store} · No playtime recorded";
        var playBlock = new TextBlock { Text = playtimeStr, Margin = new Thickness(0, 6, 0, 0) };
        playBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var bannerInfo = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = game.Title, FontSize = 24, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                playBlock
            }
        };
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { coverBox, bannerInfo } };
        Grid.SetColumn(bannerInfo, 1);

        var bannerCard = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Child = bannerGrid
        };
        bannerCard[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        bannerCard[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        // Summary & Sync Row
        _summaryCount = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 14 };
        _progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Margin = new Thickness(0, 6, 0, 4) };
        _progressBar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        _progressBar[!ProgressBar.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        _percentText = new TextBlock { FontSize = 11 };
        _percentText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        _statusText = new TextBlock { FontSize = 11, Margin = new Thickness(0, 2, 0, 0) };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        _syncButton = new Button
        {
            Content = $"Sync {copy.Store} achievements",
            Padding = new Thickness(13, 8),
            VerticalAlignment = VerticalAlignment.Top,
            IsEnabled = _coreServices is not null && copy.Id > 0
        };
        _syncButton.Click += async (_, _) => await SyncAchievementsAsync();

        var summaryLeft = new StackPanel { Children = { _summaryCount, _progressBar, _percentText, _statusText } };
        var summaryRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 14,
            Margin = new Thickness(0, 18, 0, 0),
            Children = { summaryLeft, _syncButton }
        };
        Grid.SetColumn(_syncButton, 1);

        // Filter / Search / Sort / Global Rarity Toolbar
        _globalStatsSwitch = new ToggleSwitch
        {
            IsChecked = true,
            OnContent = "Global rarity",
            OffContent = "Global rarity",
            VerticalAlignment = VerticalAlignment.Center
        };
        _globalStatsSwitch.IsCheckedChanged += (_, _) => RenderRows();

        _filterBox = new ComboBox
        {
            Width = 130,
            Height = 34,
            ItemsSource = new[] { "All", "Unlocked", "Locked" },
            SelectedIndex = 0
        };
        _filterBox.SelectionChanged += (_, _) => RenderRows();

        _searchBox = new TextBox
        {
            MinWidth = 180,
            Height = 34,
            PlaceholderText = "Search achievements…",
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.TextChanged += (_, _) => RenderRows();

        _sortBox = new ComboBox
        {
            Width = 145,
            Height = 34,
            ItemsSource = new[] { "Unlocked first", "Rarest first", "Name A–Z", "Most recent" },
            SelectedIndex = 0
        };
        _sortBox.SelectionChanged += (_, _) => RenderRows();

        var toolbar = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 8,
            Margin = new Thickness(0, 12, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _globalStatsSwitch, _filterBox, _searchBox, _sortBox }
        };

        // Achievement Rows
        _rowsHost = new StackPanel { Spacing = 0 };
        var scroller = new ScrollViewer
        {
            Margin = new Thickness(0, 14, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rowsHost
        };

        var root = new Grid
        {
            Margin = new Thickness(22),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*"),
            Children = { header, bannerCard, summaryRow, toolbar, scroller }
        };
        Grid.SetRow(bannerCard, 1);
        Grid.SetRow(summaryRow, 2);
        Grid.SetRow(toolbar, 3);
        Grid.SetRow(scroller, 4);

        Content = root;
        UpdateSummary();
        RenderRows();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        try { _lifetime.Cancel(); _lifetime.Dispose(); } catch { }
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        base.OnKeyDown(e);
    }

    private async Task SyncAchievementsAsync()
    {
        if (_syncing || _coreServices is null || _copy.Id <= 0) return;
        _syncing = true;
        _syncButton.IsEnabled = false;
        _statusText.Text = $"Syncing {_copy.Store} achievements…";
        try
        {
            var result = await _coreServices.AchievementSync.SyncAsync(_copy, _lifetime.Token);
            if (_closed) return;
            var view = await _store.GetAchievementViewAsync(_copy.Id, _lifetime.Token);
            if (_closed) return;
            _achievements = view.Achievements;
            _statusText.Text = !string.IsNullOrWhiteSpace(result.Status)
                ? result.Status
                : $"Synced · {_achievements.Count(a => a.IsUnlocked)} of {_achievements.Count} unlocked.";
            UpdateSummary();
            RenderRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) _statusText.Text = ex.Message; }
        finally
        {
            _syncing = false;
            if (!_closed) _syncButton.IsEnabled = true;
        }
    }

    private void UpdateSummary()
    {
        var total = _achievements.Count;
        var unlocked = _achievements.Count(a => a.IsUnlocked);
        var pct = total > 0 ? Math.Clamp(unlocked * 100.0 / total, 0, 100) : 0;
        _summaryCount.Text = total > 0 ? $"{unlocked} of {total} achievements unlocked" : "No achievements synced yet";
        _progressBar.Value = pct;
        _percentText.Text = total > 0 ? $"{Math.Round(pct)} % complete" : "";
    }

    private void RenderRows()
    {
        if (_closed) return;
        _rowsHost.Children.Clear();

        var filterIdx = _filterBox.SelectedIndex;
        var search = _searchBox.Text?.Trim() ?? "";
        var sortIdx = _sortBox.SelectedIndex;
        var showRarity = _globalStatsSwitch.IsChecked == true;

        IEnumerable<GameAchievement> seq = _achievements;
        if (filterIdx == 1) seq = seq.Where(a => a.IsUnlocked);
        else if (filterIdx == 2) seq = seq.Where(a => !a.IsUnlocked);

        if (!string.IsNullOrEmpty(search))
            seq = seq.Where(a => a.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || (!string.IsNullOrWhiteSpace(a.Description) && a.Description.Contains(search, StringComparison.CurrentCultureIgnoreCase)));

        seq = sortIdx switch
        {
            1 => seq.OrderBy(a => a.RarityPercent ?? 100.0).ThenByDescending(a => a.IsUnlocked),
            2 => seq.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
            3 => seq.OrderByDescending(a => a.UnlockedAtUtc ?? DateTimeOffset.MinValue).ThenByDescending(a => a.IsUnlocked),
            _ => seq.OrderByDescending(a => a.IsUnlocked).ThenBy(a => a.RarityPercent ?? 100.0)
        };

        var items = seq.ToArray();
        if (items.Length == 0)
        {
            var empty = new TextBlock { Text = "No achievements match the current filter.", Margin = new Thickness(0, 20), HorizontalAlignment = HorizontalAlignment.Center };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            _rowsHost.Children.Add(empty);
            return;
        }

        foreach (var ach in items)
            _rowsHost.Children.Add(BuildAchievementRow(ach, showRarity));
    }

    private Border BuildAchievementRow(GameAchievement ach, bool showRarity)
    {
        var iconImg = new Image { Stretch = Stretch.UniformToFill, Opacity = ach.IsUnlocked ? 1.0 : 0.4 };
        var fallback = new TextBlock
        {
            Text = ach.IsUnlocked ? "★" : "🔒",
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.6
        };
        var candidates = new List<string>();
        var url = ach.IconUrl;
        if (!string.IsNullOrWhiteSpace(url))
        {
            var cachedPath = _coreServices?.AchievementIcons.GetCachedPath(url);
            if (!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath)) candidates.Add(cachedPath);
            candidates.Add(url);
        }
        if (candidates.Count > 0)
            AvaloniaArtworkCache.LoadIntoImage(iconImg, candidates, 64, ok => fallback.IsVisible = !ok, _lifetime.Token);

        var iconBox = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Child = new Grid { Children = { fallback, iconImg } }
        };
        iconBox[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var desc = new TextBlock
        {
            Text = ach.Description ?? "",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        desc[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var middle = new StackPanel
        {
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = ach.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                desc
            }
        };

        var stateBlock = new TextBlock
        {
            Text = ach.IsUnlocked ? "Unlocked" : "Locked",
            FontSize = 12,
            FontWeight = ach.IsUnlocked ? FontWeight.SemiBold : FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        if (!ach.IsUnlocked)
            stateBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var dateBlock = new TextBlock
        {
            Text = ach.UnlockedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        dateBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var statusCol = new StackPanel
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { stateBlock, dateBlock }
        };

        var grid = new Grid
        {
            ColumnDefinitions = showRarity ? new ColumnDefinitions("58,*,165,68") : new ColumnDefinitions("58,*,165"),
            Children = { iconBox, middle, statusCol }
        };
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(statusCol, 2);

        if (showRarity)
        {
            var rarityText = new TextBlock
            {
                Text = ach.RarityPercent is { } r ? $"{r:0.0}%" : "—",
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            rarityText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            Grid.SetColumn(rarityText, 3);
            grid.Children.Add(rarityText);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(9, 10),
            Child = grid
        };
        border[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return border;
    }
}
