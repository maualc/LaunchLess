using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

// The idle screen of Console: after some minutes without input (Settings > General) the window shows the art of the library's
// games until the next input, which only wakes it. It never appears over a game being started or running, a trailer, a web page
// or the start-up, nor while Console is not the window in front.
public sealed partial class ControllerWindow
{
    private ConsoleIdleMonitor _idleMonitor = new();
    private readonly DispatcherTimer _idleWatch = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private ConsoleIdleScreen? _idleScreen;
    private bool _idleBuilding;
    private Point _idleMouse = new(double.NaN, double.NaN);
    private Key _idleSwallowedKey = Key.None;

    internal bool IdleScreenShowing => _idleScreen is not null;

    private void InitializeIdleScreen()
    {
        _idleWatch.Tick += (_, _) => CheckIdleScreen();
        _idleWatch.Start();
        _input.Sampled += IdleScreenSampled;
        Activated += (_, _) => _idleMonitor.Touch();
        Deactivated += (_, _) => EndIdleScreen(immediately: true);
        Closed += (_, _) =>
        {
            _idleWatch.Stop();
            _input.Sampled -= IdleScreenSampled;
            EndIdleScreen(immediately: true);
        };
    }

    // Real input starts the quiet over. While the screen is up it only wakes it: the press, click or turn that did so reaches
    // nothing else, nor does the key still held down or the button still pressed.
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!TakeKeyForIdleScreen(e)) base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (e.Key == _idleSwallowedKey)
        {
            _idleSwallowedKey = Key.None;
            e.Handled = true;
        }
        base.OnPreviewKeyUp(e);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (WakeIdleScreen()) e.Handled = true;
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (WakeIdleScreen()) e.Handled = true;
        base.OnPreviewMouseWheel(e);
    }

    // a mouse resting on the window still reports moves when what is under it changes: only a new position counts
    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if (position != _idleMouse)
        {
            _idleMouse = position;
            WakeIdleScreen();
        }
        base.OnPreviewMouseMove(e);
    }

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        if (WakeIdleScreen()) e.Handled = true;
        base.OnPreviewTouchDown(e);
    }

    private bool TakeKeyForIdleScreen(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // the media and volume keys work on the music, not on Console: they neither wake it nor count as input
        if (key is Key.MediaPlayPause or Key.MediaStop or Key.MediaNextTrack or Key.MediaPreviousTrack
            or Key.VolumeMute or Key.VolumeDown or Key.VolumeUp) return false;
        if (e.IsRepeat && key == _idleSwallowedKey)
        {
            e.Handled = true;
            return true;
        }
        if (!WakeIdleScreen()) return false;
        _idleSwallowedKey = key;
        e.Handled = true;
        return true;
    }

    private bool TakeActionForIdleScreen()
    {
        if (!WakeIdleScreen()) return false;
        _input.RequireRelease();
        return true;
    }

    private void IdleScreenSampled(ControllerSample sample)
    {
        if (sample.HasInput && WakeIdleScreen()) _input.RequireRelease();
    }

    // The quiet starts over; true when the idle screen was up (it goes away, and that input is not meant for anything else).
    private bool WakeIdleScreen()
    {
        _idleMonitor.Touch();
        if (_idleScreen is not { } screen) return false;
        _idleScreen = null;
        screen.Stop();
        return true;
    }

    private void EndIdleScreen(bool immediately)
    {
        var screen = _idleScreen;
        _idleScreen = null;
        screen?.Stop(immediately);
    }

    private void CheckIdleScreen()
    {
        if (_idleScreen is null && !_idleBuilding && _idleMonitor.IsIdle && IdleScreenCanShow()) _ = ShowIdleScreenAsync();
    }

    // Console is the window in front and nothing is going on that the screen would hide or fight with.
    private bool IdleScreenCanShow() =>
        !_closed && IsVisible && IsActive && WindowState != WindowState.Minimized && IdleScreenAllowedHere();

    // A web page or a trailer is a window of its own over Console's: they would stay in front of the screen, and what is playing
    // is being watched. A game starting or running, the start-up and the choice of profile are not the time for it either.
    internal bool IdleScreenAllowedHere() =>
        _loadingScreen is null && _entryOverlay is null && !_consoleProfileEntryRequired && !_consoleProfileSigningIn
        && _launchOverlay is null && !_launching && _vm.GameLauncher.ActiveGameLaunch is null
        && _screen is not ("Tiendas" or "Navegador")
        && _steamTrailerPlayback?.IsPreviewVisible != true
        && !(_detail is not null && _detailTrailerHost?.Child is not null);

    private async Task ShowIdleScreenAsync()
    {
        _idleBuilding = true;
        try
        {
            var games = _games.ToArray();
            var slides = await Task.Run(() => ConsoleIdleSlides.Build(games, Random.Shared));
            if (!IdleStillDue()) return;
            // no art to show, or none that opens: look again after another full wait, not every few seconds
            if (slides.Count == 0)
            {
                _idleMonitor.Touch();
                return;
            }
            // the games whose art has no title logo get one from Steam, when the images policy allows asking for it
            var gallery = _mediaGalleryService;
            var screen = new ConsoleIdleScreen(slides, MotionEnabled, _accessibilitySettings.HighContrast || SystemParameters.HighContrast,
                CultureInfo.CurrentCulture, findLogo: gallery is null ? null : (slide, token) => gallery.FindTitleLogoAsync(slide.Source!, token));
            if (!await screen.PrepareAsync())
            {
                _idleMonitor.Touch();
                return;
            }
            if (!IdleStillDue()) return;
            _idleScreen = screen;
            Panel.SetZIndex(screen, 100);
            _root.Children.Add(screen);
            screen.Begin();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _idleMonitor.Touch();
        }
        finally { _idleBuilding = false; }
    }

    // input may have come, or something started, while the pictures were being found
    private bool IdleStillDue() => _idleScreen is null && _idleMonitor.IsIdle && IdleScreenCanShow();

    private void AddIdleScreenSetting(Panel page)
    {
        static string Label(int minutes) => minutes == 0
            ? "IdleScreenNever" : LocalizationService.FormatKey("IdleScreenMinutes", minutes);
        AddSettingsChoice(page, "idle-screen", "IdleScreenTitle", "IdleScreenDescription", Label(_idleMonitor.Minutes), "Pantalla",
            ConsoleIdleMonitor.MinuteChoices.Select(minutes => (minutes.ToString(CultureInfo.InvariantCulture), Label(minutes))).ToArray(),
            async value =>
            {
                var minutes = ConsoleIdleMonitor.NormalizeMinutes(value);
                await _store.SetPreferenceAsync(ConsoleIdleMonitor.PreferenceKey, minutes.ToString(CultureInfo.InvariantCulture));
                _idleMonitor.Minutes = minutes;
                _idleMonitor.Touch();
                return true;
            }, selectedId: _idleMonitor.Minutes.ToString(CultureInfo.InvariantCulture));
    }
}
