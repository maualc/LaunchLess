using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private static readonly IBrush ConsoleFocusWhiteBrush = new SolidColorBrush(Color.Parse("#F5F5F5"));
    private static readonly IBrush ConsoleFocusTintBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
    private static readonly IBrush ConsoleRowFocusTintBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
    private static readonly IBrush ConsoleHeaderFocusTintBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));

    // ==================== Platinum Trophy Asset (Windows parity: platinum-trophy.png) ====================
    private Bitmap? _platinumTrophyBitmap;

    private Bitmap? GetPlatinumTrophyBitmap()
    {
        if (_platinumTrophyBitmap is not null) return _platinumTrophyBitmap;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://LaunchLess.App.Avalonia/Assets/platinum-trophy.png"));
            _platinumTrophyBitmap = new Bitmap(stream);
        }
        catch { }
        return _platinumTrophyBitmap;
    }

    // ==================== Paginated Console Library + Filter Overlay (Windows parity) ====================
    private int _libraryPageIndex;
    private int _libraryPageTileIndex;
    private int _libraryPageColumns = 6;
    private const int LibraryPageRows = 2;
    private bool _libraryInPagerBar;
    private int _libraryPagerIndex;
    private readonly List<(Border Card, Game Game)> _libraryPageTiles = [];
    private readonly List<(Button Button, Action Invoke)> _libraryPagerButtons = [];

    private Border? _libraryFiltersOverlay;
    private StackPanel? _libraryFiltersListHost;
    private readonly List<(Button Button, Action Invoke)> _libraryFilterItems = [];
    private int _libraryFilterSelectedIndex;

    private int ResolveLibraryColumns() => Bounds.Width is > 100 and < 1260 ? 5 : 6;

    private Control BuildLibraryView()
    {
        _libraryPageTiles.Clear();
        _libraryPagerButtons.Clear();
        _libraryPageColumns = ResolveLibraryColumns();
        var pageSize = _libraryPageColumns * LibraryPageRows;
        var pageCount = Math.Max(1, (_filteredGames.Count + pageSize - 1) / pageSize);
        _libraryPageIndex = Math.Clamp(_libraryPageIndex, 0, pageCount - 1);

        var pageGames = _filteredGames.Skip(_libraryPageIndex * pageSize).Take(pageSize).ToArray();
        _libraryPageTileIndex = pageGames.Length > 0
            ? Math.Clamp(_libraryPageTileIndex, 0, pageGames.Length - 1)
            : 0;
        if (pageGames.Length == 0)
            _libraryInPagerBar = true;

        var activeFilterBits = new List<string>();
        if (_libraryFavoritesOnly || _libraryQuickFilter == "favorites") activeFilterBits.Add(Loc.T("UiFavorites", "Favorites"));
        else if (_libraryQuickFilter == "installed") activeFilterBits.Add(Loc.T("UiInstalled", "Installed"));
        else if (_libraryQuickFilter == "unplayed") activeFilterBits.Add("Unplayed");
        else if (_libraryQuickFilter == "emulated") activeFilterBits.Add(Loc.T("UiEmulation", "Emulation"));
        if (!string.IsNullOrWhiteSpace(_libraryStoreFilter)) activeFilterBits.Add(_libraryStoreFilter);
        if (!string.IsNullOrWhiteSpace(_librarySearchQuery)) activeFilterBits.Add($"\"{_librarySearchQuery}\"");
        var hasActiveFilter = activeFilterBits.Count > 0;

        var headerStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Margin = new Thickness(4, 2, 4, 8),
            VerticalAlignment = VerticalAlignment.Bottom,
            Children =
            {
                new TextBlock
                {
                    Text = Loc.T("UiLibrary", "Library"),
                    FontSize = 36,
                    FontWeight = FontWeight.Normal,
                    Foreground = ConsoleThemeHelper.TextBrush,
                    VerticalAlignment = VerticalAlignment.Bottom
                }
            }
        };
        if (hasActiveFilter)
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", activeFilterBits),
                FontSize = 18,
                Foreground = ConsoleThemeHelper.MutedBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 5)
            });
        }

        Control centerBody;
        if (pageGames.Length == 0)
        {
            centerBody = ConsoleThemeHelper.MakeSectionSurface(new StackPanel
            {
                Spacing = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "No games match the current filter.",
                        FontSize = 20,
                        Foreground = ConsoleThemeHelper.MutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    ConsoleThemeHelper.MakeConsoleButton("Clear filters", () =>
                    {
                        _librarySearchQuery = "";
                        _libraryFavoritesOnly = false;
                        _libraryQuickFilter = "all";
                        _libraryStoreFilter = null;
                        _libraryPageIndex = 0;
                        _libraryPageTileIndex = 0;
                        _libraryInPagerBar = false;
                        ApplyLibraryFilter();
                        RenderActiveSection();
                    }, primary: true, minHeight: 46, fontSize: 15)
                }
            }, new Thickness(32, 28));
        }
        else
        {
            var grid = new UniformGrid
            {
                Columns = _libraryPageColumns,
                Rows = LibraryPageRows,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            for (var i = 0; i < pageGames.Length; i++)
            {
                var localIndex = i;
                var game = pageGames[i];
                var card = BuildPaginatedLibraryTile(game, localIndex);
                _libraryPageTiles.Add((card, game));
                grid.Children.Add(card);
            }
            centerBody = grid;
        }

        // Bottom-right pager bar matching Windows RenderLibraryPager: [Filters] [‹] 1 / N [›]
        var filterBtn = ConsoleThemeHelper.MakeIconOnlyButton(
            ConsoleThemeHelper.IconFilter,
            Loc.T("UiFilters", "Filters"),
            OpenConsoleLibraryFiltersModal,
            size: 46,
            iconSize: 20,
            iconBrush: hasActiveFilter ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush);
        if (hasActiveFilter)
            filterBtn.Background = ConsoleThemeHelper.SelectedBrush;

        var prevBtn = ConsoleThemeHelper.MakeIconOnlyButton(
            ConsoleThemeHelper.IconBack,
            "Previous page",
            () => ChangeLibraryPage(-1, keepRow: false),
            size: 46,
            iconSize: 18);
        prevBtn.IsEnabled = _libraryPageIndex > 0;

        var nextBtn = ConsoleThemeHelper.MakeIconOnlyButton(
            ConsoleThemeHelper.IconForward,
            "Next page",
            () => ChangeLibraryPage(1, keepRow: false),
            size: 46,
            iconSize: 18);
        nextBtn.IsEnabled = _libraryPageIndex + 1 < pageCount;

        _libraryPagerButtons.Add((filterBtn, OpenConsoleLibraryFiltersModal));
        _libraryPagerButtons.Add((prevBtn, () => { if (_libraryPageIndex > 0) ChangeLibraryPage(-1, keepRow: false); }));
        _libraryPagerButtons.Add((nextBtn, () => { if (_libraryPageIndex + 1 < pageCount) ChangeLibraryPage(1, keepRow: false); }));
        _libraryPagerIndex = Math.Clamp(_libraryPagerIndex, 0, _libraryPagerButtons.Count - 1);

        var pagerBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Margin = new Thickness(0, 10, 4, 2),
            Children =
            {
                filterBtn,
                prevBtn,
                new TextBlock
                {
                    Text = $"{_libraryPageIndex + 1} / {pageCount}",
                    FontSize = 18,
                    Foreground = ConsoleThemeHelper.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0)
                },
                nextBtn
            }
        };

        UpdateLibraryFocusVisuals();
        ScheduleLibraryAdjacentPagePrefetch(pageSize, pageCount);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        Grid.SetRow(headerStack, 0);
        Grid.SetRow(centerBody, 1);
        Grid.SetRow(pagerBar, 2);
        root.Children.Add(headerStack);
        root.Children.Add(centerBody);
        root.Children.Add(pagerBar);
        return root;
    }

    private Border BuildPaginatedLibraryTile(Game game, int localIndex)
    {
        var coverFallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(10),
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = game.Initials, FontSize = 32, FontWeight = FontWeight.Light, Foreground = ConsoleThemeHelper.MutedBrush, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = game.Title, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxLines = 2 }
            }
        };
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        var coverCandidates = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (coverCandidates.Count > 0)
            AvaloniaArtworkCache.LoadIntoImage(coverImg, coverCandidates, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, ok => { if (ok) coverFallback.IsVisible = false; }, _lifetime.Token);

        var coverGrid = new Grid
        {
            Background = ConsoleThemeHelper.RaisedBrush,
            ClipToBounds = true,
            Children = { coverFallback, coverImg }
        };
        if (IsGameInstalledLocally(game))
        {
            coverGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                Background = ConsoleThemeHelper.AccentBrush,
                Padding = new Thickness(6, 2),
                Child = new TextBlock { Text = Loc.T("UiInstalled", "Installed"), FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.AccentTextBrush }
            });
        }

        var playLabel = game.PlaytimeSeconds > 0 ? $" · {Game.FormatDuration(game.PlaytimeSeconds)}" : "";
        var copyText = string.IsNullOrWhiteSpace(game.CopiesLabel) ? game.PrimaryStoreLabel : game.CopiesLabel;

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,Auto"),
            ClipToBounds = true
        };
        Grid.SetRow(coverGrid, 0);
        layout.Children.Add(coverGrid);

        var titleBlock = new TextBlock
        {
            Text = game.Title,
            FontSize = 17,
            FontWeight = FontWeight.Normal,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(4, 7, 4, 1),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(titleBlock, 1);
        layout.Children.Add(titleBlock);

        var metaBlock = new TextBlock
        {
            Text = $"{copyText}{playLabel}",
            FontSize = 13,
            Foreground = ConsoleThemeHelper.MutedBrush,
            Margin = new Thickness(4, 0, 4, 4),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(metaBlock, 2);
        layout.Children.Add(metaBlock);

        var card = new Border
        {
            Margin = new Thickness(5),
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(2.5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = layout
        };
        card.PointerEntered += (_, _) =>
        {
            ClearTopHeaderFocus();
            _libraryInPagerBar = false;
            _libraryPageTileIndex = localIndex;
            _selectedGame = game;
            UpdateLibraryFocusVisuals();
        };
        card.PointerPressed += (_, e) =>
        {
            ClearTopHeaderFocus();
            _libraryInPagerBar = false;
            _libraryPageTileIndex = localIndex;
            _selectedGame = game;
            OpenGamePage(game);
            e.Handled = true;
        };
        return card;
    }

    private void UpdateLibraryFocusVisuals()
    {
        for (var i = 0; i < _libraryPageTiles.Count; i++)
        {
            var focused = !_topHeaderFocused && !_libraryInPagerBar && i == _libraryPageTileIndex;
            var (card, game) = _libraryPageTiles[i];
            card.BorderBrush = focused ? ConsoleFocusWhiteBrush : Brushes.Transparent;
            card.Background = focused ? ConsoleFocusTintBrush : Brushes.Transparent;
            if (focused) _selectedGame = game;
        }
        for (var i = 0; i < _libraryPagerButtons.Count; i++)
        {
            var focused = !_topHeaderFocused && _libraryInPagerBar && i == _libraryPagerIndex;
            var btn = _libraryPagerButtons[i].Button;
            btn.BorderBrush = focused ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(focused ? 2.5 : 1);
        }
    }

    private void ScheduleLibraryAdjacentPagePrefetch(int pageSize, int pageCount)
    {
        if (_closed || pageCount <= 1 || _filteredGames.Count == 0) return;
        var upcoming = new List<Game>(pageSize * 2);
        if (_libraryPageIndex + 1 < pageCount)
            upcoming.AddRange(_filteredGames.Skip((_libraryPageIndex + 1) * pageSize).Take(pageSize));
        if (_libraryPageIndex > 0)
            upcoming.AddRange(_filteredGames.Skip((_libraryPageIndex - 1) * pageSize).Take(pageSize));
        if (upcoming.Count > 0)
            _libraryPrefetcher.ScheduleCovers(upcoming, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, allowNetwork: true, delayMs: 140);
    }

    private void ChangeLibraryPage(int delta, bool keepRow, int targetRow = 0, int targetCol = 0)
    {
        var pageSize = Math.Max(1, _libraryPageColumns * LibraryPageRows);
        var pageCount = Math.Max(1, (_filteredGames.Count + pageSize - 1) / pageSize);
        var nextPage = Math.Clamp(_libraryPageIndex + delta, 0, pageCount - 1);
        if (nextPage == _libraryPageIndex) return;
        _libraryPageIndex = nextPage;
        var itemsOnNext = Math.Min(pageSize, Math.Max(0, _filteredGames.Count - nextPage * pageSize));
        if (keepRow && itemsOnNext > 0)
            _libraryPageTileIndex = Math.Clamp(targetRow * _libraryPageColumns + targetCol, 0, itemsOnNext - 1);
        else
            _libraryPageTileIndex = 0;
        _uiSounds.Play(UiSound.Navigate);
        RenderActiveSection();
    }

    private bool HandleLibraryDirectionalInput(GamepadNavigationAction action)
    {
        if (ActiveSection != ConsoleSection.Library) return false;
        var pageSize = Math.Max(1, _libraryPageColumns * LibraryPageRows);
        var pageCount = Math.Max(1, (_filteredGames.Count + pageSize - 1) / pageSize);

        if (action == GamepadNavigationAction.PageUp)
        {
            ChangeLibraryPage(-1, keepRow: false);
            return true;
        }
        if (action == GamepadNavigationAction.PageDown)
        {
            ChangeLibraryPage(1, keepRow: false);
            return true;
        }

        if (_libraryInPagerBar)
        {
            switch (action)
            {
                case GamepadNavigationAction.Left:
                    _libraryPagerIndex = Math.Max(0, _libraryPagerIndex - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                    return true;
                case GamepadNavigationAction.Right:
                    _libraryPagerIndex = Math.Min(_libraryPagerButtons.Count - 1, _libraryPagerIndex + 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                    return true;
                case GamepadNavigationAction.Up:
                    if (_libraryPageTiles.Count > 0)
                    {
                        _libraryInPagerBar = false;
                        _libraryPageTileIndex = Math.Clamp(_libraryPageTileIndex, 0, _libraryPageTiles.Count - 1);
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateLibraryFocusVisuals();
                    }
                    else
                    {
                        EnterTopHeaderFocus(ConsoleSection.Library);
                    }
                    return true;
                case GamepadNavigationAction.Play:
                    if (_libraryPagerIndex >= 0 && _libraryPagerIndex < _libraryPagerButtons.Count)
                    {
                        _uiSounds.Play(UiSound.Confirm);
                        _libraryPagerButtons[_libraryPagerIndex].Invoke();
                    }
                    return true;
                case GamepadNavigationAction.Down:
                    return true;
                default:
                    return false;
            }
        }

        if (_libraryPageTiles.Count == 0)
        {
            if (action == GamepadNavigationAction.Up)
                return EnterTopHeaderFocus(ConsoleSection.Library);
            return false;
        }

        var cols = Math.Max(1, _libraryPageColumns);
        var row = _libraryPageTileIndex / cols;
        var col = _libraryPageTileIndex % cols;

        switch (action)
        {
            case GamepadNavigationAction.Right:
                if (col + 1 < cols && _libraryPageTileIndex + 1 < _libraryPageTiles.Count)
                {
                    _libraryPageTileIndex++;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                else if (_libraryPageIndex + 1 < pageCount)
                {
                    ChangeLibraryPage(1, keepRow: true, targetRow: row, targetCol: 0);
                }
                return true;

            case GamepadNavigationAction.Left:
                if (col > 0)
                {
                    _libraryPageTileIndex--;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                else if (_libraryPageIndex > 0)
                {
                    ChangeLibraryPage(-1, keepRow: true, targetRow: row, targetCol: cols - 1);
                }
                return true;

            case GamepadNavigationAction.Down:
                var below = _libraryPageTileIndex + cols;
                if (below < _libraryPageTiles.Count)
                {
                    _libraryPageTileIndex = below;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                else if (row == 0 && _libraryPageTiles.Count > cols)
                {
                    _libraryPageTileIndex = _libraryPageTiles.Count - 1;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                else
                {
                    _libraryInPagerBar = true;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                return true;

            case GamepadNavigationAction.Up:
                if (row > 0)
                {
                    _libraryPageTileIndex = Math.Max(0, _libraryPageTileIndex - cols);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateLibraryFocusVisuals();
                }
                else
                {
                    EnterTopHeaderFocus(ConsoleSection.Library);
                }
                return true;

            case GamepadNavigationAction.Play:
                if (_libraryPageTileIndex >= 0 && _libraryPageTileIndex < _libraryPageTiles.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    OpenGamePage(_libraryPageTiles[_libraryPageTileIndex].Game);
                }
                return true;
        }
        return false;
    }

    private Border BuildConsoleLibraryFiltersOverlay()
    {
        _libraryFiltersListHost = new StackPanel { Spacing = 8 };
        var card = new Border
        {
            Width = 520,
            MaxHeight = 640,
            Background = ConsoleThemeHelper.CanvasBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(24, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.T("UiFilters", "Filters"),
                        FontSize = 26,
                        FontWeight = FontWeight.Normal,
                        Foreground = ConsoleThemeHelper.TextBrush
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 500,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = _libraryFiltersListHost
                    }
                }
            }
        };

        _libraryFiltersOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(196, 0, 0, 0)),
            Child = card
        };
        _libraryFiltersOverlay.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _libraryFiltersOverlay))
                CloseConsoleLibraryFiltersModal();
        };
        return _libraryFiltersOverlay;
    }

    private void OpenConsoleLibraryFiltersModal()
    {
        if (_libraryFiltersOverlay is null || _libraryFiltersListHost is null) return;
        _libraryFiltersListHost.Children.Clear();
        _libraryFilterItems.Clear();

        void AddRow(string label, bool active, Action invoke)
        {
            var idx = _libraryFilterItems.Count;
            var text = active ? $"{label}  ✓" : label;
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = text,
                    FontSize = 18,
                    FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 50,
                Padding = new Thickness(16, 8),
                Background = active ? ConsoleThemeHelper.SelectedBrush : ConsoleThemeHelper.SurfaceBrush,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.PointerEntered += (_, _) => { _libraryFilterSelectedIndex = idx; UpdateLibraryFiltersFocus(); };
            btn.Click += (_, _) => invoke();
            _libraryFilterItems.Add((btn, invoke));
            _libraryFiltersListHost.Children.Add(btn);
        }

        // Quick filters
        foreach (var (key, label) in new[] { ("all", "All games"), ("installed", "Installed"), ("favorites", "Favorites"), ("unplayed", "Unplayed"), ("emulated", "Emulation") })
        {
            var ck = key;
            var active = string.Equals(_libraryQuickFilter, ck, StringComparison.OrdinalIgnoreCase) && (!_libraryFavoritesOnly || ck == "favorites");
            AddRow(label, active, () =>
            {
                _libraryQuickFilter = ck;
                _libraryFavoritesOnly = ck == "favorites";
                _libraryPageIndex = 0;
                _libraryPageTileIndex = 0;
                _libraryInPagerBar = false;
                ApplyLibraryFilter();
                CloseConsoleLibraryFiltersModal(silent: true);
                RenderActiveSection();
            });
        }

        // Store filter cycle
        var stores = _games.Select(g => g.PrimaryStoreLabel).Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (stores.Length > 1)
        {
            var storeLabel = string.IsNullOrWhiteSpace(_libraryStoreFilter) ? "Store: All" : $"Store: {_libraryStoreFilter}";
            AddRow(storeLabel, !string.IsNullOrWhiteSpace(_libraryStoreFilter), () =>
            {
                var idx = string.IsNullOrWhiteSpace(_libraryStoreFilter) ? -1 : Array.FindIndex(stores, s => string.Equals(s, _libraryStoreFilter, StringComparison.OrdinalIgnoreCase));
                _libraryStoreFilter = idx + 1 < stores.Length ? stores[idx + 1] : null;
                _libraryPageIndex = 0;
                _libraryPageTileIndex = 0;
                ApplyLibraryFilter();
                RenderActiveSection();
                OpenConsoleLibraryFiltersModal();
            });
        }

        // Sort mode cycle
        var sortModes = new (string Id, string Label)[] { ("playtime", "Sort: Playtime"), ("title", "Sort: Title"), ("lastPlayed", "Sort: Recent"), ("store", "Sort: Store") };
        var curSort = sortModes.FirstOrDefault(m => m.Id == _librarySortMode).Label ?? "Sort: Playtime";
        AddRow(curSort, false, () =>
        {
            var idx = Array.FindIndex(sortModes, m => m.Id == _librarySortMode);
            _librarySortMode = sortModes[(idx + 1) % sortModes.Length].Id;
            _libraryPageIndex = 0;
            _libraryPageTileIndex = 0;
            ApplyLibraryFilter();
            RenderActiveSection();
            OpenConsoleLibraryFiltersModal();
        });

        // Search filter
        var searchLabel = string.IsNullOrWhiteSpace(_librarySearchQuery) ? "Search library…" : $"Search: \"{_librarySearchQuery}\"";
        AddRow(searchLabel, !string.IsNullOrWhiteSpace(_librarySearchQuery), () =>
        {
            CloseConsoleLibraryFiltersModal(silent: true);
            _virtualKeyboard.Open(_librarySearchQuery, "Filter Console library");
        });

        // Clear filters
        if (!string.IsNullOrEmpty(_librarySearchQuery) || _libraryFavoritesOnly || _libraryQuickFilter != "all" || !string.IsNullOrWhiteSpace(_libraryStoreFilter))
        {
            AddRow("Clear filters", false, () =>
            {
                _librarySearchQuery = "";
                _libraryFavoritesOnly = false;
                _libraryQuickFilter = "all";
                _libraryStoreFilter = null;
                _libraryPageIndex = 0;
                _libraryPageTileIndex = 0;
                _libraryInPagerBar = false;
                ApplyLibraryFilter();
                CloseConsoleLibraryFiltersModal(silent: true);
                RenderActiveSection();
            });
        }

        AddRow(Loc.T("UiBack", "Back"), false, () => CloseConsoleLibraryFiltersModal());

        _libraryFilterSelectedIndex = Math.Clamp(_libraryFilterSelectedIndex, 0, Math.Max(0, _libraryFilterItems.Count - 1));
        _libraryFiltersOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);
        UpdateLibraryFiltersFocus();
    }

    private void CloseConsoleLibraryFiltersModal(bool silent = false)
    {
        if (_libraryFiltersOverlay is null || !_libraryFiltersOverlay.IsVisible) return;
        _libraryFiltersOverlay.IsVisible = false;
        if (!silent) _uiSounds.Play(UiSound.Back);
    }

    private void UpdateLibraryFiltersFocus()
    {
        for (var i = 0; i < _libraryFilterItems.Count; i++)
        {
            var sel = i == _libraryFilterSelectedIndex;
            var btn = _libraryFilterItems[i].Button;
            btn.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (sel) btn.BringIntoView();
        }
    }

    private bool HandleLibraryFiltersModalInput(GamepadNavigationAction action)
    {
        if (_libraryFiltersOverlay is not { IsVisible: true }) return false;
        switch (action)
        {
            case GamepadNavigationAction.Back:
                CloseConsoleLibraryFiltersModal();
                return true;
            case GamepadNavigationAction.Up:
                _libraryFilterSelectedIndex = (_libraryFilterSelectedIndex - 1 + _libraryFilterItems.Count) % Math.Max(1, _libraryFilterItems.Count);
                _uiSounds.Play(UiSound.Navigate);
                UpdateLibraryFiltersFocus();
                return true;
            case GamepadNavigationAction.Down:
                _libraryFilterSelectedIndex = (_libraryFilterSelectedIndex + 1) % Math.Max(1, _libraryFilterItems.Count);
                _uiSounds.Play(UiSound.Navigate);
                UpdateLibraryFiltersFocus();
                return true;
            case GamepadNavigationAction.Play:
                if (_libraryFilterSelectedIndex >= 0 && _libraryFilterSelectedIndex < _libraryFilterItems.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _libraryFilterItems[_libraryFilterSelectedIndex].Invoke();
                }
                return true;
        }
        return true;
    }

    // ==================== Achievements / Trophies In-Place Focus Navigation (Zero Cover Reload!) ====================
    private enum TrophyFocusZone { Rarest, Games, Header, Pager }
    private readonly List<(Border Card, Action Activate)> _trophyRarestCards = [];
    private readonly List<(Border Card, Action Activate)> _trophyGameCards = [];
    private readonly List<(Button Button, Action Activate)> _trophyHeaderButtons = [];
    private readonly List<(Button Button, Action Activate)> _trophyPagerButtons = [];
    private TrophyFocusZone _trophyFocusZone = TrophyFocusZone.Games;
    private int _trophyFocusIndex;
    private int _trophyTotalPages = 1;

    private readonly List<(Border Row, Action Activate)> _perGameAchRows = [];
    private int _perGameAchRowIndex;

    private void UpdateTrophiesFocusVisuals()
    {
        for (var i = 0; i < _trophyRarestCards.Count; i++)
        {
            var sel = !_topHeaderFocused && _trophyFocusZone == TrophyFocusZone.Rarest && i == _trophyFocusIndex;
            var card = _trophyRarestCards[i].Card;
            card.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            card.BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (sel) card.BringIntoView();
        }
        for (var i = 0; i < _trophyGameCards.Count; i++)
        {
            var sel = !_topHeaderFocused && _trophyFocusZone == TrophyFocusZone.Games && i == _trophyFocusIndex;
            var card = _trophyGameCards[i].Card;
            card.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            card.BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (sel) card.BringIntoView();
        }
        for (var i = 0; i < _trophyHeaderButtons.Count; i++)
        {
            var sel = !_topHeaderFocused && _trophyFocusZone == TrophyFocusZone.Header && i == _trophyFocusIndex;
            var btn = _trophyHeaderButtons[i].Button;
            btn.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(sel ? 2.5 : 1);
        }
        for (var i = 0; i < _trophyPagerButtons.Count; i++)
        {
            var sel = !_topHeaderFocused && _trophyFocusZone == TrophyFocusZone.Pager && i == _trophyFocusIndex;
            var btn = _trophyPagerButtons[i].Button;
            btn.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(sel ? 2.5 : 1);
        }
    }

    private void UpdatePerGameAchFocusVisuals()
    {
        for (var i = 0; i < _perGameAchRows.Count; i++)
        {
            var sel = i == _perGameAchRowIndex;
            var row = _perGameAchRows[i].Row;
            row.Background = sel ? ConsoleRowFocusTintBrush : Brushes.Transparent;
            row.BorderBrush = sel ? ConsoleFocusWhiteBrush : ConsoleRowFocusTintBrush;
            row.BorderThickness = sel ? new Thickness(2) : new Thickness(0, 0, 0, 1);
            if (sel) row.BringIntoView();
        }
    }

    private bool HandleTrophiesDirectionalInput(GamepadNavigationAction action)
    {
        if (ActiveSection != ConsoleSection.Trophies) return false;

        if (_achievementsDetailGame is not null)
        {
            if (_perGameAchRows.Count == 0) return false;
            switch (action)
            {
                case GamepadNavigationAction.Up:
                    _perGameAchRowIndex = Math.Max(0, _perGameAchRowIndex - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdatePerGameAchFocusVisuals();
                    return true;
                case GamepadNavigationAction.Down:
                    _perGameAchRowIndex = Math.Min(_perGameAchRows.Count - 1, _perGameAchRowIndex + 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdatePerGameAchFocusVisuals();
                    return true;
                case GamepadNavigationAction.PageUp:
                    _perGameAchRowIndex = Math.Max(0, _perGameAchRowIndex - 6);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdatePerGameAchFocusVisuals();
                    return true;
                case GamepadNavigationAction.PageDown:
                    _perGameAchRowIndex = Math.Min(_perGameAchRows.Count - 1, _perGameAchRowIndex + 6);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdatePerGameAchFocusVisuals();
                    return true;
                case GamepadNavigationAction.Play:
                    if (_perGameAchRowIndex >= 0 && _perGameAchRowIndex < _perGameAchRows.Count)
                    {
                        _uiSounds.Play(UiSound.Confirm);
                        _perGameAchRows[_perGameAchRowIndex].Activate();
                    }
                    return true;
                case GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                    return true;
            }
            return false;
        }

        if (action == GamepadNavigationAction.PageUp)
        {
            if (_trophiesPageIndex > 0) { _trophiesPageIndex--; _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = 0; _uiSounds.Play(UiSound.Navigate); RenderActiveSection(); }
            return true;
        }
        if (action == GamepadNavigationAction.PageDown)
        {
            if (_trophiesPageIndex + 1 < _trophyTotalPages) { _trophiesPageIndex++; _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = 0; _uiSounds.Play(UiSound.Navigate); RenderActiveSection(); }
            return true;
        }

        var gameCols = _trophiesPageIndex == 0 ? 2 : 3;
        switch (_trophyFocusZone)
        {
            case TrophyFocusZone.Games:
                if (_trophyGameCards.Count == 0)
                {
                    if (action == GamepadNavigationAction.Up)
                    {
                        if (_trophyHeaderButtons.Count > 0) { _trophyFocusZone = TrophyFocusZone.Header; _trophyFocusIndex = 0; _uiSounds.Play(UiSound.Navigate); UpdateTrophiesFocusVisuals(); }
                        else EnterTopHeaderFocus(ConsoleSection.Trophies);
                    }
                    else if (_trophyHeaderButtons.Count > 0) { _trophyFocusZone = TrophyFocusZone.Header; _trophyFocusIndex = 0; UpdateTrophiesFocusVisuals(); }
                    return true;
                }
                var gRow = _trophyFocusIndex / gameCols;
                var gCol = _trophyFocusIndex % gameCols;
                if (action == GamepadNavigationAction.Right)
                {
                    if (gCol + 1 < gameCols && _trophyFocusIndex + 1 < _trophyGameCards.Count)
                    {
                        _trophyFocusIndex++;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophiesPageIndex + 1 < _trophyTotalPages)
                    {
                        _trophiesPageIndex++;
                        _trophyFocusZone = TrophyFocusZone.Games;
                        _trophyFocusIndex = gRow * 3;
                        _uiSounds.Play(UiSound.Navigate);
                        RenderActiveSection();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Left)
                {
                    if (gCol > 0)
                    {
                        _trophyFocusIndex--;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophiesPageIndex == 0 && _trophyRarestCards.Count > 0)
                    {
                        _trophyFocusZone = TrophyFocusZone.Rarest;
                        var rRow = Math.Clamp(gRow, 0, Math.Max(0, (_trophyRarestCards.Count - 1) / 4));
                        _trophyFocusIndex = Math.Min(_trophyRarestCards.Count - 1, rRow * 4 + 3);
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophiesPageIndex > 0)
                    {
                        _trophiesPageIndex--;
                        var prevCols = _trophiesPageIndex == 0 ? 2 : 3;
                        _trophyFocusZone = TrophyFocusZone.Games;
                        _trophyFocusIndex = gRow * prevCols + (prevCols - 1);
                        _uiSounds.Play(UiSound.Navigate);
                        RenderActiveSection();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Down)
                {
                    var next = _trophyFocusIndex + gameCols;
                    if (next < _trophyGameCards.Count)
                    {
                        _trophyFocusIndex = next;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophyPagerButtons.Count > 0)
                    {
                        _trophyFocusZone = TrophyFocusZone.Pager;
                        _trophyFocusIndex = Math.Min(1, _trophyPagerButtons.Count - 1);
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Up)
                {
                    if (gRow > 0)
                    {
                        _trophyFocusIndex -= gameCols;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophyHeaderButtons.Count > 0)
                    {
                        _trophyFocusZone = TrophyFocusZone.Header;
                        _trophyFocusIndex = 0;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else
                    {
                        EnterTopHeaderFocus(ConsoleSection.Trophies);
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Play)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _trophyGameCards[_trophyFocusIndex].Activate();
                    return true;
                }
                return true;

            case TrophyFocusZone.Rarest:
                if (_trophyRarestCards.Count == 0) { _trophyFocusZone = TrophyFocusZone.Games; _trophyFocusIndex = 0; UpdateTrophiesFocusVisuals(); return true; }
                var rRow2 = _trophyFocusIndex / 4;
                var rCol2 = _trophyFocusIndex % 4;
                if (action == GamepadNavigationAction.Right)
                {
                    if (rCol2 + 1 < 4 && _trophyFocusIndex + 1 < _trophyRarestCards.Count)
                    {
                        _trophyFocusIndex++;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophyGameCards.Count > 0)
                    {
                        _trophyFocusZone = TrophyFocusZone.Games;
                        _trophyFocusIndex = Math.Min(_trophyGameCards.Count - 1, rRow2 * gameCols);
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Left)
                {
                    if (rCol2 > 0)
                    {
                        _trophyFocusIndex--;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Down)
                {
                    if (_trophyFocusIndex + 4 < _trophyRarestCards.Count)
                    {
                        _trophyFocusIndex += 4;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Up)
                {
                    if (rRow2 > 0)
                    {
                        _trophyFocusIndex -= 4;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else if (_trophyHeaderButtons.Count > 0)
                    {
                        _trophyFocusZone = TrophyFocusZone.Header;
                        _trophyFocusIndex = 0;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateTrophiesFocusVisuals();
                    }
                    else
                    {
                        EnterTopHeaderFocus(ConsoleSection.Trophies);
                    }
                    return true;
                }
                if (action == GamepadNavigationAction.Play)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _trophyRarestCards[_trophyFocusIndex].Activate();
                    return true;
                }
                return true;

            case TrophyFocusZone.Header:
                if (action == GamepadNavigationAction.Up)
                {
                    EnterTopHeaderFocus(ConsoleSection.Trophies);
                    return true;
                }
                if (action == GamepadNavigationAction.Left && _trophyFocusIndex > 0)
                {
                    _trophyFocusIndex--;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Right && _trophyFocusIndex + 1 < _trophyHeaderButtons.Count)
                {
                    _trophyFocusIndex++;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Down && _trophyGameCards.Count > 0)
                {
                    _trophyFocusZone = TrophyFocusZone.Games;
                    _trophyFocusIndex = 0;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Play && _trophyFocusIndex >= 0 && _trophyFocusIndex < _trophyHeaderButtons.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _trophyHeaderButtons[_trophyFocusIndex].Activate();
                    return true;
                }
                return true;

            case TrophyFocusZone.Pager:
                if (action == GamepadNavigationAction.Left && _trophyFocusIndex > 0)
                {
                    _trophyFocusIndex--;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Right && _trophyFocusIndex + 1 < _trophyPagerButtons.Count)
                {
                    _trophyFocusIndex++;
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Up && _trophyGameCards.Count > 0)
                {
                    _trophyFocusZone = TrophyFocusZone.Games;
                    _trophyFocusIndex = Math.Max(0, _trophyGameCards.Count - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateTrophiesFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Play && _trophyFocusIndex >= 0 && _trophyFocusIndex < _trophyPagerButtons.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _trophyPagerButtons[_trophyFocusIndex].Activate();
                    return true;
                }
                return true;
        }
        return true;
    }

    // ==================== Top Navigation Bar Focus Traversal (Windows Parity) ====================
    private bool _topHeaderFocused;
    private int _topHeaderFocusIndex;
    private Control? _spatialSavedBeforeHeader;

    private List<(Button Button, ConsoleSection? Section)> GetVisibleTopHeaderTargets()
    {
        var list = new List<(Button, ConsoleSection?)>();
        if (!_topHeaderBar.IsVisible) return list;

        foreach (var tab in _topNavTabs)
        {
            if (tab.Button.IsVisible && tab.Button.IsEnabled)
                list.Add((tab.Button, tab.Section));
        }

        if (_headerUtilitiesPanel.IsVisible)
        {
            foreach (var child in _headerUtilitiesPanel.Children)
            {
                if (child is Button { IsVisible: true, IsEnabled: true } utilBtn)
                    list.Add((utilBtn, null));
            }
        }

        return list;
    }

    private void UpdateTopHeaderFocusVisuals()
    {
        var targets = GetVisibleTopHeaderTargets();
        Button? focusedButton = null;
        if (_topHeaderFocused && targets.Count > 0)
        {
            _topHeaderFocusIndex = Math.Clamp(_topHeaderFocusIndex, 0, targets.Count - 1);
            focusedButton = targets[_topHeaderFocusIndex].Button;
        }

        foreach (var tab in _topNavTabs)
        {
            var isFocused = ReferenceEquals(tab.Button, focusedButton);
            tab.Button.BorderBrush = isFocused ? ConsoleFocusWhiteBrush : Brushes.Transparent;
            tab.Button.Background = isFocused ? ConsoleHeaderFocusTintBrush : Brushes.Transparent;
            if (isFocused) tab.Button.BringIntoView();
        }

        foreach (var child in _headerUtilitiesPanel.Children)
        {
            if (child is Button utilBtn)
            {
                var isFocused = ReferenceEquals(utilBtn, focusedButton);
                utilBtn.BorderBrush = isFocused ? ConsoleFocusWhiteBrush : Brushes.Transparent;
                utilBtn.Background = isFocused ? ConsoleHeaderFocusTintBrush : Brushes.Transparent;
                if (isFocused) utilBtn.BringIntoView();
            }
        }
    }

    private void ClearTopHeaderFocus()
    {
        if (!_topHeaderFocused) return;
        _topHeaderFocused = false;
        UpdateTopHeaderFocusVisuals();
    }

    private bool EnterTopHeaderFocus(ConsoleSection? preferredSection = null)
    {
        var targets = GetVisibleTopHeaderTargets();
        if (targets.Count == 0) return false;

        var sec = preferredSection ?? ActiveSection;
        if (sec == ConsoleSection.GamePage)
            sec = _gamePageReturnSection == ConsoleSection.GamePage ? ConsoleSection.Home : _gamePageReturnSection;

        var chosen = targets.FindIndex(t => t.Section == sec);
        if (chosen < 0 && _consoleQuickMenuButton is not null)
            chosen = targets.FindIndex(t => ReferenceEquals(t.Button, _consoleQuickMenuButton));
        if (chosen < 0) chosen = 0;

        if (_spatialFocusedControl is not null)
        {
            _spatialSavedBeforeHeader = _spatialFocusedControl;
            ClearSpatialFocus();
        }

        _topHeaderFocused = true;
        _topHeaderFocusIndex = chosen;
        RefreshCurrentSectionFocusVisuals(enteringSection: false);
        UpdateTopHeaderFocusVisuals();
        _uiSounds.Play(UiSound.Navigate);

        if (FocusManager?.GetFocusedElement() is Button)
            Focus();

        return true;
    }

    private void ExitTopHeaderFocus(bool playSound = true)
    {
        if (!_topHeaderFocused) return;
        _topHeaderFocused = false;
        UpdateTopHeaderFocusVisuals();
        RefreshCurrentSectionFocusVisuals(enteringSection: true);
        if (playSound)
            _uiSounds.Play(UiSound.Navigate);
    }

    private void RefreshCurrentSectionFocusVisuals(bool enteringSection)
    {
        switch (ActiveSection)
        {
            case ConsoleSection.Home when _activeHomeSubPage is null:
                ApplyHomeSelectionVisuals(instant: false);
                UpdateHomeSubFocusVisuals();
                break;
            case ConsoleSection.Library:
                UpdateLibraryFocusVisuals();
                break;
            case ConsoleSection.Trophies when _achievementsDetailGame is null:
                UpdateTrophiesFocusVisuals();
                break;
            case ConsoleSection.GamePage:
                var activeBands = _gamePageBands.Where(b => b.Items.Count > 0).ToList();
                if (activeBands.Count > 0)
                    ApplyGamePageBandFocusVisuals(activeBands, scrollVertical: false);
                break;
            case ConsoleSection.Browser:
            case ConsoleSection.Stores:
                break;
            default:
                if (enteringSection)
                    RestoreSpatialFocus();
                break;
        }
    }

    private bool HandleTopHeaderInput(GamepadNavigationAction action)
    {
        if (!_topHeaderFocused) return false;
        var targets = GetVisibleTopHeaderTargets();
        if (targets.Count == 0)
        {
            ClearTopHeaderFocus();
            return false;
        }

        _topHeaderFocusIndex = Math.Clamp(_topHeaderFocusIndex, 0, targets.Count - 1);
        switch (action)
        {
            case GamepadNavigationAction.Left:
                _topHeaderFocusIndex = (_topHeaderFocusIndex - 1 + targets.Count) % targets.Count;
                _uiSounds.Play(UiSound.Navigate);
                UpdateTopHeaderFocusVisuals();
                return true;

            case GamepadNavigationAction.Right:
                _topHeaderFocusIndex = (_topHeaderFocusIndex + 1) % targets.Count;
                _uiSounds.Play(UiSound.Navigate);
                UpdateTopHeaderFocusVisuals();
                return true;

            case GamepadNavigationAction.Up:
                return true;

            case GamepadNavigationAction.Down:
                ExitTopHeaderFocus(playSound: true);
                return true;

            case GamepadNavigationAction.Back:
                ExitTopHeaderFocus(playSound: false);
                _uiSounds.Play(UiSound.Back);
                return true;

            case GamepadNavigationAction.Play:
            {
                var target = targets[_topHeaderFocusIndex];
                if (target.Section is { } sec)
                {
                    if (sec == ActiveSection && _activeHomeSubPage is null && _achievementsDetailGame is null)
                    {
                        ExitTopHeaderFocus(playSound: false);
                        _uiSounds.Play(UiSound.Confirm);
                    }
                    else
                    {
                        _activeHomeSubPage = null;
                        _achievementsDetailGame = null;
                        NavigateToSection((int)sec);
                    }
                }
                else
                {
                    ClearTopHeaderFocus();
                    _uiSounds.Play(UiSound.Confirm);
                    target.Button.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                return true;
            }

            default:
                return false;
        }
    }

    // ==================== Generic Spatial Focus Navigation (Offers, Downloads, Media, Connections, Profile, Settings) ====================
    private Control? _spatialFocusedControl;
    private IBrush? _spatialSavedBorderBrush;
    private Thickness _spatialSavedBorderThickness;

    private void ClearSpatialFocus()
    {
        if (_spatialFocusedControl is Border b)
        {
            b.BorderBrush = _spatialSavedBorderBrush;
            b.BorderThickness = _spatialSavedBorderThickness;
        }
        else if (_spatialFocusedControl is Button btn)
        {
            btn.BorderBrush = _spatialSavedBorderBrush;
            btn.BorderThickness = _spatialSavedBorderThickness;
        }
        _spatialFocusedControl = null;
    }

    private void ApplySpatialFocus(Control target)
    {
        if (ReferenceEquals(_spatialFocusedControl, target)) return;
        ClearSpatialFocus();
        _spatialFocusedControl = target;
        if (target is Border b)
        {
            _spatialSavedBorderBrush = b.BorderBrush;
            _spatialSavedBorderThickness = b.BorderThickness;
            b.BorderBrush = ConsoleFocusWhiteBrush;
            b.BorderThickness = new Thickness(2.5);
        }
        else if (target is Button btn)
        {
            _spatialSavedBorderBrush = btn.BorderBrush;
            _spatialSavedBorderThickness = btn.BorderThickness;
            btn.BorderBrush = ConsoleFocusWhiteBrush;
            btn.BorderThickness = new Thickness(2.5);
        }
        target.BringIntoView();
    }

    private List<Control> CollectSpatialCandidates(Control root)
    {
        var candidates = new List<Control>();
        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is Button { IsEffectivelyVisible: true, IsEnabled: true } btn && btn.Bounds.Width > 8 && btn.Bounds.Height > 8)
            {
                candidates.Add(btn);
            }
            else if (visual is Border { IsEffectivelyVisible: true, Tag: Action } taggedCard && taggedCard.Bounds.Width > 8 && taggedCard.Bounds.Height > 8)
            {
                candidates.Add(taggedCard);
            }
        }
        return candidates;
    }

    private void RestoreSpatialFocus()
    {
        if (_sectionHost.Content is not Control root) return;
        var candidates = CollectSpatialCandidates(root);
        if (candidates.Count == 0) return;

        if (_spatialSavedBeforeHeader is not null && candidates.Contains(_spatialSavedBeforeHeader))
        {
            var saved = _spatialSavedBeforeHeader;
            _spatialSavedBeforeHeader = null;
            ApplySpatialFocus(saved);
            return;
        }

        _spatialSavedBeforeHeader = null;
        ApplySpatialFocus(candidates[0]);
    }

    private bool HandleGenericSpatialNavigation(GamepadNavigationAction action)
    {
        if (_sectionHost.Content is not Control root) return false;
        if (ActiveSection is ConsoleSection.Browser or ConsoleSection.Stores) return false;

        var candidates = CollectSpatialCandidates(root);
        if (candidates.Count == 0)
        {
            if (action == GamepadNavigationAction.Up)
                EnterTopHeaderFocus(ActiveSection);
            return true;
        }

        if (_spatialFocusedControl is null || !candidates.Contains(_spatialFocusedControl))
        {
            if (action == GamepadNavigationAction.Up)
            {
                EnterTopHeaderFocus(ActiveSection);
                return true;
            }
            ApplySpatialFocus(candidates[0]);
            _uiSounds.Play(UiSound.Navigate);
            return true;
        }

        if (action == GamepadNavigationAction.Play)
        {
            _uiSounds.Play(UiSound.Confirm);
            if (_spatialFocusedControl is Button btn)
                btn.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            else if (_spatialFocusedControl is Border { Tag: Action invoke })
                invoke();
            return true;
        }

        if (action is not (GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down))
            return false;

        if (_spatialFocusedControl.TranslatePoint(new Point(_spatialFocusedControl.Bounds.Width / 2, _spatialFocusedControl.Bounds.Height / 2), root) is not { } origin)
            return true;

        Control? best = null;
        var bestScore = double.MaxValue;
        foreach (var cand in candidates)
        {
            if (ReferenceEquals(cand, _spatialFocusedControl)) continue;
            if (cand.TranslatePoint(new Point(cand.Bounds.Width / 2, cand.Bounds.Height / 2), root) is not { } center) continue;
            var dx = center.X - origin.X;
            var dy = center.Y - origin.Y;

            double primary, secondary;
            switch (action)
            {
                case GamepadNavigationAction.Right:
                    if (dx <= 10) continue;
                    primary = dx; secondary = Math.Abs(dy);
                    break;
                case GamepadNavigationAction.Left:
                    if (dx >= -10) continue;
                    primary = -dx; secondary = Math.Abs(dy);
                    break;
                case GamepadNavigationAction.Down:
                    if (dy <= 10) continue;
                    primary = dy; secondary = Math.Abs(dx);
                    break;
                case GamepadNavigationAction.Up:
                    if (dy >= -10) continue;
                    primary = -dy; secondary = Math.Abs(dx);
                    break;
                default:
                    continue;
            }

            var score = primary + secondary * 2.4;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }

        if (best is not null)
        {
            ApplySpatialFocus(best);
            _uiSounds.Play(UiSound.Navigate);
        }
        else if (action == GamepadNavigationAction.Up)
        {
            EnterTopHeaderFocus(ActiveSection);
        }
        return true;
    }

    // ==================== Browser & Stores Auto-Triggered Compact OSK ====================
    private ConsoleVirtualKeyboardOverlay _browserOsk = null!;
    private LinuxWebViewControl? _browserOskWebView;
    private TextBox? _browserOskAddressBox;
    private Action<string>? _browserOskAddressSubmit;

    private ConsoleVirtualKeyboardOverlay BuildBrowserOskOverlay()
    {
        _browserOsk = new ConsoleVirtualKeyboardOverlay();
        _browserOsk.TextEntered += text =>
        {
            _uiSounds.Play(UiSound.Navigate);
            if (_browserOskAddressBox is { } box)
            {
                var caret = Math.Clamp(box.CaretIndex, 0, (box.Text ?? "").Length);
                var current = box.Text ?? "";
                box.Text = current.Insert(caret, text);
                box.CaretIndex = caret + text.Length;
            }
            else
            {
                _browserOskWebView?.InjectText(text);
            }
        };
        _browserOsk.BackspaceRequested += () =>
        {
            _uiSounds.Play(UiSound.Navigate);
            if (_browserOskAddressBox is { } box)
            {
                var current = box.Text ?? "";
                var caret = Math.Clamp(box.CaretIndex, 0, current.Length);
                if (caret > 0)
                {
                    box.Text = current.Remove(caret - 1, 1);
                    box.CaretIndex = caret - 1;
                }
            }
            else
            {
                _browserOskWebView?.InjectVirtualKey(0x08);
            }
        };
        _browserOsk.CursorLeftRequested += () =>
        {
            if (_browserOskAddressBox is { } box)
                box.CaretIndex = Math.Max(0, box.CaretIndex - 1);
            else
                _browserOskWebView?.InjectVirtualKey(0x25);
        };
        _browserOsk.CursorRightRequested += () =>
        {
            if (_browserOskAddressBox is { } box)
                box.CaretIndex = Math.Min((box.Text ?? "").Length, box.CaretIndex + 1);
            else
                _browserOskWebView?.InjectVirtualKey(0x27);
        };
        _browserOsk.SubmitRequested += () =>
        {
            _uiSounds.Play(UiSound.Confirm);
            if (_browserOskAddressBox is { } box && _browserOskAddressSubmit is { } submit)
            {
                var value = box.Text ?? "";
                CloseBrowserOsk();
                submit(value);
            }
            else
            {
                var view = _browserOskWebView;
                CloseBrowserOsk();
                view?.InjectVirtualKey(0x0D);
            }
        };
        _browserOsk.DismissRequested += () =>
        {
            _uiSounds.Play(UiSound.Back);
            CloseBrowserOsk();
        };
        return _browserOsk;
    }

    private void OpenBrowserOskForWebView(LinuxWebViewControl webView)
    {
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores) && _connectionAuthOverlay is not { IsVisible: true }) return;
        _browserOskAddressBox = null;
        _browserOskAddressSubmit = null;
        _browserOskWebView = webView;
        _browserOsk.Open(Loc.T("ConsoleOskTypeOnPage", "Type on this page"), Loc.T("UiEnter", "Enter"));
    }

    private void OpenBrowserOskForAddressBar(TextBox addressBox, Action<string> onSubmit)
    {
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores)) return;
        _browserOskWebView = null;
        _browserOskAddressBox = addressBox;
        _browserOskAddressSubmit = onSubmit;
        _browserOsk.Open(Loc.T("ConsoleOskWebAddress", "Web address or search"), Loc.T("UiGo", "Go"));
    }

    private void CloseBrowserOsk()
    {
        _browserOskWebView = null;
        _browserOskAddressBox = null;
        _browserOskAddressSubmit = null;
        _browserOsk?.Close();
    }
}
