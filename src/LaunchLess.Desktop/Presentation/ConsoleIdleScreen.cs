using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

// What Console shows when it has been left alone: the art of the library's games one after another, each slowly growing a
// little and crossfading into the next, with its logo or name, the stores it comes from and how long it was played at the
// bottom left, and the clock and date at the bottom right. It only paints: the window decides when it appears and ends it
// with the first input.
internal sealed class ConsoleIdleScreen : Grid
{
    private static readonly TimeSpan TurnTime = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan FadeTime = TimeSpan.FromMilliseconds(1800);
    private static readonly TimeSpan ZoomTime = TimeSpan.FromSeconds(14);
    private static readonly TimeSpan PrefetchPause = TimeSpan.FromMilliseconds(200);
    private const double ZoomTo = 1.08;
    private const int MinimumPictureWidth = 640, MaximumPictureWidth = 2560, MaximumLogoWidth = 800;

    private sealed record Ready(int Index, BitmapSource Picture, BitmapSource? Logo);

    private readonly IReadOnlyList<ConsoleIdleSlide> _slides;
    private readonly bool _motion;
    private readonly CultureInfo _culture;
    private readonly Func<DateTime> _now;
    private readonly Func<ConsoleIdleSlide, CancellationToken, Task<string?>>? _findLogo;
    private readonly TimeSpan _firstLogoWait, _laterLogoWait;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, Task<string?>> _logoLookups = [];
    private readonly Random _random = new();
    private readonly DispatcherTimer _turn = new() { Interval = TurnTime };
    private readonly DispatcherTimer _clockTick = new();
    private readonly HashSet<int> _unreadable = [];
    private readonly Image _first = NewPicture(), _second = NewPicture();
    private readonly Grid _captions = new() { IsHitTestVisible = false };
    private readonly StackPanel _hintsBar = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(80, 0, 0, 22),
        Opacity = 0.84,
        IsHitTestVisible = false
    };
    private readonly TextBlock _clock, _date;
    private readonly bool _highContrast;
    private ConsoleInputMode _inputMode;
    private ControllerFamily _controllerFamily;
    private Image _top;
    private Task<Ready?>? _preloading;
    private Ready? _prepared;
    private int _next, _shown = -1;
    private bool _stopped, _turning;

    // findLogo looks for the title logo of a slide that has none (on disk or from the web); the first slide waits for it a few
    // seconds, the others have a whole slide's time while the one before is shown, and whatever arrives late is there the next time.
    public ConsoleIdleScreen(IReadOnlyList<ConsoleIdleSlide> slides, bool motion, bool highContrast, CultureInfo culture,
        Func<DateTime>? now = null, Func<ConsoleIdleSlide, CancellationToken, Task<string?>>? findLogo = null, TimeSpan? logoWait = null,
        ConsoleInputMode inputMode = ConsoleInputMode.Gamepad, ControllerFamily controllerFamily = ControllerFamily.Xbox)
    {
        _slides = slides;
        _motion = motion;
        _highContrast = highContrast;
        _culture = culture;
        _now = now ?? (() => DateTime.Now);
        _findLogo = findLogo;
        _firstLogoWait = logoWait ?? TimeSpan.FromSeconds(3);
        _laterLogoWait = logoWait ?? TimeSpan.FromSeconds(9);
        _inputMode = inputMode;
        _controllerFamily = controllerFamily;
        _top = _second;
        Background = Brushes.Black;
        Cursor = Cursors.None;
        Focusable = false;

        Panel.SetZIndex(_first, 0);
        Panel.SetZIndex(_second, 0);
        Children.Add(_first);
        Children.Add(_second);
        // a dim over the whole picture, deeper along the bottom where the words are
        var dim = new Border { Background = new SolidColorBrush(Color.FromArgb(highContrast ? (byte)0x8C : (byte)0x5C, 0, 0, 0)), IsHitTestVisible = false };
        Panel.SetZIndex(dim, 5);
        Children.Add(dim);
        var shade = new Border
        {
            Height = 420, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 0, 0, 0), 0), new(Color.FromArgb(0xB8, 0, 0, 0), 1)
            }, 90)
        };
        Panel.SetZIndex(shade, 6);
        Children.Add(shade);
        Panel.SetZIndex(_captions, 7);
        Children.Add(_captions);

        var textAlpha = highContrast ? (byte)0xFF : (byte)0xE6;
        _clock = new TextBlock
        {
            FontSize = 72, FontFamily = new FontFamily("Bahnschrift, Segoe UI"), FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Right, Foreground = Ink(textAlpha)
        };
        _date = new TextBlock
        {
            FontSize = 20, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 2, 0),
            Foreground = Ink(highContrast ? (byte)0xFF : (byte)0xA6)
        };
        var corner = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 80, 64), IsHitTestVisible = false
        };
        corner.Children.Add(_clock);
        corner.Children.Add(_date);
        Panel.SetZIndex(corner, 8);
        Children.Add(corner);
        Panel.SetZIndex(_hintsBar, 8);
        Children.Add(_hintsBar);
        UpdateControlHints(_inputMode, _controllerFamily);

        // the screen is decoration: whatever goes wrong while it turns, it ends quietly instead of taking Console with it
        _turn.Tick += async (_, _) =>
        {
            try { await TurnAsync(); }
            catch (Exception) { Stop(immediately: true); }
        };
        _clockTick.Tick += (_, _) => UpdateClock();
    }

    // The slide on screen now (the first one until the screen has turned).
    internal ConsoleIdleSlide? Current => _shown >= 0 ? _slides[_shown] : null;

    internal string ClockText => _clock.Text;

    internal TextBlock Clock => _clock;

    internal string HintSummaryText { get; private set; } = string.Empty;

    internal void UpdateControlHints(ConsoleInputMode mode, ControllerFamily family)
    {
        _inputMode = mode;
        _controllerFamily = family;
        _hintsBar.Children.Clear();
        _hintsBar.Opacity = _highContrast ? 1.0 : 0.84;
        var detailText = LocalizationService.TranslateKey("IdleScreenHintOpenDetail");
        var playText = LocalizationService.TranslateKey("IdleScreenHintPlay");
        var backText = LocalizationService.TranslateKey("IdleScreenHintBack");

        if (mode == ConsoleInputMode.Mouse)
        {
            var mouseHint = LocalizationService.TranslateKey("IdleScreenHintMouseWake");
            HintSummaryText = mouseHint;
            _hintsBar.Children.Add(new TextBlock
            {
                Text = mouseHint,
                FontSize = 14,
                Foreground = Ink(_highContrast ? (byte)0xFF : (byte)0xCC),
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var summaryParts = new List<string>(3);
        void AddHint(FrameworkElement? glyph, string keyLabel, string actionLabel)
        {
            if (_hintsBar.Children.Count > 0)
            {
                _hintsBar.Children.Add(new TextBlock
                {
                    Text = "·",
                    FontSize = 14,
                    Foreground = Ink(0x88),
                    Margin = new Thickness(12, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            if (glyph is not null)
            {
                glyph.Margin = new Thickness(0, 0, 7, 0);
                glyph.VerticalAlignment = VerticalAlignment.Center;
                _hintsBar.Children.Add(glyph);
            }
            _hintsBar.Children.Add(new TextBlock
            {
                Text = actionLabel,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Ink(_highContrast ? (byte)0xFF : (byte)0xE0),
                VerticalAlignment = VerticalAlignment.Center
            });
            summaryParts.Add($"{keyLabel} {actionLabel}");
        }

        if (mode == ConsoleInputMode.Gamepad)
        {
            var confirmLabel = ConsoleButtonGlyphs.Label(ConsoleControl.Confirm, mode, family) ?? "A";
            var contextLabel = ConsoleButtonGlyphs.Label(ConsoleControl.Context, mode, family) ?? "X";
            var backLabel = ConsoleButtonGlyphs.Label(ConsoleControl.Back, mode, family) ?? "B";
            AddHint(ConsoleButtonGlyphs.Create(ConsoleControl.Confirm, mode, family, 20), confirmLabel, detailText);
            AddHint(ConsoleButtonGlyphs.Create(ConsoleControl.Context, mode, family, 20), contextLabel, playText);
            AddHint(ConsoleButtonGlyphs.Create(ConsoleControl.Back, mode, family, 20), backLabel, backText);
        }
        else
        {
            var enterLabel = LocalizationService.TranslateKey("ConsoleKeyEnter");
            var spaceLabel = LocalizationService.TranslateKey("IdleScreenHintSpace");
            AddHint(ConsoleButtonGlyphs.Keycap(enterLabel, 20), enterLabel, detailText);
            AddHint(ConsoleButtonGlyphs.Keycap(spaceLabel, 20), spaceLabel, playText);
            AddHint(ConsoleButtonGlyphs.Keycap("Esc", 20), "Esc", backText);
        }

        HintSummaryText = string.Join(" · ", summaryParts);
    }

    // Opens the first picture that can be read; false when none can, so there is nothing to show.
    public async Task<bool> PrepareAsync()
    {
        _prepared = await LoadNextAsync(_firstLogoWait);
        return _prepared is not null;
    }

    // Fades in over whatever is under it (the window adds the screen just before) and starts turning through the pictures.
    public void Begin()
    {
        if (_prepared is not { } first || _stopped) return;
        _prepared = null;
        if (_motion)
        {
            Opacity = 0;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(1200)));
        }
        UpdateClock();
        _clockTick.Start();
        Show(first);
        // the logos the slides lack are looked for one after another from the start, so most are there when their turn comes
        _ = PrefetchLogosAsync();
        if (_slides.Count > 1)
        {
            _preloading = LoadNextAsync(_laterLogoWait);
            _turn.Start();
        }
    }

    // Ends it: it fades out and takes itself off its parent, or goes at once when asked to (or when motion is off).
    public void Stop(bool immediately = false)
    {
        if (_stopped) return;
        _stopped = true;
        _lifetime.Cancel();
        _turn.Stop();
        _clockTick.Stop();
        IsHitTestVisible = false;
        if (!_motion || immediately)
        {
            Remove();
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(400)) { FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) => Remove();
        BeginAnimation(OpacityProperty, fade);
    }

    private void Remove()
    {
        BeginAnimation(OpacityProperty, null);
        _first.Source = null;
        _second.Source = null;
        _captions.Children.Clear();
        (Parent as Panel)?.Children.Remove(this);
    }

    private async Task TurnAsync()
    {
        if (_stopped || _turning) return;
        _turning = true;
        try
        {
            var ready = _preloading is { } pending ? await pending : await LoadNextAsync(_laterLogoWait);
            _preloading = null;
            if (_stopped) return;
            if (ready is not null && ready.Index != _shown) Show(ready);
            _preloading = LoadNextAsync(_laterLogoWait);
        }
        finally { _turning = false; }
    }

    // The next slide whose picture opens (the ones that do not are left out from then on), with its title logo if there is one.
    private async Task<Ready?> LoadNextAsync(TimeSpan logoWait)
    {
        for (var tried = 0; tried < _slides.Count && !_stopped; tried++)
        {
            var index = _next;
            _next = (_next + 1) % _slides.Count;
            if (_unreadable.Contains(index)) continue;
            var picture = await LoadAsync(_slides[index].Picture, MaximumPictureWidth, MinimumPictureWidth, cropTransparency: false);
            if (picture is null)
            {
                _unreadable.Add(index);
                continue;
            }
            var logoPath = _slides[index].Logo ?? await FindLogoAsync(index, logoWait);
            var logo = logoPath is not null ? await LoadAsync(logoPath, MaximumLogoWidth, 1, cropTransparency: true) : null;
            return new Ready(index, picture, logo);
        }
        return null;
    }

    // One lookup per slide, however many times it is asked for; it goes on after the wait, so a late answer is there next time.
    private async Task<string?> FindLogoAsync(int index, TimeSpan wait)
    {
        if (_findLogo is null || _slides[index].Source is null) return null;
        var lookup = LookupFor(index);
        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var finished = await Task.WhenAny(lookup, Task.Delay(wait, stopWaiting.Token));
        stopWaiting.Cancel();
        return finished == lookup ? await lookup : null;
    }

    private Task<string?> LookupFor(int index)
    {
        if (!_logoLookups.TryGetValue(index, out var lookup)) _logoLookups[index] = lookup = LookUpLogoAsync(_slides[index]);
        return lookup;
    }

    // Never throws: a logo that cannot be found is a title written out.
    private async Task<string?> LookUpLogoAsync(ConsoleIdleSlide slide)
    {
        try { return await _findLogo!(slide, _lifetime.Token); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or HttpRequestException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    private async Task PrefetchLogosAsync()
    {
        if (_findLogo is null) return;
        for (var index = 0; index < _slides.Count && !_stopped; index++)
        {
            if (_slides[index].Logo is not null || _slides[index].Source is null) continue;
            await LookupFor(index);
            try { await Task.Delay(PrefetchPause, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    // Decoded away from the window's thread in a single file open, no wider than the screen can use, and frozen so it can be shared.
    private static Task<BitmapSource?> LoadAsync(string path, int maximumWidth, int minimumWidth, bool cropTransparency) => Task.Run(() =>
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) return null;
            var width = decoder.Frames[0].PixelWidth;
            if (width < minimumWidth) return null;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width > maximumWidth) bitmap.DecodePixelWidth = maximumWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return cropTransparency ? GameLogoArtwork.CropTransparency(bitmap) as BitmapSource : bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or ArgumentException or InvalidOperationException or System.Security.SecurityException
            or System.Runtime.InteropServices.COMException or OutOfMemoryException)
        {
            return null;
        }
    });

    // The picture fades in over the last one while growing a little, and its words rise in as the old ones fade.
    private void Show(Ready ready)
    {
        var incoming = ReferenceEquals(_top, _first) ? _second : _first;
        var outgoing = _top;
        _top = incoming;
        _shown = ready.Index;
        Panel.SetZIndex(incoming, 1);
        Panel.SetZIndex(outgoing, 0);
        incoming.BeginAnimation(OpacityProperty, null);
        incoming.Source = ready.Picture;
        var scale = new ScaleTransform(1, 1);
        incoming.RenderTransform = scale;
        incoming.RenderTransformOrigin = new Point(.35 + _random.NextDouble() * .3, .35 + _random.NextDouble() * .3);
        if (_motion)
        {
            incoming.Opacity = 0;
            // half the frame rate is plenty for a slow drift, and it halves the work of a screen that can stay up for hours
            var zoom = new DoubleAnimation(1, ZoomTo, ZoomTime);
            Timeline.SetDesiredFrameRate(zoom, 30);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            var fade = new DoubleAnimation(0, 1, FadeTime);
            Timeline.SetDesiredFrameRate(fade, 30);
            fade.Completed += (_, _) => { if (ReferenceEquals(_top, incoming)) Release(outgoing); };
            incoming.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            incoming.Opacity = 1;
            Release(outgoing);
        }
        ShowCaption(_slides[ready.Index], ready.Logo);
    }

    private static void Release(Image picture)
    {
        picture.BeginAnimation(OpacityProperty, null);
        picture.Opacity = 0;
        picture.Source = null;
        picture.RenderTransform = null;
    }

    private void ShowCaption(ConsoleIdleSlide slide, BitmapSource? logo)
    {
        foreach (var old in _captions.Children.OfType<FrameworkElement>().ToArray())
        {
            if (!_motion) { _captions.Children.Remove(old); continue; }
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(600));
            fadeOut.Completed += (_, _) => _captions.Children.Remove(old);
            old.BeginAnimation(OpacityProperty, fadeOut);
        }
        var words = BuildCaption(slide, logo);
        _captions.Children.Add(words);
        if (!_motion) return;
        var rise = new TranslateTransform(0, 14);
        words.RenderTransform = rise;
        words.Opacity = 0;
        var begin = TimeSpan.FromMilliseconds(500);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        words.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(900)) { BeginTime = begin, EasingFunction = ease });
        rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(1100)) { BeginTime = begin, EasingFunction = ease });
    }

    // The logo or, without one, the name; under it a pill with the state and the figures as small labels over their values.
    private StackPanel BuildCaption(ConsoleIdleSlide slide, BitmapSource? logo)
    {
        var words = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(80, 0, 0, 64), IsHitTestVisible = false
        };
        if (logo is not null)
            words.Children.Add(new Image
            {
                Source = logo, MaxWidth = 520, MaxHeight = 170, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 16, Opacity = .6, Color = Colors.Black }
            });
        else
            words.Children.Add(new TextBlock
            {
                Text = slide.Title, FontSize = 46, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                MaxWidth = 900, TextTrimming = TextTrimming.CharacterEllipsis
            });

        var facts = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 18, 0, 0) };
        foreach (var store in slide.Stores.Take(3)) facts.Children.Add(StoreChip(store));
        if (slide.Stores.Count > 0) facts.Children.Add(new Border { Width = 14 });
        facts.Children.Add(Figure(LocalizationService.Translate("Tiempo jugado"), slide.Playtime));
        if (slide.LastPlayed is { } last)
        {
            facts.Children.Add(new Border { Width = 1, Background = Ink(0x4D), Margin = new Thickness(0, 4, 22, 4) });
            facts.Children.Add(Figure(LocalizationService.TranslateKey("IdleScreenLastPlayed"), last));
        }
        words.Children.Add(facts);
        return words;
    }

    // A store a game comes from: its mark, when it has one, and its name.
    private static Border StoreChip(string store)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (StoreLogos.Create(store, 18, Brushes.White) is { } mark)
        {
            mark.Margin = new Thickness(0, 0, 8, 0);
            content.Children.Add(mark);
        }
        content.Children.Add(new TextBlock
        {
            Text = GameCopy.StoreLabel(store), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ink(0xF2),
            VerticalAlignment = VerticalAlignment.Center
        });
        return new Border
        {
            CornerRadius = new CornerRadius(14), Padding = new Thickness(11, 4, 14, 5), Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center, Background = Ink(0x33), BorderBrush = Ink(0x40),
            BorderThickness = new Thickness(1), Child = content
        };
    }

    private StackPanel Figure(string label, string value)
    {
        var figure = new StackPanel { Margin = new Thickness(0, 0, 22, 0), VerticalAlignment = VerticalAlignment.Center };
        figure.Children.Add(new TextBlock { Text = label.ToUpper(_culture), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Ink(0x99) });
        figure.Children.Add(new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 1, 0, 0) });
        return figure;
    }

    // The time as the PC's region writes it, and the date with its weekday; it changes again at the start of the next minute.
    private void UpdateClock()
    {
        var now = _now();
        _clock.Text = now.ToString("t", _culture);
        var weekday = now.ToString("dddd", _culture);
        _date.Text = (weekday.Length > 0 ? char.ToUpper(weekday[0], _culture) + weekday[1..] : weekday)
            + ", " + now.ToString(_culture.DateTimeFormat.MonthDayPattern, _culture);
        _clockTick.Interval = TimeSpan.FromSeconds(Math.Max(1, 60 - now.Second));
    }

    private static Image NewPicture() => new CenteredCropImage
    {
        Stretch = Stretch.UniformToFill, Opacity = 0, RenderTransformOrigin = new Point(.5, .5), IsHitTestVisible = false
    };

    private static SolidColorBrush Ink(byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF));
        brush.Freeze();
        return brush;
    }
}
