using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Interactive animated game wheel for Console Home ("Surprise me") with real game cover artwork,
/// live/cached HowLongToBeat main story hours, category filter chips, and decelerating spin animation.
/// </summary>
public sealed class SurpriseWheelView : Border
{
    private readonly Image _coverImage;
    private readonly TextBlock _coverFallbackText;
    private readonly TextBlock _prevText;
    private readonly TextBlock _selectedText;
    private readonly TextBlock _nextText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _hltbText;
    private readonly Border _slotBorder;
    private readonly ScaleTransform _slotScale = new(1.0, 1.0);
    private readonly Button _spinButton;
    private readonly Button _playButton;
    private readonly Button _detailsButton;
    private readonly StackPanel _filterRow;
    private readonly DispatcherTimer _spinTimer = new();
    private readonly Dictionary<long, GameHowLongToBeat> _hltbCache = [];
    private LibraryStore? _store;
    private IReadOnlyList<Game> _allGames = [];
    private IReadOnlyList<Game> _pool = [];
    private string _activeFilter = "all";
    private int _currentIndex;
    private int _remainingTicks;
    private Bitmap? _activeCoverBitmap;
    private CancellationTokenSource? _hltbFetchCts;

    public event Action<Game>? PlayRequested;
    public event Action<Game>? DetailsRequested;
    public event Action? TickSoundRequested;

    public Game? SelectedGame => _pool.Count > 0 ? _pool[_currentIndex % _pool.Count] : null;

    public SurpriseWheelView()
    {
        Classes.Add("card");
        Padding = new Thickness(24);

        _coverImage = new Image { Width = 112, Height = 156, Stretch = Stretch.UniformToFill };
        _coverFallbackText = new TextBlock
        {
            Text = "🎲",
            FontSize = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7
        };
        var coverHost = new Border
        {
            Width = 112,
            Height = 156,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#1F2636")),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 122, 162, 247)),
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _coverFallbackText, _coverImage } }
        };

        _prevText = new TextBlock { FontSize = 15, Opacity = 0.45, TextTrimming = TextTrimming.CharacterEllipsis };
        _selectedText = new TextBlock { FontSize = 26, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
        _nextText = new TextBlock { FontSize = 15, Opacity = 0.45, TextTrimming = TextTrimming.CharacterEllipsis };
        _metaText = new TextBlock { FontSize = 14, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
        _hltbText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#8BE9FD")),
            TextWrapping = TextWrapping.Wrap
        };

        var slotGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 18
        };
        slotGrid.Children.Add(coverHost);
        var infoStack = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _prevText, _selectedText, _metaText, _hltbText, _nextText }
        };
        Grid.SetColumn(infoStack, 1);
        slotGrid.Children.Add(infoStack);

        _slotBorder = new Border
        {
            Classes = { "console-tile", "focused" },
            MinWidth = 480,
            MaxWidth = 760,
            Padding = new Thickness(20, 16),
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(200, 22, 28, 42)),
            BorderBrush = new SolidColorBrush(Color.Parse("#7AA2F7")),
            BorderThickness = new Thickness(2),
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _slotScale,
            Child = slotGrid
        };

        _filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        RebuildFilterChips();

        _spinButton = new Button { Content = "🎲 Spin wheel", Classes = { "accent" }, MinWidth = 148, Padding = new Thickness(18, 10) };
        _spinButton.Click += (_, _) => StartSpin();
        _playButton = new Button { Content = "▶ Play selected", MinWidth = 148, Padding = new Thickness(18, 10), IsEnabled = false };
        _playButton.Click += (_, _) => { if (SelectedGame is { } g) PlayRequested?.Invoke(g); };
        _detailsButton = new Button { Content = "Open Game Page", MinWidth = 148, Padding = new Thickness(16, 10), IsEnabled = false };
        _detailsButton.Click += (_, _) => { if (SelectedGame is { } g) DetailsRequested?.Invoke(g); };

        Child = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = Loc.T("UiSurpriseMe", "Surprise Wheel"), Classes = { "h2" }, HorizontalAlignment = HorizontalAlignment.Center },
                _filterRow,
                _slotBorder,
                new WrapPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    ItemSpacing = 12,
                    LineSpacing = 8,
                    Children = { _spinButton, _playButton, _detailsButton }
                }
            }
        };

        _spinTimer.Tick += (_, _) => AdvanceSpin();
    }

    public void AttachStore(LibraryStore store)
    {
        _store = store;
        _ = LoadCachedHltbAsync();
    }

    public void SetPool(IReadOnlyList<Game> games)
    {
        _allGames = games ?? [];
        ApplyFilter();
        if (_store is not null) _ = LoadCachedHltbAsync();
    }

    public void StartSpin()
    {
        if (_pool.Count == 0)
        {
            _selectedText.Text = "No eligible games in this filter.";
            return;
        }
        _hltbFetchCts?.Cancel();
        _remainingTicks = 20 + Random.Shared.Next(12);
        _spinTimer.Interval = TimeSpan.FromMilliseconds(45);
        _playButton.IsEnabled = false;
        _detailsButton.IsEnabled = false;
        _slotScale.ScaleX = _slotScale.ScaleY = 0.99;
        _spinTimer.Start();
    }

    private void RebuildFilterChips()
    {
        _filterRow.Children.Clear();
        foreach (var (id, label) in new[] { ("all", "All"), ("favorites", "Favorites"), ("unplayed", "Unplayed"), ("short", "Quick Play") })
        {
            var captured = id;
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(12, 6),
                FontSize = 12
            };
            btn.Classes.Set("accent", _activeFilter == id);
            btn.Click += (_, _) =>
            {
                _activeFilter = captured;
                RebuildFilterChips();
                ApplyFilter();
            };
            _filterRow.Children.Add(btn);
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<Game> seq = _allGames;
        seq = _activeFilter switch
        {
            "favorites" => seq.Where(g => g.IsFavorite),
            "unplayed" => seq.Where(g => g.PlaytimeSeconds < 300),
            "short" => seq.Where(g => _hltbCache.TryGetValue(g.Id, out var h) && h.MainStoryMinutes is > 0 and <= 720),
            _ => seq
        };
        _pool = seq.ToArray();
        if (_pool.Count == 0 && _activeFilter == "short")
            _pool = _allGames;
        _currentIndex = _pool.Count > 0 ? Math.Clamp(_currentIndex, 0, _pool.Count - 1) : 0;
        RenderSlot(fetchLiveHltb: false);
    }

    private void AdvanceSpin()
    {
        if (_pool.Count == 0) { _spinTimer.Stop(); return; }
        _currentIndex = (_currentIndex + 1) % _pool.Count;
        RenderSlot(fetchLiveHltb: false);
        TickSoundRequested?.Invoke();
        _remainingTicks--;

        // Smooth deceleration curve
        if (_remainingTicks <= 3) _spinTimer.Interval = TimeSpan.FromMilliseconds(220);
        else if (_remainingTicks <= 7) _spinTimer.Interval = TimeSpan.FromMilliseconds(140);
        else if (_remainingTicks <= 12) _spinTimer.Interval = TimeSpan.FromMilliseconds(85);

        if (_remainingTicks <= 0)
        {
            _spinTimer.Stop();
            _slotScale.ScaleX = _slotScale.ScaleY = 1.02;
            DispatcherTimer.RunOnce(() => _slotScale.ScaleX = _slotScale.ScaleY = 1.0, TimeSpan.FromMilliseconds(220));
            _playButton.IsEnabled = true;
            _detailsButton.IsEnabled = true;
            RenderSlot(fetchLiveHltb: true);
        }
    }

    private void RenderSlot(bool fetchLiveHltb)
    {
        if (_pool.Count == 0)
        {
            _prevText.Text = "";
            _selectedText.Text = "Ready to spin";
            _nextText.Text = "";
            _metaText.Text = "";
            _hltbText.Text = "";
            SetCoverPath(null);
            _playButton.IsEnabled = false;
            _detailsButton.IsEnabled = false;
            return;
        }
        var prev = _pool[(_currentIndex - 1 + _pool.Count) % _pool.Count];
        var curr = _pool[_currentIndex];
        var next = _pool[(_currentIndex + 1) % _pool.Count];

        _prevText.Text = _pool.Count > 1 ? $"▲ {prev.Title}" : "";
        _selectedText.Text = curr.Title;
        _nextText.Text = _pool.Count > 1 ? $"▼ {next.Title}" : "";
        _metaText.Text = $"{curr.PrimaryStoreLabel} · {curr.Platform} · {(curr.PlaytimeSeconds / 3600d):0.1} h · {curr.CompletionStatusLabel}";

        var coverPath = !string.IsNullOrWhiteSpace(curr.CoverPath) && File.Exists(curr.CoverPath) ? curr.CoverPath
            : !string.IsNullOrWhiteSpace(curr.MetadataCoverPath) && File.Exists(curr.MetadataCoverPath) ? curr.MetadataCoverPath
            : (!string.IsNullOrWhiteSpace(curr.ArtworkSource) && File.Exists(curr.ArtworkSource) ? curr.ArtworkSource : null);
        SetCoverPath(coverPath);

        if (_hltbCache.TryGetValue(curr.Id, out var hltb) && hltb.HasAnyEstimate)
        {
            _hltbText.Text = $"⏱ HLTB Main: {hltb.MainStoryLabel}  ·  Main+Extra: {hltb.MainExtraLabel}";
        }
        else if (fetchLiveHltb && _store is not null)
        {
            _hltbText.Text = "⏱ Checking HowLongToBeat…";
            _ = FetchLiveHltbForGameAsync(curr);
        }
        else
        {
            _hltbText.Text = "⏱ HLTB: Spin to check main story length";
        }

        var idle = !_spinTimer.IsEnabled;
        _playButton.IsEnabled = idle;
        _detailsButton.IsEnabled = idle;
    }

    private void SetCoverPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _coverImage.Source = null;
            _coverFallbackText.IsVisible = true;
            _activeCoverBitmap?.Dispose();
            _activeCoverBitmap = null;
            return;
        }
        try
        {
            using var stream = File.OpenRead(path);
            var bmp = Bitmap.DecodeToWidth(stream, 220);
            var old = _activeCoverBitmap;
            _activeCoverBitmap = bmp;
            _coverImage.Source = bmp;
            _coverFallbackText.IsVisible = false;
            old?.Dispose();
        }
        catch
        {
            _coverImage.Source = null;
            _coverFallbackText.IsVisible = true;
        }
    }

    private async Task LoadCachedHltbAsync()
    {
        if (_store is null || _allGames.Count == 0) return;
        try
        {
            var map = await _store.GetHowLongToBeatMapAsync(_allGames.Select(g => g.Id).ToArray());
            foreach (var (id, value) in map)
                _hltbCache[id] = value;
            Dispatcher.UIThread.Post(() => RenderSlot(fetchLiveHltb: false));
        }
        catch { }
    }

    private async Task FetchLiveHltbForGameAsync(Game game)
    {
        if (_store is null) return;
        _hltbFetchCts?.Cancel();
        _hltbFetchCts?.Dispose();
        _hltbFetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = _hltbFetchCts.Token;
        try
        {
            using var hltb = new HowLongToBeatService(_store);
            var result = await hltb.GetOrFetchAsync(game.Id, game.Title, forceRefresh: false, ct: ct);
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (SelectedGame?.Id != game.Id) return;
                if (result is not null && result.HasAnyEstimate)
                {
                    _hltbCache[game.Id] = result;
                    _hltbText.Text = $"⏱ HLTB Main: {result.MainStoryLabel}  ·  Main+Extra: {result.MainExtraLabel}";
                }
                else
                {
                    _hltbText.Text = "⏱ HLTB: No estimate available";
                }
            });
        }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (SelectedGame?.Id == game.Id)
                    _hltbText.Text = "⏱ HLTB unavailable offline";
            });
        }
    }
}
