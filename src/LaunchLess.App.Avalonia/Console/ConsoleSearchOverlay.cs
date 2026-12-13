using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public enum ConsoleSearchResultKind
{
    Game,
    EmulatedRom,
    Friend,
    Achievement,
    Offer,
    QuickAction
}

public sealed record ConsoleSearchResultItem(
    ConsoleSearchResultKind Kind,
    string Title,
    string Subtitle,
    string Badge,
    object? Payload);

/// <summary>
/// Windows-matching 2-column Banded Global Search Overlay for Console Mode:
/// Left column: 36px title, 62px Accent-bordered search box, 2x2 Recent Searches, always-visible 5-row OSK.
/// Right column: Visual artwork result bands (Games covers, 16:9 Offers tiles, Friends, Achievements & Actions).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleSearchOverlay : Border
{
    private static readonly string[][] OskRows =
    [
        ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
        ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"],
        ["a", "s", "d", "f", "g", "h", "j", "k", "l", "⌫"],
        ["z", "x", "c", "v", "b", "n", "m", "-", ".", "_"]
    ];

    private readonly TextBox _queryBox;
    private readonly WrapPanel _recentsHost;
    private readonly StackPanel _bandsHost;
    private readonly TextBlock _countText;
    private readonly StackPanel _hintsHost;
    private readonly List<string> _recentQueries = [];
    private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private (Game Game, string FoldedTitle, string FoldedPlatform, string FoldedStore)[] _indexedGames = [];
    private (FriendEntry Friend, string FoldedName, string FoldedGame)[] _indexedFriends = [];
    private (GameOffer Offer, string FoldedTitle, string FoldedStore)[] _indexedOffers = [];
    private (string Id, string Title, string Subtitle, string FoldedTitle, string FoldedSubtitle)[] _indexedActions = [];
    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<FriendEntry> _friends = [];
    private IReadOnlyList<ConsoleTrophyEntry> _trophies = [];
    private IReadOnlyList<OfferTrackedProduct> _trackedOffers = [];
    private IReadOnlyList<GameOffer> _cachedOffers = [];
    private IReadOnlyList<(string Id, string Title, string Subtitle)> _quickActions = [];
    private CancellationTokenSource? _searchRenderCts;
    private bool _suppressQueryDebounce;
    private List<ConsoleSearchResultItem> _visibleResults = [];
    private List<Border> _resultCards = [];
    private int _selectedResultIndex;
    private GamepadGlyphFamily _glyphFamily = GamepadGlyphFamily.Xbox;

    public event Action<ConsoleSearchResultItem>? ResultActivated;
    public event Action? Closed;
    public event Action? NavigateSoundRequested;
    public event Action? ConfirmSoundRequested;

    public ConsoleSearchOverlay()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(232, 8, 8, 10));
        Padding = new Thickness(44, 34, 44, 24);

        _queryBox = new TextBox
        {
            PlaceholderText = Loc.T("UiConsoleGlobalSearchPlaceholder", "Search games, offers, friends, actions…"),
            FontSize = 22,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (IsVisible) RebuildResults();
        };
        _queryBox.TextChanged += (_, _) =>
        {
            if (_suppressQueryDebounce) return;
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        };
        _queryBox.KeyDown += OnQueryKeyDown;

        var clearQueryBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconClose, "Clear search", () => { _queryBox.Text = ""; _queryBox.Focus(); }, size: 38, iconSize: 14, circular: true);
        clearQueryBtn.Background = Brushes.Transparent;
        clearQueryBtn.BorderThickness = new Thickness(0);

        var fieldBorder = new Border
        {
            Height = 62,
            CornerRadius = new CornerRadius(6),
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.AccentBrush,
            BorderThickness = new Thickness(2),
            Padding = new Thickness(16, 0, 10, 0),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 12,
                Children =
                {
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconSearch, 22, ConsoleThemeHelper.MutedBrush, 2.0),
                    new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Child = _queryBox },
                    new Border { [Grid.ColumnProperty] = 2, VerticalAlignment = VerticalAlignment.Center, Child = clearQueryBtn }
                }
            }
        };

        _recentsHost = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };

        // Always-visible 5-row embedded OSK matching Windows ConsoleSearchOverlay!
        var oskPanel = BuildEmbeddedOsk();

        var leftCol = new StackPanel
        {
            Width = 540,
            Spacing = 16,
            VerticalAlignment = VerticalAlignment.Top,
            Children =
            {
                new TextBlock { Text = Loc.T("UiSearch", "Search"), FontSize = 36, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                fieldBorder,
                _recentsHost,
                oskPanel
            }
        };

        _countText = new TextBlock { FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush };
        _bandsHost = new StackPanel { Spacing = 20, Margin = new Thickness(0, 4, 8, 24) };

        var closeTopBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconClose, Loc.T("UiClose", "Close"), Close, size: 44, iconSize: 18, circular: true);

        var rightCol = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new Border { [DockPanel.DockProperty] = Dock.Right, Child = closeTopBtn },
                        _countText
                    }
                },
                new ScrollViewer
                {
                    [Grid.RowProperty] = 1,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = _bandsHost
                }
            }
        };

        var columnsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 44,
            Children =
            {
                leftCol,
                new Border { [Grid.ColumnProperty] = 1, Child = rightCol }
            }
        };

        _hintsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        RebuildHints();

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 16,
            Children =
            {
                columnsGrid,
                new Border { [Grid.RowProperty] = 1, Child = _hintsHost }
            }
        };

        Child = root;
        PointerPressed += (_, e) => { if (e.Source == this) Close(); };
    }

    private StackPanel BuildEmbeddedOsk()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var rowKeys in OskRows)
        {
            var row = new UniformGrid { Columns = rowKeys.Length };
            foreach (var k in rowKeys)
            {
                var captured = k;
                var keyBtn = new Button
                {
                    Content = new TextBlock
                    {
                        Text = captured.ToUpperInvariant(),
                        FontSize = 17,
                        FontWeight = FontWeight.Medium,
                        Foreground = ConsoleThemeHelper.TextBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    Height = 50,
                    Margin = new Thickness(3),
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                keyBtn.Click += (_, _) =>
                {
                    NavigateSoundRequested?.Invoke();
                    if (captured == "⌫")
                    {
                        var cur = _queryBox.Text ?? "";
                        if (cur.Length > 0) _queryBox.Text = cur[..^1];
                    }
                    else
                    {
                        _queryBox.Text = (_queryBox.Text ?? "") + captured;
                    }
                    _queryBox.CaretIndex = (_queryBox.Text ?? "").Length;
                };
                row.Children.Add(keyBtn);
            }
            panel.Children.Add(row);
        }

        // Row 5: Space | Clear | Accept
        var bottomRow = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*,*"), ColumnSpacing = 8, Margin = new Thickness(3, 2, 3, 0) };
        var spaceBtn = ConsoleThemeHelper.MakeConsoleButton("Space", () =>
        {
            NavigateSoundRequested?.Invoke();
            _queryBox.Text = (_queryBox.Text ?? "") + " ";
            _queryBox.CaretIndex = (_queryBox.Text ?? "").Length;
        }, minHeight: 48, fontSize: 15, cornerRadius: 6);
        spaceBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var clearBtn = ConsoleThemeHelper.MakeConsoleButton("Clear", () =>
        {
            NavigateSoundRequested?.Invoke();
            _queryBox.Text = "";
        }, minHeight: 48, fontSize: 15, cornerRadius: 6);
        clearBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var doneBtn = ConsoleThemeHelper.MakeConsoleButton("Open top", ActivateSelected, primary: true, minHeight: 48, fontSize: 15, cornerRadius: 6);
        doneBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        bottomRow.Children.Add(spaceBtn);
        Grid.SetColumn(clearBtn, 1);
        bottomRow.Children.Add(clearBtn);
        Grid.SetColumn(doneBtn, 2);
        bottomRow.Children.Add(doneBtn);
        panel.Children.Add(bottomRow);
        return panel;
    }

    public void UpdateGlyphFamily(GamepadGlyphFamily family)
    {
        _glyphFamily = family;
        RebuildHints();
    }

    public void Open(
        IReadOnlyList<Game> games,
        IReadOnlyList<FriendEntry> friends,
        IReadOnlyList<ConsoleTrophyEntry> trophies,
        IReadOnlyList<OfferTrackedProduct> trackedOffers,
        IReadOnlyList<GameOffer> cachedOffers,
        IReadOnlyList<(string Id, string Title, string Subtitle)> quickActions)
    {
        _games = games;
        _friends = friends;
        _trophies = trophies;
        _trackedOffers = trackedOffers;
        _cachedOffers = cachedOffers;
        _quickActions = quickActions;

        // Pre-fold search keys once on Open so typing never repeats FormD Unicode normalization across thousands of items.
        _indexedGames = new (Game, string, string, string)[games.Count];
        for (var i = 0; i < games.Count; i++)
        {
            var g = games[i];
            _indexedGames[i] = (g, FoldSearch(g.Title), FoldSearch(g.Platform), FoldSearch(g.PrimaryStoreLabel));
        }
        _indexedFriends = new (FriendEntry, string, string)[friends.Count];
        for (var i = 0; i < friends.Count; i++)
        {
            var f = friends[i];
            _indexedFriends[i] = (f, FoldSearch(f.Name), FoldSearch(f.GameTitle));
        }
        _indexedOffers = new (GameOffer, string, string)[cachedOffers.Count];
        for (var i = 0; i < cachedOffers.Count; i++)
        {
            var o = cachedOffers[i];
            _indexedOffers[i] = (o, FoldSearch(o.Title), FoldSearch(o.Store));
        }
        _indexedActions = new (string, string, string, string, string)[quickActions.Count];
        for (var i = 0; i < quickActions.Count; i++)
        {
            var a = quickActions[i];
            _indexedActions[i] = (a.Id, a.Title, a.Subtitle, FoldSearch(a.Title), FoldSearch(a.Subtitle));
        }

        _selectedResultIndex = 0;
        _searchDebounceTimer.Stop();
        _suppressQueryDebounce = true;
        _queryBox.Text = "";
        _suppressQueryDebounce = false;
        RebuildRecents();
        RebuildResults();
        IsVisible = true;
        _queryBox.Focus();
    }

    public void Close()
    {
        if (!IsVisible) return;
        _searchDebounceTimer.Stop();
        CancelSearchRenderLoads();
        IsVisible = false;
        Closed?.Invoke();
    }

    private void CancelSearchRenderLoads()
    {
        try { _searchRenderCts?.Cancel(); } catch { }
        try { _searchRenderCts?.Dispose(); } catch { }
        _searchRenderCts = null;
    }

    public bool HandleKeyDown(KeyEventArgs e)
    {
        if (!IsVisible) return false;
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                return true;
            case Key.Enter:
                ActivateSelected();
                return true;
            case Key.Down:
                StepSelection(1);
                return true;
            case Key.Up:
                StepSelection(-1);
                return true;
            default:
                return false;
        }
    }

    public void HandleGamepad(GamepadNavigationAction action)
    {
        if (!IsVisible) return;
        switch (action)
        {
            case GamepadNavigationAction.Back or GamepadNavigationAction.Search:
                Close();
                break;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Left:
                StepSelection(-1);
                break;
            case GamepadNavigationAction.Down or GamepadNavigationAction.Right:
                StepSelection(1);
                break;
            case GamepadNavigationAction.Play:
                ActivateSelected();
                break;
        }
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Enter) { ActivateSelected(); e.Handled = true; }
        else if (e.Key == Key.Down) { StepSelection(1); e.Handled = true; }
        else if (e.Key == Key.Up) { StepSelection(-1); e.Handled = true; }
    }

    private void StepSelection(int delta)
    {
        if (_visibleResults.Count == 0) return;
        _selectedResultIndex = (_selectedResultIndex + delta + _visibleResults.Count) % _visibleResults.Count;
        NavigateSoundRequested?.Invoke();
        UpdateResultFocusVisuals();
    }

    private void ActivateSelected()
    {
        if (_selectedResultIndex < 0 || _selectedResultIndex >= _visibleResults.Count) return;
        var item = _visibleResults[_selectedResultIndex];
        var q = _queryBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(q))
        {
            _recentQueries.RemoveAll(r => r.Equals(q, StringComparison.OrdinalIgnoreCase));
            _recentQueries.Insert(0, q);
            if (_recentQueries.Count > 4) _recentQueries.RemoveAt(_recentQueries.Count - 1);
        }
        ConfirmSoundRequested?.Invoke();
        IsVisible = false;
        ResultActivated?.Invoke(item);
    }

    private void RebuildRecents()
    {
        _recentsHost.Children.Clear();
        foreach (var recent in _recentQueries.Take(4))
        {
            var captured = recent;
            var chip = ConsoleThemeHelper.MakeChipButton(captured, false, () =>
            {
                _queryBox.Text = captured;
                _queryBox.CaretIndex = captured.Length;
            }, fontSize: 14, minHeight: 38);
            chip.CornerRadius = new CornerRadius(6);
            _recentsHost.Children.Add(chip);
        }
    }

    private void RebuildHints()
    {
        _hintsHost.Children.Clear();
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Confirm, "Open"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Back, "Close"));
    }

    private static string FoldSearch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static bool Matches(string? hay, string foldedQuery) =>
        !string.IsNullOrEmpty(hay) && FoldSearch(hay).Contains(foldedQuery, StringComparison.Ordinal);

    private void RebuildResults()
    {
        CancelSearchRenderLoads();
        _searchRenderCts = new CancellationTokenSource();
        var renderToken = _searchRenderCts.Token;

        var rawQuery = _queryBox.Text?.Trim() ?? "";
        var folded = FoldSearch(rawQuery);
        var hasQuery = folded.Length > 0;

        _bandsHost.Children.Clear();
        _visibleResults.Clear();
        _resultCards.Clear();
        _selectedResultIndex = 0;

        // 1. Games Band (cover-art grid, up to 10)
        var gameHits = (hasQuery
            ? _indexedGames
                .Where(g => g.FoldedTitle.Contains(folded, StringComparison.Ordinal)
                    || g.FoldedPlatform.Contains(folded, StringComparison.Ordinal)
                    || g.FoldedStore.Contains(folded, StringComparison.Ordinal))
                .Select(g => g.Game)
            : _games.OrderByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenByDescending(g => g.PlaytimeSeconds))
            .Take(10)
            .ToArray();

        if (gameHits.Length > 0)
        {
            var grid = new WrapPanel { ItemSpacing = 12, LineSpacing = 14 };
            foreach (var g in gameHits)
            {
                var captured = g;
                var idx = _visibleResults.Count;
                var isRom = captured.SourceCopies.Any(c => !c.IsRetired && string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase));
                var item = new ConsoleSearchResultItem(
                    isRom ? ConsoleSearchResultKind.EmulatedRom : ConsoleSearchResultKind.Game,
                    captured.Title,
                    $"{captured.PrimaryStoreLabel} · {captured.Platform}",
                    isRom ? "ROM" : "GAME",
                    captured);
                _visibleResults.Add(item);

                var coverImg = new Image { Stretch = Stretch.UniformToFill };
                var cands = AvaloniaArtworkCache.GetCoverCandidates(captured);
                if (cands.Count > 0) AvaloniaArtworkCache.LoadIntoImage(coverImg, cands, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, null, renderToken);

                var card = new Border
                {
                    Width = 136,
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                Height = 172,
                                Background = ConsoleThemeHelper.RaisedBrush,
                                Child = new Grid
                                {
                                    Children =
                                    {
                                        new TextBlock { Text = captured.Initials, FontSize = 24, FontWeight = FontWeight.Light, Foreground = ConsoleThemeHelper.MutedBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                                        coverImg
                                    }
                                }
                            },
                            new TextBlock
                            {
                                Text = captured.Title,
                                FontSize = 13,
                                FontWeight = FontWeight.SemiBold,
                                Foreground = ConsoleThemeHelper.TextBrush,
                                Margin = new Thickness(8, 6, 8, 8),
                                TextTrimming = TextTrimming.CharacterEllipsis
                            }
                        }
                    }
                };
                card.PointerPressed += (_, _) => { _selectedResultIndex = idx; ActivateSelected(); };
                _resultCards.Add(card);
                grid.Children.Add(card);
            }

            _bandsHost.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = hasQuery ? "Games" : "Recently played", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    grid
                }
            });
        }

        // 2. Offers Band (16:9 deal tiles, up to 6)
        var offerHits = (hasQuery
            ? _indexedOffers
                .Where(o => o.FoldedTitle.Contains(folded, StringComparison.Ordinal) || o.FoldedStore.Contains(folded, StringComparison.Ordinal))
                .Select(o => o.Offer)
            : _cachedOffers.Where(o => o.IsDiscount).OrderByDescending(o => o.DiscountPercent ?? 0))
            .Take(6)
            .ToArray();

        if (offerHits.Length > 0)
        {
            var grid = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
            foreach (var offer in offerHits)
            {
                var captured = offer;
                var idx = _visibleResults.Count;
                _visibleResults.Add(new ConsoleSearchResultItem(ConsoleSearchResultKind.Offer, captured.Title, $"{captured.Store} · {captured.CardPriceLabel}", "OFFER", captured));

                var img = new Image { Stretch = Stretch.UniformToFill };
                var imgUrl = captured.HeroImageUrl ?? captured.ImageUrl ?? captured.CoverImageUrl;
                if (!string.IsNullOrWhiteSpace(imgUrl))
                    AvaloniaArtworkCache.LoadIntoImage(img, [imgUrl], AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth, null, renderToken);

                var card = new Border
                {
                    Width = 228,
                    Height = 128,
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        Children =
                        {
                            img,
                            new Border
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Height = 72,
                                Background = new LinearGradientBrush
                                {
                                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                                    GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(235, 0, 0, 0), 1)]
                                }
                            },
                            new StackPanel
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Margin = new Thickness(10, 0, 10, 8),
                                Spacing = 2,
                                Children =
                                {
                                    new TextBlock { Text = captured.Title, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new StackPanel
                                    {
                                        Orientation = Orientation.Horizontal,
                                        Spacing = 6,
                                        Children =
                                        {
                                            new Border
                                            {
                                                IsVisible = !string.IsNullOrWhiteSpace(captured.ShortKindLabel),
                                                Background = ConsoleThemeHelper.DiscountBgBrush,
                                                CornerRadius = new CornerRadius(3),
                                                Padding = new Thickness(5, 1),
                                                Child = new TextBlock { Text = captured.ShortKindLabel, FontSize = 10, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush }
                                            },
                                            new TextBlock { Text = captured.CardPriceLabel, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
                                        }
                                    }
                                }
                            }
                        }
                    }
                };
                card.PointerPressed += (_, _) => { _selectedResultIndex = idx; ActivateSelected(); };
                _resultCards.Add(card);
                grid.Children.Add(card);
            }

            _bandsHost.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Offers", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    grid
                }
            });
        }

        // 3. Friends Band (when query matches or online friends exist)
        var friendHits = (hasQuery
            ? _indexedFriends
                .Where(f => f.FoldedName.Contains(folded, StringComparison.Ordinal) || f.FoldedGame.Contains(folded, StringComparison.Ordinal))
                .Select(f => f.Friend)
            : _friends.Where(f => f.Availability is FriendAvailability.Playing or FriendAvailability.Online))
            .Take(4)
            .ToArray();

        if (friendHits.Length > 0)
        {
            var grid = new WrapPanel { ItemSpacing = 12, LineSpacing = 10 };
            foreach (var f in friendHits)
            {
                var captured = f;
                var idx = _visibleResults.Count;
                _visibleResults.Add(new ConsoleSearchResultItem(ConsoleSearchResultKind.Friend, captured.Name, captured.GameTitle ?? captured.Availability.ToString(), "FRIEND", captured));
                var card = new Border
                {
                    Width = 228,
                    CornerRadius = new CornerRadius(6),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 10),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = captured.Name, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = !string.IsNullOrWhiteSpace(captured.GameTitle) ? $"Playing {captured.GameTitle}" : captured.Availability.ToString(), FontSize = 12, Foreground = captured.Availability == FriendAvailability.Playing ? ConsoleThemeHelper.SuccessBrush : ConsoleThemeHelper.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }
                        }
                    }
                };
                card.PointerPressed += (_, _) => { _selectedResultIndex = idx; ActivateSelected(); };
                _resultCards.Add(card);
                grid.Children.Add(card);
            }
            _bandsHost.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Friends", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    grid
                }
            });
        }

        // 4. Settings & Quick Actions Band
        var actionHits = (hasQuery
            ? _indexedActions
                .Where(a => a.FoldedTitle.Contains(folded, StringComparison.Ordinal) || a.FoldedSubtitle.Contains(folded, StringComparison.Ordinal))
                .Select(a => (a.Id, a.Title, a.Subtitle))
            : _quickActions)
            .Take(6)
            .ToArray();

        if (actionHits.Length > 0)
        {
            var grid = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
            foreach (var act in actionHits)
            {
                var captured = act;
                var idx = _visibleResults.Count;
                _visibleResults.Add(new ConsoleSearchResultItem(ConsoleSearchResultKind.QuickAction, captured.Title, captured.Subtitle, "ACTION", captured.Id));
                var card = new Border
                {
                    Width = 228,
                    CornerRadius = new CornerRadius(6),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 10),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = captured.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = captured.Subtitle, FontSize = 11.5, Foreground = ConsoleThemeHelper.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }
                        }
                    }
                };
                card.PointerPressed += (_, _) => { _selectedResultIndex = idx; ActivateSelected(); };
                _resultCards.Add(card);
                grid.Children.Add(card);
            }
            _bandsHost.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Settings & Quick Actions", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    grid
                }
            });
        }

        _countText.Text = _visibleResults.Count == 0
            ? (hasQuery ? $"No results for \"{rawQuery}\"." : "Type or use the keyboard to search games, offers, friends and settings.")
            : $"{_visibleResults.Count} result(s)";
        UpdateResultFocusVisuals();
    }

    private void UpdateResultFocusVisuals()
    {
        for (var i = 0; i < _resultCards.Count; i++)
        {
            var sel = i == _selectedResultIndex;
            _resultCards[i].BorderBrush = sel ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.LineBrush;
            _resultCards[i].BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (sel) _resultCards[i].BringIntoView();
        }
    }
}
