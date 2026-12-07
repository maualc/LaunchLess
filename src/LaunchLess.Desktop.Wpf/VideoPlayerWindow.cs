using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public sealed partial class VideoPlayerWindow : Window
{
    private const string PlayerHost = "launchless-player.local";
    private const string PlayerOrigin = "https://launchless-player.local";
    private const string MediaHost = "launchless-media.local";
    private const string MediaOrigin = "https://launchless-media.local";
    private readonly bool _consoleMode;
    // Console's player for a video you opened: no window furniture, the video fills the window and the controls are icons over it.
    private readonly bool _cinema;
    private readonly WebView2CompositionControl _webView = new();
    private readonly ConcurrentDictionary<string, VideoPlaybackItem> _approved = new(StringComparer.Ordinal);
    private readonly object _streamLock = new();
    private readonly Dictionary<string, List<Stream>> _responseStreams = new(StringComparer.Ordinal);
    private readonly VideoPlaybackStateMachine _states = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _startupTimer = new() { Interval = TimeSpan.FromSeconds(24) };
    // for a trailer playing as Console's background: ends it even if the page never reports "ended" (see PreviewEndDetector)
    private readonly DispatcherTimer _previewEndWatch = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly PreviewEndDetector _previewEndDetector = new();
    private readonly Stopwatch _previewClock = Stopwatch.StartNew();
    private bool _previewEnding;
    private bool _autoplay = true;
    private readonly TextBlock _title = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _stateLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
    private readonly TextBlock _position = new() { MinWidth = 58, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, FontSize = 13 };
    private readonly TextBlock _duration = new() { MinWidth = 58, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
    private readonly TextBlock _placeholderTitle = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock _placeholderStatus = new() { FontSize = 15, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MaxWidth = 480 };
    private readonly TextBlock _failureText = new() { FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxWidth = 500, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _controllerHint = new() { FontSize = 13, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 9, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Border _placeholder = new() { Background = new SolidColorBrush(Color.FromRgb(13, 15, 19)) };
    private readonly Border _failurePanel = new() { Background = new SolidColorBrush(Color.FromArgb(242, 19, 22, 27)), Padding = new Thickness(26), CornerRadius = new CornerRadius(8), Visibility = Visibility.Collapsed };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, SmallChange = 5, LargeChange = 10, IsEnabled = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 1, Value = 1, SmallChange = .05, LargeChange = .1, Width = 115, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 12, 0) };
    private readonly Button _playPause = new() { MinWidth = 92, Margin = new Thickness(4) };
    private readonly Button _mute = new() { MinWidth = 74, Margin = new Thickness(4) };
    private readonly Button _fullscreen = new() { MinWidth = 100, Margin = new Thickness(4) };
    private readonly Button _previous = new() { MinWidth = 68, Margin = new Thickness(4) };
    private readonly Button _next = new() { MinWidth = 68, Margin = new Thickness(4) };
    private readonly Button _external = new() { MinWidth = 180, Margin = new Thickness(4) };
    private readonly Button _close = new() { MinWidth = 86, Margin = new Thickness(4) };
    private readonly Button _seekBack = new() { MinWidth = 64, Margin = new Thickness(4) };
    private readonly Button _seekForward = new() { MinWidth = 64, Margin = new Thickness(4) };
    private readonly TaskCompletionSource<bool> _pageLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _clearAcks = new(StringComparer.Ordinal);
    private CoreWebView2Environment? _environment;
    private CoreWebView2? _core;
    private IReadOnlyList<VideoPlaybackItem> _playlist = [];
    private VideoPlaybackItem? _current;
    private int _index;
    private double _positionSeconds;
    private double _durationSeconds;
    private double _volumeValue = 1;
    private bool _muted;
    private bool _seekable;
    private bool _updatingControls;
    private bool _disposed;
    private bool _embeddedPreview;
    private Grid? _backgroundSurface;
    private bool _isFullscreen;
    private string _failureSource = string.Empty;
    private int _mediaRequestCount;
    private int? _lastMediaResponseStatus;
    private int? _lastMediaErrorCode;
    private int _pageMessageCount;
    private string? _pageScriptStatus;
    private string? _startupFailureDetail;
    private string? _lastPageMessageType;
    private string? _lastPageMessageHost;
    private bool _lastPageMessageAccepted;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private Rect _savedBounds;

    public VideoPlaybackState PlaybackState => _states.State;
    public bool HasDisplayedFirstFrame => _states.HasFirstFrame;
    internal event EventHandler? FirstFrameDisplayed;
    // raised when a trailer playing as Console's background has ended and is fading out (see EndEmbeddedPreview)
    internal event EventHandler? PreviewEnded;
    public bool OffersExternalPlayback => _failurePanel.Visibility == Visibility.Visible;
    public string? ActivePlaybackId => _states.PlaybackId;
    public double DurationSeconds => _durationSeconds;
    public double PositionSeconds => _positionSeconds;
    public bool IsSeekable => _seekable;
    internal int MediaRequestCount => _mediaRequestCount;
    internal int? LastMediaResponseStatus => _lastMediaResponseStatus;
    internal int? LastMediaErrorCode => _lastMediaErrorCode;
    internal bool PageReadyConfirmed => _pageReady.Task.IsCompletedSuccessfully;
    internal string? PageScriptStatus => _pageScriptStatus;
    internal string? StartupFailureDetail => _startupFailureDetail;
    internal int PageMessageCount => _pageMessageCount;
    internal string? LastPageMessageType => _lastPageMessageType;
    internal string? LastPageMessageHost => _lastPageMessageHost;
    internal bool LastPageMessageAccepted => _lastPageMessageAccepted;

    internal async Task CapturePageRuntimeStatusAsync()
    {
        if (_core is null || _disposed) return;
        _pageScriptStatus = await _core.ExecuteScriptAsync("JSON.stringify({href:location.href,ready:document.readyState,src:document.getElementById('video').src,currentSrc:document.getElementById('video').currentSrc,networkState:document.getElementById('video').networkState,readyState:document.getElementById('video').readyState,error:document.getElementById('video').error&&document.getElementById('video').error.code,resources:performance.getEntriesByType('resource').map(item=>item.name)})");
    }

    // for the checks: runs a script in the player page (to take away the page's own "ended" report, for instance)
    internal async Task<string> ExecutePageScriptAsync(string script)
    {
        if (_core is null || _disposed) return "";
        return await _core.ExecuteScriptAsync(script);
    }

    // Console asks the window for these when the video belongs to a collection of captures: the text under the video, and what the
    // previous and next buttons do (they may lead to a screenshot, which Console shows in its own viewer).
    internal Func<MediaAsset, (string Title, string? Subtitle)>? CaptionProvider { get; set; }
    internal Func<MediaAsset, int, bool>? NeighbourAvailable { get; set; }
    internal Func<MediaAsset, int, Task>? NavigateNeighbour { get; set; }
    public MediaAsset? CurrentAsset => _current?.Asset;
    internal int IndexOfAsset(string assetId) => _playlist.ToList().FindIndex(item => item.Asset.Id == assetId);

    // Places the window over the given area of the screen instead of covering the whole screen.
    internal void UseBounds(Rect bounds)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        MinWidth = MinHeight = 0;
        Left = bounds.Left; Top = bounds.Top; Width = bounds.Width; Height = bounds.Height;
    }

    public VideoPlayerWindow(bool consoleMode, bool previewMode = false, bool? cinemaMode = null)
    {
        _consoleMode = consoleMode;
        _cinema = (cinemaMode ?? consoleMode) && !previewMode;
        _webView.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
        Title = T("Video player");
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = previewMode ? 880 : consoleMode ? 1280 : 1120;
        Height = previewMode ? 520 : 760;
        MinWidth = previewMode ? 640 : consoleMode ? 860 : 760;
        MinHeight = previewMode ? 360 : consoleMode ? 540 : 480;
        Background = Brushes.Black;
        ShowActivated = !previewMode;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        if (_cinema)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (consoleMode) WindowState = WindowState.Maximized;
        }

        Content = BuildLayout();
        _startupTimer.Tick += StartupTimer_Tick;
        _previewEndWatch.Tick += PreviewEndWatch_Tick;
        _playPause.Click += (_, _) => TogglePlayPause();
        _mute.Click += (_, _) => SetMuted(!_muted);
        _fullscreen.Click += (_, _) => ToggleFullscreen();
        _previous.Click += (_, _) => _ = StepAsync(-1);
        _next.Click += (_, _) => _ = StepAsync(1);
        _seekBack.Click += (_, _) => SeekBy(-10);
        _seekForward.Click += (_, _) => SeekBy(10);
        _external.Click += (_, _) => OpenSelectedExternally();
        _close.Click += (_, _) => Close();
        _seek.ValueChanged += Seek_ValueChanged;
        _volume.ValueChanged += Volume_ValueChanged;
        PreviewKeyDown += Window_PreviewKeyDown;
        if (_cinema)
        {
            _chromeTimer.Tick += ChromeTimer_Tick;
            PreviewMouseMove += (_, e) =>
            {
                var position = e.GetPosition(this);
                if ((position - _lastMouse).Length < 3) return;
                _lastMouse = position;
                ShowChrome();
            };
        }
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        Closed += Window_Closed;
        RefreshLocalizedLabels();
    }

    internal UIElement DetachBackgroundSurface()
    {
        var layout = (Grid)Content;
        var stage = (Grid)layout.Children.Cast<UIElement>().Single(child => Grid.GetRow(child) == 1);
        layout.Children.Remove(stage);
        Grid.SetRow(stage, 0);
        stage.IsHitTestVisible = false;
        _embeddedPreview = true;
        _backgroundSurface = stage;
        ((UIElement)_webView).Opacity = 0;
        _placeholder.Opacity = 0;
        _failurePanel.Opacity = 0;
        return stage;
    }

    // The video itself, the card shown while it is prepared and the one shown when it cannot be played.
    private Grid BuildStage()
    {
        var stage = new Grid { ClipToBounds = true, Background = Brushes.Transparent };
        _webView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        stage.Children.Add(_webView);
        var placeholderContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 580 };
        var logoGeometry = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M12,0 L24,20 L17,20 L17,43 L7,43 L7,20 L0,20 Z M12,52 L17,43 L7,43 Z"),
            Fill = new SolidColorBrush(Color.FromRgb(218, 222, 228)), Width = 32, Height = 56,
            HorizontalAlignment = HorizontalAlignment.Center, Stretch = Stretch.Uniform
        };
        placeholderContent.Children.Add(logoGeometry);
        placeholderContent.Children.Add(_placeholderTitle);
        placeholderContent.Children.Add(_placeholderStatus);
        _placeholder.Child = placeholderContent;
        stage.Children.Add(_placeholder);

        var failureContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        failureContent.Children.Add(_failureText);
        _external.SetResourceReference(StyleProperty, "PrimaryButton");
        failureContent.Children.Add(_external);
        _failurePanel.Child = failureContent;
        stage.Children.Add(_failurePanel);
        return stage;
    }

    private UIElement BuildLayout()
    {
        if (_cinema) return BuildCinemaLayout();
        var root = new Grid { Margin = _consoleMode ? new Thickness(24, 18, 24, 16) : new Thickness(20, 14, 20, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(_close, Dock.Right);
        header.Children.Add(_close);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(_title);
        titleRow.Children.Add(_stateLabel);
        header.Children.Add(titleRow);
        root.Children.Add(header);

        var stage = BuildStage();
        Grid.SetRow(stage, 1);
        root.Children.Add(stage);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var seekRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        seekRow.Children.Add(_position);
        Grid.SetColumn(_seek, 1); seekRow.Children.Add(_seek);
        Grid.SetColumn(_duration, 2); seekRow.Children.Add(_duration);
        footer.Children.Add(seekRow);

        var controls = new DockPanel { LastChildFill = true };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(_previous);
        left.Children.Add(_seekBack);
        _playPause.SetResourceReference(StyleProperty, "PrimaryButton");
        left.Children.Add(_playPause);
        left.Children.Add(_seekForward);
        left.Children.Add(_next);
        DockPanel.SetDock(left, Dock.Left); controls.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(_mute);
        right.Children.Add(_volume);
        right.Children.Add(_fullscreen);
        DockPanel.SetDock(right, Dock.Right); controls.Children.Add(right);
        footer.Children.Add(controls);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        _controllerHint.Text = T("A: play or pause · B: close · Left/Right: seek · LB/RB: change clip");
        _controllerHint.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        _controllerHint.Visibility = _consoleMode ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(_controllerHint, 2); footer.Children.Add(_controllerHint);
        Grid.SetRow(controls, 1);

        ApplyButtonStyle(_close); ApplyButtonStyle(_previous); ApplyButtonStyle(_next);
        ApplyButtonStyle(_seekBack); ApplyButtonStyle(_seekForward); ApplyButtonStyle(_mute); ApplyButtonStyle(_fullscreen);
        SetMuted(false);
        AutomationProperties.SetName(_seek, T("Seek bar"));
        AutomationProperties.SetName(_volume, T("Volume"));
        AutomationProperties.SetName(stage, T("Video playback surface"));
        return root;
    }

    private void ApplyButtonStyle(Button button)
    {
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.MinHeight = _consoleMode ? 58 : 42;
        button.Padding = _consoleMode ? new Thickness(14, 7, 14, 7) : new Thickness(10, 4, 10, 4);
        button.FontSize = _consoleMode ? 16 : 13;
    }

    public async Task OpenAsync(IReadOnlyList<VideoPlaybackItem> playlist, int selectedIndex, bool muted = false,
        double initialVolume = 1, bool autoplay = true)
    {
        if (_disposed || playlist.Count == 0 || selectedIndex < 0 || selectedIndex >= playlist.Count) return;
        _playlist = playlist;
        _index = selectedIndex;
        _current = _playlist[_index];
        _autoplay = autoplay;
        _muted = muted;
        _volumeValue = double.IsFinite(initialVolume) ? Math.Clamp(initialVolume, 0, 1) : 1;
        _startupFailureDetail = null;
        _approved[_current.PlaybackId] = _current;
        _states.Begin(_current.PlaybackId);
        _title.Text = _current.DisplayName;
        _placeholderTitle.Text = _current.DisplayName;
        UpdateCaption();
        _failureSource = string.Empty;
        _placeholderStatus.Text = T("Preparing video…");
        _failurePanel.Visibility = Visibility.Collapsed;
        _placeholder.Visibility = Visibility.Visible;
        _position.Text = "00:00";
        _duration.Text = "00:00";
        _positionSeconds = 0;
        _durationSeconds = 0;
        _seekable = false;
        _startupTimer.Stop();
        _startupTimer.Start();
        UpdateControls();

        try
        {
            await EnsurePageAsync(_lifetime.Token);
            var current = _current;
            if (_disposed || current is null || current.PlaybackId != _states.PlaybackId) return;
            PostCommand(new VideoPlaybackHostCommand("load", current.PlaybackId, current.DisplayName,
                Volume: _volumeValue, Muted: _muted, StreamUri: current.StreamUri?.AbsoluteUri, Autoplay: _autoplay));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            _startupFailureDetail = error.ToString();
            ShowFailure(T("The player could not start. Check that WebView2 Runtime is installed."));
        }
    }

    internal void StartPreparedPlayback()
    {
        if (_autoplay || _disposed) return;
        _autoplay = true;
        if (_current is { } item) PostCommand(new VideoPlaybackHostCommand("play", item.PlaybackId));
    }

    private async Task EnsurePageAsync(CancellationToken cancellationToken)
    {
        if (_core is not null) return;
        var dataFolder = Path.Combine(Infrastructure.AppDataPaths.MachineRuntimeFor(Infrastructure.AppDataPaths.ApplicationRoot),
            "WebView2", "VideoPlayer");
        Directory.CreateDirectory(dataFolder);
        var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
        _environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataFolder, options: options);
        await _webView.EnsureCoreWebView2Async(_environment).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        _core = _webView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 did not create its core player.");
        _core.Settings.IsGeneralAutofillEnabled = false;
        _core.Settings.IsPasswordAutosaveEnabled = false;
        _core.Settings.IsStatusBarEnabled = false;
        _core.Settings.IsZoomControlEnabled = false;
        _core.Settings.AreDevToolsEnabled = false;
        _core.SetVirtualHostNameToFolderMapping(PlayerHost,
            Path.Combine(AppContext.BaseDirectory, "Assets", "VideoPlayer"), CoreWebView2HostResourceAccessKind.Deny);
        _core.AddWebResourceRequestedFilter($"{MediaOrigin}/media/*", CoreWebView2WebResourceContext.All);
        _core.AddWebResourceRequestedFilter($"{MediaOrigin}/offline/*", CoreWebView2WebResourceContext.All);
        _core.AddWebResourceRequestedFilter("https://video.akamai.steamstatic.com/*", CoreWebView2WebResourceContext.All);
        _core.AddWebResourceRequestedFilter($"https://{XboxStoreMediaProvider.TrailerHost}/*", CoreWebView2WebResourceContext.All);
        _core.NavigationStarting += Core_NavigationStarting;
        _core.NavigationCompleted += Core_NavigationCompleted;
        _core.NewWindowRequested += Core_NewWindowRequested;
        _core.PermissionRequested += Core_PermissionRequested;
        _core.DownloadStarting += Core_DownloadStarting;
        _core.WebResourceRequested += Core_WebResourceRequested;
        _core.WebMessageReceived += Core_WebMessageReceived;
        var current = _current ?? throw new InvalidOperationException("There is no approved clip to play.");
        _core.Navigate($"{PlayerOrigin}/index.html?playbackId={current.PlaybackId}");
        await _pageLoaded.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        if (_embeddedPreview)
            await _core.ExecuteScriptAsync("document.getElementById('video').style.objectFit = 'cover'");
    }

    private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, PlayerHost, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath != "/index.html") e.Cancel = true;
    }

    private void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess) _pageLoaded.TrySetResult(true);
        else _pageLoaded.TrySetException(new InvalidOperationException(T("The local video player page could not be opened.")));
    }

    private static void Core_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e) => e.Handled = true;
    private static void Core_PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e) => e.State = CoreWebView2PermissionState.Deny;
    private static void Core_DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e) => e.Cancel = true;

    private async void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        Interlocked.Increment(ref _mediaRequestCount);
        var deferral = e.GetDeferral();
        try
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }

            if (string.Equals(uri.Host, "video.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                var appId = _current is null ? string.Empty : ExtractTrailerAppId(_current);
                if (_current?.StreamUri is { } manifest && appId.Length > 0
                    && _current.Asset.Kind == GameMediaKind.Trailer
                    && SteamStoreTrailerProvider.IsApprovedManifestUri(manifest, appId)
                    && (uri == manifest || SteamStoreTrailerProvider.IsApprovedSegmentUri(uri, manifest, appId))) return;
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }
            if (string.Equals(uri.Host, XboxStoreMediaProvider.TrailerHost, StringComparison.OrdinalIgnoreCase))
            {
                if (_current is { Asset.Kind: GameMediaKind.Trailer, StreamUri: { } manifest }
                    && XboxStoreMediaProvider.IsApprovedTrailerManifest(manifest)
                    && (uri == manifest || XboxStoreMediaProvider.IsApprovedTrailerSegment(uri))) return;
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }
            if (!string.Equals(uri.Host, MediaHost, StringComparison.OrdinalIgnoreCase))
            {
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }
            if (uri.AbsolutePath.StartsWith("/offline/", StringComparison.Ordinal))
            {
                ServeOfflineTrailerEntry(uri, e);
                return;
            }
            if (!uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal))
            {
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }

            var playbackId = uri.AbsolutePath["/media/".Length..];
            if (!Guid.TryParseExact(playbackId, "N", out _)
                || _current is null
                || !string.Equals(_current.PlaybackId, playbackId, StringComparison.Ordinal)
                || !_approved.TryGetValue(playbackId, out var item))
            {
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }

            if (item.LocalPath is null)
            {
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }
            var range = TryGetHeader(e.Request.Headers, "Range");
            var method = e.Request.Method.ToUpperInvariant();
            var response = await Task.Run(() => VideoMediaResponse.Create(item.LocalPath, item.MimeType, method, range,
                stream => TrackResponseStream(playbackId, stream),
                stream => UntrackResponseStream(playbackId, stream)));
            if (_disposed || _current?.PlaybackId != playbackId)
            {
                response.Dispose();
                e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
                return;
            }
            _lastMediaResponseStatus = response.StatusCode;
            e.Response = CreateResponse(response.Content, response.StatusCode, response.ReasonPhrase, response.Headers);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
        }
        finally { deferral.Complete(); }
    }

    private void ServeOfflineTrailerEntry(Uri uri, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var entryName = parts.Length >= 3 ? string.Join('/', parts.Skip(2)) : string.Empty;
        if (parts.Length < 3 || parts.Length > 4 || parts[0] != "offline" || _current is null
            || !Guid.TryParseExact(parts[1], "N", out _) || parts[1] != _current.PlaybackId
            || _current.Asset.Kind != GameMediaKind.Trailer
            || !SteamDashTrailerCacheService.IsPackageMimeType(_current.Asset.MimeType)
            || _current.LocalPath is not { } packagePath
            || !SteamDashTrailerCacheService.TryOpenPackageEntry(packagePath, entryName, out var content, out var archive,
                out var file, out var contentType, out var length)
            || content is null || archive is null || file is null)
        {
            e.Response = CreateResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");
            return;
        }

        var playbackId = _current.PlaybackId;
        var tracked = new ZipEntryResponseStream(content, archive, file, stream => UntrackResponseStream(playbackId, stream));
        TrackResponseStream(playbackId, tracked);
        var headers = $"Content-Type: {contentType}\r\nContent-Length: {length}\r\n"
            + "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, HEAD\r\n"
            + "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n";
        e.Response = CreateResponse(tracked, 200, "OK", headers);
    }

    private static string ExtractTrailerAppId(VideoPlaybackItem item)
    {
        if (!item.Asset.Id.StartsWith("steam-trailer-", StringComparison.Ordinal)) return string.Empty;
        var parts = item.Asset.Id.Split('-');
        return parts.Length >= 4 && uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? parts[2] : string.Empty;
    }

    private CoreWebView2WebResourceResponse CreateResponse(Stream? content, int status, string reason, string headers) =>
        (_environment ?? throw new InvalidOperationException("The player environment is unavailable."))
            .CreateWebResourceResponse(content, status, reason, headers);

    private static string? TryGetHeader(CoreWebView2HttpRequestHeaders headers, string name)
    {
        try { return headers.Contains(name) ? headers.GetHeader(name) : null; }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private void TrackResponseStream(string playbackId, Stream stream)
    {
        lock (_streamLock)
        {
            if (!_responseStreams.TryGetValue(playbackId, out var streams)) _responseStreams[playbackId] = streams = [];
            streams.Add(stream);
        }
    }

    private void UntrackResponseStream(string playbackId, Stream stream)
    {
        lock (_streamLock)
        {
            if (!_responseStreams.TryGetValue(playbackId, out var streams)) return;
            streams.Remove(stream);
            if (streams.Count == 0) _responseStreams.Remove(playbackId);
        }
    }

    private sealed class ZipEntryResponseStream(Stream entryStream, ZipArchive archive, FileStream fileStream, Action<Stream>? closed = null) : Stream
    {
        private bool _disposed;
        public override bool CanRead => !_disposed && entryStream.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => entryStream.Length;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => entryStream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            entryStream.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                entryStream.Dispose();
                archive.Dispose();
                fileStream.Dispose();
                closed?.Invoke(this);
            }
            base.Dispose(disposing);
        }
    }

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        _pageMessageCount++;
        _lastPageMessageAccepted = false;
        _lastPageMessageHost = Uri.TryCreate(e.Source, UriKind.Absolute, out var messageSource) ? messageSource.Host : null;
        try
        {
            using var messageDocument = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            if (messageDocument.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && messageDocument.RootElement.TryGetProperty("type", out var messageType)
                && messageType.ValueKind == System.Text.Json.JsonValueKind.String)
                _lastPageMessageType = messageType.GetString();
        }
        catch (System.Text.Json.JsonException) { }
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source)
            || !string.Equals(source.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.Host, PlayerHost, StringComparison.OrdinalIgnoreCase)
            || _current is null
            || !VideoPlaybackProtocol.TryReadEvent(e.WebMessageAsJson, _current.PlaybackId, out var message)
            || message is null) return;
        _lastPageMessageAccepted = true;

        switch (message.Type)
        {
            case "cleared":
                if (_clearAcks.TryGetValue(message.PlaybackId, out var ack)) ack.TrySetResult(true);
                break;
            case "ready":
                _pageReady.TrySetResult(true);
                break;
            case "firstframe":
                if (_states.MarkFirstFrame(message.PlaybackId))
                {
                    _startupTimer.Stop();
                    if (_embeddedPreview)
                    {
                        ((UIElement)_webView).Opacity = 1;
                        _previewEndWatch.Start();
                        TrailerPreviewLog.Write($"first frame, duration {_durationSeconds:0.0} s");
                    }
                    _placeholder.Visibility = Visibility.Collapsed;
                    _failurePanel.Visibility = Visibility.Collapsed;
                    UpdateControls();
                    FirstFrameDisplayed?.Invoke(this, EventArgs.Empty);
                }
                break;
            case "metadata":
                if (message.DurationSeconds is { } duration) _durationSeconds = duration;
                if (message.PositionSeconds is { } position) _positionSeconds = position;
                if (message.Volume is { } volume) _volumeValue = volume;
                if (message.Muted is { } muted) _muted = muted;
                if (message.Seekable is { } seekable) _seekable = seekable && _durationSeconds > 0;
                UpdateControls();
                break;
            case "time":
                if (message.PositionSeconds is { } time) _positionSeconds = time;
                if (message.DurationSeconds is { } timeDuration) _durationSeconds = timeDuration;
                if (message.Volume is { } currentVolume) _volumeValue = currentVolume;
                if (message.Muted is { } currentMute) _muted = currentMute;
                if (message.Seekable is { } currentSeekable) _seekable = currentSeekable && _durationSeconds > 0;
                UpdateControls();
                break;
            case "state":
                if (Enum.TryParse<VideoPlaybackState>(message.State, ignoreCase: true, out var state)
                    && _states.Move(message.PlaybackId, state))
                {
                    UpdateControls();
                    if (_embeddedPreview) TrailerPreviewLog.Write($"state {state}, position {_positionSeconds:0.0}/{_durationSeconds:0.0} s");
                    if (state == VideoPlaybackState.Ended) EndEmbeddedPreview();
                }
                break;
            case "error":
                _lastMediaErrorCode = message.MediaErrorCode;
                _states.Move(message.PlaybackId, VideoPlaybackState.Failed);
                ShowFailure(T("This video could not be played. It may use an unsupported codec or format."));
                break;
        }
    }

    // A trailer that plays as Console's background must not leave its last frame there: it fades out over the game's own
    // background and the window releases itself (closing it takes the surface out of Console). A trailer in the game page's
    // box (its parent is a Border, not a Panel) is not faded here: the page puts its title back and then closes the window.
    private void EndEmbeddedPreview()
    {
        if (!_embeddedPreview || _disposed || _previewEnding) return;
        _previewEndWatch.Stop();
        if (_backgroundSurface is not { Parent: Panel } surface)
        {
            _previewEnding = true;
            TrailerPreviewLog.Write($"end: in a box (parent {_backgroundSurface?.Parent?.GetType().Name ?? "none"}), handed to the page");
            PreviewEnded?.Invoke(this, EventArgs.Empty);
            return;
        }
        _previewEnding = true;
        TrailerPreviewLog.Write("end: fading out");
        PreviewEnded?.Invoke(this, EventArgs.Empty);
        if (!SystemParameters.ClientAreaAnimation)
        {
            Close();
            return;
        }
        var fade = new DoubleAnimation(surface.Opacity, 0, TimeSpan.FromMilliseconds(700))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) => { if (!_disposed) Close(); };
        surface.BeginAnimation(OpacityProperty, fade);
    }

    private void PreviewEndWatch_Tick(object? sender, EventArgs e)
    {
        if (_disposed || _previewEnding) { _previewEndWatch.Stop(); return; }
        if (!_previewEndDetector.Observe(_positionSeconds, _durationSeconds, _previewClock.Elapsed)) return;
        TrailerPreviewLog.Write($"watchdog: no end reported, position {_positionSeconds:0.0}/{_durationSeconds:0.0} s, state {_states.State}");
        EndEmbeddedPreview();
    }

    private void PostCommand(VideoPlaybackHostCommand command)
    {
        if (_disposed || _core is null) return;
        try { _core.PostWebMessageAsJson(VideoPlaybackProtocol.SerializeCommand(command)); }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
    }

    private Task MoveAsync(int direction)
    {
        if (_playlist.Count < 2 || _current is null) return Task.CompletedTask;
        return MoveToAsync((_index + direction + _playlist.Count) % _playlist.Count);
    }

    private async Task MoveToAsync(int next)
    {
        if (_current is null || next < 0 || next >= _playlist.Count || next == _index) return;
        var previousId = _current.PlaybackId;
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clearAcks[previousId] = ack;
        PostCommand(new VideoPlaybackHostCommand("clear", previousId));
        try { await ack.Task.WaitAsync(TimeSpan.FromMilliseconds(700), _lifetime.Token); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException) { }
        _clearAcks.Remove(previousId);
        _approved.TryRemove(previousId, out _);
        DisposeResponseStreams(previousId);
        if (_disposed) return;

        _index = next;
        _current = _playlist[_index];
        _approved[_current.PlaybackId] = _current;
        _states.Begin(_current.PlaybackId);
        _title.Text = _current.DisplayName;
        _placeholderTitle.Text = _current.DisplayName;
        UpdateCaption();
        _placeholderStatus.Text = T("Preparing video…");
        _placeholder.Visibility = Visibility.Visible;
        _failurePanel.Visibility = Visibility.Collapsed;
        _positionSeconds = 0;
        _durationSeconds = 0;
        _seekable = false;
        _startupTimer.Stop();
        _startupTimer.Start();
        UpdateControls();
        PostCommand(new VideoPlaybackHostCommand("load", _current.PlaybackId, _current.DisplayName,
            Muted: _muted, StreamUri: _current.StreamUri?.AbsoluteUri));
    }

    private void TogglePlayPause()
    {
        if (_current is null) return;
        if (_states.State == VideoPlaybackState.Playing || _states.State == VideoPlaybackState.Buffering)
            PostCommand(new VideoPlaybackHostCommand("pause", _current.PlaybackId));
        else
        {
            if (_states.State == VideoPlaybackState.Ended && _seekable)
                PostCommand(new VideoPlaybackHostCommand("seek", _current.PlaybackId, PositionSeconds: 0));
            PostCommand(new VideoPlaybackHostCommand("play", _current.PlaybackId));
        }
    }

    private void SeekBy(double seconds)
    {
        if (_current is null || !_seekable || !double.IsFinite(_durationSeconds) || _durationSeconds <= 0) return;
        var destination = Math.Clamp(_positionSeconds + seconds, 0, _durationSeconds);
        PostCommand(new VideoPlaybackHostCommand("seek", _current.PlaybackId, PositionSeconds: destination));
    }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingControls || !_seek.IsMouseCaptureWithin || _current is null || !_seekable) return;
        PostCommand(new VideoPlaybackHostCommand("seek", _current.PlaybackId, PositionSeconds: _seek.Value));
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingControls || _current is null) return;
        _volumeValue = Math.Clamp(_volume.Value, 0, 1);
        PostCommand(new VideoPlaybackHostCommand("volume", _current.PlaybackId, Volume: _volumeValue));
        if (_muted) SetMuted(false);
    }

    private void SetMuted(bool muted)
    {
        _muted = muted;
        if (_current is not null) PostCommand(new VideoPlaybackHostCommand("mute", _current.PlaybackId, Muted: muted));
        if (!_cinema) _mute.Content = T(muted ? "Unmute" : "Mute");
        AutomationProperties.SetName(_mute, T(muted ? "Unmute" : "Mute"));
        ApplyCinemaIcons();
    }

    internal void SetTrailerPreviewAudioEnabled(bool enabled)
    {
        if (_disposed || _current is null) return;
        _volumeValue = .35;
        _updatingControls = true;
        _volume.Value = _volumeValue;
        _updatingControls = false;
        PostCommand(new VideoPlaybackHostCommand("volume", _current.PlaybackId, Volume: _volumeValue));
        SetMuted(!enabled);
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height)
                : RestoreBounds;
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = _savedWindowStyle;
            ResizeMode = _savedResizeMode;
            WindowState = _savedWindowState;
            if (_savedWindowState == WindowState.Normal && !_savedBounds.IsEmpty)
            { Left = _savedBounds.Left; Top = _savedBounds.Top; Width = _savedBounds.Width; Height = _savedBounds.Height; }
            _isFullscreen = false;
        }
        UpdateCinemaFrame();
        RefreshLocalizedLabels();
    }

    private void OpenSelectedExternally()
    {
        if (_current?.FallbackUri is { } fallback)
        {
            try { Process.Start(new ProcessStartInfo(fallback.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { _failureSource = "MediaTrailerFallbackFailed"; _failureText.Text = LocalizationService.TranslateKey(_failureSource); }
            return;
        }
        if (_current?.LocalPath is not { } localPath || !File.Exists(localPath))
        {
            _failureSource = "The selected video is no longer available.";
            _failureText.Text = T(_failureSource);
            return;
        }
        try { Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { _failureSource = "Windows could not open this video in another player."; _failureText.Text = T(_failureSource); }
    }

    public bool HandleControllerAction(ControllerAction action)
    {
        ShowChrome();
        if (_failurePanel.Visibility == Visibility.Visible)
        {
            switch (action)
            {
                case ControllerAction.Confirm:
                    if (Keyboard.FocusedElement is Button focusedButton && ReferenceEquals(focusedButton, _close)) Close();
                    else if (_external.IsVisible && _external.IsEnabled) OpenSelectedExternally();
                    else Close();
                    return true;
                case ControllerAction.Back:
                    Close();
                    return true;
                case ControllerAction.Left:
                case ControllerAction.Right:
                case ControllerAction.Up:
                case ControllerAction.Down:
                    if (ReferenceEquals(Keyboard.FocusedElement, _external) && _close.IsVisible && _close.IsEnabled) _close.Focus();
                    else if (_external.IsVisible && _external.IsEnabled) _external.Focus();
                    else if (_close.IsVisible && _close.IsEnabled) _close.Focus();
                    return true;
                case ControllerAction.Previous: _ = StepAsync(-1); return true;
                case ControllerAction.Next: _ = StepAsync(1); return true;
                default: return false;
            }
        }
        switch (action)
        {
            case ControllerAction.Confirm: TogglePlayPause(); break;
            case ControllerAction.Back: Close(); break;
            case ControllerAction.Left: SeekBy(-10); break;
            case ControllerAction.Right: SeekBy(10); break;
            case ControllerAction.Up when _cinema: AdjustVolume(.1); break;
            case ControllerAction.Down when _cinema: AdjustVolume(-.1); break;
            case ControllerAction.Previous: _ = StepAsync(-1); break;
            case ControllerAction.Next: _ = StepAsync(1); break;
            default: return false;
        }
        return true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ShowChrome();
        if (e.Key is Key.Escape or Key.Back) { Close(); e.Handled = true; return; }
        if (e.Key == Key.Space && Keyboard.FocusedElement is not ButtonBase)
        { TogglePlayPause(); e.Handled = true; return; }
        if (e.Key == Key.Left) { SeekBy(-10); e.Handled = true; return; }
        if (e.Key == Key.Right) { SeekBy(10); e.Handled = true; return; }
        if (e.Key == Key.F) { ToggleFullscreen(); e.Handled = true; return; }
        if (e.Key == Key.M) { SetMuted(!_muted); e.Handled = true; return; }
        if (e.Key == Key.PageUp) { _ = StepAsync(-1); e.Handled = true; return; }
        if (e.Key == Key.PageDown) { _ = StepAsync(1); e.Handled = true; }
    }

    private void StartupTimer_Tick(object? sender, EventArgs e)
    {
        _startupTimer.Stop();
        if (!_states.HasFirstFrame && _states.State != VideoPlaybackState.Disposed)
        {
            _states.Move(_states.PlaybackId ?? string.Empty, VideoPlaybackState.Failed);
            ShowFailure(T("The video is taking too long to start. You can try another player."));
        }
    }

    private void ShowFailure(string message)
    {
        if (_embeddedPreview)
        {
            ((UIElement)_webView).Opacity = 0;
            Close();
            return;
        }
        _startupTimer.Stop();
        if (_current is { } current) _states.Move(current.PlaybackId, VideoPlaybackState.Failed);
        _failureSource = message;
        _failureText.Text = T(_failureSource);
        _failurePanel.Visibility = Visibility.Visible;
        _placeholder.Visibility = Visibility.Visible;
        _placeholderStatus.Visibility = Visibility.Collapsed;
        UpdateControls();
        ShowChrome();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_disposed || _failurePanel.Visibility != Visibility.Visible) return;
            if (_external.IsVisible && _external.IsEnabled) _external.Focus();
            else if (_close.IsVisible && _close.IsEnabled) _close.Focus();
        }));
    }

    private void UpdateControls()
    {
        if (_disposed) return;
        _stateLabel.Text = T(_states.State switch
        {
            VideoPlaybackState.Preparing => "Preparing video…",
            VideoPlaybackState.Ready => "Playback ready",
            VideoPlaybackState.Playing => "Playing",
            VideoPlaybackState.Paused => "Paused",
            VideoPlaybackState.Buffering => "Buffering",
            VideoPlaybackState.Ended => "Ended",
            VideoPlaybackState.Failed => "Playback failed",
            _ => "Video player"
        });
        _placeholderStatus.Visibility = _failurePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (!_cinema) _playPause.Content = T(_states.State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering ? "Pause" : "Play");
        AutomationProperties.SetName(_playPause, T(_states.State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering ? "Pause" : "Play"));
        _previous.IsEnabled = NeighbourAvailable is { } available && _current is not null ? available(_current.Asset, -1) : _playlist.Count > 1;
        _next.IsEnabled = NeighbourAvailable is { } availableNext && _current is not null ? availableNext(_current.Asset, 1) : _playlist.Count > 1;
        _seek.IsEnabled = _seekable && double.IsFinite(_durationSeconds) && _durationSeconds > 0;
        _updatingControls = true;
        _seek.Maximum = Math.Max(1, _durationSeconds);
        _seek.Value = Math.Clamp(_positionSeconds, _seek.Minimum, _seek.Maximum);
        _volume.Value = Math.Clamp(_volumeValue, _volume.Minimum, _volume.Maximum);
        _position.Text = FormatTime(_positionSeconds);
        _duration.Text = FormatTime(_durationSeconds);
        _updatingControls = false;
        _placeholderStatus.Text = _failurePanel.Visibility == Visibility.Visible ? _failureText.Text : T("Preparing video…");
        if (!_cinema) _fullscreen.Content = T(_isFullscreen ? "Exit full screen" : "Full screen");
        AutomationProperties.SetName(_fullscreen, T(_isFullscreen ? "Exit full screen" : "Full screen"));
        AutomationProperties.SetName(_previous, T("Previous clip"));
        AutomationProperties.SetName(_next, T("Next clip"));
        AutomationProperties.SetName(_seekBack, T("Skip back 10 seconds"));
        AutomationProperties.SetName(_seekForward, T("Skip forward 10 seconds"));
        _external.Content = T("Open in another player");
        AutomationProperties.SetName(_external, T("Open in another player"));
        AutomationProperties.SetName(_close, T("Close player"));
        if (_cinema)
        {
            _close.ToolTip = T("Close player");
            _playPause.ToolTip = T(_states.State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering ? "Pause" : "Play");
            _previous.ToolTip = T("Previous clip");
            _next.ToolTip = T("Next clip");
            _seekBack.ToolTip = T("Skip back 10 seconds");
            _seekForward.ToolTip = T("Skip forward 10 seconds");
            _mute.ToolTip = T(_muted ? "Unmute" : "Mute");
            _fullscreen.ToolTip = T(_isFullscreen ? "Exit full screen" : "Full screen");
        }
        if (!_cinema)
        {
            _close.Content = T("Close player");
            _previous.Content = T("Previous");
            _next.Content = T("Next");
            _seekBack.Content = T("Back 10s");
            _seekForward.Content = T("Forward 10s");
        }
        ApplyCinemaIcons();
        UpdateCinemaTime();
        if (_cinema && _states.State is not VideoPlaybackState.Playing) ShowChrome();
        _controllerHint.Text = T("A: play or pause · B: close · Left/Right: seek · LB/RB: change clip");
        if (!string.IsNullOrWhiteSpace(_failureSource)) _failureText.Text = T(_failureSource);
    }

    private void RefreshLocalizedLabels()
    {
        if (_disposed) return;
        Title = T("Video player");
        if (!_cinema)
        {
            _seekBack.Content = T("Back 10s");
            _seekForward.Content = T("Forward 10s");
            _mute.Content = T(_muted ? "Unmute" : "Mute");
        }
        UpdateControls();
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e) => RefreshLocalizedLabels();

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _startupTimer.Stop();
        _startupTimer.Tick -= StartupTimer_Tick;
        _previewEndWatch.Stop();
        _previewEndWatch.Tick -= PreviewEndWatch_Tick;
        _chromeTimer.Stop();
        _chromeTimer.Tick -= ChromeTimer_Tick;
        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        _states.Dispose();
        if (_core is not null)
        {
            try
            {
                _core.Stop();
                _core.NavigationStarting -= Core_NavigationStarting;
                _core.NavigationCompleted -= Core_NavigationCompleted;
                _core.NewWindowRequested -= Core_NewWindowRequested;
                _core.PermissionRequested -= Core_PermissionRequested;
                _core.DownloadStarting -= Core_DownloadStarting;
                _core.WebResourceRequested -= Core_WebResourceRequested;
                _core.WebMessageReceived -= Core_WebMessageReceived;
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        try { _webView.Dispose(); } catch (InvalidOperationException) { }
        Stream[] remainingStreams;
        lock (_streamLock)
        {
            remainingStreams = _responseStreams.Values.SelectMany(streams => streams).ToArray();
            _responseStreams.Clear();
        }
        foreach (var stream in remainingStreams)
            try { stream.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        _approved.Clear();
        _clearAcks.Clear();
        _pageReady.TrySetCanceled();
        _lifetime.Dispose();
    }

    private void DisposeResponseStreams(string playbackId)
    {
        Stream[]? toDispose;
        lock (_streamLock)
        {
            if (!_responseStreams.Remove(playbackId, out var streams)) return;
            toDispose = streams.ToArray();
        }
        foreach (var stream in toDispose)
            try { stream.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "00:00";
        var total = Math.Floor(seconds);
        var time = TimeSpan.FromSeconds(Math.Min(total, TimeSpan.MaxValue.TotalSeconds));
        return total >= 3600
            ? $"{(long)(total / 3600):00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(long)(total / 60):00}:{time.Seconds:00}";
    }

    private static string T(string source) => LocalizationService.Translate(source);
}
