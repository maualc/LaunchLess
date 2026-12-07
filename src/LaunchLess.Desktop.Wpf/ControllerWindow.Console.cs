using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Web.WebView2.Wpf;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private static readonly IReadOnlyDictionary<ConsoleFocusColor, SolidColorBrush> ConsoleFocusBrushes = new Dictionary<ConsoleFocusColor, SolidColorBrush>
    {
        [ConsoleFocusColor.White] = FreezeBrush(Colors.White),
        [ConsoleFocusColor.Gray] = FreezeBrush(Color.FromRgb(0xB3, 0xB3, 0xB3))
    };
    private SolidColorBrush CurrentConsoleFocusBrush => (_accessibilitySettings.HighContrast || SystemParameters.HighContrast)
        ? ConsoleFocusBrushes[ConsoleFocusColor.White]
        : _accessibilitySettings.FocusColor == ConsoleFocusColor.Accent
            ? Resources["AccentBrush"] as SolidColorBrush ?? ConsoleFocusBrushes[ConsoleFocusColor.White]
            : _accessibilitySettings.FocusColor == ConsoleFocusColor.White && IsLightConsoleTheme
                ? Resources["TextBrush"] as SolidColorBrush ?? ConsoleFocusBrushes[ConsoleFocusColor.White]
                : ConsoleFocusBrushes[_accessibilitySettings.FocusColor];

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly Border _consoleFocus = new() { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly ScaleTransform _consoleFocusScale = new(1, 1);
    private readonly Canvas _focusLayer = new() { IsHitTestVisible = false, ClipToBounds = true };
    private FrameworkElement? _focusTarget;
    private FrameworkElement? _lastFocusRenderedTarget;
    private bool _consoleFocusAppearActive;
    private int _consoleFocusAppearGeneration;
    private Button? _retainedHomeCoverFocus;
    private FrameworkElement? _focusSizeSnapTarget;
    private Rect _focusRect;
    private Rect _focusClipRect = Rect.Empty;
    private bool _homeCoverFocusFollowActive;
    private long _homeCoverFocusFollowUntil;
    // The rail scrolls at once and its row glides from where it was seen on a critically damped spring stepped every frame.
    // A move while the row is still gliding only moves the target and keeps its speed, so a held direction runs smoothly
    // instead of as a chain of short slides that each brake; a single move starts at full speed and eases out.
    private const double HomeRailGlideOmega = 18;
    private static readonly TimeSpan HomeRailChainedMoveWindow = TimeSpan.FromMilliseconds(260);
    private bool _homeCoverScrollAnimationActive;
    private TranslateTransform? _homeRailGlide;
    private double _homeRailGlideVelocity;
    private TimeSpan _homeRailGlideLastFrame;
    private long _homeRailLastMove;
    private bool _consoleFocusUpdateQueued;
    private bool _consoleFocusUpdateAnimateQueued;
    private bool _achievementPage;
    // Darkens the left of the page of a game, where its text sits, and the foot where the bands are, leaving the art on the right.
    private readonly Grid _gamePageScrim = new()
    {
        IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        Children =
        {
            new Border { Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(235, 0, 0, 0), 0), new(Color.FromArgb(190, 0, 0, 0), .4),
                new(Color.FromArgb(70, 0, 0, 0), .72), new(Color.FromArgb(0, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(1, 0)) },
            new Border { Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 0, 0, 0), .45), new(Color.FromArgb(170, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(0, 1)) }
        }
    };
    private bool MotionEnabled => !_reducedMotion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private const double FocusOutlineClearance = 4;
    private const double FocusOutlineExtent = FocusOutlineClearance + 3;
    private readonly ConsoleAmbientBackground _ambientVisual = new();
    private string _ambientStyle = ConsoleAmbientBackground.DefaultStyle;

    private static ListBox? ParentList(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ListBox list) return list;
        return null;
    }

    private void InitializeConsolePresentation()
    {
        _consoleFocus.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _consoleFocus.RenderTransformOrigin = new Point(.5, .5);
        _consoleFocus.RenderTransform = _consoleFocusScale;
        Panel.SetZIndex(_focusLayer, 100);
        _focusLayer.Children.Add(_consoleFocus); _root.Children.Add(_focusLayer);
        _root.AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            var target = e.NewFocus as DependencyObject;
            while (target is not null && target != _root)
            {
                if (target is FrameworkElement element && element.Focusable)
                {
                    element.FocusVisualStyle = null;
                    UpdateHomeStripForFocus(element);
                    MoveConsoleFocus(element);
                    return;
                }
                target = VisualTreeHelper.GetParent(target);
            }
            _focusTarget = null; _retainedHomeCoverFocus = null; HideConsoleFocus();
        }), true);
        _root.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => ScheduleConsoleFocusUpdate()), true);
        _root.LayoutUpdated += (_, _) => ScheduleConsoleFocusUpdate();
    }

    private static Border FocusOutlineViewport(UIElement content) => new()
    {
        Padding = new Thickness(FocusOutlineClearance),
        Child = content
    };

    private void BringConsoleFocusIntoView(FrameworkElement target)
    {
        if (_modal is null && GamePageActive)
        {
            BringGamePageIntoView(target);
            return;
        }
        if (_modal is null && OfferDetailActive)
        {
            BringStoreDetailIntoView(target);
            return;
        }
        if (_screen == "Ofertas" && (target is not Button offerCard || !_storeCarouselContexts.ContainsKey(offerCard)))
            CancelOfferScroll(_storeScroller);
        if (_modal is null && _screen == "Ofertas" && target is Button card
            && _storeCarouselContexts.TryGetValue(card, out var shelf))
        {
            BringControllerStoreShelfIntoView(shelf, card);
            return;
        }
        // Profile owns vertical movement through the same scroll view. Move only enough
        // to reveal the selected control and its exterior focus frame.
        if (_modal is null && (_screen == "Perfil" || _achievementPage))
        {
            var scroll = _achievementPage ? _achievementListScroll : _bodyScroll;
            var presenter = Descendants(scroll).OfType<ScrollContentPresenter>().FirstOrDefault(item => item.IsVisible);
            // The fixed achievements header does not participate in list scrolling.
            if (presenter is null || !target.IsDescendantOf(presenter)) return;
            var bounds = target.TransformToAncestor(presenter).TransformBounds(new Rect(target.RenderSize));
            var offset = scroll.VerticalOffset;
            var inset = _achievementPage ? FocusOutlineExtent : 3;
            if (bounds.Top < inset) offset += bounds.Top - inset;
            else if (bounds.Bottom + inset > presenter.ActualHeight) offset += bounds.Bottom + inset - presenter.ActualHeight;
            scroll.ScrollToVerticalOffset(offset);
            return;
        }

        var clearance = FocusOutlineExtent;
        // the foot of Home dissolves into the background: a card of a panel that takes the focus is kept above that stretch
        var foot = _modal is null && _screen == "Inicio" && _detail is null && target is Button panelCard && _homeTileCards.Contains(panelCard)
            ? HomeBottomFadeHeight : 0;
        target.BringIntoView(new Rect(-clearance, -clearance,
            target.ActualWidth + clearance * 2, target.ActualHeight + clearance * 2 + foot));
    }

    private void InitializeAmbientBackground()
    {
        _ambientBackground.Children.Add(_ambientVisual);
        _ambientBackground.SizeChanged += (_, _) =>
        {
            _ambientVisual.Width = _ambientBackground.ActualWidth;
            _ambientVisual.Height = _ambientBackground.ActualHeight;
            _ambientVisual.InvalidateVisual();
        };
        _localBackground.SizeChanged += (_, _) => ApplyLocalBackgroundFraming();
        Activated += (_, _) =>
        {
            UpdateAmbientBackground();
            UpdateHomeScreenshotShimmers();
            UpdateControllerBrowserActivity();
            ScheduleConsoleFocusUpdate();
        };
        Deactivated += (_, _) =>
        {
            _retainedHomeCoverFocus = _modal is null && _screen == "Inicio" && _detail is null
                && _focusTarget is Button cover && _homeRailItems.Contains(cover) ? cover : null;
            UpdateAmbientBackground();
            UpdateHomeScreenshotShimmers();
            UpdateControllerBrowserActivity();
            ScheduleConsoleFocusUpdate();
        };
        StateChanged += (_, _) => { UpdateAmbientBackground(); UpdateHomeScreenshotShimmers(); UpdateControllerBrowserActivity(); };
    }

    private void UpdateAmbientBackground()
    {
        if (_closed) return;
        if (_accessibilitySettings.HighContrast || SystemParameters.HighContrast)
        {
            _gamePageScrim.Visibility = Visibility.Collapsed;
            ClearOutgoingGameBackground();
            _background.BeginAnimation(OpacityProperty, null);
            _background.Visibility = Visibility.Collapsed;
            _background.Opacity = 0;
            _localBackground.Visibility = Visibility.Collapsed;
            StopSteamVideoBackground();
            _scrim.Opacity = 0;
            _artworkScrim.Opacity = 0;
            _ambientBackground.Visibility = Visibility.Collapsed;
            _ambientVisual.SetPlaybackEnabled(false);
            return;
        }
        var home = _screen == "Inicio" && _detail is null;
        var gameDetail = _detail is not null && _background.Source is not null;
        // the pages of the Home panels (Activity, Surprise me, News) show the picture of what they are about
        var tilePage = (IsHomeTileScreen(_screen) || _screen == "Capturas") && _detail is null && _background.Source is not null;
        var mode = home ? _homeBackgroundMode : gameDetail || tilePage ? "game" : _ambientMode;
        var offerDetail = _screen == "Ofertas" && _storeRoute is ControllerStoreRoute.Detail or ControllerStoreRoute.Wishlist;
        if (offerDetail && mode == "game") mode = "ambient";
        var showingGameArtwork = (_detail is not null || (home && _focusedGame.HasValue) || tilePage)
            && _background.Source is not null && mode == "game";
        var showingLocalArtwork = mode == "local" && _localBackground.Source is not null;
        var coveredByBrowser = _screen is "Navegador" or "Tiendas" or "Ofertas";
        var showArtwork = !coveredByBrowser && showingGameArtwork;
        _gamePageScrim.Visibility = showArtwork && gameDetail ? Visibility.Visible : Visibility.Collapsed;
        _background.Visibility = showArtwork ? Visibility.Visible : Visibility.Collapsed;
        if (!showArtwork)
        {
            ClearOutgoingGameBackground();
            _background.BeginAnimation(OpacityProperty, null);
            _background.Opacity = 0;
            _scrim.Opacity = 0;
            _artworkScrim.Opacity = 0;
        }
        else
        {
            // a screenshot is busy: behind the grid of Captures it only glows
            _background.Opacity = _detail is not null ? .96 : _screen == "Capturas" ? _captureHeroOpacity : 1;
            var screenScale = gameDetail ? .72 : 1.0;
            _scrim.Opacity = ResolveAdaptiveScrimOpacity(_background.Source as BitmapSource, screenScale);
            _artworkScrim.Opacity = _previewArtworkPresentation.Scrim;
        }
        var showLocalArtwork = !coveredByBrowser && !showArtwork && showingLocalArtwork;
        _localBackground.Visibility = showLocalArtwork ? Visibility.Visible : Visibility.Collapsed;
        var allowVideoBg = showLocalArtwork
            && !string.IsNullOrWhiteSpace(_localBackgroundVideoPath)
            && File.Exists(_localBackgroundVideoPath)
            && MotionEnabled && _accessibilitySettings.AnimateBackground
            && _mediaPolicySettings.Images.NetworkMode != Services.Media.MediaNetworkMode.Off
            && IsActive && WindowState != WindowState.Minimized;
        if (allowVideoBg)
        {
            _steamVideoBackground.Opacity = _detail is not null ? .96 : 1;
            _steamVideoBackground.Visibility = Visibility.Visible;
            if (!string.Equals(_activeVideoBackgroundSource, _localBackgroundVideoPath, StringComparison.OrdinalIgnoreCase))
            {
                _activeVideoBackgroundSource = _localBackgroundVideoPath;
                _steamVideoBackground.Source = new Uri(_localBackgroundVideoPath, UriKind.Absolute);
            }
            _steamVideoBackground.Play();
        }
        else
        {
            StopSteamVideoBackground();
        }
        if (showLocalArtwork)
        {
            _localBackground.Opacity = _detail is not null ? .96 : 1;
            var screenScale = _detail is not null ? .78 : .85;
            _scrim.Opacity = ResolveAdaptiveScrimOpacity(_localBackground.Source as BitmapSource, screenScale);
            _artworkScrim.Opacity = 0;
            ApplyLocalBackgroundFraming();
        }
        var showAmbient = !showArtwork && !showLocalArtwork && !coveredByBrowser && mode != "solid";
        _ambientBackground.Opacity = _ambientIntensity switch { "subtle" => .62, "intense" => 1, _ => .82 };
        _ambientBackground.Visibility = showAmbient ? Visibility.Visible : Visibility.Collapsed;
        _ambientVisual.SetPlaybackEnabled(showAmbient && MotionEnabled && _accessibilitySettings.AnimateBackground
            && !_accessibilitySettings.HighContrast && !SystemParameters.HighContrast && IsActive && WindowState != WindowState.Minimized);
    }

    private int _adaptiveScrimGeneration;
    private bool? _appliedScrimIsLight;
    private Color _appliedScrimCanvasColor;

    private void UpdateAdaptiveScrimBrush()
    {
        var isLight = IsLightConsoleTheme;
        var canvasColor = (Resources["CanvasBrush"] as SolidColorBrush)?.Color ?? Color.FromRgb(248, 248, 248);
        if (_appliedScrimIsLight == isLight && (!isLight || _appliedScrimCanvasColor == canvasColor)) return;
        _appliedScrimIsLight = isLight;
        _appliedScrimCanvasColor = canvasColor;
        _scrim.Background = AdaptiveContrastService.CreateScrimBrush(isLight, canvasColor);
    }

    private double ResolveAdaptiveScrimOpacity(BitmapSource? source, double screenScale)
    {
        UpdateAdaptiveScrimBrush();
        if (_backgroundShading == "none") return 0;
        var isLight = IsLightConsoleTheme;
        if (source is not null && AdaptiveContrastService.TryGetCached(source, isLight, out var cached))
            return AdaptiveContrastService.ApplyShading(cached.RecommendedScrimOpacity, _backgroundShading, screenScale);

        if (source is not null)
        {
            var generation = ++_adaptiveScrimGeneration;
            _ = Safe(async () =>
            {
                var measured = await AdaptiveContrastService.MeasureBitmapAsync(source, isLight);
                if (_closed || generation != _adaptiveScrimGeneration) return;
                if (ReferenceEquals(_background.Source, source) && _background.Visibility == Visibility.Visible
                    || ReferenceEquals(_localBackground.Source, source) && _localBackground.Visibility == Visibility.Visible)
                {
                    _scrim.Opacity = AdaptiveContrastService.ApplyShading(measured.RecommendedScrimOpacity, _backgroundShading, screenScale);
                }
            });
        }
        return AdaptiveContrastService.ApplyShading(AdaptiveContrastService.DefaultScrimOpacity, _backgroundShading, screenScale);
    }

    private double BackgroundShadingMultiplier => AdaptiveContrastService.ShadingPercentage(_backgroundShading);

    private double ApplyBackgroundShading(double opacity) => Math.Clamp(opacity * BackgroundShadingMultiplier, 0, 1);

    private void ApplyLocalBackgroundFraming()
    {
        if (_localBackground.ActualWidth <= 0 || _localBackground.ActualHeight <= 0) return;
        var zoom = double.Parse(NormalizeBackgroundZoom(_localBackgroundZoom), System.Globalization.CultureInfo.InvariantCulture);
        var x = double.Parse(NormalizeBackgroundOffset(_localBackgroundX), System.Globalization.CultureInfo.InvariantCulture);
        var y = double.Parse(NormalizeBackgroundOffset(_localBackgroundY), System.Globalization.CultureInfo.InvariantCulture);
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(zoom, zoom));
        transform.Children.Add(new TranslateTransform(x * _localBackground.ActualWidth, y * _localBackground.ActualHeight));
        _localBackground.RenderTransformOrigin = new Point(.5, .5);
        _localBackground.RenderTransform = transform;
    }

    private void StopSteamVideoBackground()
    {
        if (_steamVideoBackground.Visibility != Visibility.Collapsed)
        {
            _steamVideoBackground.Stop();
            _steamVideoBackground.Visibility = Visibility.Collapsed;
        }
    }

    private void StopAmbientBackground()
    {
        StopSteamVideoBackground();
        _ambientVisual.Dispose();
    }

    private void MoveConsoleFocus(FrameworkElement button)
    {
        _retainedHomeCoverFocus = null;
        _focusTarget = button;
        if (IsSelectorPopupFocus(button)) _focusSizeSnapTarget = button;
        else if (!ReferenceEquals(button, _focusSizeSnapTarget)) _focusSizeSnapTarget = null;
        ScheduleConsoleFocusUpdate(animateTransition: true);
    }

    private void ScheduleConsoleFocusUpdate(bool animateTransition = false)
    {
        _consoleFocusUpdateAnimateQueued |= animateTransition;
        if (_closed || _consoleFocusUpdateQueued) return;
        _consoleFocusUpdateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _consoleFocusUpdateQueued = false;
            var animate = _consoleFocusUpdateAnimateQueued;
            _consoleFocusUpdateAnimateQueued = false;
            if (!_closed) UpdateConsoleFocus(animateTransition: animate);
        }));
    }

    private bool IsSelectorPopupFocus(FrameworkElement target)
    {
        var modal = _modal;
        return modal is not null
            && string.Equals(modal.Tag as string, "console-selector", StringComparison.Ordinal)
            && IsInside(target, modal);
    }

    private void ApplyConsoleFocusAppearance()
    {
        if (_accessibilitySettings.FocusTransition || !MotionEnabled) ResetConsoleFocusAppearEffect();
        var color = CurrentConsoleFocusBrush.Color;

        if (_accessibilitySettings.FocusStyle == ConsoleFocusStyle.Background)
        {
            _consoleFocus.Background = FreezeBrush(Color.FromArgb(88, color.R, color.G, color.B));
            _consoleFocus.BorderBrush = Brushes.Transparent;
            _consoleFocus.BorderThickness = new Thickness(0);
            return;
        }

        _consoleFocus.Background = Brushes.Transparent;
        _consoleFocus.BorderBrush = CurrentConsoleFocusBrush;
        _consoleFocus.BorderThickness = _accessibilitySettings.StrongFocus ? new Thickness(4) : new Thickness(2);
    }

    private void HideConsoleFocus()
    {
        _consoleFocus.Visibility = Visibility.Collapsed;
        _lastFocusRenderedTarget = null;
        ResetConsoleFocusAppearEffect();
    }

    private void ResetConsoleFocusAppearEffect()
    {
        _consoleFocusAppearGeneration++;
        if (!_consoleFocusAppearActive) return;
        _consoleFocusAppearActive = false;
        _consoleFocus.BeginAnimation(OpacityProperty, null);
        _consoleFocus.Opacity = 1;
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _consoleFocusScale.ScaleX = 1;
        _consoleFocusScale.ScaleY = 1;
    }

    private void PlayConsoleFocusAppearEffect(Rect rect)
    {
        var generation = ++_consoleFocusAppearGeneration;
        var duration = TimeSpan.FromMilliseconds(110);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _consoleFocusAppearActive = true;
        _consoleFocus.BeginAnimation(OpacityProperty, null);
        _consoleFocus.Opacity = 1;
        var opacityAnimation = new DoubleAnimation(.2, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };
        opacityAnimation.Completed += (_, _) =>
        {
            if (generation == _consoleFocusAppearGeneration) ResetConsoleFocusAppearEffect();
        };
        _consoleFocus.BeginAnimation(OpacityProperty, opacityAnimation);
        var startScaleX = rect.Width > 0 ? Math.Clamp((rect.Width - 10) / rect.Width, .95, .992) : .965;
        var startScaleY = rect.Height > 0 ? Math.Clamp((rect.Height - 10) / rect.Height, .95, .992) : .965;
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _consoleFocusScale.ScaleX = 1;
        _consoleFocusScale.ScaleY = 1;
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(startScaleX, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
        _consoleFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(startScaleY, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
    }

    private Rect GetConsoleFocusBounds(FrameworkElement target)
    {
        var outlineTarget = target;
        if (target.Tag is string profileTag && (profileTag.StartsWith("quick-profile-", StringComparison.Ordinal) || profileTag == "console-avatar-choice"))
            outlineTarget = Descendants(target).OfType<FrameworkElement>()
                .FirstOrDefault(element => Equals(element.Tag, "console-profile-avatar")) ?? target;
        var rect = outlineTarget.TransformToAncestor(_root).TransformBounds(new Rect(outlineTarget.RenderSize));
        var isHomeRail = _screen == "Inicio" && _detail is null && target is Button rail && _homeRailItems.Contains(rail);
        var inflate = isHomeRail && _accessibilitySettings.FocusStyle != ConsoleFocusStyle.Background
            ? (_accessibilitySettings.StrongFocus ? 7d : 3d)
            : 3d;
        rect.Inflate(inflate, inflate);
        return rect;
    }

    private bool IsWebViewFocusTarget(DependencyObject? element)
    {
        for (var current = element; current is not null && current != _root; current = VisualTreeHelper.GetParent(current))
            if (current is WebView2CompositionControl or WebView2 or StorefrontWebViewHost) return true;
        return false;
    }

    private void UpdateConsoleFocus(bool animateTransition = true)
    {
        if (_consoleProfileSigningIn || _modal?.Tag is "console-quick-menu" or "rare-trophy-detail" or ScreenshotViewerTag
            or OfferCurrencyPicker { IsClosing: true })
        { HideConsoleFocus(); return; }
        var target = _focusTarget is { IsKeyboardFocusWithin: true, IsVisible: true } focused
            ? focused
            : _retainedHomeCoverFocus is { IsVisible: true, IsEnabled: true } retained && retained.IsDescendantOf(_root)
                ? retained
                : null;
        if (target is null || !target.IsDescendantOf(_root)
            || target.IsDescendantOf(_contentHost) && _contentHost.Opacity < .99)
        { HideConsoleFocus(); return; }
        if (target is ListBox or ScrollViewer or ScrollContentPresenter || target is ConsoleSearchOverlay || IsWebViewFocusTarget(target))
        { HideConsoleFocus(); return; }
        // the slanted background cards of the profile look draw their own outline along their shape
        if (target.Tag is string lookTag && (lookTag.StartsWith("profile-look-background:", StringComparison.Ordinal) || lookTag == "profile-look-more-backgrounds"))
        { HideConsoleFocus(); return; }
        if (target.RenderSize.Width <= 0 || target.RenderSize.Height <= 0)
        { HideConsoleFocus(); return; }
        var snapFocusSize = IsSelectorPopupFocus(target) || ReferenceEquals(target, _focusSizeSnapTarget);
        if (ReferenceEquals(target, _focusSizeSnapTarget)) _focusSizeSnapTarget = null;
        var rect = GetConsoleFocusBounds(target);
        var isHomeRailItem = _screen == "Inicio" && _detail is null && target is Button railItem && _homeRailItems.Contains(railItem);
        if (_accessibilitySettings.FocusStyle != ConsoleFocusStyle.Background)
        {
            var baseThickness = _accessibilitySettings.StrongFocus ? 4d : 2d;
            _consoleFocus.BorderThickness = new Thickness(isHomeRailItem ? baseThickness * 2.1 : baseThickness);
        }
        _consoleFocus.CornerRadius = (string.Equals(target.Tag as string, "console-home-favorite", StringComparison.Ordinal)
            || target.Tag is "store:detail:external" or "store:detail:track"
            || target.Tag is string profileActionTag && (profileActionTag.StartsWith("console-profile-action:", StringComparison.Ordinal)
                || profileActionTag.StartsWith("quick-profile-", StringComparison.Ordinal) || profileActionTag == "console-avatar-choice"))
            ? new CornerRadius(10000)
            // The section bar keeps the rounded Home frame on every screen.
            : UsesModernConsoleFocusPresentation && !IsNavigationButton(target) ? new CornerRadius(0) : new CornerRadius(6);
        var visibleRect = GetVisibleFocusOutlineBounds(target, rect);
        if (visibleRect.IsEmpty)
        { HideConsoleFocus(); return; }
        // Clip is a layout-affecting property. Replacing its geometry on every
        // LayoutUpdated creates another layout even when the focus never moved.
        var clipRect = visibleRect == rect ? Rect.Empty
            : new Rect(visibleRect.Left - rect.Left, visibleRect.Top - rect.Top, visibleRect.Width, visibleRect.Height);
        if (clipRect != _focusClipRect)
        {
            _focusClipRect = clipRect;
            RectangleGeometry? clip = clipRect.IsEmpty ? null : new RectangleGeometry(clipRect);
            clip?.Freeze();
            _consoleFocus.Clip = clip;
        }
        var wasVisible = _consoleFocus.Visibility == Visibility.Visible;
        var targetChanged = !ReferenceEquals(target, _lastFocusRenderedTarget);
        var followHomeCover = _homeCoverFocusFollowActive && _screen == "Inicio"
            && _accessibilitySettings.FocusCoverZoom && target is Button cover && _homeRailItems.Contains(cover);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        if (rect == _focusRect && wasVisible && !followHomeCover)
        {
            _lastFocusRenderedTarget = target;
            if (_accessibilitySettings.FocusTransition || !MotionEnabled) ResetConsoleFocusAppearEffect();
            return;
        }
        var animate = animateTransition && MotionEnabled && _accessibilitySettings.FocusTransition && wasVisible && !followHomeCover;
        var appear = animateTransition && MotionEnabled && !_accessibilitySettings.FocusTransition && (targetChanged || !wasVisible);
        _focusRect = rect;
        _lastFocusRenderedTarget = target;
        _consoleFocus.Visibility = Visibility.Visible;
        Move(Canvas.LeftProperty, rect.Left); Move(Canvas.TopProperty, rect.Top);
        Move(WidthProperty, rect.Width, !snapFocusSize); Move(HeightProperty, rect.Height, !snapFocusSize);
        if (appear) PlayConsoleFocusAppearEffect(rect);
        else if (_accessibilitySettings.FocusTransition || !MotionEnabled) ResetConsoleFocusAppearEffect();
        void Move(DependencyProperty property, double value, bool animateSize = true)
        {
            var current = (double)_consoleFocus.GetValue(property);
            _consoleFocus.BeginAnimation(property, null); _consoleFocus.SetValue(property, value);
            if (animate && animateSize && double.IsFinite(current))
                _consoleFocus.BeginAnimation(property, new DoubleAnimation(current, value, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }
    }

    private Rect GetVisibleFocusOutlineBounds(FrameworkElement target, Rect outline)
    {
        var visibleBounds = outline;
        for (DependencyObject? ancestor = VisualTreeHelper.GetParent(target);
             ancestor is not null && ancestor != _root;
             ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            // the rows of Activity and News slide inside a clipped host instead of a scroll view: the frame is cut at its edges
            // too, so it never covers the header above while the rows glide into place
            if (ancestor is FrameworkElement rowsHost && (ReferenceEquals(rowsHost, _activityRowsHost) || ReferenceEquals(rowsHost, _newsRowsHost)))
            {
                if (!rowsHost.IsVisible) return Rect.Empty;
                visibleBounds.Intersect(rowsHost.TransformToAncestor(_root).TransformBounds(new Rect(rowsHost.RenderSize)));
                if (visibleBounds.IsEmpty) return Rect.Empty;
                continue;
            }
            if (ancestor is not ScrollViewer scrollViewer) continue;

            var viewport = scrollViewer.Template?.FindName("PART_ScrollContentPresenter", scrollViewer) as ScrollContentPresenter
                ?? Descendants(scrollViewer).OfType<ScrollContentPresenter>().FirstOrDefault();
            if (viewport is null || !viewport.IsVisible || !viewport.IsDescendantOf(_root)) return Rect.Empty;

            var viewportBounds = viewport.TransformToAncestor(_root).TransformBounds(new Rect(viewport.RenderSize));
            if (viewportBounds.IsEmpty) return Rect.Empty;
            visibleBounds.Intersect(viewportBounds);
            if (visibleBounds.IsEmpty) return Rect.Empty;
        }

        return visibleBounds;
    }

    private void AnimateHomeCoverSelection(Button? selected, bool instant = false)
    {
        if (selected is null)
        {
            StopHomeCoverFocusFollow();
            StopHomeCoverScrollAnimation();
        }
        else if (!instant) BeginHomeCoverFocusFollow();
        var selectedIndex = selected is null ? -1 : _homeRailItems.IndexOf(selected);
        var zoomSelected = _accessibilitySettings.FocusCoverZoom ? selected : null;
        var extraWidth = zoomSelected is not null
            ? (zoomSelected.ActualWidth > 0 ? zoomSelected.ActualWidth : double.IsFinite(zoomSelected.Width) ? zoomSelected.Width : 0) * (HomeCoverSelectionScale - 1)
            : 0;
        var anchor = selected?.RenderTransformOrigin.X ?? 0;
        for (var index = 0; index < _homeRailItems.Count; index++)
        {
            var isSelected = index == selectedIndex;
            var offset = selectedIndex < 0 || index == selectedIndex ? 0
                : index < selectedIndex ? -extraWidth * anchor : extraWidth * (1 - anchor);
            var duration = instant ? 0 : Math.Abs(index - (selectedIndex < 0 ? _homeRailItems.FindIndex(c => c.Tag is long id && id == _focusedGame) : selectedIndex)) <= 14 ? HomeCoverTransitionDurationMs : 0;
            AnimateCover(_homeRailItems[index], zoomSelected is not null && isSelected ? HomeCoverSelectionScale : 1, offset, duration);
            AnimateHomeCoverDimmer(_homeRailItems[index], selectedIndex < 0 || isSelected ? 0 : HomeCoverDimOpacity);
        }

        if (selected is not null) QueueHomeCoverPosition(selected);
    }

    private void AnimateHomeCoverDimmer(Button card, double opacity)
    {
        if (!_homeCoverDimmers.TryGetValue(card, out var dimmer)) return;
        if (Math.Abs((double)dimmer.GetAnimationBaseValue(UIElement.OpacityProperty) - opacity) < .001) return;
        var previous = dimmer.Opacity;
        dimmer.BeginAnimation(UIElement.OpacityProperty, null);
        dimmer.Opacity = opacity;
        if (!MotionEnabled || Math.Abs(previous - opacity) < .001) return;
        dimmer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(previous, opacity, TimeSpan.FromMilliseconds(HomeCoverTransitionDurationMs))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
    }

    private void QueueHomeCoverPosition(Button selected)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Inicio" || _detail is not null
                || !ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, selected)) return;
            PositionHomeCoverInRail(selected);
        }));
    }

    private void PositionHomeCoverInRail(Button selected)
    {
        var scrollViewer = _homeGamesScrollViewer;
        if (scrollViewer is null || scrollViewer.Content is not Panel row) return;
        var selectedIndex = _homeRailItems.IndexOf(selected);
        if (selectedIndex < 0) return;
        // the rail has not been laid out yet (Home was just built): wait for it, so the first position is the right one
        if (scrollViewer.ViewportWidth <= 0 && !_homeRailPositionRetried)
        {
            _homeRailPositionRetried = true;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (!_closed && _screen == "Inicio" && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, selected)) PositionHomeCoverInRail(selected);
            }));
            return;
        }
        _homeRailPositionRetried = false;
        var snap = _homeRailSnapNext;
        _homeRailSnapNext = false;
        if (selectedIndex < HomeCoverSelectedSlot)
        {
            if (snap) SnapHomeCoverScrollTo(0); else AnimateHomeCoverScrollTo(0);
            return;
        }

        var selectedCenter = row.Margin.Left;
        foreach (var card in _homeRailItems)
        {
            selectedCenter += card.Margin.Left;
            if (ReferenceEquals(card, selected))
            {
                selectedCenter += card.ActualWidth / 2;
                break;
            }
            selectedCenter += card.ActualWidth + card.Margin.Right;
        }

        var targetCard = _homeRailItems[HomeCoverSelectedSlot];
        var targetCenter = row.Margin.Left + _homeRailItems.Take(HomeCoverSelectedSlot)
            .Sum(card => card.Margin.Left + card.ActualWidth + card.Margin.Right)
            + targetCard.Margin.Left + targetCard.ActualWidth / 2;
        var offset = Math.Clamp(selectedCenter - targetCenter, 0, scrollViewer.ScrollableWidth);
        if (snap) SnapHomeCoverScrollTo(offset); else AnimateHomeCoverScrollTo(offset);
    }

    // Home has just been built: the rail starts where the selection belongs, without sliding there.
    private void SnapHomeCoverScrollTo(double offset)
    {
        var scrollViewer = _homeGamesScrollViewer;
        if (scrollViewer is null) return;
        StopHomeCoverScrollAnimation();
        scrollViewer.ScrollToHorizontalOffset(Math.Clamp(offset, 0, scrollViewer.ScrollableWidth));
    }

    private void AnimateHomeCoverScrollTo(double targetOffset)
    {
        var scrollViewer = _homeGamesScrollViewer;
        if (scrollViewer?.Content is not FrameworkElement row) return;
        targetOffset = Math.Clamp(targetOffset, 0, scrollViewer.ScrollableWidth);
        var currentOffset = scrollViewer.HorizontalOffset;
        if (!MotionEnabled)
        {
            StopHomeCoverScrollAnimation();
            scrollViewer.ScrollToHorizontalOffset(targetOffset);
            return;
        }
        // the rail is already there: a glide still under way just carries on
        if (Math.Abs(targetOffset - currentOffset) < .5) return;

        var chained = _homeRailLastMove != 0 && Stopwatch.GetElapsedTime(_homeRailLastMove) < HomeRailChainedMoveWindow;
        _homeRailLastMove = Stopwatch.GetTimestamp();
        if (!ReferenceEquals(row.RenderTransform, _homeRailGlide) || _homeRailGlide is null)
        {
            StopHomeCoverScrollAnimation();
            _homeRailGlide = new TranslateTransform();
            row.RenderTransform = _homeRailGlide;
        }
        scrollViewer.ScrollToHorizontalOffset(targetOffset);
        scrollViewer.UpdateLayout();
        // the covers jumped by the scroll in layout: shift the row back so it starts where it was seen
        _homeRailGlide.X += scrollViewer.HorizontalOffset - currentOffset;
        if (!chained || !_homeCoverScrollAnimationActive) _homeRailGlideVelocity = -HomeRailGlideOmega * _homeRailGlide.X;
        if (_homeCoverScrollAnimationActive) return;
        _homeCoverScrollAnimationActive = true;
        _homeRailGlideLastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += HomeCoverScrollAnimation_Rendering;
    }

    private void HomeCoverScrollAnimation_Rendering(object? sender, EventArgs e)
    {
        var glide = _homeRailGlide;
        if (_closed || _screen != "Inicio" || _homeGamesScrollViewer is null || glide is null)
        {
            StopHomeCoverScrollAnimation();
            return;
        }
        var now = ((RenderingEventArgs)e).RenderingTime;
        // Rendering can be raised more than once for the same frame
        if (now == _homeRailGlideLastFrame) return;
        var step = _homeRailGlideLastFrame == TimeSpan.Zero ? 1 / 60d : Math.Min(.05, (now - _homeRailGlideLastFrame).TotalSeconds);
        _homeRailGlideLastFrame = now;
        // exact critically damped step towards 0: x(t) = (x0 + (v0 + w x0) t) e^-wt
        var x0 = glide.X;
        var decay = Math.Exp(-HomeRailGlideOmega * step);
        var b = _homeRailGlideVelocity + HomeRailGlideOmega * x0;
        var x = (x0 + b * step) * decay;
        _homeRailGlideVelocity = (_homeRailGlideVelocity - HomeRailGlideOmega * b * step) * decay;
        if (Math.Abs(x) < .3 && Math.Abs(_homeRailGlideVelocity) < 6)
        {
            StopHomeCoverScrollAnimation();
            QueueVisibleHomeCoverArtwork();
            return;
        }
        glide.X = x;
    }

    // Stops the glide with the row at rest where the scroll put it.
    private void StopHomeCoverScrollAnimation()
    {
        _homeRailGlideVelocity = 0;
        if (_homeRailGlide is { } glide) glide.X = 0;
        if (!_homeCoverScrollAnimationActive) return;
        CompositionTarget.Rendering -= HomeCoverScrollAnimation_Rendering;
        _homeCoverScrollAnimationActive = false;
    }

    private void BeginHomeCoverFocusFollow()
    {
        if (!MotionEnabled) return;
        // Track the focused cover while its zoom, spacing, dimming and rail
        // movement settle into their new positions.
        _homeCoverFocusFollowUntil = Stopwatch.GetTimestamp()
            + Stopwatch.Frequency * HomeCoverTransitionDurationMs / 1000;
        if (_homeCoverFocusFollowActive) return;
        _homeCoverFocusFollowActive = true;
        CompositionTarget.Rendering += HomeCoverFocusFollow_Rendering;
    }

    private void HomeCoverFocusFollow_Rendering(object? sender, EventArgs e)
    {
        if (_closed)
        {
            StopHomeCoverFocusFollow();
            return;
        }
        if (_screen != "Inicio" || _focusTarget is not Button focused || !_homeRailItems.Contains(focused))
        {
            StopHomeCoverFocusFollow();
            return;
        }

        UpdateConsoleFocus(animateTransition: false);
        // the frame rides with the rail for as long as it glides
        if (Stopwatch.GetTimestamp() >= _homeCoverFocusFollowUntil && !_homeCoverScrollAnimationActive)
            StopHomeCoverFocusFollow();
    }

    private void StopHomeCoverFocusFollow()
    {
        if (!_homeCoverFocusFollowActive) return;
        CompositionTarget.Rendering -= HomeCoverFocusFollow_Rendering;
        _homeCoverFocusFollowActive = false;
    }

    private void AnimateCover(FrameworkElement card, double scale, double offset = 0, int durationMilliseconds = 100)
    {
        if (card.RenderTransform is not TransformGroup group)
        {
            group = new TransformGroup();
            group.Children.Add(new ScaleTransform(1, 1)); group.Children.Add(new TranslateTransform());
            card.RenderTransform = group;
        }
        var sizing = (ScaleTransform)group.Children[0];
        var position = (TranslateTransform)group.Children[1];
        Animate(sizing, ScaleTransform.ScaleXProperty, scale);
        Animate(sizing, ScaleTransform.ScaleYProperty, scale);
        Animate(position, TranslateTransform.XProperty, offset);
        void Animate(Animatable transform, DependencyProperty property, double value)
        {
            // Preserve animations already travelling to this destination during rapid input.
            if (Math.Abs((double)transform.GetAnimationBaseValue(property) - value) < .001) return;
            var previous = (double)transform.GetValue(property);
            transform.BeginAnimation(property, null); transform.SetValue(property, value);
            if (!MotionEnabled || durationMilliseconds <= 0) return;
            var animation = new DoubleAnimation(previous, value, TimeSpan.FromMilliseconds(durationMilliseconds))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };
            if (property == ScaleTransform.ScaleYProperty)
                animation.Completed += (_, _) =>
                {
                    var focusedHomeCover = _screen == "Inicio" && card is Button homeCard && _homeRailItems.Contains(homeCard);
                    var focusedOfferCover = _screen == "Ofertas" && card is Button offerCard && _storeCarouselCards.Contains(offerCard);
                    var focusedGameCard = GamePageActive && _gameBands.Any(band => band.Items.Contains(card));
                    if ((focusedHomeCover || focusedOfferCover || focusedGameCard) && ReferenceEquals(_focusTarget, card))
                        UpdateConsoleFocus(animateTransition: false);
                };
            transform.BeginAnimation(property, animation);
        }
    }

    private int _backgroundAnimationGeneration;

    private void ClearOutgoingGameBackground()
    {
        ++_backgroundAnimationGeneration;
        _outgoingGameBackground.Source = null;
        _outgoingGameBackground.Visibility = Visibility.Collapsed;
    }

    private void AnimateGamePreview()
    {
        _background.BeginAnimation(OpacityProperty, null);
        if (!MotionEnabled || _consoleProfileSigningIn || _background.Visibility != Visibility.Visible || _background.Opacity <= 0)
        {
            ClearOutgoingGameBackground();
            return;
        }
        // The previous image remains opaque until the new one has fully arrived.
        var generation = ++_backgroundAnimationGeneration;
        var homeCrossfade = ShowingHome && _outgoingGameBackground.Visibility == Visibility.Visible;
        var fade = new DoubleAnimation(0, _background.Opacity, TimeSpan.FromMilliseconds(homeCrossfade ? 382 : 238))
        {
            EasingFunction = homeCrossfade
                ? new QuadraticEase { EasingMode = EasingMode.EaseInOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (generation == _backgroundAnimationGeneration) ClearOutgoingGameBackground();
        };
        _background.BeginAnimation(OpacityProperty, fade);
    }

    private void AddTrophySummary(Panel panel, FrameworkElement toolbar)
    {
        var summary = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        var hideUnavailableAchievementStatus = new HideUnavailableAchievementStatusConverter();
        var count = Text("", 26); count.Margin = new Thickness(0, 4, 0, 6);
        count.SetBinding(TextBlock.TextProperty, new Binding("SelectedAchievementCountLabel"));
        count.SetBinding(UIElement.VisibilityProperty, new Binding("SelectedAchievementCountLabel") { Converter = hideUnavailableAchievementStatus });
        summary.Children.Add(count);
        var progressLabel = Text("", 20); progressLabel.Margin = new Thickness(0, 0, 0, 10);
        progressLabel.SetBinding(TextBlock.TextProperty, new Binding("SelectedAchievementProgressLabel"));
        progressLabel.SetBinding(UIElement.VisibilityProperty, new Binding("SelectedAchievementProgressLabel") { Converter = hideUnavailableAchievementStatus });
        summary.Children.Add(progressLabel);
        var progress = new ProgressBar { Maximum = 1, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        progress.SetBinding(ProgressBar.ValueProperty, new Binding("SelectedAchievementProgress") { Mode = BindingMode.OneWay });
        var progressRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        progressRow.Children.Add(progress);
        Grid.SetColumn(toolbar, 1); progressRow.Children.Add(toolbar); summary.Children.Add(progressRow);
        void UpdateProgressVisibility() => progress.Visibility = _vm.HasVerifiedAchievementProgress ? Visibility.Visible : Visibility.Collapsed;
        PropertyChangedEventHandler summaryChanged = (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.HasVerifiedAchievementProgress) or nameof(MainViewModel.SelectedAchievementProgress)) UpdateProgressVisibility();
        };
        _vm.PropertyChanged += summaryChanged; _unwire.Add(() => _vm.PropertyChanged -= summaryChanged); UpdateProgressVisibility();
        var tiers = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 0, 16) };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var labels = new StackPanel();
        summary.Children.Remove(count); summary.Children.Remove(progressLabel);
        labels.Children.Add(count); labels.Children.Add(progressLabel); header.Children.Add(labels);
        var officialAward = Text("", 16); officialAward.Margin = new Thickness(0, 0, 0, 6);
        officialAward.SetBinding(TextBlock.TextProperty, new Binding("SelectedOfficialAwardLabel"));
        officialAward.SetBinding(UIElement.VisibilityProperty, new Binding("SelectedOfficialAwardLabel") { Converter = hideUnavailableAchievementStatus });
        labels.Children.Add(officialAward);
        Grid.SetColumn(tiers, 1); header.Children.Add(tiers); summary.Children.Insert(0, header); panel.Children.Add(summary);
        void Refresh()
        {
            tiers.Children.Clear();
            foreach (var grade in new[] { "Platinum", "Gold", "Silver", "Bronze" })
            {
                var known = _vm.SelectedAchievements.Where(a => a.IsVerified && ConsoleTrophies.Grade(a) == grade).ToArray();
                var unlocked = grade == "Platinum" ? (_vm.HasVerifiedAchievementProgress && _vm.SelectedAchievementProgress >= 1 ? 1 : 0) : known.Count(a => a.IsUnlocked);
                var total = grade == "Platinum" ? (_vm.SelectedAchievements.Any(a => a.IsVerified) ? 1 : 0) : known.Length;
                var row = new StackPanel { Margin = new Thickness(0, 0, 26, 4) };
                var number = new StackPanel { Orientation = Orientation.Horizontal };
                var icon = ControllerIcons.Create("Logros", 27); icon.Stroke = TrophyBrush(grade);
                number.Children.Add(icon); number.Children.Add(new TextBlock { Text = $"  {unlocked} / {total}", FontSize = 23 }); row.Children.Add(number);
                var label = RawText(ConsoleTrophies.GradeLabel(grade), 14); label.Margin = new Thickness(0, 5, 0, 0); label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); row.Children.Add(label);
                AutomationProperties.SetName(row, ConsoleTrophies.GradeLabel(grade) + $" {unlocked} / {total}");
                tiers.Children.Add(row);
            }
        }

        var refreshQueued = false;
        var disposed = false;
        NotifyCollectionChangedEventHandler changed = (_, _) =>
        {
            if (refreshQueued || disposed) return;
            refreshQueued = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                refreshQueued = false;
                if (!disposed) Refresh();
            }));
        };
        _vm.SelectedAchievements.CollectionChanged += changed;
        _unwire.Add(() => { disposed = true; _vm.SelectedAchievements.CollectionChanged -= changed; }); Refresh();
    }

    private sealed class HideUnavailableAchievementStatusConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var text = value?.ToString();
            var unavailable = text is not null && (
                text.Contains("no publica logros", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no ofrece logros", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no tiene logros", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no expone el progreso", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no están disponibles", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no estan disponibles", StringComparison.OrdinalIgnoreCase)
                || text.Contains("progreso desconocido", StringComparison.OrdinalIgnoreCase)
                || text.Contains("progreso no disponible", StringComparison.OrdinalIgnoreCase)
                || text.Contains("perfil privado", StringComparison.OrdinalIgnoreCase)
                || text.Contains("does not publish achievements", StringComparison.OrdinalIgnoreCase)
                || text.Contains("does not expose progress", StringComparison.OrdinalIgnoreCase)
                || text.Contains("progress unknown", StringComparison.OrdinalIgnoreCase)
                || text.Contains("achievements are not available", StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(text) || text.Contains("Progreso sincronizado", StringComparison.OrdinalIgnoreCase) || unavailable
                ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
    }

    private static DataTemplate AchievementRowTemplate() => (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                      xmlns:p="clr-namespace:LaunchLess.Desktop.Presentation;assembly=LaunchLess">
          <DataTemplate.Resources><p:FileImageConverter x:Key="Artwork" /><p:ConsoleTrophyGradeConverter x:Key="Grade" /></DataTemplate.Resources>
          <Grid Margin="8,6" Tag="achievement-row">
            <Grid.ColumnDefinitions><ColumnDefinition Width="72"/><ColumnDefinition Width="2*"/><ColumnDefinition Width="3*"/><ColumnDefinition Width="Auto" SharedSizeGroup="AchievementGrade"/></Grid.ColumnDefinitions>
            <Grid Width="56" Height="56" VerticalAlignment="Center" Margin="0,0,16,0">
              <Border Background="{DynamicResource RaisedBrush}" CornerRadius="5"/>
              <Path Data="M7,2 H17 V9 C17,16 7,16 7,9 Z M7,4 H2 V7 C2,11 5,12 8,12 M17,4 H22 V7 C22,11 19,12 16,12 M12,14 V20 M7,22 H17"
                    Width="34" Height="34" Stretch="Uniform" StrokeThickness="1.6">
                <Path.Style><Style TargetType="Path"><Setter Property="Stroke" Value="{DynamicResource MutedBrush}"/>
                  <Style.Triggers>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Gold"><Setter Property="Stroke" Value="#D4AF37"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Silver"><Setter Property="Stroke" Value="#C0C0C0"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Bronze"><Setter Property="Stroke" Value="#CD7F32"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Platinum"><Setter Property="Stroke" Value="#F2F2F2"/></DataTrigger>
                  </Style.Triggers>
                </Style></Path.Style>
              </Path>
              <Image Source="{Binding IconUrl, Converter={StaticResource Artwork}, ConverterParameter=96}" Stretch="Uniform"/>
            </Grid>
            <StackPanel Grid.Column="1">
              <TextBlock Text="{Binding Name}" FontSize="24" FontWeight="SemiBold" TextWrapping="Wrap"/>
              <WrapPanel Margin="0,5,16,0">
                <TextBlock Text="{Binding StateLabel}" FontSize="17" Foreground="{DynamicResource AccentBrush}" Margin="0,0,14,0"/>
                <TextBlock Text="{Binding UnlockedAtLabel}" FontSize="17" Foreground="{DynamicResource MutedBrush}"/>
              </WrapPanel>


            </StackPanel>
            <TextBlock Grid.Column="2" Text="{Binding Description}" FontSize="19" Foreground="{DynamicResource MutedBrush}" TextWrapping="Wrap" VerticalAlignment="Center" Margin="24,0,8,0"/>
            <StackPanel Grid.Column="3" Tag="achievement-grade" Orientation="Horizontal" VerticalAlignment="Center" Margin="24,0,0,0">
              <StackPanel.Style><Style TargetType="StackPanel"><Style.Triggers>
                <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value=""><Setter Property="Visibility" Value="Collapsed"/></DataTrigger>
              </Style.Triggers></Style></StackPanel.Style>
              <Path Data="M7,2 H17 V9 C17,16 7,16 7,9 Z M7,4 H2 V7 C2,11 5,12 8,12 M17,4 H22 V7 C22,11 19,12 16,12 M12,14 V20 M7,22 H17"
                    Width="24" Height="26" Stretch="Uniform" StrokeThickness="1.6" Margin="0,0,8,0">
                <Path.Style><Style TargetType="Path"><Setter Property="Stroke" Value="{DynamicResource MutedBrush}"/>
                  <Style.Triggers>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Gold"><Setter Property="Stroke" Value="#E8C46A"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Silver"><Setter Property="Stroke" Value="#C0C4CC"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Bronze"><Setter Property="Stroke" Value="#D79A70"/></DataTrigger>
                    <DataTrigger Binding="{Binding Converter={StaticResource Grade}}" Value="Platinum"><Setter Property="Stroke" Value="#C8D9FF"/></DataTrigger>
                  </Style.Triggers>
                </Style></Path.Style>
              </Path>
              <TextBlock Text="{Binding Converter={StaticResource Grade}, ConverterParameter=label}" FontSize="16" Foreground="{DynamicResource MutedBrush}" VerticalAlignment="Center"/>
            </StackPanel>
          </Grid>
        </DataTemplate>
        """);

    private int _trophyRenderGeneration;
    private Game[]? _trophyLibraryGames;
    private Dictionary<long, (int Unlocked, int Total, double Percent)>? _trophyLibraryProgress;
    private IReadOnlyList<ConsoleTrophyEntry>? _consoleTrophyEntries;
    private Dictionary<long, (int Unlocked, int Total, double Percent)> _trophyCardCopies = [];
    private int _trophyPagingFocus;
    private Game[] _sortedTrophyGames = [];
    private readonly List<Button> _trophyGameButtons = [];
    private long? _focusedTrophyGame;
    private bool _achievementFromTrophyLibrary;
    private bool _restoreTrophyFocus;
    private string _trophySort = "percent";
    private sealed class TrophyGridHeightConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => Math.Max(160, (value is double height ? height : 440) - 132);
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
    }

    private void ShowTrophySort(FrameworkElement? anchor = null)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Ordenar logros", 30));
        Button? selectedOption = null;
        foreach (var option in new[] { ("percent", "Porcentaje completado"), ("title", "Orden alfabético"), ("store", "Tienda") })
        {
            var button = Button(option.Item2, () => { _trophySort = option.Item1; _page = 0; Dismiss(); Render(); });
            button.Tag = "trophy-order-" + option.Item1;
            if (_trophySort == option.Item1) button.Content = LocalizationService.Translate(option.Item2) + " ✓";
            if (_trophySort == option.Item1) selectedOption = button;
            panel.Children.Add(button);
        }
        anchor ??= Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "trophy-sort"));
        ShowSelectorPopup(panel, anchor, selectedOption);
    }

    private async void TrophyLibrary()
    {
        var generation = ++_trophyRenderGeneration;
        _trophyGameButtons.Clear();
        _trophyPageCopies.Clear();
        _body.Children.Add(Text("Tus trofeos", 36));
        var gamesPanel = new StackPanel(); _body.Children.Add(gamesPanel);
        try
        {
            var progressByGame = _trophyLibraryProgress ?? new Dictionary<long, (int Unlocked, int Total, double Percent)>();
            var games = _trophyLibraryGames;
            if (games is null)
            {
                var entries = await _store.GetConsoleTrophiesAsync();
                if (_closed || _screen != "Logros" || generation != _trophyRenderGeneration) return;
                Dictionary<long, (int Unlocked, int Total, double Percent)> cardCopies = [];
                games = await Task.Run(async () =>
                {
                    var library = (await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Where(game => !game.IsHidden).ToArray();
                    var summaries = await _vm.AchievementReads.GetCardSummariesAsync();
                    cardCopies = summaries;
                    foreach (var game in library)
                    {
                        if (_closed || generation != _trophyRenderGeneration || _screen != "Logros") return library;
                        progressByGame[game.Id] = game.Copies.Where(copy => Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(copy.Store))
                            .Select(copy => summaries.GetValueOrDefault(copy.Id, (Unlocked: 0, Total: 0, Percent: -1d)))
                            .OrderByDescending(summary => summary.Percent).ThenByDescending(summary => summary.Total)
                            .FirstOrDefault((Unlocked: 0, Total: 0, Percent: -1d));
                    }
                    return library;
                });
                if (_closed || _screen != "Logros" || generation != _trophyRenderGeneration) return;
                _trophyLibraryGames = games;
                _trophyLibraryProgress = progressByGame;
                _consoleTrophyEntries = entries;
                _trophyCardCopies = cardCopies;
            }
            games = (_trophySort switch
            {
                "title" => games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
                "store" => games.OrderBy(game => string.Join(" · ", game.Copies.Select(copy => copy.Store).Distinct().OrderBy(store => store)), StringComparer.CurrentCultureIgnoreCase).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => games.OrderByDescending(game => progressByGame[game.Id].Percent).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            }).ToArray();
            if (_closed || _screen != "Logros" || generation != _trophyRenderGeneration) return;
            _sortedTrophyGames = games;
            var pageCount = ConsoleTrophies.PageCount(games.Length);
            _page = Math.Clamp(_page, 0, pageCount - 1);
            _bodyScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            var page = new Grid { Margin = new Thickness(0, 12, 0, 6) };
            page.SetBinding(HeightProperty, new Binding(nameof(ActualHeight)) { Source = _contentHost, Converter = new TrophyGridHeightConverter() });
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = _page == 0 ? 2 : 3, Rows = 4 };
            var entriesByCopy = (_consoleTrophyEntries ?? []).GroupBy(entry => entry.CopyId).ToDictionary(group => group.Key, group => group.ToArray());
            if (_page == 0)
            {
                page.ColumnDefinitions.Add(new ColumnDefinition());
                page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                page.Children.Add(CreateTrophyOverview(games, progressByGame));
                Grid.SetColumn(grid, 1);
            }
            page.Children.Add(grid); gamesPanel.Children.Add(page);
            foreach (var game in games.Skip(ConsoleTrophies.PageOffset(_page)).Take(ConsoleTrophies.PageSize(_page)))
            {
                var compact = ActualHeight < 850;
                var bestCopy = game.Copies.Where(copy => entriesByCopy.ContainsKey(copy.Id))
                    .OrderByDescending(copy => _trophyCardCopies.GetValueOrDefault(copy.Id, (Unlocked: 0, Total: 0, Percent: -1d)).Percent)
                    .ThenByDescending(copy => _trophyCardCopies.GetValueOrDefault(copy.Id).Total).ThenBy(copy => copy.Id).FirstOrDefault();
                if (bestCopy is not null) _trophyPageCopies.Add(bestCopy);
                var button = RawButton(game.Title + " · " + LocalizationService.Translate("Ver logros"), () =>
                {
                    _focusedTrophyGame = game.Id;
                    _achievementFromTrophyLibrary = true;
                    _achievementFromHome = false;
                    _achievementCopyId = bestCopy?.Id;
                    _detail = game;
                    _achievementPage = true;
                    _vm.SelectLibraryGameCommand.Execute(game);
                    Render();
                });
                LaunchLess.Desktop.Presentation.ConsoleComponents.StyleCardButton(button, UsesModernConsolePresentation);
                button.Tag = game.Id;
                _trophyGameButtons.Add(button);
                button.GotKeyboardFocus += (_, _) => { _trophyPagingFocus = 0; _focusedTrophyGame = game.Id; ScheduleConsoleAchievementPreparation(); };
                button.Padding = new Thickness(compact ? 5 : 8);
                if (compact) button.Margin = new Thickness(0, 0, 12, 6);
                button.BorderThickness = new Thickness(1);
                button.SetResourceReference(BorderBrushProperty, "LineBrush");
                button.ClipToBounds = true;
                var content = new Grid();
                content.RowDefinitions.Add(new RowDefinition());
                content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var heading = new DockPanel();
                var art = new Grid { Width = Width >= 1400 ? 70 : 48, Margin = new Thickness(0, 0, 10, 0), ClipToBounds = true };
                DockPanel.SetDock(art, Dock.Left); heading.Children.Add(art);
                art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
                var initials = RawText(game.Initials, 30);
                initials.HorizontalAlignment = HorizontalAlignment.Center; initials.VerticalAlignment = VerticalAlignment.Center;
                art.Children.Add(initials);
                if (game.ArtworkSource is { } artwork)
                    art.Children.Add(new Image { Source = _images.Convert(artwork, typeof(ImageSource), 240, System.Globalization.CultureInfo.CurrentCulture) as ImageSource, Stretch = Stretch.UniformToFill });
                var stats = progressByGame[game.Id];
                if (stats.Total > 0 && stats.Unlocked >= stats.Total && stats.Percent >= 100)
                {
                    var trophy = new Image
                    {
                        Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Brand/platinum-trophy.png")),
                        Width = Width >= 1400 ? 78 : 56,
                        Margin = new Thickness(10, 0, 0, 0),
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Stretch
                    };
                    DockPanel.SetDock(trophy, Dock.Right);
                    heading.Children.Add(trophy);
                }
                var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                details.Children.Add(new TextBlock { Text = game.Title, FontSize = compact ? 17 : 21,
                    TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = compact ? 24 : 56 });
                if (bestCopy is not null)
                {
                    if (!compact)
                    {
                        var provider = RawText(bestCopy.Store, 13); provider.Margin = new Thickness(0, 4, 0, 0);
                        provider.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); details.Children.Add(provider);
                    }
                    details.Children.Add(CreateTrophyGradeCounts(entriesByCopy[bestCopy.Id].Select(entry => entry.Achievement).ToArray(), compact ? 12 : 14, false));
                }
                heading.Children.Add(details);
                content.Children.Add(heading);
                var footer = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
                var progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Max(0, stats.Percent), Height = 4 };
                progress.SetResourceReference(ForegroundProperty, "AccentBrush"); footer.Children.Add(progress);
                footer.Children.Add(new TextBlock { Text = (compact && bestCopy is not null ? bestCopy.Store + " · " : "") + (stats.Percent >= 0
                    ? $"{stats.Unlocked} / {stats.Total} · {stats.Percent:0}%"
                    : $"{stats.Unlocked} / {stats.Total} · " + LocalizationService.Translate("Progreso incompleto")), FontSize = compact ? 12 : 15 });
                Grid.SetRow(footer, 1); content.Children.Add(footer);
                button.Content = content; button.HorizontalContentAlignment = HorizontalAlignment.Stretch; grid.Children.Add(button);
            }
            if (games.Length == 0) gamesPanel.Children.Add(Text("Importa juegos para consultar sus logros guardados.", 22));
            {
                var paging = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                Button? sort = null;
                sort = IconButton("Filtros", () => ShowTrophySort(sort)); sort.Tag = "trophy-sort"; paging.Children.Add(sort);
                var previous = IconButton("Página anterior", () => { _page--; _trophyPagingFocus = -1; Render(); });
                previous.IsEnabled = _page > 0;
                paging.Children.Add(previous);
                var pageLabel = Text($"{_page + 1} / {pageCount}", 19);
                pageLabel.VerticalAlignment = VerticalAlignment.Center; pageLabel.Margin = new Thickness(8, 0, 18, 8);
                paging.Children.Add(pageLabel);
                var next = IconButton("Página siguiente", () => { _page++; _trophyPagingFocus = 1; Render(); });
                next.Tag = "trophy-next";
                next.IsEnabled = _page + 1 < pageCount;
                paging.Children.Add(next);
                _libraryPager.HorizontalAlignment = HorizontalAlignment.Right;
                _libraryPager.Children.Add(paging); _libraryPager.Visibility = Visibility.Visible;
            }
            if (_restoreTrophyFocus)
            {
                _restoreTrophyFocus = false;
                var target = grid.Children.OfType<Button>().FirstOrDefault(button => button.Tag is long id && id == _focusedTrophyGame)
                    ?? grid.Children.OfType<Button>().FirstOrDefault();
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (generation == _trophyRenderGeneration && _screen == "Logros" && target is not null) { target.Focus(); BringConsoleFocusIntoView(target); }
                }));
            }
            else if (_trophyPagingFocus != 0 && _libraryPager.Children.OfType<StackPanel>().LastOrDefault() is { } pager)
            { var buttons = pager.Children.OfType<Button>().Where(b => b.IsEnabled && !Equals(b.Tag, "trophy-sort")).ToArray(); var target = _trophyPagingFocus < 0 ? buttons.FirstOrDefault() : buttons.LastOrDefault();
              _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => { if (generation == _trophyRenderGeneration && _screen == "Logros" && target is not null) { target.Focus(); BringConsoleFocusIntoView(target); } })); }
            else FocusFirst(gamesPanel);
            ScheduleAccessibilityAppearance();
            ScheduleConsoleAchievementPreparation();
        }
        catch (Exception error) { if (!_closed && _screen == "Logros") gamesPanel.Children.Add(RawText(LocalizationService.Translate("No se pudieron cargar los juegos: ") + error.Message, 22)); }
    }
}
