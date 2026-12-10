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
    private static readonly SolidColorBrush ConsoleFocusWhiteBrush = new(Color.Parse("#F5F5F5"));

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
            AvaloniaArtworkCache.LoadIntoImage(coverImg, coverCandidates, 320, ok => { if (ok) coverFallback.IsVisible = false; }, _lifetime.Token);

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
            _libraryInPagerBar = false;
            _libraryPageTileIndex = localIndex;
            _selectedGame = game;
            UpdateLibraryFocusVisuals();
        };
        card.PointerPressed += (_, e) =>
        {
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
            var focused = !_libraryInPagerBar && i == _libraryPageTileIndex;
            var (card, game) = _libraryPageTiles[i];
            card.BorderBrush = focused ? ConsoleFocusWhiteBrush : Brushes.Transparent;
            card.Background = focused ? new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)) : Brushes.Transparent;
            if (focused) _selectedGame = game;
        }
        for (var i = 0; i < _libraryPagerButtons.Count; i++)
        {
            var focused = _libraryInPagerBar && i == _libraryPagerIndex;
            var btn = _libraryPagerButtons[i].Button;
            btn.BorderBrush = focused ? ConsoleFocusWhiteBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(focused ? 2.5 : 1);
        }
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
            return false;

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
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores)) return;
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