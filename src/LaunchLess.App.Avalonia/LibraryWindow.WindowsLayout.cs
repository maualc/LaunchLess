using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private bool _sidebarCollapsed;
    private bool _friendsExpanded;
    private bool _showingGameDetail;
    private bool _syncingHeaderCombos;
    private string _activeDesktopSection = "library";
    private Action? _activeEmbeddedCleanup;

    private bool UseEmbeddedDesktopSections => !Classes.Contains("console") && _activeConsoleShell is null;

    private static readonly (string Id, string Label)[] HeaderFilterOptions =
    [
        ("all", "All"),
        ("installed", "Installed"),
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
        SetLibraryHomeMode(true);
    }

    private void SetLibraryHomeMode(bool isHome)
    {
        if (isHome) ClearEmbeddedSection();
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

    private void CloseDesktopPopovers()
    {
        if (this.FindControl<Grid>("DesktopMoreOverlay") is { } more) more.IsVisible = false;
        if (this.FindControl<Grid>("AudioPopupOverlay") is { } audio) audio.IsVisible = false;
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
            audio.IsVisible = !audio.IsVisible;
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
        _friendsExpanded = !_friendsExpanded;
        if (this.FindControl<Border>("DesktopFriendsPanel") is { } panel)
            panel.Width = _friendsExpanded ? 260 : 60;
        if (this.FindControl<Grid>("DesktopFriendsCollapsed") is { } collapsed)
            collapsed.IsVisible = !_friendsExpanded;
        if (this.FindControl<Grid>("DesktopFriendsExpanded") is { } expanded)
            expanded.IsVisible = _friendsExpanded;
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
        if (recent.Length == 0)
        {
            section.IsVisible = false;
            return;
        }

        foreach (var entry in recent)
            strip.Children.Add(BuildWindowsCoverCard(entry, 154, 231));
        section.IsVisible = true;
    }

    private Control BuildWindowsCoverCard(LibraryEntry entry, double width, double coverHeight)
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
        var coverCandidates = AvaloniaArtworkCache.GetCoverCandidates(entry.Game, entry.SteamAppId);
        if (coverCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadIntoImage(coverImg, coverCandidates, 360, loaded =>
            {
                if (loaded) fallback.IsVisible = false;
            }, _closing.Token);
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

        var coverBorder = new Border
        {
            Height = coverHeight,
            Background = raisedBrush,
            CornerRadius = new CornerRadius(2),
            ClipToBounds = true,
            Child = coverGrid
        };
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
        var storeLabel = entry.Game?.CopiesLabel;
        if (string.IsNullOrWhiteSpace(storeLabel)) storeLabel = entry.Source;
        metaPanel.Children.Add(new TextBlock
        {
            Text = storeLabel,
            Foreground = mutedBrush,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var playtimeLabel = FormatWindowsPlaytime(entry.Game);
        if (!string.IsNullOrWhiteSpace(playtimeLabel))
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = playtimeLabel,
                Foreground = mutedBrush,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        root.Children.Add(metaPanel);

        var captured = entry;
        root.PointerEntered += (_, _) => ShowHoverPreview(captured);
        root.PointerExited += (_, _) => HideHoverPreview();
        root.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(root).Properties.IsLeftButtonPressed)
            {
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

    private void RebuildSidebarGamesTree()
    {
        if (this.FindControl<StackPanel>("SidebarGamesHost") is not { } host) return;
        host.Children.Clear();

        var favorites = _entries.Where(e => e.Game?.IsFavorite == true)
            .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var allSorted = _entries
            .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        if (favorites.Length > 0)
            host.Children.Add(BuildSidebarCategoryExpander(Loc.T("UiFavorites", "Favorites"), favorites, true));

        host.Children.Add(BuildSidebarCategoryExpander(Loc.T("UiAll", "All"), allSorted, true));
    }

    private readonly HashSet<string> _collapsedSidebarCategories = new(StringComparer.Ordinal);

    private Control BuildSidebarCategoryExpander(string name, LibraryEntry[] items, bool isExpanded)
    {
        var active = AvaloniaAppearanceService.Current;
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#B3B3B3");
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush", "#282828");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush", "#E6E6E6");
        var selectedKey = _showingGameDetail ? (_gamesView.SelectedItem as LibraryEntry)?.Key : null;
        var expanded = isExpanded && !_collapsedSidebarCategories.Contains(name);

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
            Margin = new Thickness(0, 6, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = headerGrid
        };

        var list = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(0, 0, 0, 4),
            IsVisible = expanded
        };

        headerBtn.Click += (_, _) =>
        {
            var nowExpanded = !list.IsVisible;
            list.IsVisible = nowExpanded;
            chevron.RenderTransform = new RotateTransform(nowExpanded ? 90 : 0);
            if (nowExpanded) _collapsedSidebarCategories.Remove(name);
            else _collapsedSidebarCategories.Add(name);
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
            var thumbCandidates = AvaloniaArtworkCache.GetCoverCandidates(entry.Game, entry.SteamAppId);
            if (thumbCandidates.Count > 0)
                AvaloniaArtworkCache.LoadIntoImage(thumbImg, thumbCandidates, 64, null, _closing.Token);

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
            ToolTip.SetTip(btn, captured.Title);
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

        return new StackPanel
        {
            Spacing = 0,
            Children = { headerBtn, list }
        };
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
        var primaryCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0);
        if (primaryCopy is null) return;
        var btn = this.FindControl<Button>("SyncGameAchievementsButton");
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            await _coreServices.AchievementSync.SyncAsync(primaryCopy, _closing.Token, forceRefresh: true);
            await LoadWindowsParityAchievementsCardAsync(entry, _selectedDetailCopy ?? primaryCopy, _closing.Token);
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

    private void OnDesktopFriendsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_closed) RefreshDesktopFriendsRail();
        });
    }

    private void DesktopFriendsRefreshClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices is { } core)
            _ = core.Friends.RefreshAsync(lists: true);
    }

    private void DesktopFriendsSearchChanged(object? sender, TextChangedEventArgs e) => RefreshDesktopFriendsRail();

    private void RefreshDesktopFriendsRail()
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
        var playing = allFriends.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing).ToArray();
        var online = allFriends.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Online
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Away).ToArray();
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

        // Populate collapsed avatar rail (up to 10 playing/online friends)
        collapsedList.Children.Clear();
        var active = AvaloniaAppearanceService.Current;
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush", "#282828");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#B3B3B3");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush", "#F2F2F2");

        foreach (var friend in playing.Concat(online).Take(10))
        {
            var statusColor = friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing
                ? "#67E48A"
                : friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Away ? "#F3B64B" : "#4EA1FF";
            var avatar = new Grid { Width = 36, Height = 36, Cursor = new Cursor(StandardCursorType.Hand) };
            avatar.Children.Add(new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = raisedBrush,
                Child = new TextBlock
                {
                    Text = friend.Initials,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = textBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
            avatar.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.Parse(statusColor)),
                BorderBrush = AvaloniaAppearanceService.Brush(active, "SidebarBrush", "#181818"),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            });
            ToolTip.SetTip(avatar, string.IsNullOrWhiteSpace(friend.GameTitle)
                ? $"{friend.Name} ({friend.Availability})"
                : $"{friend.Name} — Playing {friend.GameTitle}");
            avatar.PointerPressed += (_, _) =>
            {
                if (!_friendsExpanded) DesktopFriendsToggleClicked(null, new RoutedEventArgs());
            };
            collapsedList.Children.Add(avatar);
        }

        // Populate expanded friend rows
        expandedList.Children.Clear();
        var query = this.FindControl<TextBox>("DesktopFriendsSearchBox")?.Text?.Trim() ?? "";
        var filtered = allFriends
            .Where(f => string.IsNullOrEmpty(query)
                || f.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(f.GameTitle) && f.GameTitle.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (filtered.Length == 0)
        {
            expandedList.Children.Add(new TextBlock
            {
                Text = allFriends.Length == 0
                    ? "Connect Steam, Epic, GOG or Xbox accounts in Connections to see your friends here."
                    : "No friends match your filter.",
                FontSize = 12,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 8)
            });
            return;
        }

        void AddSection(string title, IEnumerable<LaunchLess.Desktop.Models.Friends.FriendEntry> entries)
        {
            var list = entries.ToArray();
            if (list.Length == 0) return;
            expandedList.Children.Add(new TextBlock
            {
                Text = $"{title} ({list.Length})",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = mutedBrush,
                Margin = new Thickness(6, 8, 6, 2)
            });
            foreach (var friend in list)
            {
                var dotHex = friend.Availability switch
                {
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing => "#67E48A",
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Online => "#4EA1FF",
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Away => "#F3B64B",
                    _ => "#6E7684"
                };
                var sub = !string.IsNullOrWhiteSpace(friend.GameTitle)
                    ? $"Playing {friend.GameTitle}"
                    : !string.IsNullOrWhiteSpace(friend.ActivityText) ? friend.ActivityText : friend.Availability.ToString();

                var avatarBox = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
                avatarBox.Children.Add(new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(15),
                    Background = raisedBrush,
                    Child = new TextBlock
                    {
                        Text = friend.Initials,
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
                avatarBox.Children.Add(new Border
                {
                    Width = 9,
                    Height = 9,
                    CornerRadius = new CornerRadius(4.5),
                    Background = new SolidColorBrush(Color.Parse(dotHex)),
                    BorderBrush = AvaloniaAppearanceService.Brush(active, "SidebarBrush", "#181818"),
                    BorderThickness = new Thickness(1.5),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom
                });

                var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = friend.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                info.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 11,
                    Foreground = friend.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing
                        ? new SolidColorBrush(Color.Parse("#67E48A"))
                        : mutedBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    ColumnSpacing = 9
                };
                row.Children.Add(avatarBox);
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var card = new Border
                {
                    Padding = new Thickness(6, 5),
                    CornerRadius = new CornerRadius(6),
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = row
                };
                card.PointerPressed += (_, _) => FriendsClicked(null, new RoutedEventArgs());
                expandedList.Children.Add(card);
            }
        }

        AddSection("IN-GAME", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing));
        AddSection("ONLINE", filtered.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Online
            or LaunchLess.Desktop.Models.Friends.FriendAvailability.Away));
        AddSection("OFFLINE", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline).Take(30));
    }

    private static string BuildInitials(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "?";
        var parts = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]))
            : title[..Math.Min(2, title.Length)].ToUpperInvariant();
    }

    private static string FormatWindowsPlaytime(Game? game)
    {
        if (game is null || game.PlaytimeSeconds <= 0) return "";
        if (!string.IsNullOrWhiteSpace(game.PlaytimeLabel)) return game.PlaytimeLabel;
        var totalMinutes = game.PlaytimeSeconds / 60;
        var hours = totalMinutes / 60;
        var mins = totalMinutes % 60;
        if (hours > 0 && mins > 0) return $"{hours} h {mins} min";
        if (hours > 0) return $"{hours} h";
        return $"{Math.Max(1, mins)} min";
    }
}
