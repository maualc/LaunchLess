using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

internal static class SidebarCategoryOrder
{
    public static List<string>? Reorder(
        IReadOnlyList<string> currentKeys,
        string sourceKey,
        string targetKey,
        bool after)
    {
        if (string.Equals(sourceKey, targetKey, StringComparison.Ordinal)) return null;
        var keys = currentKeys.ToList();
        if (!keys.Contains(sourceKey) || !keys.Contains(targetKey)) return null;
        keys.Remove(sourceKey);
        keys.Insert(keys.IndexOf(targetKey) + (after ? 1 : 0), sourceKey);
        return keys.SequenceEqual(currentKeys, StringComparer.Ordinal) ? null : keys;
    }
}

public sealed partial class LibraryWindow
{
    private sealed class CoverCardSlot
    {
        public required LibraryEntry Entry { get; set; }
        public required Image CoverImage { get; init; }
        public required Control? Fallback { get; init; }
        public required int DecodeWidth { get; init; }
        public bool LoadStarted { get; set; }
        public bool Loaded { get; set; }
    }

    private bool _sidebarCollapsed;
    private bool _friendsExpanded;
    private bool _showingGameDetail;
    private bool _syncingHeaderCombos;
    private string _activeDesktopSection = "library";
    private Action? _activeEmbeddedCleanup;
    private bool _libraryHomeScrollHooked;
    private CancellationTokenSource? _coverGridLoadCts;
    private CancellationTokenSource? _sidebarLoadCts;
    private JustifiedCoverPanel? _activeCoverGridPanel;
    private readonly List<CoverCardSlot> _coverGridSlots = [];
    private readonly List<CoverCardSlot> _recentCoverSlots = [];
    private readonly List<CoverCardSlot> _sidebarCoverSlots = [];

    private bool UseEmbeddedDesktopSections => !Classes.Contains("console") && _activeConsoleShell is null;

    private static readonly (string Id, string Label)[] HeaderFilterOptions =
    [
        ("all", "All"),
        ("installed", "Installed"),
        ("linux-playable", "Playable on Linux"),
        ("favorites", "Favorites"),
        ("unplayed", "Unplayed"),
        ("recent", "Recently played"),
        ("emulated", "Emulation"),
        ("hidden", "Hidden")
    ];

    private void InitializeWindowsDesktopLayout()
    {
        _syncingHeaderCombos = true;
        try
        {
            if (this.FindControl<ComboBox>("LibraryFilterCombo") is { } filterCombo)
            {
                filterCombo.ItemsSource = HeaderFilterOptions.Select(o => o.Label).ToArray();
                filterCombo.SelectedIndex = 0;
            }
            if (this.FindControl<ComboBox>("LibraryCollectionCombo") is { } colCombo)
            {
                colCombo.ItemsSource = new[] { "All collections" };
                colCombo.SelectedIndex = 0;
            }
        }
        finally
        {
            _syncingHeaderCombos = false;
        }
        if (!_libraryHomeScrollHooked)
        {
            _libraryHomeScrollHooked = true;
            if (this.FindControl<ScrollViewer>("LibraryHomeScroll") is { } homeScroll)
            {
                homeScroll.ScrollChanged += (_, _) => EnsureVisibleLibraryCoversLoaded();
                homeScroll.SizeChanged += (_, _) => EnsureVisibleLibraryCoversLoaded();
            }
            if (this.FindControl<ScrollViewer>("SidebarGamesScroll") is { } sideScroll)
            {
                sideScroll.ScrollChanged += (_, _) => EnsureVisibleSidebarCoversLoaded();
                sideScroll.SizeChanged += (_, _) => EnsureVisibleSidebarCoversLoaded();
            }
        }
        SetLibraryHomeMode(true);
    }

    private void SetLibraryHomeMode(bool isHome)
    {
        ClearEmbeddedSection();
        _showingGameDetail = !isHome;
        if (this.FindControl<Grid>("LibraryHomePanel") is { } home)
            home.IsVisible = isHome;
        if (this.FindControl<Border>("GameDetailsCard") is { } detail)
            detail.IsVisible = !isHome;
        if (this.FindControl<Border>("EmbeddedSectionFrame") is { } embedded)
            embedded.IsVisible = false;
        SetActiveSidebarNav("library");
    }

    private void ClearEmbeddedSection()
    {
        var cleanup = _activeEmbeddedCleanup;
        _activeEmbeddedCleanup = null;
        if (this.FindControl<ContentControl>("EmbeddedSectionHost") is { } host)
            host.Content = null;
        if (this.FindControl<Border>("EmbeddedSectionFrame") is { } frame)
            frame.IsVisible = false;
        try { cleanup?.Invoke(); } catch { }
    }

    private void EmbedSectionWindow(string sectionKey, Window sourceWindow, Action? onActivate = null, Action? onCleanup = null)
    {
        CloseGameHoverPreview();
        CloseDesktopPopovers();
        ClearEmbeddedSection();

        var content = sourceWindow.Content as Control;
        sourceWindow.Content = null;

        _showingGameDetail = false;
        if (this.FindControl<Grid>("LibraryHomePanel") is { } home) home.IsVisible = false;
        if (this.FindControl<Border>("GameDetailsCard") is { } detail) detail.IsVisible = false;
        if (this.FindControl<ContentControl>("EmbeddedSectionHost") is { } host) host.Content = content;
        if (this.FindControl<Border>("EmbeddedSectionFrame") is { } frame) frame.IsVisible = true;

        _activeEmbeddedCleanup = onCleanup;
        SetActiveSidebarNav(sectionKey);
        onActivate?.Invoke();
    }

    private void SetActiveSidebarNav(string sectionKey)
    {
        _activeDesktopSection = sectionKey;
        (string ControlName, string Key)[] navButtons =
        [
            ("DesktopLibraryButton", "library"),
            ("EmulationManagerButton", "emulation"),
            ("OffersButton", "offers"),
            ("StorefrontsButton", "stores"),
            ("ConnectionsButton", "connections"),
            ("DownloadsButton", "downloads"),
            ("DesktopMoreButton", "more")
        ];
        foreach (var (name, key) in navButtons)
        {
            if (this.FindControl<Button>(name) is { } btn)
                btn.Classes.Set("active", string.Equals(sectionKey, key, StringComparison.Ordinal));
        }
    }

    private void OpenGameDetailView(LibraryEntry entry)
    {
        CloseGameHoverPreview();
        if (!_gamesView.Items.Contains(entry))
        {
            _activeFilter = null;
            _quickFilter = _sidebarFilter = "all";
            Control<TextBox>("SearchBox").Text = "";
            Control<Button>("FiltersButton").Content = Loc.T("UiFilters", "Filters");
            SyncHeaderCombosFromState();
            UpdateQuickFilterPillsUi();
            FilterGames();
        }
        _gamesView.SelectedItem = entry;
        UpdateSelection();
        SetLibraryHomeMode(false);
        RebuildSidebarGamesTree();
    }

    private void DesktopLibraryHomeClicked(object? sender, RoutedEventArgs e)
    {
        DisposeDesktopMediaVideo();
        CloseDesktopPopovers();
        SetLibraryHomeMode(true);
    }

    private async void OpenRepositoryClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_platform is not null)
                await _platform.OpenPathOrUriAsync(ProductIdentity.RepositoryUrl, _closing.Token);
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ProductIdentity.RepositoryUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private long? _friendDetailPersonId;

    private void CloseDesktopPopovers()
    {
        if (this.FindControl<Grid>("DesktopMoreOverlay") is { } more) more.IsVisible = false;
        if (this.FindControl<Grid>("AudioPopupOverlay") is { } audio) audio.IsVisible = false;
        if (this.FindControl<Grid>("FriendDetailPopupOverlay") is { } friend) friend.IsVisible = false;
        _friendDetailPersonId = null;
    }

    private void FriendDetailBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender && this.FindControl<Grid>("FriendDetailPopupOverlay") is { } overlay)
        {
            overlay.IsVisible = false;
            _friendDetailPersonId = null;
        }
    }

    private void DesktopMoreToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Grid>("AudioPopupOverlay") is { } audio) audio.IsVisible = false;
        if (this.FindControl<Grid>("DesktopMoreOverlay") is { } more)
            more.IsVisible = !more.IsVisible;
    }

    private void DesktopMoreBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender && this.FindControl<Grid>("DesktopMoreOverlay") is { } more)
            more.IsVisible = false;
    }

    private void AudioPopupToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Grid>("DesktopMoreOverlay") is { } more) more.IsVisible = false;
        if (this.FindControl<Grid>("AudioPopupOverlay") is { } audio)
        {
            audio.IsVisible = !audio.IsVisible;
            if (audio.IsVisible) OnDesktopMusicPopoverOpened();
        }
    }

    private void AudioPopupBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender && this.FindControl<Grid>("AudioPopupOverlay") is { } audio)
            audio.IsVisible = false;
    }

    private void MoreMenuActionClicked(object? sender, RoutedEventArgs e)
    {
        CloseDesktopPopovers();
        if (sender is not Button { Tag: string tag }) return;
        switch (tag)
        {
            case "Captures": CapturesClicked(sender, e); break;
            case "News": NewsClicked(sender, e); break;
            case "Browser": BrowserClicked(sender, e); break;
            case "Friends": FriendsClicked(sender, e); break;
            case "Activity": ActivityClicked(sender, e); break;
            case "SteamChat": SteamChatClicked(sender, e); break;
            case "YouTube": YouTubeClicked(sender, e); break;
            case "ImportRoms": ImportRomsClicked(sender, e); break;
            case "Metadata": MetadataSourcesClicked(sender, e); break;
            case "ExternalImport": ExternalImportClicked(sender, e); break;
            case "GameGroups": GameGroupsClicked(sender, e); break;
            case "Plugins": PluginsClicked(sender, e); break;
            case "Epic": EpicConnectionClicked(sender, e); break;
            case "GOG":
                if (sender is Button gog) { gog.Tag = "GOG"; StoreConnectionClicked(gog, e); }
                break;
            case "Amazon":
                if (sender is Button amz) { amz.Tag = "Amazon"; StoreConnectionClicked(amz, e); }
                break;
            case "SyncNow": SyncNowClicked(sender, e); break;
            case "QuickMenu": QuickMenuClicked(sender, e); break;
            case "Tray": MinimizeToTrayClicked(sender, e); break;
            case "Updates": UpdatesClicked(sender, e); break;
        }
    }

    private void ClearSearchClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<TextBox>("SearchBox") is { } box)
        {
            box.Text = "";
            box.Focus();
        }
    }

    private void QuickFiltersDrawerToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Border>("DesktopQuickFilterDrawer") is not { } drawer) return;
        drawer.IsVisible = !drawer.IsVisible;
        if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("QuickFiltersChevronPath") is { } chevron)
        {
            chevron.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            chevron.RenderTransform = new RotateTransform(drawer.IsVisible ? 180 : 0);
        }
    }

    private void LibraryFilterComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingHeaderCombos || _gamesView is null) return;
        if (sender is not ComboBox combo || combo.SelectedIndex < 0 || combo.SelectedIndex >= HeaderFilterOptions.Length) return;
        var (id, label) = HeaderFilterOptions[combo.SelectedIndex];
        _quickFilter = id;
        if (id == "all") _sidebarFilter = "all";
        if (this.FindControl<TextBlock>("LibrarySectionTitle") is { } sectionTitle)
            sectionTitle.Text = label;
        UpdateQuickFilterPillsUi();
        FilterGames();
    }

    private void LibraryCollectionComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingHeaderCombos || _gamesView is null) return;
        if (sender is not ComboBox combo || combo.SelectedIndex < 0) return;
        if (combo.SelectedIndex == 0)
        {
            if (_sidebarFilter.StartsWith("collection:", StringComparison.Ordinal))
                _sidebarFilter = "all";
        }
        else if (combo.SelectedIndex - 1 < _sidebarCollections.Count)
        {
            var col = _sidebarCollections[combo.SelectedIndex - 1];
            _sidebarFilter = "collection:" + col.Id;
        }
        FilterGames();
    }

    private void SyncHeaderCombosFromState()
    {
        _syncingHeaderCombos = true;
        try
        {
            if (this.FindControl<ComboBox>("LibraryFilterCombo") is { } filterCombo)
            {
                var idx = Array.FindIndex(HeaderFilterOptions, o => string.Equals(o.Id, _quickFilter, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    filterCombo.SelectedIndex = idx;
                    if (this.FindControl<TextBlock>("LibrarySectionTitle") is { } sectionTitle)
                        sectionTitle.Text = HeaderFilterOptions[idx].Label;
                }
            }
            if (this.FindControl<ComboBox>("LibraryCollectionCombo") is { } colCombo)
            {
                var items = new List<string> { "All collections" };
                foreach (var c in _sidebarCollections) items.Add(c.Name);
                colCombo.ItemsSource = items;
                var selIdx = 0;
                if (_sidebarFilter.StartsWith("collection:", StringComparison.Ordinal)
                    && long.TryParse(_sidebarFilter[11..], out var activeId))
                {
                    var found = _sidebarCollections.ToList().FindIndex(c => c.Id == activeId);
                    if (found >= 0) selIdx = found + 1;
                }
                colCombo.SelectedIndex = selIdx;
            }
        }
        finally
        {
            _syncingHeaderCombos = false;
        }
    }

    private void ViewGridToggleClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = LibraryViewMode.Grid;
        ApplyViewMode();
    }

    private void ViewListToggleClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = LibraryViewMode.List;
        ApplyViewMode();
    }

    private void ViewTableToggleClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = LibraryViewMode.Table;
        ApplyViewMode();
    }

    private void SyncViewToggleButtons()
    {
        if (this.FindControl<ToggleButton>("ViewGridToggle") is { } grid)
            grid.IsChecked = _viewMode == LibraryViewMode.Grid;
        if (this.FindControl<ToggleButton>("ViewListToggle") is { } list)
            list.IsChecked = _viewMode == LibraryViewMode.List;
        if (this.FindControl<ToggleButton>("ViewTableToggle") is { } table)
            table.IsChecked = _viewMode == LibraryViewMode.Table;
    }

    private void DesktopFriendsToggleClicked(object? sender, RoutedEventArgs e)
    {
        CloseFriendHoverPreview();
        _friendsExpanded = !_friendsExpanded;
        if (this.FindControl<Border>("DesktopFriendsPanel") is { } panel)
            panel.Width = _friendsExpanded ? 300 : 60;
        if (this.FindControl<Grid>("DesktopFriendsCollapsed") is { } collapsed)
            collapsed.IsVisible = !_friendsExpanded;
        if (this.FindControl<Grid>("DesktopFriendsExpanded") is { } expanded)
            expanded.IsVisible = _friendsExpanded;
        if (this.FindControl<Border>("FriendDetailPopupCard") is { } popupCard)
            popupCard.Margin = new Thickness(0, 0, _friendsExpanded ? 308 : 68, 0);
    }

    private void ApplySidebarCollapsedState()
    {
        if (this.FindControl<Border>("DesktopSidebar") is { } sidebar)
            sidebar.Width = _sidebarCollapsed ? 60 : 240;

        string[] labelNames =
        [
            "DesktopLibraryLabel",
            "DesktopEmulationLabel",
            "DesktopOffersLabel",
            "DesktopStoresLabel",
            "DesktopConnectionsLabel",
            "DesktopConsoleLabel",
            "DesktopMoreLabel",
            "DesktopSidebarToggleLabel",
            "DesktopAddGameLabel"
        ];
        foreach (var name in labelNames)
        {
            if (this.FindControl<TextBlock>(name) is { } tb)
                tb.IsVisible = !_sidebarCollapsed;
        }
        if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("DesktopMoreChevron") is { } moreChev)
            moreChev.IsVisible = !_sidebarCollapsed;
        if (this.FindControl<Grid>("DesktopSidebarAllGamesPanel") is { } gamesPanel)
            gamesPanel.IsVisible = !_sidebarCollapsed;
        if (this.FindControl<Border>("DesktopSidebarActionSeparator") is { } sep)
            sep.IsVisible = !_sidebarCollapsed;
        if (this.FindControl<Button>("AddButton") is { } addBtn)
            addBtn.IsVisible = !_sidebarCollapsed;
        if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("DesktopSidebarToggleIcon") is { } toggleIcon)
        {
            toggleIcon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            toggleIcon.RenderTransform = new RotateTransform(_sidebarCollapsed ? 180 : 0);
        }
    }

    private void RebuildRecentlyPlayedShelf()
    {
        var section = this.FindControl<StackPanel>("RecentlyPlayedSection");
        var strip = this.FindControl<StackPanel>("RecentlyPlayedStrip");
        if (section is null || strip is null) return;

        var search = this.FindControl<TextBox>("SearchBox")?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(search) || _quickFilter != "all" || _sidebarFilter != "all")
        {
            section.IsVisible = false;
            return;
        }

        var recent = _entries
            .Where(e => e.Game?.LastPlayedAtUtc is not null || (e.Game?.PlaytimeSeconds ?? 0) > 0)
            .OrderByDescending(e => e.Game?.LastPlayedAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(e => e.Game?.PlaytimeSeconds ?? 0)
            .Take(8)
            .ToArray();

        strip.Children.Clear();
        _recentCoverSlots.Clear();
        if (recent.Length == 0)
        {
            section.IsVisible = false;
            return;
        }

        foreach (var entry in recent)
        {
            strip.Children.Add(BuildWindowsCoverCard(entry, 154, 231, deferLoad: false, _closing.Token, out var slot));
            _recentCoverSlots.Add(slot);
        }
        section.IsVisible = true;
    }

    private Control BuildWindowsCoverCard(
        LibraryEntry entry,
        double width,
        double coverHeight,
        bool deferLoad,
        CancellationToken loadToken,
        out CoverCardSlot slot)
    {
        var active = AvaloniaAppearanceService.Current;
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush", "#282828");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush", "#E6E6E6");
        var accentTextBrush = AvaloniaAppearanceService.Brush(active, "AccentTextBrush", "#101010");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#B3B3B3");

        var root = new StackPanel
        {
            Spacing = 0,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        if (!double.IsNaN(width))
            root.Width = width;
        else
            root.HorizontalAlignment = HorizontalAlignment.Stretch;

        var coverGrid = new Grid();
        var initials = entry.Game?.Initials ?? BuildInitials(entry.Title);

        // Fallback monogram (matches WPF CoverCard)
        var fallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12),
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = initials,
                    FontSize = 30,
                    FontWeight = FontWeight.Light,
                    Foreground = accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Text = entry.Title,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    MaxLines = 3,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };
        coverGrid.Children.Add(fallback);

        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        coverGrid.Children.Add(coverImg);
        var createdSlot = new CoverCardSlot
        {
            Entry = entry,
            CoverImage = coverImg,
            Fallback = fallback,
            DecodeWidth = AvaloniaArtworkCache.LibraryCoverDecodeWidth
        };
        slot = createdSlot;

        var coverCandidates = AvaloniaArtworkCache.GetCoverCandidates(entry.Game, entry.SteamAppId);
        if (coverCandidates.Count > 0)
        {
            if (AvaloniaArtworkCache.TryGetCachedBitmap(coverCandidates, createdSlot.DecodeWidth, out var cached) && cached is not null)
            {
                coverImg.Source = cached;
                fallback.IsVisible = false;
                createdSlot.LoadStarted = true;
                createdSlot.Loaded = true;
            }
            else if (!deferLoad)
            {
                createdSlot.LoadStarted = true;
                AvaloniaArtworkCache.LoadIntoImage(coverImg, coverCandidates, createdSlot.DecodeWidth, loaded =>
                {
                    if (loaded)
                    {
                        createdSlot.Loaded = true;
                        fallback.IsVisible = false;
                    }
                }, loadToken);
            }
        }

        // Installed badge (top-left, AccentBrush)
        if (entry.CanPlay || entry.Game?.IsInstalled == true)
        {
            coverGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                Background = accentBrush,
                Padding = new Thickness(5, 3),
                Child = new TextBlock
                {
                    Text = Loc.T("UiInstalled", "Installed"),
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = accentTextBrush
                }
            });
        }

        // Favorite bottom bar (matches WPF #DA151515)
        if (entry.Game?.IsFavorite == true)
        {
            coverGrid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(Color.Parse("#DA151515")),
                Padding = new Thickness(8, 4),
                Child = new TextBlock
                {
                    Text = Loc.T("UiFavorite", "Favorite"),
                    Foreground = new SolidColorBrush(Color.Parse("#F2F2F2")),
                    FontSize = 11
                }
            });
        }

        var isCardSelected = entry.GameId is { } cGid && _selectedGameIds.Contains(cGid);
        var lineBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "LineBrush");
        var coverBorder = new Border
        {
            Height = coverHeight,
            Background = raisedBrush,
            BorderBrush = isCardSelected ? accentBrush : lineBrush,
            BorderThickness = new Thickness(isCardSelected ? 2 : 0),
            CornerRadius = new CornerRadius(2),
            ClipToBounds = true,
            Child = coverGrid
        };
        if (entry.GameId is { } gridGid && double.IsNaN(width))
            _gridCardBorders[gridGid] = coverBorder;
        if (!double.IsNaN(width))
            coverBorder.Width = width;
        else
            coverBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        root.Children.Add(coverBorder);

        var metaPanel = new StackPanel
        {
            Margin = new Thickness(0, 8, 0, 0),
            Spacing = 2
        };
        metaPanel.Children.Add(new TextBlock
        {
            Text = entry.Title,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var metadataRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2, 0, 0) };
        metadataRow.Children.Add(StorefrontIconView.CreateStoreStrip(entry.StoreIds, iconSize: 14, tint: mutedBrush, spacing: 5));
        var playtime = new TextBlock
        {
            Text = entry.PlaytimeLabel,
            Foreground = mutedBrush,
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(playtime, 1);
        metadataRow.Children.Add(playtime);
        metaPanel.Children.Add(metadataRow);
        root.Children.Add(metaPanel);

        var captured = entry;
        root.PointerEntered += (_, _) => OnGameCoverPointerEntered(root, captured);
        root.PointerExited += (_, _) => OnGameCoverPointerExited(root);
        root.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(root).Properties.IsLeftButtonPressed)
            {
                if (HandleMultiSelectClick(captured, args.KeyModifiers))
                {
                    args.Handled = true;
                    return;
                }
                if (args.ClickCount >= 2)
                {
                    _gamesView.SelectedItem = captured;
                    UpdateSelection();
                    PlayGame();
                }
                else
                {
                    OpenGameDetailView(captured);
                }
            }
        };
        root.ContextRequested += (_, args) =>
        {
            _gamesView.SelectedItem = captured;
            UpdateSelection();
            OpenContextMenuForEntry(root, captured);
            args.Handled = true;
        };

        return root;
    }

    private async void CreateSidebarCategoryClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        try
        {
            var dialog = new CreateCategoryWindow(session.Store);
            if (await ShowOwnedDialogAsync<bool>(dialog) && !_closed)
            {
                await RefreshLibraryAsync();
                await RefreshSidebarFacetsAsync();
            }
        }
        catch (Exception ex)
        {
            if (!_closed) RecordError("Create category", ex);
        }
    }

    private sealed record SidebarCategorySlot(string Key, StackPanel Section, Border HeaderBorder);

    private readonly List<SidebarCategorySlot> _sidebarCategorySlots = [];
    private List<string> _sidebarCategoryOrder = [];
    private bool _sidebarCategoryOrderLoaded;
    private bool _savingSidebarCategoryOrder;
    private string? _categoryDragSourceKey;
    private Border? _categoryDragSourceBorder;
    private Point _categoryDragStart;
    private bool _categoryDragActive;
    private bool _suppressCategoryHeaderClick;
    private string? _categoryDropTargetKey;
    private bool _categoryDropAfter;
    private Border? _categoryDropTargetBorder;

    private void LoadSidebarCategoryOrder(string? value)
    {
        if (_sidebarCategoryOrderLoaded) return;
        _sidebarCategoryOrderLoaded = true;
        try { _sidebarCategoryOrder = JsonSerializer.Deserialize<List<string>>(value ?? "[]") ?? []; }
        catch (JsonException) { _sidebarCategoryOrder = []; }
    }

    internal async Task MoveSidebarCategoryAsync(string sourceKey, string targetKey, bool after)
    {
        if (_savingSidebarCategoryOrder || _closed || _session is not { } session) return;
        var currentKeys = _sidebarCategorySlots.Select(slot => slot.Key).ToList();
        var updated = SidebarCategoryOrder.Reorder(currentKeys, sourceKey, targetKey, after);
        if (updated is null) return;

        _savingSidebarCategoryOrder = true;
        try
        {
            await session.Store.SetPreferenceAsync("library.sidebarOrder", JsonSerializer.Serialize(updated), _closing.Token);
            if (_closed) return;
            _sidebarCategoryOrder = updated;
            RebuildSidebarGamesTree();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            if (!_closed) RecordError("Reorder category", ex);
        }
        finally
        {
            _savingSidebarCategoryOrder = false;
        }
    }

    private void CancelSidebarCategoryDrag()
    {
        if (_categoryDragSourceBorder is { } sourceBorder)
        {
            sourceBorder.Opacity = 1;
            sourceBorder.Cursor = null;
        }
        ClearSidebarCategoryDropIndicator();
        _categoryDragSourceKey = null;
        _categoryDragSourceBorder = null;
        _categoryDragActive = false;
        _categoryDropTargetKey = null;
        _categoryDropAfter = false;
    }

    private void ClearSidebarCategoryDropIndicator()
    {
        if (_categoryDropTargetBorder is { } targetBorder)
        {
            targetBorder.BorderBrush = Brushes.Transparent;
            targetBorder.BorderThickness = new Thickness(0, 1, 0, 1);
            _categoryDropTargetBorder = null;
        }
    }

    private void UpdateSidebarCategoryDropTarget(double pointerY)
    {
        ClearSidebarCategoryDropIndicator();
        _categoryDropTargetKey = null;
        _categoryDropAfter = false;

        if (_sidebarCategorySlots.Count == 0 || _categoryDragSourceKey is null) return;

        SidebarCategorySlot? target = null;
        var after = false;

        if (pointerY < _sidebarCategorySlots[0].Section.Bounds.Top)
        {
            target = _sidebarCategorySlots[0];
            after = false;
        }
        else if (pointerY > _sidebarCategorySlots[^1].Section.Bounds.Bottom)
        {
            target = _sidebarCategorySlots[^1];
            after = true;
        }
        else
        {
            for (var i = 0; i < _sidebarCategorySlots.Count; i++)
            {
                var slot = _sidebarCategorySlots[i];
                var sectionTop = slot.Section.Bounds.Top;
                var sectionBottom = slot.Section.Bounds.Bottom;
                var nextTop = i + 1 < _sidebarCategorySlots.Count
                    ? _sidebarCategorySlots[i + 1].Section.Bounds.Top
                    : double.PositiveInfinity;

                if (pointerY >= sectionTop && pointerY < nextTop)
                {
                    target = slot;
                    var headerTop = sectionTop + slot.HeaderBorder.Bounds.Top;
                    var headerHeight = slot.HeaderBorder.Bounds.Height;
                    after = pointerY <= headerTop + headerHeight
                        ? pointerY >= headerTop + headerHeight / 2.0
                        : true;
                    break;
                }
            }
        }

        if (target is null || string.Equals(target.Key, _categoryDragSourceKey, StringComparison.Ordinal)) return;

        _categoryDropTargetKey = target.Key;
        _categoryDropAfter = after;
        _categoryDropTargetBorder = target.HeaderBorder;
        target.HeaderBorder.BorderBrush = AvaloniaAppearanceService.Brush(
            AvaloniaAppearanceService.Current, "AccentBrush", "#E6E6E6");
        target.HeaderBorder.BorderThickness = new Thickness(0, after ? 0 : 2, 0, after ? 2 : 0);
    }

    private void RebuildSidebarGamesTree()
    {
        if (this.FindControl<StackPanel>("SidebarGamesHost") is not { } host) return;
        CancelSidebarCategoryDrag();
        _sidebarLoadCts?.Cancel();
        _sidebarLoadCts?.Dispose();
        _sidebarLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _sidebarCoverSlots.Clear();
        _sidebarCategorySlots.Clear();
        host.Children.Clear();

        var favorites = _entries.Where(e => e.Game?.IsFavorite == true)
            .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var allSorted = _entries
            .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var categories = new List<(string Key, string Name, LibraryEntry[] Items, SidebarCollection? Collection)>();
        if (favorites.Length > 0)
            categories.Add(("favorites", Loc.T("UiFavorites", "Favorites"), favorites, null));

        categories.Add(("all", Loc.T("UiAll", "All"), allSorted, null));

        foreach (var col in _sidebarCollections)
        {
            var memberIds = _collectionsById.TryGetValue(col.Id, out var ids)
                ? ids
                : col.GameIds.ToHashSet();
            var colEntries = _entries
                .Where(e => e.GameId is { } gid && memberIds.Contains(gid))
                .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            categories.Add(($"collection:{col.Id}", col.Name, colEntries, col));
        }

        var ordered = categories
            .OrderBy(cat => _sidebarCategoryOrder.IndexOf(cat.Key) is var index && index >= 0 ? index : int.MaxValue);

        foreach (var cat in ordered)
            host.Children.Add(BuildSidebarCategoryExpander(cat.Key, cat.Name, cat.Items, true, cat.Collection));

        EnsureVisibleSidebarCoversLoaded();
        Dispatcher.UIThread.Post(EnsureVisibleSidebarCoversLoaded, DispatcherPriority.Loaded);
    }

    private readonly HashSet<string> _collapsedSidebarCategories = new(StringComparer.Ordinal);

    private Control BuildSidebarCategoryExpander(
        string categoryKey,
        string name,
        LibraryEntry[] items,
        bool isExpanded,
        SidebarCollection? customCollection = null)
    {
        var active = AvaloniaAppearanceService.Current;
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#B3B3B3");
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush", "#282828");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush", "#E6E6E6");
        var selectedKey = _showingGameDetail ? (_gamesView.SelectedItem as LibraryEntry)?.Key : null;
        var expanded = isExpanded && !_collapsedSidebarCategories.Contains(categoryKey);

        // Flat WPF-matching category header: left chevron (17px) + SemiBold name + right-aligned count, no box border
        var chevron = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L4,4 L0,8"),
            Stroke = mutedBrush,
            StrokeThickness = 1.5,
            Width = 5,
            Height = 9,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = new RotateTransform(expanded ? 90 : 0)
        };

        var headerDock = new DockPanel { LastChildFill = true };
        var count = new TextBlock
        {
            Text = items.Length.ToString(),
            Foreground = mutedBrush,
            FontSize = 12,
            Margin = new Thickness(10, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(count, Dock.Right);
        headerDock.Children.Add(count);
        headerDock.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = textBrush,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("17,*"),
            Children =
            {
                chevron,
                WithColumn(headerDock, 1)
            }
        };

        var headerBtn = new Button
        {
            Classes = { "nav" },
            MinHeight = 30,
            Padding = new Thickness(5, 4),
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = headerGrid
        };

        var headerBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 1),
            BorderBrush = Brushes.Transparent,
            Margin = new Thickness(0, 6, 0, 2),
            Child = headerBtn
        };

        if (customCollection is { } col)
        {
            headerBtn.ContextRequested += (_, args) =>
            {
                OpenSidebarCategoryContextMenu(headerBtn, col);
                args.Handled = true;
            };
        }

        headerBorder.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(headerBorder).Properties.IsLeftButtonPressed) return;
            if (this.FindControl<StackPanel>("SidebarGamesHost") is not { } host) return;
            _categoryDragSourceKey = categoryKey;
            _categoryDragSourceBorder = headerBorder;
            _categoryDragStart = args.GetPosition(host);
            _categoryDragActive = false;
            _suppressCategoryHeaderClick = false;
        }, RoutingStrategies.Tunnel);

        headerBorder.AddHandler(InputElement.PointerMovedEvent, (_, args) =>
        {
            if (!string.Equals(_categoryDragSourceKey, categoryKey, StringComparison.Ordinal)
                || !ReferenceEquals(_categoryDragSourceBorder, headerBorder))
                return;
            if (this.FindControl<StackPanel>("SidebarGamesHost") is not { } host) return;
            if (!args.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
            {
                CancelSidebarCategoryDrag();
                return;
            }

            var pos = args.GetPosition(host);
            if (!_categoryDragActive)
            {
                var delta = pos - _categoryDragStart;
                if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
                _categoryDragActive = true;
                _suppressCategoryHeaderClick = true;
                headerBorder.Opacity = 0.55;
                headerBorder.Cursor = new Cursor(StandardCursorType.DragMove);
                args.Pointer.Capture(headerBorder);
            }

            args.Handled = true;
            if (this.FindControl<ScrollViewer>("SidebarGamesScroll") is { } scroll)
            {
                var scrollPos = args.GetPosition(scroll);
                var maxOffset = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                if (scrollPos.Y < 24 && scroll.Offset.Y > 0)
                    scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y - 14));
                else if (scrollPos.Y > scroll.Bounds.Height - 24 && scroll.Offset.Y < maxOffset)
                    scroll.Offset = new Vector(scroll.Offset.X, Math.Min(maxOffset, scroll.Offset.Y + 14));
            }
            UpdateSidebarCategoryDropTarget(args.GetPosition(host).Y);
        }, RoutingStrategies.Tunnel);

        headerBorder.AddHandler(InputElement.PointerReleasedEvent, (_, args) =>
        {
            if (!string.Equals(_categoryDragSourceKey, categoryKey, StringComparison.Ordinal)
                || !ReferenceEquals(_categoryDragSourceBorder, headerBorder))
                return;

            if (_categoryDragActive)
            {
                var sourceKey = _categoryDragSourceKey;
                var targetKey = _categoryDropTargetKey;
                var after = _categoryDropAfter;
                CancelSidebarCategoryDrag();
                args.Pointer.Capture(null);
                args.Handled = true;
                Dispatcher.UIThread.Post(() => _suppressCategoryHeaderClick = false);
                if (sourceKey is not null && targetKey is not null
                    && !string.Equals(sourceKey, targetKey, StringComparison.Ordinal))
                {
                    _ = MoveSidebarCategoryAsync(sourceKey, targetKey, after);
                }
            }
            else
            {
                _categoryDragSourceKey = null;
                _categoryDragSourceBorder = null;
            }
        }, RoutingStrategies.Tunnel);

        headerBorder.PointerCaptureLost += (_, _) =>
        {
            if (_categoryDragActive && ReferenceEquals(_categoryDragSourceBorder, headerBorder))
            {
                CancelSidebarCategoryDrag();
                Dispatcher.UIThread.Post(() => _suppressCategoryHeaderClick = false);
            }
        };

        var list = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(0, 0, 0, 4),
            IsVisible = expanded
        };

        headerBtn.Click += (_, _) =>
        {
            if (_suppressCategoryHeaderClick)
            {
                _suppressCategoryHeaderClick = false;
                return;
            }
            var nowExpanded = !list.IsVisible;
            list.IsVisible = nowExpanded;
            chevron.RenderTransform = new RotateTransform(nowExpanded ? 90 : 0);
            if (nowExpanded) _collapsedSidebarCategories.Remove(categoryKey);
            else _collapsedSidebarCategories.Add(categoryKey);
        };

        foreach (var entry in items.Take(250))
        {
            var captured = entry;
            var thumbGrid = new Grid();
            thumbGrid.Children.Add(new TextBlock
            {
                Text = entry.Game?.Initials ?? BuildInitials(entry.Title),
                FontSize = 8,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            var thumbImg = new Image { Stretch = Stretch.UniformToFill };
            thumbGrid.Children.Add(thumbImg);
            var sidebarSlot = new CoverCardSlot
            {
                Entry = entry,
                CoverImage = thumbImg,
                Fallback = null,
                DecodeWidth = 64
            };
            _sidebarCoverSlots.Add(sidebarSlot);
            var thumbCandidates = AvaloniaArtworkCache.GetCoverCandidates(entry.Game, entry.SteamAppId);
            if (thumbCandidates.Count > 0
                && AvaloniaArtworkCache.TryGetCachedBitmap(thumbCandidates, 64, out var cachedThumb)
                && cachedThumb is not null)
            {
                thumbImg.Source = cachedThumb;
                sidebarSlot.LoadStarted = true;
                sidebarSlot.Loaded = true;
            }

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("31,*"),
                Children =
                {
                    new Border
                    {
                        Width = 24,
                        Height = 34,
                        Background = raisedBrush,
                        CornerRadius = new CornerRadius(2),
                        ClipToBounds = true,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = thumbGrid
                    },
                    WithColumn(new TextBlock
                    {
                        Text = entry.Title,
                        Foreground = textBrush,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(5, 0, 6, 0),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }, 1)
                }
            };

            var btn = new Button
            {
                Classes = { "sidebar-game" },
                Content = rowGrid
            };
            if (selectedKey == captured.Key) btn.Classes.Add("selected");
            btn.Click += (_, _) => OpenGameDetailView(captured);
            btn.ContextRequested += (_, args) =>
            {
                _gamesView.SelectedItem = captured;
                UpdateSelection();
                OpenContextMenuForEntry(btn, captured);
                args.Handled = true;
            };
            list.Children.Add(btn);
        }

        var section = new StackPanel
        {
            Spacing = 0,
            Children = { headerBorder, list }
        };
        _sidebarCategorySlots.Add(new SidebarCategorySlot(categoryKey, section, headerBorder));
        return section;
    }

    private void OpenSidebarCategoryContextMenu(Control anchor, SidebarCollection collection)
    {
        if (_session is not { } session || _closed) return;

        var renameItem = new MenuItem
        {
            Header = Loc.T("UiRenameCategory", "Rename category")
        };
        renameItem.Click += async (_, _) =>
        {
            if (_closed) return;
            try
            {
                var current = (await session.Store.GetSidebarCollectionsAsync(_closing.Token))
                    .FirstOrDefault(c => c.Id == collection.Id);
                if (current is null || _closed) return;
                var dialog = new CreateCategoryWindow(session.Store, current);
                if (await ShowOwnedDialogAsync<bool>(dialog) && !_closed)
                {
                    await RefreshLibraryAsync();
                    await RefreshSidebarFacetsAsync();
                }
            }
            catch (Exception ex)
            {
                if (!_closed) RecordError("Rename category", ex);
            }
        };

        var deleteItem = new MenuItem
        {
            Header = Loc.T("UiDeleteCategory", "Delete category")
        };
        deleteItem.Click += async (_, _) =>
        {
            if (_closed) return;
            try
            {
                var current = (await session.Store.GetSidebarCollectionsAsync(_closing.Token))
                    .FirstOrDefault(c => c.Id == collection.Id);
                if (current is null || _closed) return;
                var confirmed = await ConfirmDialog.ShowAsync(
                    this,
                    Loc.T("UiDeleteCategory", "Delete category"),
                    $"Delete category \"{current.Name}\"? Games in this category will remain in your library.",
                    Loc.T("UiDelete", "Delete"),
                    Loc.T("UiCancel", "Cancel"),
                    isDestructive: true);
                if (!confirmed || _closed) return;
                await session.Store.DeleteCollectionAsync(current.Id, _closing.Token);
                if (string.Equals(_sidebarFilter, $"collection:{current.Id}", StringComparison.Ordinal))
                    _sidebarFilter = "all";
                await RefreshLibraryAsync();
                await RefreshSidebarFacetsAsync();
            }
            catch (Exception ex)
            {
                if (!_closed) RecordError("Delete category", ex);
            }
        };

        var menu = new ContextMenu
        {
            ItemsSource = new object[] { renameItem, deleteItem }
        };
        menu.Open(anchor);
    }

    private async Task LoadInlineGameAchievementsAsync(LibraryEntry entry, CancellationToken ct)
    {
        var section = this.FindControl<Border>("AchievementsSection");
        var summaryText = this.FindControl<TextBlock>("GameAchievementsSummaryText");
        var progressBar = this.FindControl<ProgressBar>("GameAchievementsProgressBar");
        var host = this.FindControl<WrapPanel>("GameAchievementsHost");
        if (section is null || summaryText is null || progressBar is null || host is null) return;

        if (_session is not { } session || entry.Game is not { } game)
        {
            section.IsVisible = false;
            return;
        }

        var copies = game.SourceCopies.Where(c => !c.IsRetired && c.Id > 0).ToArray();
        if (copies.Length == 0)
        {
            section.IsVisible = false;
            return;
        }

        section.IsVisible = true;
        summaryText.Text = "Loading…";
        progressBar.Value = 0;
        host.Children.Clear();

        try
        {
            var all = new List<GameAchievement>();
            foreach (var copy in copies)
            {
                var view = await session.Store.GetAchievementViewAsync(copy.Id, ct);
                if (view.Achievements.Count > 0)
                    all.AddRange(view.Achievements);
            }
            if (ct.IsCancellationRequested || _closed) return;

            var total = all.Count;
            var unlocked = all.Count(a => a.IsUnlocked);
            var pct = total > 0 ? Math.Clamp(unlocked * 100.0 / total, 0, 100) : 0;

            var palette = AvaloniaAppearanceService.Current;
            var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
            var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
            var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
            var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
            var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");

            summaryText.Text = total > 0
                ? $"{unlocked} / {total} unlocked ({pct:0}%)"
                : "No achievements synced yet. Click Sync to fetch.";
            progressBar.Value = pct;
            host.Children.Clear();

            foreach (var ach in all.OrderByDescending(a => a.IsUnlocked).ThenBy(a => a.RarityPercent ?? 100.0).Take(12))
            {
                var iconGrid = new Grid();
                var fallback = new TextBlock
                {
                    Text = ach.IsUnlocked ? "🏆" : "🔒",
                    FontSize = 18,
                    Foreground = ach.IsUnlocked ? accentBrush : mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var img = new Image { Stretch = Stretch.UniformToFill, Opacity = ach.IsUnlocked ? 1.0 : 0.45 };
                iconGrid.Children.Add(fallback);
                iconGrid.Children.Add(img);

                var iconCandidates = new List<string>();
                var url = ach.IconUrl;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    var cached = _coreServices?.AchievementIcons.GetCachedPath(url);
                    if (!string.IsNullOrWhiteSpace(cached)) iconCandidates.Add(cached);
                    iconCandidates.Add(url);
                }
                if (iconCandidates.Count > 0)
                {
                    AvaloniaArtworkCache.LoadIntoImage(img, iconCandidates, 64, loaded =>
                    {
                        if (loaded) fallback.IsVisible = false;
                    }, ct);
                }

                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    ColumnSpacing = 10,
                    Children =
                    {
                        new Border
                        {
                            Width = 42,
                            Height = 42,
                            CornerRadius = new CornerRadius(3),
                            ClipToBounds = true,
                            Background = raisedBrush,
                            BorderBrush = lineBrush,
                            BorderThickness = new Thickness(1),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = iconGrid
                        },
                        WithColumn(new StackPanel
                        {
                            Spacing = 2,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = ach.Name, FontSize = 12.5, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                new TextBlock
                                {
                                    Text = string.Join(" · ", new[] { ach.IsUnlocked ? "Unlocked" : "Locked", ach.RarityPercent is { } r ? $"{r:0.#}%" : null, ach.UnlockedAtLabel }.Where(s => !string.IsNullOrWhiteSpace(s))),
                                    FontSize = 11,
                                    Foreground = ach.IsUnlocked ? accentBrush : mutedBrush,
                                    TextTrimming = TextTrimming.CharacterEllipsis
                                },
                                new TextBlock { Text = ach.Description ?? "", FontSize = 11, Foreground = mutedBrush, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis }
                            }
                        }, 1)
                    }
                };

                host.Children.Add(new Border
                {
                    Width = 310,
                    Background = raisedBrush,
                    BorderBrush = lineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 8),
                    Child = row
                });
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async void SyncGameAchievementsClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices is null || _gamesView.SelectedItem is not LibraryEntry { Game: { } game } entry) return;
        var primaryCopy = _selectedDetailCopy is { IsRetired: false, Id: > 0 } sel && _coreServices.AchievementSync.IsProviderAvailable(sel.Store)
            ? sel
            : game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0 && _coreServices.AchievementSync.IsProviderAvailable(c.Store))
                ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0);
        if (primaryCopy is null) return;
        var btn = this.FindControl<Button>("SyncGameAchievementsButton");
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            await _coreServices.AchievementSync.SyncAsync(primaryCopy, _closing.Token, forceRefresh: true);
            await LoadWindowsParityAchievementsCardAsync(entry, primaryCopy, _closing.Token);
        }
        catch (Exception ex)
        {
            ShowToast($"Achievement sync warning: {ex.Message}");
        }
        finally
        {
            if (btn is not null) btn.IsEnabled = true;
        }
    }

    private DispatcherTimer? _friendsRailDebounceTimer;
    private string? _lastFriendsRailSignature;

    private void OnDesktopFriendsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _friendsRailDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _friendsRailDebounceTimer.Stop();
            _friendsRailDebounceTimer.Tick -= OnFriendsRailDebounceTick;
            _friendsRailDebounceTimer.Tick += OnFriendsRailDebounceTick;
            _friendsRailDebounceTimer.Start();
        });
    }

    private void OnFriendsRailDebounceTick(object? sender, EventArgs e)
    {
        _friendsRailDebounceTimer?.Stop();
        if (!_closed) RefreshDesktopFriendsRail();
    }

    private void DesktopFriendsRefreshClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices is { } core)
            _ = core.Friends.RefreshAsync(lists: true);
    }

    private void DesktopFriendsSearchChanged(object? sender, TextChangedEventArgs e) => RefreshDesktopFriendsRail(force: true);

    private void RefreshDesktopFriendsRail(bool force = false)
    {
        if (_closed) return;
        var core = _coreServices;
        var collapsedList = this.FindControl<StackPanel>("DesktopFriendsCollapsedList");
        var expandedList = this.FindControl<StackPanel>("DesktopFriendsExpandedList");
        var onlineBadge = this.FindControl<Border>("FriendsOnlineBadge");
        var onlineCountText = this.FindControl<TextBlock>("FriendsOnlineCountText");
        var summaryText = this.FindControl<TextBlock>("FriendsSummaryText");
        if (collapsedList is null || expandedList is null) return;

        var allFriends = core?.Friends.Friends.ToArray() ?? [];
        if (allFriends.Length == 0 && core?.Friends.IsRefreshing == true && collapsedList.Children.Count > 0)
            return;
        var query = this.FindControl<TextBox>("DesktopFriendsSearchBox")?.Text?.Trim() ?? "";

        var sigBuilder = new System.Text.StringBuilder(allFriends.Length * 48 + 32);
        sigBuilder.Append(query).Append('|').Append(allFriends.Length);
        foreach (var f in allFriends)
        {
            sigBuilder.Append(';').Append(f.PersonId).Append('|').Append(f.Name).Append('|')
                .Append((int)f.Availability).Append('|').Append(f.GameTitle ?? "").Append('|')
                .Append(f.AvatarPath ?? "");
        }
        var signature = sigBuilder.ToString();
        if (!force && string.Equals(signature, _lastFriendsRailSignature, StringComparison.Ordinal))
            return;
        _lastFriendsRailSignature = signature;

        var playing = allFriends.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing).ToArray();
        var online = allFriends.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Online
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Away
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Busy).ToArray();
        var offline = allFriends.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Unknown).ToArray();
        var activeCount = playing.Length + online.Length;

        if (onlineBadge is not null && onlineCountText is not null)
        {
            onlineBadge.IsVisible = activeCount > 0;
            onlineCountText.Text = activeCount > 99 ? "99+" : activeCount.ToString();
        }
        if (summaryText is not null)
        {
            summaryText.Text = allFriends.Length == 0
                ? "Connect accounts to see friends"
                : playing.Length > 0
                    ? $"{playing.Length} playing · {activeCount} online"
                    : $"{activeCount} online · {allFriends.Length} friends";
        }

        // Populate collapsed avatar rail (48x48 clickable buttons with 36x36 circular avatars).
        // Matches Windows: playing & online/away first, followed by offline friends so the rail fills naturally.
        collapsedList.Children.Clear();
        var active = AvaloniaAppearanceService.Current;
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush", "#454545");
        var sidebarBrush = AvaloniaAppearanceService.Brush(active, "SidebarBrush", "#151515");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush", "#E6E6E6");

        foreach (var friend in playing.Concat(online).Concat(offline))
        {
            var captured = friend;
            var isOffline = friend.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline
                or LaunchLess.Desktop.Models.Friends.FriendAvailability.Unknown;
            var avatar = BuildFriendAvatarControl(friend, size: 36, dotSize: 12, raisedBrush, lineBrush, sidebarBrush, accentBrush);
            var btn = new Button
            {
                Width = 48,
                Height = 48,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Opacity = isOffline ? 0.62 : 1.0,
                Content = avatar
            };
            btn.PointerEntered += (_, _) => OnCollapsedFriendPointerEntered(btn, captured);
            btn.PointerExited += (_, _) => OnCollapsedFriendPointerExited(btn);
            btn.Click += (_, _) =>
            {
                CloseFriendHoverPreview();
                OpenFriendDetailPopup(captured, btn);
            };
            collapsedList.Children.Add(btn);
        }

        // Populate expanded friend rows with Windows collapsible Expander sections
        expandedList.Children.Clear();
        var filtered = allFriends
            .Where(f => string.IsNullOrEmpty(query)
                || f.Matches(query)
                || (!string.IsNullOrWhiteSpace(f.GameTitle) && f.GameTitle.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (filtered.Length == 0)
        {
            var emptyStack = new StackPanel
            {
                Margin = new Thickness(14, 18, 14, 0),
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = allFriends.Length == 0 ? "No friends connected yet" : "No matching friends",
                        FontSize = 14,
                        FontWeight = FontWeight.SemiBold
                    },
                    new TextBlock
                    {
                        Text = allFriends.Length == 0
                            ? "Connect Steam, Epic, GOG, Xbox, EA, Ubisoft, Rockstar or PlayStation accounts in Connections to see your friends."
                            : "Try a different filter term.",
                        FontSize = 12,
                        Foreground = mutedBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
            if (allFriends.Length == 0)
            {
                var openSettingsBtn = new Button { Content = "Open Settings", Padding = new Thickness(12, 6), HorizontalAlignment = HorizontalAlignment.Left };
                openSettingsBtn.Click += SettingsClicked;
                emptyStack.Children.Add(openSettingsBtn);
            }
            expandedList.Children.Add(emptyStack);
            return;
        }

        void AddSection(string title, IEnumerable<LaunchLess.Desktop.Models.Friends.FriendEntry> entries, bool expandedByDefault)
        {
            var list = entries.ToArray();
            if (list.Length == 0) return;

            var itemsStack = new StackPanel { Spacing = 2 };
            foreach (var friend in list)
            {
                var captured = friend;
                var isPlaying = friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing;
                var sub = !string.IsNullOrWhiteSpace(friend.GameTitle)
                    ? friend.GameTitle
                    : !string.IsNullOrWhiteSpace(friend.ActivityText) ? friend.ActivityText : friend.Availability.ToString();

                var avatarBox = BuildFriendAvatarControl(friend, size: 38, dotSize: 12, raisedBrush, lineBrush, sidebarBrush, accentBrush);

                // Top name line: Name + favorite star + right-aligned provider icons
                var providerIcons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center
                };
                foreach (var provider in friend.Accounts.Select(a => a.Provider).Distinct(StringComparer.OrdinalIgnoreCase).Take(3))
                {
                    if (StorefrontIconView.Create(provider, 13, mutedBrush) is { } pIcon)
                        providerIcons.Children.Add(pIcon);
                }

                var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
                nameLine.Children.Add(new TextBlock
                {
                    Text = friend.Name,
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 158
                });
                if (friend.IsFavorite)
                    nameLine.Children.Add(WindowsParityIcons.CreateFill(WindowsParityIcons.Star, 11, accentBrush));

                var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { nameLine, providerIcons } };
                Grid.SetColumn(providerIcons, 1);

                var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(topRow);
                info.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 11.5,
                    Foreground = isPlaying ? WindowsParityIcons.FriendPlayingBrush : mutedBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (!string.IsNullOrWhiteSpace(friend.OtherNames))
                {
                    info.Children.Add(new TextBlock
                    {
                        Text = friend.OtherNames,
                        FontSize = 11,
                        Foreground = mutedBrush,
                        Opacity = 0.8,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("44,*"),
                    ColumnSpacing = 4,
                    Children = { avatarBox, info }
                };
                Grid.SetColumn(info, 1);

                var rowCard = new Border
                {
                    MinHeight = 54,
                    Padding = new Thickness(8, 6),
                    Margin = new Thickness(4, 0, 4, 2),
                    CornerRadius = new CornerRadius(6),
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = rowGrid
                };
                rowCard.PointerEntered += (_, _) => rowCard[!Border.BackgroundProperty] = this.GetResourceObservable("HoverBrush").ToBinding();
                rowCard.PointerExited += (_, _) => rowCard.Background = Brushes.Transparent;
                rowCard.PointerPressed += (_, _) => OpenFriendDetailPopup(captured, rowCard);
                itemsStack.Children.Add(rowCard);
            }

            itemsStack.IsVisible = expandedByDefault;
            var chevron = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M1,1 L5,5 L9,1"),
                Width = 9,
                Height = 5,
                Margin = new Thickness(1.5),
                ClipToBounds = false,
                Stretch = Stretch.Uniform,
                Stroke = mutedBrush,
                StrokeThickness = 1.5,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RenderTransform = new RotateTransform(expandedByDefault ? 0 : -90)
            };
            var headerBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 8, 10, 6),
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        chevron,
                        new TextBlock
                        {
                            Text = $"{title} · {list.Length}",
                            FontSize = 11.5,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = mutedBrush,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            headerBtn.Click += (_, _) =>
            {
                itemsStack.IsVisible = !itemsStack.IsVisible;
                chevron.RenderTransform = new RotateTransform(itemsStack.IsVisible ? 0 : -90);
            };
            expandedList.Children.Add(new StackPanel
            {
                Spacing = 0,
                Children = { headerBtn, itemsStack }
            });
        }

        AddSection("Playing", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing), expandedByDefault: true);
        AddSection("Online", filtered.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Online
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Away
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Busy), expandedByDefault: true);
        AddSection("Offline", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline), expandedByDefault: playing.Length + online.Length == 0);
    }

    private Grid BuildFriendAvatarControl(
        LaunchLess.Desktop.Models.Friends.FriendEntry friend,
        double size,
        double dotSize,
        IBrush raisedBrush,
        IBrush lineBrush,
        IBrush sidebarBrush,
        IBrush accentBrush)
    {
        var isOffline = friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline;
        var dotBrush = friend.Availability switch
        {
            LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing => WindowsParityIcons.FriendPlayingBrush,
            LaunchLess.Desktop.Models.Friends.FriendAvailability.Online => WindowsParityIcons.FriendOnlineBrush,
            LaunchLess.Desktop.Models.Friends.FriendAvailability.Away => WindowsParityIcons.FriendAwayBrush,
            LaunchLess.Desktop.Models.Friends.FriendAvailability.Busy => WindowsParityIcons.FriendBusyBrush,
            _ => WindowsParityIcons.FriendOfflineBrush
        };

        var initials = new TextBlock
        {
            Text = friend.Initials,
            FontSize = size >= 56 ? 20 : 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = accentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var img = new Image { Stretch = Stretch.UniformToFill };
        var avatarPath = friend.AvatarPath ?? friend.Accounts.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.AvatarPath))?.AvatarPath;
        if (!string.IsNullOrWhiteSpace(avatarPath))
        {
            var decodeWidth = (int)(size * 2);
            if (AvaloniaArtworkCache.TryGetCachedBitmap([avatarPath], decodeWidth, out var cachedAvatar) && cachedAvatar is not null)
            {
                img.Source = cachedAvatar;
                initials.IsVisible = false;
            }
            else
            {
                AvaloniaArtworkCache.LoadIntoImage(img, [avatarPath], decodeWidth, ok => initials.IsVisible = !ok, _closing.Token);
            }
        }

        var circle = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Opacity = isOffline ? 0.62 : 1.0,
            Child = new Grid { Children = { initials, img } }
        };

        var dot = new Border
        {
            Width = dotSize,
            Height = dotSize,
            CornerRadius = new CornerRadius(dotSize / 2),
            Background = dotBrush,
            BorderBrush = sidebarBrush,
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -1, -1)
        };

        return new Grid
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { circle, dot }
        };
    }

    private void OpenFriendDetailPopup(LaunchLess.Desktop.Models.Friends.FriendEntry friend, Control? anchor = null)
    {
        CloseFriendHoverPreview();
        var overlay = this.FindControl<Grid>("FriendDetailPopupOverlay");
        var card = this.FindControl<Border>("FriendDetailPopupCard");
        var host = this.FindControl<StackPanel>("FriendDetailPopupHost");
        if (overlay is null || card is null || host is null) return;

        if (overlay.IsVisible && _friendDetailPersonId == friend.PersonId)
        {
            overlay.IsVisible = false;
            _friendDetailPersonId = null;
            return;
        }

        CloseDesktopPopovers();
        _friendDetailPersonId = friend.PersonId;
        var rightMargin = _friendsExpanded ? 308.0 : 68.0;
        host.Children.Clear();

        var palette = AvaloniaAppearanceService.Current;
        var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var sidebarBrush = AvaloniaAppearanceService.Brush(palette, "SidebarBrush", "#151515");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");

        // Header: 64x64 avatar + 18px SemiBold Name + OtherNames + Activity
        var avatar = BuildFriendAvatarControl(friend, size: 64, dotSize: 16, raisedBrush, lineBrush, sidebarBrush, accentBrush);
        var isPlaying = friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing;
        var activityLabel = !string.IsNullOrWhiteSpace(friend.GameTitle)
            ? $"Playing {friend.GameTitle}"
            : !string.IsNullOrWhiteSpace(friend.ActivityText) ? friend.ActivityText : friend.Availability.ToString();

        var headerInfo = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 3
        };
        headerInfo.Children.Add(new TextBlock { Text = friend.Name, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(friend.OtherNames))
        {
            headerInfo.Children.Add(new TextBlock
            {
                Text = friend.OtherNames,
                FontSize = 12,
                Foreground = mutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        headerInfo.Children.Add(new TextBlock
        {
            Text = activityLabel,
            FontSize = 12.5,
            Foreground = isPlaying ? WindowsParityIcons.FriendPlayingBrush : mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Children = { avatar, headerInfo } };
        Grid.SetColumn(headerInfo, 1);
        host.Children.Add(headerGrid);

        // Contextual actions: Open game / Compare Steam library
        var actionButtons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        if (!string.IsNullOrWhiteSpace(friend.GameTitle))
        {
            var matchedGame = _entries.FirstOrDefault(e => string.Equals(e.Title, friend.GameTitle, StringComparison.OrdinalIgnoreCase));
            if (matchedGame is not null)
            {
                var openGameBtn = new Button { Content = "Open game", Classes = { "accent" }, Padding = new Thickness(12, 6) };
                openGameBtn.Click += (_, _) => { overlay.IsVisible = false; _friendDetailPersonId = null; OpenGameDetailView(matchedGame); };
                actionButtons.Children.Add(openGameBtn);
            }
        }
        var steamAccount = friend.Accounts.FirstOrDefault(a => string.Equals(a.Provider, "Steam", StringComparison.OrdinalIgnoreCase));
        if (steamAccount is not null)
        {
            var capturedSteamId = steamAccount.ExternalId;
            var capturedFriendName = friend.Name;
            var compareBtn = new Button { Content = "Compare Steam library", Padding = new Thickness(12, 6) };
            compareBtn.Click += async (_, _) =>
            {
                overlay.IsVisible = false;
                _friendDetailPersonId = null;
                if (_session is not { } session || _closed) return;
                var dialog = new SteamLibraryComparisonWindow(session.Store, _coreServices, capturedSteamId, capturedFriendName);
                await ShowOwnedDialogAsync(dialog);
            };
            actionButtons.Children.Add(compareBtn);
        }
        if (actionButtons.Children.Count > 0)
            host.Children.Add(actionButtons);

        // Connected Accounts list with Chat & Profile SVG icon buttons
        if (friend.Accounts.Count > 0)
        {
            host.Children.Add(new TextBlock { Text = "ACCOUNTS", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = mutedBrush });
            var accStack = new StackPanel { Spacing = 0 };
            foreach (var acc in friend.Accounts)
            {
                var accIcon = StorefrontIconView.Create(acc.Provider, 18, mutedBrush);
                var accText = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = acc.DisplayName, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{acc.Provider} · {acc.Availability}", FontSize = 11, Foreground = mutedBrush }
                    }
                };
                var accBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                if (string.Equals(acc.Provider, "Steam", StringComparison.OrdinalIgnoreCase))
                {
                    var chatBtn = new Button
                    {
                        Width = 30,
                        Height = 30,
                        Padding = new Thickness(0),
                        Content = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.Chat, 14, "TextBrush", 1.7)
                    };
                    ToolTip.SetTip(chatBtn, "Open Steam Chat");
                    var friendChatName = !string.IsNullOrWhiteSpace(acc.DisplayName) ? acc.DisplayName : friend.Name;
                    chatBtn.Click += (_, _) => { overlay.IsVisible = false; _friendDetailPersonId = null; _ = OpenSteamChatAsync(friendChatName); };
                    accBtns.Children.Add(chatBtn);
                }
                if (acc.ProfileUri is { } profileUri)
                {
                    var uri = profileUri;
                    var profBtn = new Button
                    {
                        Width = 30,
                        Height = 30,
                        Padding = new Thickness(0),
                        Content = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.ProfileLink, 14, "TextBrush", 1.7)
                    };
                    ToolTip.SetTip(profBtn, "Open profile");
                    profBtn.Click += (_, _) => { _ = Launcher.LaunchUriAsync(uri); };
                    accBtns.Children.Add(profBtn);
                }

                var accGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
                if (accIcon is not null) accGrid.Children.Add(accIcon);
                Grid.SetColumn(accText, 1);
                accGrid.Children.Add(accText);
                Grid.SetColumn(accBtns, 2);
                accGrid.Children.Add(accBtns);

                accStack.Children.Add(new Border
                {
                    BorderBrush = lineBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 8),
                    Child = accGrid
                });
            }
            host.Children.Add(accStack);
        }

        // Bottom actions: Nickname + Custom picture + Favorite toggle
        var nicknameBtn = new Button
        {
            Content = LocalizationService.TranslateKey(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname"),
            Padding = new Thickness(12, 6)
        };
        nicknameBtn.Click += async (_, _) =>
        {
            overlay.IsVisible = false;
            _friendDetailPersonId = null;
            if (_coreServices?.Friends is not { } fSvc || _closed) return;
            var entered = await TextPromptDialog.ShowAsync(
                this,
                LocalizationService.TranslateKey("FriendsNicknameCaption"),
                LocalizationService.FormatKey("FriendsNicknamePrompt", friend.PrimaryName),
                friend.Nickname ?? "",
                maxLength: 40);
            if (entered is null || _closed) return;
            await fSvc.SetNicknameAsync(friend.PersonId, entered, _closing.Token);
            RefreshDesktopFriendsRail();
        };

        var avatarBtn = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsSetAvatar"),
            Padding = new Thickness(12, 6)
        };
        avatarBtn.Click += async (_, _) =>
        {
            overlay.IsVisible = false;
            _friendDetailPersonId = null;
            if (_session is not { } session || _coreServices?.Friends is not { } fSvc || _closed) return;
            var picked = await FriendAvatarPickerWindow.ShowAsync(this, session.Store, friend);
            if (picked is null || _closed) return;
            if (picked.ResetToPlatform)
            {
                await fSvc.SetCustomAvatarAsync(friend.PersonId, null, _closing.Token);
            }
            else if (picked.SelectedBytes is { Length: > 0 } bytes)
            {
                var savedPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveBytesAsync(
                    session.Store, friend.PersonId, bytes, picked.Extension ?? ".png", friend.CustomAvatarPath, _closing.Token);
                await fSvc.SetCustomAvatarAsync(friend.PersonId, savedPath, _closing.Token);
            }
            else if (!string.IsNullOrWhiteSpace(picked.SourceFilePath) && File.Exists(picked.SourceFilePath))
            {
                var savedPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveFileAsync(
                    session.Store, friend.PersonId, picked.SourceFilePath, friend.CustomAvatarPath, _closing.Token);
                await fSvc.SetCustomAvatarAsync(friend.PersonId, savedPath, _closing.Token);
            }
            RefreshDesktopFriendsRail();
        };

        var favBtn = new Button
        {
            Content = LocalizationService.TranslateKey(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite"),
            Padding = new Thickness(12, 6)
        };
        favBtn.Click += async (_, _) =>
        {
            if (_coreServices?.Friends is { } fSvc)
            {
                await fSvc.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite, _closing.Token);
                overlay.IsVisible = false;
                _friendDetailPersonId = null;
                RefreshDesktopFriendsRail();
            }
        };
        host.Children.Add(new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { nicknameBtn, avatarBtn, favBtn } });

        overlay.IsVisible = true;
        PositionFriendDetailCard(overlay, card, anchor, rightMargin);
        Dispatcher.UIThread.Post(() =>
        {
            if (overlay.IsVisible && _friendDetailPersonId == friend.PersonId)
                PositionFriendDetailCard(overlay, card, anchor, rightMargin);
        }, DispatcherPriority.Loaded);
    }

    private void PositionFriendDetailCard(Grid overlay, Border card, Control? anchor, double rightMargin)
    {
        const double edge = 8;
        card.VerticalAlignment = VerticalAlignment.Top;
        card.Measure(new Size(card.Width > 0 ? card.Width : 340, double.PositiveInfinity));
        var cardHeight = card.Bounds.Height > 0 ? card.Bounds.Height : card.DesiredSize.Height;
        if (cardHeight <= 0) cardHeight = 260;

        var overlayHeight = overlay.Bounds.Height > 0 ? overlay.Bounds.Height : Bounds.Height;
        var headerHeight = this.FindControl<Border>("LibraryHeader")?.Bounds.Height ?? 52;
        var minTop = headerHeight + edge;
        var maxTop = Math.Max(minTop, overlayHeight - cardHeight - edge);

        double desiredTop;
        if (anchor is not null && anchor.TranslatePoint(new Point(0, 0), overlay) is { } origin)
            desiredTop = origin.Y;
        else
            desiredTop = minTop + Math.Max(0, (maxTop - minTop) / 2);

        var clampedTop = Math.Clamp(desiredTop, minTop, maxTop);
        card.Margin = new Thickness(0, clampedTop, rightMargin, 0);
    }

    private void EnsureVisibleGridCoversLoaded()
    {
        if (_closed || _viewMode != LibraryViewMode.Grid || _coverGridSlots.Count == 0
            || _coverGridLoadCts is not { IsCancellationRequested: false } cts)
        {
            return;
        }

        var (startIdx, endIdx) = ComputeVisibleCoverGridRange();
        var token = cts.Token;
        for (var i = startIdx; i < endIdx; i++)
        {
            var slot = _coverGridSlots[i];
            if (slot.LoadStarted) continue;
            StartCoverSlotLoad(slot, token);
        }
    }

    private (int StartIndex, int EndIndex) ComputeVisibleCoverGridRange(int bufferRowsAbove = 3, int bufferRowsBelow = 4)
    {
        if (_coverGridSlots.Count == 0) return (0, 0);

        var scroll = this.FindControl<ScrollViewer>("LibraryHomeScroll");
        var scrollY = scroll?.Offset.Y ?? 0;
        var viewportH = scroll is { Viewport.Height: > 100 } ? scroll.Viewport.Height : 900;
        var panelW = _activeCoverGridPanel is { Bounds.Width: > 120 }
            ? _activeCoverGridPanel.Bounds.Width
            : scroll is { Viewport.Width: > 120 }
                ? Math.Max(166, scroll.Viewport.Width - 56)
                : 1100;

        const double itemWidth = 166;
        const double itemSpacing = 16;
        const double rowStride = 316 + 16;

        var columns = Math.Max(1, (int)Math.Floor((panelW + itemSpacing) / (itemWidth + itemSpacing)));
        double gridTop = 0;
        if (this.FindControl<ScrollViewer>("CoverGridScroll") is { Bounds.Top: > 0 } gridScroll)
            gridTop = gridScroll.Bounds.Top;
        else if (this.FindControl<StackPanel>("RecentlyPlayedSection") is { IsVisible: true, Bounds.Height: > 0 } recent)
            gridTop = recent.Bounds.Height + 60;

        var visibleTop = Math.Max(0, scrollY - gridTop);
        var visibleBottom = visibleTop + viewportH;
        var firstRow = Math.Max(0, (int)Math.Floor(visibleTop / rowStride) - bufferRowsAbove);
        var lastRow = Math.Max(firstRow, (int)Math.Ceiling(visibleBottom / rowStride) + bufferRowsBelow);

        var startIdx = Math.Clamp(firstRow * columns, 0, _coverGridSlots.Count);
        var endIdx = Math.Clamp((lastRow + 1) * columns, startIdx, _coverGridSlots.Count);
        return (startIdx, endIdx);
    }

    private HashSet<long> GetVisibleViewportGameIds()
    {
        var ids = new HashSet<long>();
        if (_viewMode == LibraryViewMode.Grid && _coverGridSlots.Count > 0)
        {
            var (startIdx, endIdx) = ComputeVisibleCoverGridRange(bufferRowsAbove: 1, bufferRowsBelow: 2);
            for (var i = startIdx; i < endIdx; i++)
            {
                if (_coverGridSlots[i].Entry.GameId is { } gid)
                    ids.Add(gid);
            }
        }
        foreach (var slot in _recentCoverSlots)
        {
            if (slot.Entry.GameId is { } gid)
                ids.Add(gid);
        }
        return ids;
    }

    private void EnsureVisibleSidebarCoversLoaded()
    {
        if (_closed || _sidebarCollapsed || _sidebarCoverSlots.Count == 0
            || _sidebarLoadCts is not { IsCancellationRequested: false } cts)
        {
            return;
        }

        var scroll = this.FindControl<ScrollViewer>("SidebarGamesScroll");
        var scrollY = scroll?.Offset.Y ?? 0;
        var viewportH = scroll is { Viewport.Height: > 60 } ? scroll.Viewport.Height : 650;
        const double rowStride = 40;
        var firstIdx = Math.Max(0, (int)Math.Floor(scrollY / rowStride) - 6);
        var lastIdx = Math.Min(_sidebarCoverSlots.Count, (int)Math.Ceiling((scrollY + viewportH) / rowStride) + 12);

        var token = cts.Token;
        for (var i = firstIdx; i < lastIdx; i++)
        {
            var slot = _sidebarCoverSlots[i];
            if (slot.LoadStarted) continue;
            StartCoverSlotLoad(slot, token);
        }
    }

    private static void StartCoverSlotLoad(CoverCardSlot slot, CancellationToken token)
    {
        slot.LoadStarted = true;
        var candidates = AvaloniaArtworkCache.GetCoverCandidates(slot.Entry.Game, slot.Entry.SteamAppId);
        if (candidates.Count == 0) return;

        if (AvaloniaArtworkCache.TryGetCachedBitmap(candidates, slot.DecodeWidth, out var cached) && cached is not null)
        {
            slot.CoverImage.Source = cached;
            if (slot.Fallback is not null) slot.Fallback.IsVisible = false;
            slot.Loaded = true;
            return;
        }

        AvaloniaArtworkCache.LoadIntoImage(slot.CoverImage, candidates, slot.DecodeWidth, loaded =>
        {
            if (loaded)
            {
                slot.Loaded = true;
                if (slot.Fallback is not null) slot.Fallback.IsVisible = false;
            }
        }, token);
    }

    private void ApplyResolvedArtworkInPlace(IReadOnlyDictionary<long, Game> updatedGames)
    {
        if (_closed || updatedGames.Count == 0) return;

        var updatedEntries = new Dictionary<long, LibraryEntry>();
        for (var i = 0; i < _entries.Length; i++)
        {
            var existing = _entries[i];
            if (existing.GameId is not { } gid || !updatedGames.TryGetValue(gid, out var freshGame)) continue;
            var steamMediaId = freshGame.SourceCopies.FirstOrDefault(c => c is { IsRetired: false, Store: "Steam" })?.ExternalId
                ?? freshGame.MediaSteamAppId
                ?? existing.SteamMediaId;
            var updated = existing with { Game = freshGame, SteamMediaId = steamMediaId };
            _entries[i] = updated;
            updatedEntries[gid] = updated;
        }

        if (updatedEntries.Count == 0) return;

        for (var i = 0; i < _visibleEntries.Length; i++)
        {
            if (_visibleEntries[i].GameId is { } gid && updatedEntries.TryGetValue(gid, out var updated))
                _visibleEntries[i] = updated;
        }

        var gridToken = _coverGridLoadCts?.Token ?? _closing.Token;
        foreach (var slot in _coverGridSlots)
        {
            if (slot.Entry.GameId is not { } gid || !updatedEntries.TryGetValue(gid, out var updated)) continue;
            slot.Entry = updated;
            if (!slot.Loaded && slot.LoadStarted)
                StartCoverSlotLoad(slot, gridToken);
        }

        foreach (var slot in _recentCoverSlots)
        {
            if (slot.Entry.GameId is not { } gid || !updatedEntries.TryGetValue(gid, out var updated)) continue;
            slot.Entry = updated;
            if (!slot.Loaded)
                StartCoverSlotLoad(slot, _closing.Token);
        }

        var sidebarToken = _sidebarLoadCts?.Token ?? _closing.Token;
        foreach (var slot in _sidebarCoverSlots)
        {
            if (slot.Entry.GameId is not { } gid || !updatedEntries.TryGetValue(gid, out var updated)) continue;
            slot.Entry = updated;
            if (!slot.Loaded && slot.LoadStarted)
                StartCoverSlotLoad(slot, sidebarToken);
        }

        var listToken = _listLoadCts?.Token ?? _closing.Token;
        foreach (var slot in _listCoverSlots)
        {
            if (slot.Entry.GameId is not { } gid || !updatedEntries.TryGetValue(gid, out var updated)) continue;
            slot.Entry = updated;
            if (!slot.Loaded && slot.LoadStarted)
                StartCoverSlotLoad(slot, listToken);
        }

        var tableToken = _tableLoadCts?.Token ?? _closing.Token;
        foreach (var slot in _tableCoverSlots)
        {
            if (slot.Entry.GameId is not { } gid || !updatedEntries.TryGetValue(gid, out var updated)) continue;
            slot.Entry = updated;
            if (!slot.Loaded && slot.LoadStarted)
                StartCoverSlotLoad(slot, tableToken);
        }

        if (_showingGameDetail && _gamesView.SelectedItem is LibraryEntry selected
            && selected.GameId is { } selectedId
            && updatedEntries.TryGetValue(selectedId, out var updatedSelected))
        {
            UpdateRichDetailPanel(updatedSelected);
        }
    }

    private void DisposeCoverLoadTokens()
    {
        try { _coverGridLoadCts?.Cancel(); } catch { }
        _coverGridLoadCts?.Dispose();
        _coverGridLoadCts = null;
        try { _sidebarLoadCts?.Cancel(); } catch { }
        _sidebarLoadCts?.Dispose();
        _sidebarLoadCts = null;
        try { _listLoadCts?.Cancel(); } catch { }
        _listLoadCts?.Dispose();
        _listLoadCts = null;
        try { _tableLoadCts?.Cancel(); } catch { }
        _tableLoadCts?.Dispose();
        _tableLoadCts = null;
        _coverGridSlots.Clear();
        _recentCoverSlots.Clear();
        _sidebarCoverSlots.Clear();
        _listCoverSlots.Clear();
        _tableCoverSlots.Clear();
        _listRowBorders.Clear();
        _tableRowControls.Clear();
        _gridCardBorders.Clear();
        _activeCoverGridPanel = null;
    }

    private static string BuildInitials(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "?";
        var parts = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]))
            : title[..Math.Min(2, title.Length)].ToUpperInvariant();
    }
}
