using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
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
/// Global instant search overlay for Console Mode triggered by controller Search/Y or '/'.
/// Searches simultaneously across Games, Emulated ROMs, Friends, Achievements, Offers, and Quick Actions,
/// with both physical keyboard and on-screen controller keyboard support.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleSearchOverlay : Border
{
    private static readonly (string Id, string Label)[] FilterCategories =
    [
        ("all", "All"),
        ("games", "Games"),
        ("emulated", "ROMs"),
        ("friends", "Friends"),
        ("achievements", "Trophies"),
        ("offers", "Offers"),
        ("actions", "Actions")
    ];

    private readonly TextBox _queryBox;
    private readonly StackPanel _categoryStrip;
    private readonly ListBox _resultsList;
    private readonly TextBlock _countText;
    private readonly ConsoleSearchPanel _osk;
    private readonly StackPanel _hintsHost;
    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<FriendEntry> _friends = [];
    private IReadOnlyList<ConsoleTrophyEntry> _trophies = [];
    private IReadOnlyList<OfferTrackedProduct> _trackedOffers = [];
    private IReadOnlyList<GameOffer> _cachedOffers = [];
    private IReadOnlyList<(string Id, string Title, string Subtitle)> _quickActions = [];
    private List<ConsoleSearchResultItem> _visibleResults = [];
    private int _categoryIndex;
    private GamepadGlyphFamily _glyphFamily = GamepadGlyphFamily.Xbox;

    public event Action<ConsoleSearchResultItem>? ResultActivated;
    public event Action? Closed;
    public event Action? NavigateSoundRequested;
    public event Action? ConfirmSoundRequested;

    public ConsoleSearchOverlay()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(228, 10, 12, 18));
        Padding = new Thickness(48, 36);

        _queryBox = new TextBox
        {
            PlaceholderText = Loc.T("UiConsoleGlobalSearchPlaceholder", "Search games, ROMs, friends, trophies, offers, or quick actions…"),
            FontSize = 18,
            Padding = new Thickness(14, 10)
        };
        _queryBox.TextChanged += (_, _) => RebuildResults();
        _queryBox.KeyDown += OnQueryKeyDown;

        var oskBtn = new Button { Content = "⌨ On-Screen Keyboard", Padding = new Thickness(14, 10) };
        oskBtn.Click += (_, _) => OpenOnScreenKeyboard();

        var closeBtn = new Button { Content = Loc.T("UiClose", "Close"), Padding = new Thickness(14, 10) };
        closeBtn.Click += (_, _) => Close();

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 10
        };
        topBar.Children.Add(_queryBox);
        Grid.SetColumn(oskBtn, 1);
        topBar.Children.Add(oskBtn);
        Grid.SetColumn(closeBtn, 2);
        topBar.Children.Add(closeBtn);

        _categoryStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _countText = new TextBlock { FontSize = 13, Opacity = 0.78 };

        _resultsList = new ListBox
        {
            MinHeight = 320,
            MaxHeight = 460,
            Background = new SolidColorBrush(Color.FromArgb(185, 18, 22, 32)),
            BorderBrush = new SolidColorBrush(Color.Parse("#2F384D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };
        _resultsList.DoubleTapped += (_, _) => ActivateSelected();
        _resultsList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { ActivateSelected(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };

        _hintsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        RebuildHints();

        var card = new Border
        {
            MaxWidth = 960,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(24),
            Background = new SolidColorBrush(Color.FromArgb(245, 20, 24, 34)),
            BorderBrush = new SolidColorBrush(Color.Parse("#4B608A")),
            BorderThickness = new Thickness(1.5),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiConsoleGlobalSearch", "Global Console Search"), FontSize = 24, FontWeight = FontWeight.Bold },
                    topBar,
                    _categoryStrip,
                    _countText,
                    _resultsList,
                    _hintsHost
                }
            }
        };

        _osk = new ConsoleSearchPanel { IsVisible = false };
        _osk.Closed += submitted =>
        {
            _osk.IsVisible = false;
            if (submitted is not null)
                _queryBox.Text = submitted;
            _queryBox.Focus();
        };

        Child = new Grid { Children = { card, _osk } };
        RebuildCategories();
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
        IReadOnlyList<(string Id, string Title, string Subtitle)> quickActions,
        string initialQuery = "")
    {
        _games = games;
        _friends = friends;
        _trophies = trophies;
        _trackedOffers = trackedOffers;
        _cachedOffers = cachedOffers;
        _quickActions = quickActions;
        _categoryIndex = 0;
        _osk.IsVisible = false;
        _queryBox.Text = initialQuery;
        IsVisible = true;
        RebuildCategories();
        RebuildResults();
        _queryBox.Focus();
        _queryBox.CaretIndex = _queryBox.Text?.Length ?? 0;
    }

    public void Close()
    {
        if (!IsVisible) return;
        _osk.IsVisible = false;
        IsVisible = false;
        Closed?.Invoke();
    }

    public void HandleGamepad(GamepadNavigationAction action)
    {
        if (!IsVisible) return;
        if (_osk.IsVisible)
        {
            _osk.HandleGamepad(action);
            return;
        }

        switch (action)
        {
            case GamepadNavigationAction.Back:
                Close();
                break;
            case GamepadNavigationAction.Up:
                if (_visibleResults.Count > 0)
                {
                    _resultsList.SelectedIndex = Math.Max(0, _resultsList.SelectedIndex - 1);
                    _resultsList.ScrollIntoView(_resultsList.SelectedIndex);
                    NavigateSoundRequested?.Invoke();
                }
                break;
            case GamepadNavigationAction.Down:
                if (_visibleResults.Count > 0)
                {
                    _resultsList.SelectedIndex = Math.Min(_visibleResults.Count - 1, _resultsList.SelectedIndex + 1);
                    _resultsList.ScrollIntoView(_resultsList.SelectedIndex);
                    NavigateSoundRequested?.Invoke();
                }
                break;
            case GamepadNavigationAction.PrevTab:
            case GamepadNavigationAction.Left:
                _categoryIndex = (_categoryIndex - 1 + FilterCategories.Length) % FilterCategories.Length;
                RebuildCategories();
                RebuildResults();
                NavigateSoundRequested?.Invoke();
                break;
            case GamepadNavigationAction.NextTab:
            case GamepadNavigationAction.Right:
                _categoryIndex = (_categoryIndex + 1) % FilterCategories.Length;
                RebuildCategories();
                RebuildResults();
                NavigateSoundRequested?.Invoke();
                break;
            case GamepadNavigationAction.Search:
                OpenOnScreenKeyboard();
                break;
            case GamepadNavigationAction.Play:
                ActivateSelected();
                break;
        }
    }

    public bool HandleKeyDown(KeyEventArgs e)
    {
        if (!IsVisible) return false;
        if (_osk.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                _osk.IsVisible = false;
                _queryBox.Focus();
                return true;
            }
            return false;
        }

        switch (e.Key)
        {
            case Key.Escape:
                Close();
                return true;
            case Key.Down:
                if (_visibleResults.Count > 0)
                {
                    _resultsList.SelectedIndex = Math.Min(_visibleResults.Count - 1, _resultsList.SelectedIndex + 1);
                    _resultsList.ScrollIntoView(_resultsList.SelectedIndex);
                }
                return true;
            case Key.Up:
                if (_visibleResults.Count > 0)
                {
                    _resultsList.SelectedIndex = Math.Max(0, _resultsList.SelectedIndex - 1);
                    _resultsList.ScrollIntoView(_resultsList.SelectedIndex);
                }
                return true;
            case Key.Enter:
                ActivateSelected();
                return true;
            case Key.Tab:
                _categoryIndex = (_categoryIndex + 1) % FilterCategories.Length;
                RebuildCategories();
                RebuildResults();
                return true;
            default:
                return false;
        }
    }

    private void OpenOnScreenKeyboard()
    {
        _osk.Open(_queryBox.Text ?? "", Loc.T("UiConsoleGlobalSearch", "Global Console Search"));
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up or Key.Enter or Key.Escape)
        {
            if (HandleKeyDown(e))
                e.Handled = true;
        }
    }

    private void ActivateSelected()
    {
        var idx = _resultsList.SelectedIndex;
        if (idx < 0 || idx >= _visibleResults.Count) return;
        var chosen = _visibleResults[idx];
        ConfirmSoundRequested?.Invoke();
        Close();
        ResultActivated?.Invoke(chosen);
    }

    private void RebuildCategories()
    {
        _categoryStrip.Children.Clear();
        for (var i = 0; i < FilterCategories.Length; i++)
        {
            var idx = i;
            var btn = new Button
            {
                Content = FilterCategories[i].Label,
                Padding = new Thickness(12, 6),
                FontSize = 13
            };
            btn.Classes.Set("accent", i == _categoryIndex);
            btn.Click += (_, _) =>
            {
                _categoryIndex = idx;
                RebuildCategories();
                RebuildResults();
            };
            _categoryStrip.Children.Add(btn);
        }
    }

    private void RebuildHints()
    {
        _hintsHost.Children.Clear();
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Confirm, "Open"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Back, "Close"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Search, "On-Screen Keyboard"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintPair(_glyphFamily, ConsoleGlyphButton.PrevTab, ConsoleGlyphButton.NextTab, "Category"));
    }

    private void RebuildResults()
    {
        var q = (_queryBox.Text ?? "").Trim();
        var cat = FilterCategories[_categoryIndex].Id;
        var results = new List<ConsoleSearchResultItem>(48);
        var hasQuery = !string.IsNullOrWhiteSpace(q);

        static bool Matches(string? text, string query) =>
            !string.IsNullOrWhiteSpace(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);

        // 1. Games (non-emulated or all games)
        if (cat is "all" or "games")
        {
            foreach (var g in _games)
            {
                if (g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Emulador") && cat == "games") continue;
                if (!hasQuery || Matches(g.Title, q) || Matches(g.Platform, q) || Matches(g.Tags, q) || Matches(g.PrimaryStoreLabel, q))
                {
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.Game,
                        g.Title,
                        $"{g.PrimaryStoreLabel} · {g.Platform} · {(g.PlaytimeSeconds / 3600d):0.1} h",
                        "GAME",
                        g));
                    if (results.Count >= (cat == "all" ? 8 : 30)) break;
                }
            }
        }

        // 2. Emulated ROMs
        if (cat is "all" or "emulated")
        {
            var addedRoms = 0;
            foreach (var g in _games.Where(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Emulador")))
            {
                if (!hasQuery || Matches(g.Title, q) || Matches(g.Platform, q) || Matches(g.Tags, q))
                {
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.EmulatedRom,
                        g.Title,
                        $"Emulated · {g.Platform} · {(g.PlaytimeSeconds / 3600d):0.1} h",
                        "ROM",
                        g));
                    if (++addedRoms >= (cat == "all" ? 6 : 25)) break;
                }
            }
        }

        // 3. Friends
        if (cat is "all" or "friends")
        {
            var addedFriends = 0;
            foreach (var f in _friends)
            {
                if (!hasQuery || Matches(f.Name, q) || Matches(f.ActivityText, q) || Matches(f.GameTitle, q))
                {
                    var sub = !string.IsNullOrWhiteSpace(f.GameTitle)
                        ? $"Playing {f.GameTitle}"
                        : f.ActivityText;
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.Friend,
                        f.Name,
                        string.IsNullOrWhiteSpace(sub) ? f.Availability.ToString() : sub,
                        f.IsPlaying ? "IN-GAME" : (f.IsOnline ? "ONLINE" : "FRIEND"),
                        f));
                    if (++addedFriends >= (cat == "all" ? 5 : 25)) break;
                }
            }
        }

        // 4. Achievements
        if (cat is "all" or "achievements")
        {
            var gameLookup = _games.ToDictionary(g => g.Id, g => g.Title);
            var addedAch = 0;
            foreach (var t in _trophies)
            {
                gameLookup.TryGetValue(t.GameId, out var gTitle);
                if (!hasQuery || Matches(t.Achievement.Name, q) || Matches(t.Achievement.Description, q) || Matches(gTitle, q))
                {
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.Achievement,
                        t.Achievement.Name,
                        $"{gTitle ?? "Library"} · {(t.Achievement.IsUnlocked ? "Unlocked" : "Locked")}" +
                        (t.Achievement.RarityPercent is { } r ? $" · {r:0.#}%" : ""),
                        t.Achievement.IsUnlocked ? "🏆 UNLOCKED" : "TROPHY",
                        t));
                    if (++addedAch >= (cat == "all" ? 5 : 25)) break;
                }
            }
        }

        // 5. Offers (tracked + cached)
        if (cat is "all" or "offers")
        {
            var addedOffers = 0;
            foreach (var o in _trackedOffers)
            {
                if (!hasQuery || Matches(o.Title, q) || Matches(o.Store, q))
                {
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.Offer,
                        o.Title,
                        $"{o.Store} · Wishlisted" + (o.TargetPrice is { } tp ? $" · Alert ≤ {tp.ToDisplayString()}" : ""),
                        "WISHLIST",
                        o));
                    if (++addedOffers >= (cat == "all" ? 4 : 20)) break;
                }
            }
            foreach (var o in _cachedOffers)
            {
                if (addedOffers >= (cat == "all" ? 6 : 30)) break;
                if (!hasQuery || Matches(o.Title, q) || Matches(o.Store, q))
                {
                    var price = o.CurrentPrice?.ToDisplayString() ?? (o.Kind == GameOfferKind.Giveaway ? "Free" : "");
                    var disc = o.DiscountPercent is > 0 ? $" (-{o.DiscountPercent}%)" : "";
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.Offer,
                        o.Title,
                        $"{o.Store} · {price}{disc}",
                        "OFFER",
                        o));
                    addedOffers++;
                }
            }
        }

        // 6. Quick Actions
        if (cat is "all" or "actions")
        {
            foreach (var act in _quickActions)
            {
                if (!hasQuery || Matches(act.Title, q) || Matches(act.Subtitle, q))
                {
                    results.Add(new ConsoleSearchResultItem(
                        ConsoleSearchResultKind.QuickAction,
                        act.Title,
                        act.Subtitle,
                        "ACTION",
                        act.Id));
                }
            }
        }

        _visibleResults = results;
        var rows = new Control[results.Count];
        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            var badgeBg = item.Kind switch
            {
                ConsoleSearchResultKind.Game => "#2A4373",
                ConsoleSearchResultKind.EmulatedRom => "#4D3375",
                ConsoleSearchResultKind.Friend => "#1E5641",
                ConsoleSearchResultKind.Achievement => "#6B5218",
                ConsoleSearchResultKind.Offer => "#6A2B45",
                _ => "#2D3648"
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 12,
                Margin = new Thickness(4, 3)
            };
            row.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3),
                Background = new SolidColorBrush(Color.Parse(badgeBg)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = item.Badge, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brushes.White }
            });
            var textStack = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = item.Title, FontWeight = FontWeight.SemiBold, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = item.Subtitle, FontSize = 12, Opacity = 0.78, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };
            Grid.SetColumn(textStack, 1);
            row.Children.Add(textStack);
            rows[i] = row;
        }

        _resultsList.ItemsSource = rows;
        if (rows.Length > 0) _resultsList.SelectedIndex = 0;
        _countText.Text = rows.Length == 0
            ? (hasQuery ? $"No results for \"{q}\"." : "Type or use the on-screen keyboard to search everything.")
            : $"{rows.Length} result(s) across Games, ROMs, Friends, Trophies, Offers & Actions";
    }
}
