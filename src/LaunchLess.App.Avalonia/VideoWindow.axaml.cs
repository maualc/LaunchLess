using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class VideoWindow : Window
{
    private const double SkipDeltaSeconds = 10.0;
    private const double VolumeWheelStep = 5.0;

    private readonly VideoSurface _surface;
    private readonly Border _stageInteractionLayer;
    private readonly Border _topHud;
    private readonly Border _bottomHud;
    private readonly Border _volumePill;
    private readonly TextBlock _volumePillText;
    private readonly TextBlock _titleLabel;
    private readonly Border _galleryCounterBadge;
    private readonly TextBlock _galleryCounter;
    private readonly Border _cacheBadge;
    private readonly TextBlock _status;
    private readonly TextBlock _timeLabel;
    private readonly Slider _seekSlider;
    private readonly Slider _volumeSlider;
    private readonly Button _pause;
    private readonly Button _prevItem;
    private readonly Button _nextItem;
    private readonly Button _fullscreenButton;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _hudHideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _volumePillTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };

    private readonly IReadOnlyList<(string Title, string Source)> _gallery;
    private readonly CoreSteamDashTrailerCacheService? _dashCache;
    private int _currentIndex;
    private bool _syncingSeek;
    private bool _syncingVolume;
    private bool _hudVisible = true;
    private bool _isPaused;
    private string? _activeTempPlaybackDir;
    private CancellationTokenSource? _loadCts;

    public VideoWindow(
        string title,
        string source,
        IReadOnlyList<(string Title, string Source)>? galleryItems = null,
        int initialIndex = 0,
        CoreSteamDashTrailerCacheService? dashCache = null)
    {
        AvaloniaXamlLoader.Load(this);
        _dashCache = dashCache;
        _gallery = galleryItems is { Count: > 0 }
            ? galleryItems
            : [(title, source)];
        _currentIndex = Math.Clamp(initialIndex, 0, _gallery.Count - 1);

        _surface = this.FindControl<VideoSurface>("Surface")!;
        _stageInteractionLayer = this.FindControl<Border>("StageInteractionLayer")!;
        _topHud = this.FindControl<Border>("TopHud")!;
        _bottomHud = this.FindControl<Border>("BottomHud")!;
        _volumePill = this.FindControl<Border>("VolumePill")!;
        _volumePillText = this.FindControl<TextBlock>("VolumePillText")!;
        _titleLabel = this.FindControl<TextBlock>("TitleLabel")!;
        _galleryCounterBadge = this.FindControl<Border>("GalleryCounterBadge")!;
        _galleryCounter = this.FindControl<TextBlock>("GalleryCounter")!;
        _cacheBadge = this.FindControl<Border>("CacheBadge")!;
        _status = this.FindControl<TextBlock>("VideoStatus")!;
        _timeLabel = this.FindControl<TextBlock>("TimeLabel")!;
        _seekSlider = this.FindControl<Slider>("SeekSlider")!;
        _volumeSlider = this.FindControl<Slider>("VolumeSlider")!;
        _pause = this.FindControl<Button>("PauseButton")!;
        _prevItem = this.FindControl<Button>("PrevItemButton")!;
        _nextItem = this.FindControl<Button>("NextItemButton")!;
        _fullscreenButton = this.FindControl<Button>("FullscreenButton")!;

        ConfigureGalleryControls();

        _seekSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty && !_syncingSeek && _surface.Duration is > 0)
            {
                WakeHud();
                _surface.Seek(_seekSlider.Value);
            }
        };
        _volumeSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
            {
                _surface.SetVolume(_volumeSlider.Value);
                if (!_syncingVolume)
                    ShowVolumePill(_volumeSlider.Value);
            }
        };

        // Stage interactions: double-click for fullscreen, mouse wheel for volume, pointer move for HUD wake
        _stageInteractionLayer.DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            ToggleFullscreen();
            WakeHud();
        };
        _stageInteractionLayer.PointerWheelChanged += (_, e) =>
        {
            if (Math.Abs(e.Delta.Y) < double.Epsilon) return;
            e.Handled = true;
            AdjustVolume(e.Delta.Y > 0 ? VolumeWheelStep : -VolumeWheelStep);
        };

        PointerMoved += (_, _) => WakeHud();
        PointerPressed += (_, _) => WakeHud();
        KeyDown += HandleKeyDown;

        _hudHideTimer.Tick += (_, _) =>
        {
            _hudHideTimer.Stop();
            if (!_isPaused && string.IsNullOrEmpty(_status.Text) && !_topHud.IsPointerOver && !_bottomHud.IsPointerOver)
                SetHudVisible(false);
        };
        _volumePillTimer.Tick += (_, _) =>
        {
            _volumePillTimer.Stop();
            _volumePill.Opacity = 0;
        };

        _surface.PlaybackFailed += ShowFailure;
        LoadGalleryItem(_currentIndex);

        var started = Stopwatch.StartNew();
        _timer.Tick += (_, _) =>
        {
            _surface.CheckPlaybackError();
            if (!_surface.IsPlayerReady && started.Elapsed > TimeSpan.FromSeconds(5) && string.IsNullOrEmpty(_status.Text))
                ShowFailure("The OpenGL video surface is unavailable.");
            if (_surface.Duration is { } dur and > 0 && _surface.Position is { } pos and >= 0)
            {
                _syncingSeek = true;
                try
                {
                    _seekSlider.Maximum = dur;
                    _seekSlider.Value = Math.Clamp(pos, 0, dur);
                    _timeLabel.Text = $"{FormatSeconds(pos)} / {FormatSeconds(dur)}";
                }
                finally { _syncingSeek = false; }
            }
        };

        Opened += (_, _) =>
        {
            _timer.Start();
            WakeHud();
            _pause.Focus();
        };
    }

    public int CurrentGalleryIndex => _currentIndex;
    public int GalleryCount => _gallery.Count;
    public bool IsHudVisible => _hudVisible;

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _hudHideTimer.Stop();
        _volumePillTimer.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _surface.PlaybackFailed -= ShowFailure;
        CleanupTempPlaybackDirectory();
        base.OnClosed(e);
    }

    internal void TogglePause()
    {
        WakeHud();
        _isPaused = !_isPaused;
        _surface.TogglePause();
        if (_isPaused) _hudHideTimer.Stop();
    }

    internal void SkipBy(double deltaSeconds)
    {
        WakeHud();
        if (_surface.Duration is not { } dur || dur <= 0) return;
        var current = _surface.Position ?? _seekSlider.Value;
        var target = Math.Clamp(current + deltaSeconds, 0, dur);
        _surface.Seek(target);
    }

    internal void ToggleFullscreen()
    {
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        _fullscreenButton.Content = WindowsParityIcons.CreateStroke(
            WindowState == WindowState.FullScreen ? WindowsParityIcons.ExitFullscreen : WindowsParityIcons.EnterFullscreen,
            17,
            global::Avalonia.Media.Brushes.White,
            1.9);
        ToolTip.SetTip(_fullscreenButton, WindowState == WindowState.FullScreen ? "Exit fullscreen (F)" : "Fullscreen (F)");
        WakeHud();
    }

    internal void NavigateGallery(int offset)
    {
        if (_gallery.Count <= 1) return;
        WakeHud();
        var next = (_currentIndex + offset + _gallery.Count) % _gallery.Count;
        LoadGalleryItem(next);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        WakeHud();
        switch (action)
        {
            case GamepadNavigationAction.Play:
                TogglePause();
                break;
            case GamepadNavigationAction.Left:
                SkipBy(-SkipDeltaSeconds);
                break;
            case GamepadNavigationAction.Right:
                SkipBy(SkipDeltaSeconds);
                break;
            case GamepadNavigationAction.Up:
                AdjustVolume(VolumeWheelStep);
                break;
            case GamepadNavigationAction.Down:
                AdjustVolume(-VolumeWheelStep);
                break;
            case GamepadNavigationAction.PrevTab:
            case GamepadNavigationAction.PageUp:
                NavigateGallery(-1);
                break;
            case GamepadNavigationAction.NextTab:
            case GamepadNavigationAction.PageDown:
                NavigateGallery(1);
                break;
            case GamepadNavigationAction.Back:
                if (WindowState == WindowState.FullScreen) ToggleFullscreen();
                else Close();
                break;
        }
    }

    private void ConfigureGalleryControls()
    {
        var hasGallery = _gallery.Count > 1;
        _galleryCounterBadge.IsVisible = hasGallery;
        _prevItem.IsVisible = hasGallery;
        _nextItem.IsVisible = hasGallery;
    }

    private void LoadGalleryItem(int index)
    {
        _currentIndex = Math.Clamp(index, 0, _gallery.Count - 1);
        var (itemTitle, itemSource) = _gallery[_currentIndex];

        Title = itemTitle;
        _titleLabel.Text = itemTitle;
        _galleryCounter.Text = $"{_currentIndex + 1} / {_gallery.Count}";
        _cacheBadge.IsVisible = false;
        _status.Text = string.Empty;
        _pause.IsEnabled = true;
        _isPaused = false;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        if (_dashCache is not null && _dashCache.TryGetCachedTrailerForUri(itemSource, out var cached) && cached is not null)
        {
            _ = LoadCachedDashTrailerAsync(cached, itemSource, ct);
            return;
        }

        CleanupTempPlaybackDirectory();
        _surface.SetSource(itemSource);
    }

    private async Task LoadCachedDashTrailerAsync(
        CachedSteamDashTrailer cached,
        string fallbackSource,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"launchless-dash-{Guid.NewGuid():N}");
        try
        {
            var localManifest = await _dashCache!.ExtractForPlaybackAsync(cached, tempDir, ct);
            if (ct.IsCancellationRequested)
            {
                TryDeleteDirectory(tempDir);
                return;
            }

            if (!string.IsNullOrWhiteSpace(localManifest) && File.Exists(localManifest))
            {
                CleanupTempPlaybackDirectory();
                _activeTempPlaybackDir = tempDir;
                _cacheBadge.IsVisible = true;
                _surface.SetSource(localManifest);
                return;
            }

            TryDeleteDirectory(tempDir);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            TryDeleteDirectory(tempDir);
        }

        if (!ct.IsCancellationRequested)
        {
            _cacheBadge.IsVisible = false;
            _surface.SetSource(fallbackSource);
        }
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        WakeHud();
        switch (e.Key)
        {
            case Key.Space:
            case Key.K:
                e.Handled = true;
                TogglePause();
                break;
            case Key.Left:
                e.Handled = true;
                SkipBy(-SkipDeltaSeconds);
                break;
            case Key.Right:
                e.Handled = true;
                SkipBy(SkipDeltaSeconds);
                break;
            case Key.Up:
                e.Handled = true;
                AdjustVolume(VolumeWheelStep);
                break;
            case Key.Down:
                e.Handled = true;
                AdjustVolume(-VolumeWheelStep);
                break;
            case Key.F:
            case Key.F11:
                e.Handled = true;
                ToggleFullscreen();
                break;
            case Key.PageUp:
            case Key.OemOpenBrackets:
                if (_gallery.Count > 1)
                {
                    e.Handled = true;
                    NavigateGallery(-1);
                }
                break;
            case Key.PageDown:
            case Key.OemCloseBrackets:
                if (_gallery.Count > 1)
                {
                    e.Handled = true;
                    NavigateGallery(1);
                }
                break;
            case Key.Escape:
                e.Handled = true;
                if (WindowState == WindowState.FullScreen) ToggleFullscreen();
                else Close();
                break;
        }
    }

    private void AdjustVolume(double delta)
    {
        WakeHud();
        var next = Math.Clamp(Math.Round(_volumeSlider.Value + delta), 0, 100);
        _syncingVolume = true;
        try
        {
            _volumeSlider.Value = next;
        }
        finally { _syncingVolume = false; }
        _surface.SetVolume(next);
        ShowVolumePill(next);
    }

    private void ShowVolumePill(double volume)
    {
        var rounded = (int)Math.Round(Math.Clamp(volume, 0, 100));
        _volumePillText.Text = rounded == 0 ? "Muted" : $"Volume {rounded}%";
        _volumePill.Opacity = 1;
        _volumePillTimer.Stop();
        _volumePillTimer.Start();
    }

    private void WakeHud()
    {
        SetHudVisible(true);
        _hudHideTimer.Stop();
        if (!_isPaused && string.IsNullOrEmpty(_status.Text))
            _hudHideTimer.Start();
    }

    private void SetHudVisible(bool visible)
    {
        _hudVisible = visible;
        var opacity = visible ? 1.0 : 0.0;
        _topHud.Opacity = opacity;
        _bottomHud.Opacity = opacity;
        _topHud.IsHitTestVisible = visible;
        _bottomHud.IsHitTestVisible = visible;
    }

    private void ShowFailure(string message)
    {
        _status.Text = message;
        _pause.IsEnabled = false;
        SetHudVisible(true);
        _hudHideTimer.Stop();
    }

    private void PauseClicked(object? sender, RoutedEventArgs e) => TogglePause();
    private void SkipBackClicked(object? sender, RoutedEventArgs e) => SkipBy(-SkipDeltaSeconds);
    private void SkipForwardClicked(object? sender, RoutedEventArgs e) => SkipBy(SkipDeltaSeconds);
    private void PrevItemClicked(object? sender, RoutedEventArgs e) => NavigateGallery(-1);
    private void NextItemClicked(object? sender, RoutedEventArgs e) => NavigateGallery(1);
    private void FullscreenClicked(object? sender, RoutedEventArgs e) => ToggleFullscreen();
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void CleanupTempPlaybackDirectory()
    {
        if (_activeTempPlaybackDir is null) return;
        TryDeleteDirectory(_activeTempPlaybackDir);
        _activeTempPlaybackDir = null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static string FormatSeconds(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}
