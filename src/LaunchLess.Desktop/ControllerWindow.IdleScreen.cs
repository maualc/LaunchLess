using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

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
        var slideGame = _idleScreen?.Current?.Source;
        if (!WakeIdleScreen()) return false;
        _idleSwallowedKey = key;
        e.Handled = true;
        var mappedAction = key switch
        {
            Key.Enter => ControllerAction.Confirm,
            Key.Space => ControllerAction.Context,
            _ => (ControllerAction?)null
        };
        if (mappedAction is { } action) HandleIdleScreenWakeAction(action, slideGame);
        return true;
    }

    private bool TakeActionForIdleScreen(ControllerAction action)
    {
        var slideGame = _idleScreen?.Current?.Source;
        if (!WakeIdleScreen()) return false;
        _input.RequireRelease();
        HandleIdleScreenWakeAction(action, slideGame);
        return true;
    }

    private void HandleIdleScreenWakeAction(ControllerAction action, Game? slideGame)
    {
        if (slideGame is null) return;
        var resolved = _vm.AllLibraryGames.FirstOrDefault(game => game.Id == slideGame.Id)
            ?? _games.FirstOrDefault(game => game.Id == slideGame.Id)
            ?? slideGame;
        if (action == ControllerAction.Confirm)
        {
            OpenGameDetails(resolved);
            return;
        }
        if (action == ControllerAction.Context)
            ShowIdleScreenLaunchConfirmModal(resolved);
    }

    private void ShowIdleScreenLaunchConfirmModal(Game game)
    {
        var activeCopies = game.Copies.Where(copy => !copy.IsRetired).ToArray();
        var launchCopy = activeCopies.FirstOrDefault(copy => copy.IsInstalled) ?? activeCopies.FirstOrDefault();
        var isInstalled = launchCopy is { IsInstalled: true };

        var panel = new StackPanel { Margin = new Thickness(0) };
        var titleBlock = new TextBlock
        {
            Text = LocalizationService.TranslateKey("IdleScreenLaunchConfirmTitle"),
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(titleBlock);

        var header = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverBorder = new Border
        {
            Width = 84,
            Height = 126,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 18, 0),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        coverBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        if (!string.IsNullOrWhiteSpace(game.ArtworkSource)
            && _images.Convert(game.ArtworkSource, typeof(ImageSource), 240, CultureInfo.CurrentCulture) is ImageSource coverSource)
        {
            coverBorder.Child = new Image
            {
                Source = coverSource,
                Stretch = Stretch.UniformToFill
            };
        }
        else
        {
            var fallback = new TextBlock
            {
                Text = game.Title,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6)
            };
            fallback.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            coverBorder.Child = fallback;
        }
        header.Children.Add(coverBorder);

        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(meta, 1);
        var gameTitle = new TextBlock
        {
            Text = game.Title,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap
        };
        gameTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        meta.Children.Add(gameTitle);

        var clientText = launchCopy is not null
            ? launchCopy.WillLaunchWithClientText
            : GameCopy.StoreLabel(game.Platform);
        var installText = LocalizationService.TranslateKey(isInstalled ? "IdleScreenStatusInstalled" : "IdleScreenStatusNotInstalled");
        var metaLine = new TextBlock
        {
            Text = $"{clientText} · {installText}",
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        metaLine.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        meta.Children.Add(metaLine);

        var hintLine = new TextBlock
        {
            Text = LocalizationService.TranslateKey("IdleScreenLaunchConfirmHint"),
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        hintLine.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        meta.Children.Add(hintLine);
        header.Children.Add(meta);
        panel.Children.Add(header);

        Button CreateActionRow(string key, string tag, Action action, bool isPrimary = false)
        {
            var label = LocalizationService.TranslateKey(key);
            var button = Button(label, action, translate: false);
            button.Tag = tag;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 0, 0, 8);
            if (!isPrimary) button.SetResourceReference(StyleProperty, "ConsoleActionRow");
            return button;
        }

        if (isInstalled && launchCopy is not null)
        {
            panel.Children.Add(CreateActionRow("IdleScreenActionPlayNow", "idle-confirm-play", () =>
            {
                Dismiss();
                _ = Safe(() => LaunchAsync(game, launchCopy, bypassFilter: true));
            }, isPrimary: true));
        }

        panel.Children.Add(CreateActionRow("IdleScreenActionOpenDetail", "idle-confirm-detail", () =>
        {
            Dismiss();
            OpenGameDetails(game);
        }, isPrimary: !isInstalled));

        panel.Children.Add(CreateActionRow("IdleScreenActionCancel", "idle-confirm-cancel", () => Dismiss()));

        ShowModal(panel, backRow: false, width: 720);
        if (_modal is not null) _modal.Tag = "idle-launch-confirm";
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
            var fullLibrary = _vm.AllLibraryGames.Where(game => !game.IsHidden).ToArray();
            var games = fullLibrary.Length > 0 ? fullLibrary : _games.Where(game => !game.IsHidden).ToArray();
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
                CultureInfo.CurrentCulture, findLogo: gallery is null ? null : (slide, token) => gallery.FindTitleLogoAsync(slide.Source!, token),
                inputMode: _inputMode.Mode, controllerFamily: ControllerFamilyInUse);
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
        AddSettingsChoice(page, "idle-screen", "IdleScreenTitle", "IdleScreenDescription", Label(_idleMonitor.Minutes), "Sleep",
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
