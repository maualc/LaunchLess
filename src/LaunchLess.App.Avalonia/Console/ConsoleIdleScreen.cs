using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// One slide of the Console idle screen: a game's artwork, optional title logo, store chips, playtime, and last played date.
/// Mirrors Windows ConsoleIdleSlide 1:1.
/// </summary>
public sealed record ConsoleIdleSlide(
    string Picture,
    string? Logo,
    string Title,
    IReadOnlyList<string> Stores,
    string Playtime,
    string? LastPlayed,
    Game? Source = null);

/// <summary>
/// Fullscreen Console idle screen matching Windows ConsoleIdleScreen 1:1:
/// - Fullscreen game artwork with 12 s turns, 1.8 s crossfade, and 1.0 → 1.08 slow zoom from randomized focal points
/// - Fullscreen dim (#5C000000) + bottom 420 px gradient shade (0 → #B8000000)
/// - Bottom-left game logo (or 46 px title), store pill chips, Playtime &amp; Last Played figures
/// - Bottom-right bold 72 px clock + 20 px localized date
/// - Bottom-left gamepad hints bar (A Open details · X Play · B Back)
/// </summary>
public sealed class ConsoleIdleScreen : Border
{
    private const double TurnSeconds = 12.0;
    private const double CrossfadeSeconds = 1.8;
    private const double ZoomSeconds = 14.0;
    private const double ZoomTo = 1.08;

    private readonly Image _slideLayerA;
    private readonly Image _slideLayerB;
    private readonly ScaleTransform _scaleA = new(1.0, 1.0);
    private readonly ScaleTransform _scaleB = new(1.0, 1.0);
    private readonly Border _dimLayer;
    private readonly Grid _captionsLayer;
    private readonly StackPanel _hintsBar;
    private readonly TextBlock _clockText;
    private readonly TextBlock _dateText;
    private readonly DispatcherTimer _animTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Random _random = new();

    private const int IdleSlideDecodeWidth = 1600;

    private IReadOnlyList<ConsoleIdleSlide> _slides = [];
    private Func<ConsoleIdleSlide, CancellationToken, Task<string?>>? _findLogo;
    private CancellationTokenSource? _sessionCts;
    private int _slideIndex;
    private int _shownIndex = -1;
    private int _slideLoadGeneration;
    private bool _showingA = true;
    private double _elapsedOnSlide;
    private double _fadeProgress = 1.0;
    private Point? _lastPointerPos;
    private bool _highContrast;
    private GamepadGlyphFamily _gamepadFamily = GamepadGlyphFamily.Xbox;

    public bool ReducedMotion { get; set; }
    public bool HighContrast
    {
        get => _highContrast;
        set
        {
            _highContrast = value;
            ApplyContrastTokens();
        }
    }

    public ConsoleIdleSlide? Current => _shownIndex >= 0 && _shownIndex < _slides.Count ? _slides[_shownIndex] : null;
    public event Action? DismissRequested;

    public ConsoleIdleScreen()
    {
        IsVisible = false;
        ClipToBounds = true;
        Background = Brushes.Black;
        Cursor = new Cursor(StandardCursorType.None);

        _slideLayerA = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _scaleA
        };
        _slideLayerB = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _scaleB
        };

        _dimLayer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x5C, 0, 0, 0)),
            IsHitTestVisible = false
        };

        var bottomShade = new Border
        {
            Height = 420,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(0xB8, 0, 0, 0), 1.0)
                ]
            }
        };

        _captionsLayer = new Grid { IsHitTestVisible = false };

        _clockText = new TextBlock
        {
            FontSize = 72,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = Ink(0xE6)
        };
        _dateText = new TextBlock
        {
            FontSize = 20,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 2, 0),
            Foreground = Ink(0xA6)
        };
        var clockCorner = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 80, 64),
            IsHitTestVisible = false,
            Children = { _clockText, _dateText }
        };

        _hintsBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(80, 0, 0, 22),
            Opacity = 0.84,
            IsHitTestVisible = false,
            IsVisible = false
        };

        var overlay = new Grid();
        overlay.Children.Add(_slideLayerA);
        overlay.Children.Add(_slideLayerB);
        overlay.Children.Add(_dimLayer);
        overlay.Children.Add(bottomShade);
        overlay.Children.Add(_captionsLayer);
        overlay.Children.Add(clockCorner);
        Child = overlay;

        PointerPressed += (_, _) => Dismiss();
        PointerMoved += (_, e) =>
        {
            var pos = e.GetPosition(this);
            if (_lastPointerPos is { } prev && (Math.Abs(pos.X - prev.X) > 24 || Math.Abs(pos.Y - prev.Y) > 24))
                Dismiss();
            else if (_lastPointerPos is null)
                _lastPointerPos = pos;
        };

        _clockTimer.Tick += (_, _) => UpdateClock();
        _animTimer.Tick += (_, _) => AnimationTick();
    }

    public void Activate(IReadOnlyList<string> slideImagePaths) => Activate(slideImagePaths, null);

    public void Activate(IReadOnlyList<string> slideImagePaths, string? statusPillText)
    {
        var slides = slideImagePaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new ConsoleIdleSlide(path, null, "", [], "", null, null))
            .ToArray();
        Activate(slides);
    }

    public void Activate(
        IReadOnlyList<ConsoleIdleSlide> slides,
        Func<ConsoleIdleSlide, CancellationToken, Task<string?>>? findLogo = null,
        GamepadGlyphFamily gamepadFamily = GamepadGlyphFamily.Xbox)
    {
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();

        _slides = slides.Where(s => !string.IsNullOrWhiteSpace(s.Picture) && File.Exists(s.Picture)).ToArray();
        _findLogo = findLogo;
        _gamepadFamily = gamepadFamily;
        _slideIndex = 0;
        _shownIndex = -1;
        _elapsedOnSlide = 0;
        _fadeProgress = 1.0;
        _showingA = true;
        _lastPointerPos = null;

        ApplyContrastTokens();
        RebuildHintsBar();
        IsVisible = true;
        UpdateClock();
        LoadInitialSlide();
        _clockTimer.Start();
        _animTimer.Start();
    }

    public void UpdateStatusPill(string? statusText)
    {
        // Kept for compatibility; Windows ConsoleIdleScreen keeps the top chrome clean and uncluttered.
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        _animTimer.Stop();
        _clockTimer.Stop();
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;
        IsVisible = false;
        _lastPointerPos = null;
        _shownIndex = -1;
        _captionsLayer.Children.Clear();
        _slideLayerA.Source = null;
        _slideLayerB.Source = null;
        _slideLayerA.IsVisible = false;
        _slideLayerB.IsVisible = false;
        DismissRequested?.Invoke();
    }

    private void ApplyContrastTokens()
    {
        _dimLayer.Background = new SolidColorBrush(Color.FromArgb(_highContrast ? (byte)0x8C : (byte)0x5C, 0, 0, 0));
        _clockText.Foreground = Ink(_highContrast ? (byte)0xFF : (byte)0xE6);
        _dateText.Foreground = Ink(_highContrast ? (byte)0xFF : (byte)0xA6);
        _hintsBar.Opacity = _highContrast ? 1.0 : 0.84;
    }

    private void RebuildHintsBar()
    {
        _hintsBar.Children.Clear();
        var detailText = LocalizationService.TranslateKey("IdleScreenHintOpenDetail");
        if (detailText == "IdleScreenHintOpenDetail") detailText = "Open details";
        var playText = LocalizationService.TranslateKey("IdleScreenHintPlay");
        if (playText == "IdleScreenHintPlay") playText = "Play";
        var backText = LocalizationService.TranslateKey("IdleScreenHintBack");
        if (backText == "IdleScreenHintBack") backText = "Back";

        void AddHint(ConsoleGlyphButton btn, string label)
        {
            if (_hintsBar.Children.Count > 0)
            {
                _hintsBar.Children.Add(new TextBlock
                {
                    Text = "·",
                    FontSize = 14,
                    Foreground = Ink(0x88),
                    Margin = new Thickness(12, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            _hintsBar.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_gamepadFamily, btn, label));
        }

        AddHint(ConsoleGlyphButton.Confirm, detailText);
        AddHint(ConsoleGlyphButton.Search, playText);
        AddHint(ConsoleGlyphButton.Back, backText);
    }

    private void UpdateClock()
    {
        var culture = CultureInfo.CurrentCulture;
        var now = DateTime.Now;
        _clockText.Text = now.ToString("t", culture);
        var weekday = now.ToString("dddd", culture);
        var capitalized = weekday.Length > 0 ? char.ToUpper(weekday[0], culture) + weekday[1..] : weekday;
        _dateText.Text = $"{capitalized}, {now.ToString(culture.DateTimeFormat.MonthDayPattern, culture)}";
    }

    private void AnimationTick()
    {
        if (!IsVisible) return;
        const double dt = 0.033;
        _elapsedOnSlide += dt;

        // Crossfade between layers (1.8 s)
        if (_fadeProgress < 1.0)
        {
            _fadeProgress = ReducedMotion ? 1.0 : Math.Min(1.0, _fadeProgress + dt / CrossfadeSeconds);
            if (_showingA)
            {
                _slideLayerA.IsVisible = true;
                _slideLayerA.Opacity = _fadeProgress;
                _slideLayerB.Opacity = 1.0 - _fadeProgress;
                if (_fadeProgress >= 1.0) _slideLayerB.IsVisible = false;
            }
            else
            {
                _slideLayerB.IsVisible = true;
                _slideLayerB.Opacity = _fadeProgress;
                _slideLayerA.Opacity = 1.0 - _fadeProgress;
                if (_fadeProgress >= 1.0) _slideLayerA.IsVisible = false;
            }
        }

        // Smooth 1.0 -> 1.08 zoom over 14 s matching Windows ConsoleIdleScreen
        if (!ReducedMotion && _slides.Count > 0)
        {
            var t = Math.Clamp(_elapsedOnSlide / ZoomSeconds, 0.0, 1.0);
            var scale = 1.0 + (ZoomTo - 1.0) * t;
            if (_showingA)
                _scaleA.ScaleX = _scaleA.ScaleY = scale;
            else
                _scaleB.ScaleX = _scaleB.ScaleY = scale;
        }

        if (_slides.Count > 1 && _elapsedOnSlide >= TurnSeconds)
        {
            _elapsedOnSlide = 0;
            _slideIndex = (_slideIndex + 1) % _slides.Count;
            _showingA = !_showingA;
            _fadeProgress = 0.0;
            LoadSlideIntoLayer(_showingA, _slideIndex);
        }
    }

    private void LoadInitialSlide()
    {
        _slideLayerA.IsVisible = true;
        _slideLayerA.Opacity = 1.0;
        _slideLayerB.IsVisible = false;
        _slideLayerB.Opacity = 0.0;
        _scaleA.ScaleX = _scaleA.ScaleY = 1.0;
        _scaleB.ScaleX = _scaleB.ScaleY = 1.0;
        if (_slides.Count == 0)
        {
            _slideLayerA.Source = null;
            _slideLayerB.Source = null;
            _captionsLayer.Children.Clear();
            return;
        }
        LoadSlideIntoLayer(targetA: true, index: 0);
    }

    private void LoadSlideIntoLayer(bool targetA, int index)
    {
        if (index < 0 || index >= _slides.Count) return;
        var slide = _slides[index];
        _shownIndex = index;
        var gen = ++_slideLoadGeneration;
        var ct = _sessionCts?.Token ?? CancellationToken.None;

        var origin = new RelativePoint(0.35 + _random.NextDouble() * 0.3, 0.35 + _random.NextDouble() * 0.3, RelativeUnit.Relative);
        void ApplyBitmap(Bitmap? loaded)
        {
            if (targetA)
            {
                _slideLayerA.RenderTransformOrigin = origin;
                _scaleA.ScaleX = _scaleA.ScaleY = 1.0;
                _slideLayerA.Source = loaded;
                _slideLayerA.IsVisible = loaded is not null;
            }
            else
            {
                _slideLayerB.RenderTransformOrigin = origin;
                _scaleB.ScaleX = _scaleB.ScaleY = 1.0;
                _slideLayerB.Source = loaded;
                _slideLayerB.IsVisible = loaded is not null;
            }
        }

        if (AvaloniaArtworkCache.TryGetCachedBitmap([slide.Picture], IdleSlideDecodeWidth, out var cached) && cached is not null)
        {
            ApplyBitmap(cached);
        }
        else
        {
            _ = Task.Run(async () =>
            {
                var decoded = await AvaloniaArtworkCache.LoadBitmapAsync([slide.Picture], IdleSlideDecodeWidth, ct, ArtworkLoadPriority.High).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsVisible || ct.IsCancellationRequested || gen != _slideLoadGeneration) return;
                    ApplyBitmap(decoded);
                });
            }, ct);
        }

        ShowCaption(slide);

        // Prefetch the next slide off the UI thread so the next crossfade never stalls.
        if (_slides.Count > 1 && !ct.IsCancellationRequested)
        {
            var nextSlide = _slides[(index + 1) % _slides.Count];
            var prefetch = new List<(IReadOnlyList<string>, int, bool)>(2)
            {
                ([nextSlide.Picture], IdleSlideDecodeWidth, false)
            };
            var nextLogoCands = AvaloniaArtworkCache.GetLogoCandidates(nextSlide.Source, cachedLogoPath: nextSlide.Logo);
            if (nextLogoCands.Count > 0)
                prefetch.Add((nextLogoCands, AvaloniaArtworkCache.ConsoleLogoDecodeWidth, true));
            _ = AvaloniaArtworkCache.PreloadBatchAsync(prefetch, allowNetwork: false, ct, ArtworkLoadPriority.Low);
        }
    }

    private void ShowCaption(ConsoleIdleSlide slide)
    {
        _captionsLayer.Children.Clear();
        if (string.IsNullOrWhiteSpace(slide.Title)) return;

        var culture = CultureInfo.CurrentCulture;
        var words = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(80, 0, 0, 64),
            IsHitTestVisible = false,
            Opacity = ReducedMotion ? 1.0 : 0.0,
            Transitions = ReducedMotion
                ? null
                :
                [
                    new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(900), Easing = new CubicEaseOut() }
                ]
        };

        var logoImg = new Image
        {
            MaxWidth = 520,
            MaxHeight = 170,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false
        };
        var titleBlock = new TextBlock
        {
            Text = slide.Title,
            FontSize = 46,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            MaxWidth = 900,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var titleHost = new Grid { Children = { titleBlock, logoImg } };
        words.Children.Add(titleHost);

        var ct = _sessionCts?.Token ?? CancellationToken.None;
        var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(slide.Source, cachedLogoPath: slide.Logo);
        if (logoCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, logoCandidates, AvaloniaArtworkCache.ConsoleLogoDecodeWidth, ok =>
            {
                if (ok && !ct.IsCancellationRequested && ReferenceEquals(Current, slide))
                {
                    logoImg.IsVisible = true;
                    titleBlock.IsVisible = false;
                }
                else if (!ok && !ct.IsCancellationRequested && _findLogo is { } fallbackFinder && slide.Source is not null)
                {
                    ResolveAsyncTitleLogo(fallbackFinder, slide, logoImg, titleBlock, ct);
                }
            }, ct);
        }
        else if (_findLogo is { } finder && slide.Source is not null)
        {
            ResolveAsyncTitleLogo(finder, slide, logoImg, titleBlock, ct);
        }

        var facts = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 18, 0, 0)
        };
        foreach (var store in slide.Stores.Take(3))
            facts.Children.Add(BuildStoreChip(store));
        if (slide.Stores.Count > 0)
            facts.Children.Add(new Border { Width = 14 });

        if (!string.IsNullOrWhiteSpace(slide.Playtime))
        {
            var playtimeLabel = LocalizationService.Translate("Tiempo jugado");
            facts.Children.Add(BuildFigure(playtimeLabel, slide.Playtime, culture));
        }
        if (!string.IsNullOrWhiteSpace(slide.LastPlayed))
        {
            facts.Children.Add(new Border
            {
                Width = 1,
                Background = Ink(0x4D),
                Margin = new Thickness(0, 4, 22, 4)
            });
            var lastPlayedLabel = LocalizationService.TranslateKey("IdleScreenLastPlayed");
            if (lastPlayedLabel == "IdleScreenLastPlayed") lastPlayedLabel = "Last played";
            facts.Children.Add(BuildFigure(lastPlayedLabel, slide.LastPlayed, culture));
        }

        if (facts.Children.Count > 0)
            words.Children.Add(facts);

        _captionsLayer.Children.Add(words);
        if (!ReducedMotion)
            Dispatcher.UIThread.Post(() => words.Opacity = 1.0, DispatcherPriority.Render);
    }

    private void ResolveAsyncTitleLogo(
        Func<ConsoleIdleSlide, CancellationToken, Task<string?>> finder,
        ConsoleIdleSlide slide,
        Image logoImg,
        TextBlock titleBlock,
        CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var resolved = await finder(slide, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(resolved) || ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(Current, slide)) return;
                    AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [resolved], AvaloniaArtworkCache.ConsoleLogoDecodeWidth, ok =>
                    {
                        if (ok && !ct.IsCancellationRequested && ReferenceEquals(Current, slide))
                        {
                            logoImg.IsVisible = true;
                            titleBlock.IsVisible = false;
                        }
                    }, ct);
                });
            }
            catch { }
        }, ct);
    }

    private static Border BuildStoreChip(string store)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (StorefrontIconView.Create(store, 18, Brushes.White) is { } mark)
            content.Children.Add(mark);
        content.Children.Add(new TextBlock
        {
            Text = GameCopy.StoreLabel(store),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ink(0xF2),
            VerticalAlignment = VerticalAlignment.Center
        });
        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(11, 4, 14, 5),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Ink(0x33),
            BorderBrush = Ink(0x40),
            BorderThickness = new Thickness(1),
            Child = content
        };
    }

    private static StackPanel BuildFigure(string label, string value, CultureInfo culture) => new()
    {
        Margin = new Thickness(0, 0, 22, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new TextBlock
            {
                Text = label.ToUpper(culture),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Ink(0x99)
            },
            new TextBlock
            {
                Text = value,
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 1, 0, 0)
            }
        }
    };

    private static SolidColorBrush Ink(byte alpha) => new(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF));
}
