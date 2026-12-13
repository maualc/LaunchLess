using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

internal sealed class CaptureRow : INotifyPropertyChanged
{
    private Bitmap? _thumbnail;

    public CaptureRow(PersonalMediaCatalogEntry entry) => Entry = entry;

    public PersonalMediaCatalogEntry Entry { get; }
    public bool IsVideo => Entry.Asset.Kind == GameMediaKind.PersonalClip;
    public bool IsMissing => string.IsNullOrWhiteSpace(Entry.Asset.LocalPath) || !File.Exists(Entry.Asset.LocalPath);
    public bool HasGameLink => Entry.GameId is > 0 || !string.IsNullOrWhiteSpace(Entry.GameTitle);

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Entry.GameTitle))
                return Entry.GameTitle;
            return System.IO.Path.GetFileNameWithoutExtension(Entry.Asset.LocalPath) ?? System.IO.Path.GetFileName(Entry.Asset.LocalPath) ?? "";
        }
    }

    public string Title => System.IO.Path.GetFileName(Entry.Asset.LocalPath) ?? "";

    public string TypeBadge => IsVideo ? FormatDurationBadge(Entry.Asset.DurationMilliseconds) : "IMAGE";

    public string Detail
    {
        get
        {
            var typeLabel = IsVideo ? "Video" : "Image";
            var dateLabel = Entry.Asset.FileCreatedAtUtc?.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
            var sizeLabel = Entry.Asset.Width is > 0 && Entry.Asset.Height is > 0
                ? $"{Entry.Asset.Width}×{Entry.Asset.Height}"
                : null;
            return string.Join(" · ", new[] { typeLabel, dateLabel, sizeLabel }.Where(v => !string.IsNullOrWhiteSpace(v)));
        }
    }

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNoThumbnail));
        }
    }

    public bool HasNoThumbnail => _thumbnail is null;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string FormatDurationBadge(long? durationMs)
    {
        if (durationMs is not > 0) return "CLIP";
        var ts = TimeSpan.FromMilliseconds(durationMs.Value);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string? FormatBytes(long? bytes)
    {
        if (bytes is not > 0) return null;
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.0} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0} KB";
        return $"{bytes} B";
    }
}

[SupportedOSPlatform("linux")]
internal sealed partial class PersonalCapturesWindow : Window
{
    private const double GridGap = 14;
    private const double TargetCardWidth = 236;
    private const int MinColumns = 2;
    private const int MaxColumns = 7;
    private const int RowsPerPage = 6;

    private static readonly IBrush CardVignetteBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0.0),
            new GradientStop(Color.FromArgb(0x73, 0, 0, 0), 1.0)
        ]
    };

    private sealed record GameFilterChoice(long? GameId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record DateFilterChoice(int? DaysBack, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly DateFilterChoice[] DateChoices =
    [
        new(null, "Any date"),
        new(7, "Last 7 days"),
        new(30, "Last 30 days"),
        new(365, "Last year")
    ];

    private readonly CancellationTokenSource _lifetime = new();
    private readonly PersonalMediaCatalogService? _catalog;
    private readonly long? _lockedGameId;
    private readonly ListBox _list;
    private readonly ScrollViewer _scrollViewer;
    private readonly WrapPanel _gridWrap;
    private readonly TextBlock _emptyStateText;
    private readonly ComboBox _gameFilter;
    private readonly ComboBox _dateFilter;
    private readonly Button _clearFiltersButton;
    private readonly Button _typeAllPill;
    private readonly Button _typeImagesPill;
    private readonly Button _typeVideosPill;
    private readonly TextBlock _subHeading;
    private readonly TextBlock _status;
    private readonly TextBlock _pageIndicator;
    private readonly TextBlock _watchedFoldersCount;
    private readonly WrapPanel _watchedFolderChips;
    private readonly Border _watchedFoldersExpanded;
    private readonly StackPanel _watchedFoldersCardsHost;
    private readonly TextBlock _toggleFoldersText;
    private readonly global::Avalonia.Controls.Shapes.Path _toggleFoldersChevron;
    private readonly Grid _lightboxOverlay;
    private readonly ScrollViewer _lightboxImageHost;
    private readonly Image _lightboxImage;
    private readonly Grid _lightboxVideoHost;
    private readonly VideoSurface _lightboxVideo;
    private readonly TextBlock _lightboxVideoError;
    private readonly StackPanel _imageZoomControls;
    private readonly Grid _videoControls;
    private readonly Slider _videoSeekSlider;
    private readonly Slider _videoVolumeSlider;
    private readonly TextBlock _videoTimeLabel;
    private readonly TextBlock _zoomLabel;
    private readonly DispatcherTimer _videoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private readonly List<Bitmap> _ownedThumbnails = [];
    private IReadOnlyList<MediaWatchedFolder> _watchedFolders = [];
    private CaptureRow[] _rows = [];
    private Bitmap? _lightboxBitmap;
    private string _selectedType = "all";
    private double _zoomFactor;
    private double _lastLayoutWidth = -1;
    private int _currentPageSize = 24;
    private int _lightboxIndex = -1;
    private int _offset;
    private int _total;
    private bool _foldersExpanded;
    private bool _syncingFilters;
    private bool _updatingSeekSlider;
    private bool _busy;
    private bool _closed;

    public PersonalCapturesWindow() : this(null, null, null) { }

    internal PersonalCapturesWindow(
        PersonalMediaCatalogService? catalog,
        long? gameId,
        string? gameTitle,
        IReadOnlyList<PersonalMediaGameOption>? games = null)
    {
        _catalog = catalog;
        _lockedGameId = gameId;

        AvaloniaXamlLoader.Load(this);
        ((Control)Content!).AddHandler(KeyDownEvent, SectionKeyDown, RoutingStrategies.Tunnel);
        _list = Find<ListBox>("CapturesList");
        _scrollViewer = Find<ScrollViewer>("CapturesScrollViewer");
        _gridWrap = Find<WrapPanel>("CapturesGridWrap");
        _emptyStateText = Find<TextBlock>("EmptyStateText");
        _gameFilter = Find<ComboBox>("GameFilterBox");
        _dateFilter = Find<ComboBox>("DateFilterBox");
        _clearFiltersButton = Find<Button>("ClearFiltersButton");
        _typeAllPill = Find<Button>("TypeAllPill");
        _typeImagesPill = Find<Button>("TypeImagesPill");
        _typeVideosPill = Find<Button>("TypeVideosPill");
        _subHeading = Find<TextBlock>("SubHeading");
        _status = Find<TextBlock>("CaptureStatus");
        _pageIndicator = Find<TextBlock>("PageIndicatorText");
        _watchedFoldersCount = Find<TextBlock>("WatchedFoldersCountText");
        _watchedFolderChips = Find<WrapPanel>("WatchedFolderChipsPanel");
        _watchedFoldersExpanded = Find<Border>("WatchedFoldersExpandedPanel");
        _watchedFoldersCardsHost = Find<StackPanel>("WatchedFoldersCardsHost");
        _toggleFoldersText = Find<TextBlock>("ToggleFoldersText");
        _toggleFoldersChevron = Find<global::Avalonia.Controls.Shapes.Path>("ToggleFoldersChevron");
        _lightboxOverlay = Find<Grid>("LightboxOverlay");
        _lightboxImageHost = Find<ScrollViewer>("LightboxImageHost");
        _lightboxImage = Find<Image>("LightboxImage");
        _lightboxVideoHost = Find<Grid>("LightboxVideoHost");
        _lightboxVideo = Find<VideoSurface>("LightboxVideo");
        _lightboxVideoError = Find<TextBlock>("LightboxVideoError");
        _imageZoomControls = Find<StackPanel>("ImageZoomControls");
        _videoControls = Find<Grid>("VideoControls");
        _videoSeekSlider = Find<Slider>("VideoSeekSlider");
        _videoVolumeSlider = Find<Slider>("VideoVolumeSlider");
        _videoTimeLabel = Find<TextBlock>("VideoTimeLabel");
        _zoomLabel = Find<TextBlock>("ZoomLabel");

        _syncingFilters = true;
        try
        {
            var gameItems = new List<GameFilterChoice> { new(null, "All games") };
            if (gameId is { } locked)
            {
                gameItems.Clear();
                gameItems.Add(new(locked, gameTitle ?? $"Game #{locked}"));
                _gameFilter.IsEnabled = false;
            }
            else if (games is { Count: > 0 })
            {
                foreach (var g in games.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase))
                    gameItems.Add(new(g.Id, g.Title));
            }
            _gameFilter.ItemsSource = gameItems;
            _gameFilter.SelectedIndex = 0;

            _dateFilter.ItemsSource = DateChoices;
            _dateFilter.SelectedIndex = 0;
        }
        finally { _syncingFilters = false; }

        if (gameTitle is not null)
        {
            Find<TextBlock>("Heading").Text = gameTitle;
            Find<Border>("WatchedFoldersCard").IsVisible = false;
        }

        UpdateTypePillStyles();

        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (!_closed) RenderCaptureCards();
        };
        _scrollViewer.PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty && !_closed)
            {
                var w = _scrollViewer.Bounds.Width;
                if (w > 100 && Math.Abs(w - _lastLayoutWidth) >= 14)
                {
                    _resizeTimer.Stop();
                    _resizeTimer.Start();
                }
            }
        };

        _lightboxVideo.PlaybackFailed += err => Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _lightboxVideoError.Text = err;
            _lightboxVideoError.IsVisible = true;
        });
        _videoVolumeSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
                _lightboxVideo.SetVolume(_videoVolumeSlider.Value);
        };
        _videoTimer.Tick += (_, _) => UpdateVideoPlaybackUi();
    }

    internal bool IsInteractionActive => IsActive;
    internal Window? EmbeddedHostWindow { get; set; }
    private Window HostWindow => EmbeddedHostWindow ?? this;

    internal void ActivateEmbedded()
    {
        Find<Button>("CloseButton").IsVisible = false;
        OnOpened(EventArgs.Empty);
    }

    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_catalog is null) return;
        _catalog.CatalogChanged += CatalogChanged;
        await RunAsync(async ct =>
        {
            await RefreshWatchedFoldersAsync(ct);
            await LoadPageAsync(ct);
            // Scan in background after showing cached entries immediately
            _ = Task.Run(async () =>
            {
                try { await _catalog.ScanAllAsync(_lifetime.Token).ConfigureAwait(false); }
                catch { }
            }, _lifetime.Token);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        _videoTimer.Stop();
        _resizeTimer.Stop();
        CloseLightbox();
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_catalog is not null) _catalog.CatalogChanged -= CatalogChanged;
        DisposeThumbnails();
        _thumbGate.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_lightboxOverlay.IsVisible)
        {
            switch (action)
            {
                case GamepadNavigationAction.Back: CloseLightbox(); break;
                case GamepadNavigationAction.Left: ShowLightboxAt(_lightboxIndex - 1); break;
                case GamepadNavigationAction.Right: ShowLightboxAt(_lightboxIndex + 1); break;
                case GamepadNavigationAction.Play when _lightboxVideoHost.IsVisible: _lightboxVideo.TogglePause(); break;
            }
            return;
        }
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Left: PreviousClicked(null, new()); break;
            case GamepadNavigationAction.Right: NextClicked(null, new()); break;
        }
    }

    private void SectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (_lightboxOverlay.IsVisible)
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseLightbox(); return; }
            if (e.Key == Key.Left) { e.Handled = true; ShowLightboxAt(_lightboxIndex - 1); return; }
            if (e.Key == Key.Right) { e.Handled = true; ShowLightboxAt(_lightboxIndex + 1); return; }
            if (e.Key == Key.Space && _lightboxVideoHost.IsVisible) { e.Handled = true; _lightboxVideo.TogglePause(); return; }
            if (e.Key is Key.OemPlus or Key.Add && _lightboxImageHost.IsVisible) { e.Handled = true; AdjustZoom(0.25); return; }
            if (e.Key is Key.OemMinus or Key.Subtract && _lightboxImageHost.IsVisible) { e.Handled = true; AdjustZoom(-0.25); return; }
            return;
        }
        if (e.Key == Key.Escape && EmbeddedHostWindow is null) { e.Handled = true; Close(); }
        base.OnKeyDown(e);
    }

    internal static (int Width, int Height)? ReadImageSize(Stream stream)
    {
        using var codec = SKCodec.Create(new SKManagedStream(stream, disposeManagedStream: false));
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }

    private (int Columns, double CardWidth, double ThumbHeight) ComputeGridMetrics()
    {
        var viewportWidth = _scrollViewer.Bounds.Width > 120
            ? _scrollViewer.Bounds.Width - 14
            : Math.Max(680, Bounds.Width > 120 ? Bounds.Width - 76 : 1080);
        _lastLayoutWidth = _scrollViewer.Bounds.Width;
        var columns = Math.Clamp((int)Math.Floor((viewportWidth + GridGap) / (TargetCardWidth + GridGap)), MinColumns, MaxColumns);
        var cardWidth = Math.Max(180, Math.Floor((viewportWidth - GridGap * (columns - 1)) / columns));
        var thumbHeight = Math.Round(cardWidth * 9.0 / 16.0);
        return (columns, cardWidth, thumbHeight);
    }

    private PersonalMediaQuery BuildCurrentQuery()
    {
        var gameId = _lockedGameId ?? (_gameFilter.SelectedItem as GameFilterChoice)?.GameId;
        var daysBack = (_dateFilter.SelectedItem as DateFilterChoice)?.DaysBack;
        DateTimeOffset? fromUtc = daysBack is > 0 ? DateTimeOffset.UtcNow.AddDays(-daysBack.Value) : null;
        return new PersonalMediaQuery(Type: _selectedType, GameId: gameId, FromUtc: fromUtc);
    }

    private void UpdateTypePillStyles()
    {
        (Button Btn, string Key)[] pills =
        [
            (_typeAllPill, "all"),
            (_typeImagesPill, "images"),
            (_typeVideosPill, "videos")
        ];
        foreach (var (btn, key) in pills)
        {
            var active = string.Equals(_selectedType, key, StringComparison.OrdinalIgnoreCase);
            btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
            if (active)
            {
                btn[!BackgroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                btn[!ForegroundProperty] = this.GetResourceObservable("AccentTextBrush").ToBinding();
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn[!ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            }
        }
        UpdateClearFiltersVisibility();
    }

    private void UpdateClearFiltersVisibility()
    {
        var hasCustomType = !string.Equals(_selectedType, "all", StringComparison.OrdinalIgnoreCase);
        var hasCustomGame = _lockedGameId is null && _gameFilter.SelectedIndex > 0;
        var hasCustomDate = _dateFilter.SelectedIndex > 0;
        _clearFiltersButton.IsVisible = hasCustomType || hasCustomGame || hasCustomDate;
    }

    private async Task RefreshWatchedFoldersAsync(CancellationToken ct)
    {
        if (_catalog is null || _lockedGameId is not null) return;
        _watchedFolders = await _catalog.GetFoldersAsync(ct);
        if (_closed) return;
        RenderWatchedFolders();
    }

    private void RenderWatchedFolders()
    {
        _watchedFoldersCount.Text = _watchedFolders.Count.ToString(CultureInfo.InvariantCulture);
        _watchedFolderChips.Children.Clear();
        _watchedFoldersCardsHost.Children.Clear();

        foreach (var folder in _watchedFolders)
        {
            var exists = Directory.Exists(folder.Path);
            var friendlyName = System.IO.Path.GetFileName(folder.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(friendlyName)) friendlyName = folder.Path;

            var statusBrush = exists
                ? new SolidColorBrush(Color.Parse("#4CD180"))
                : new SolidColorBrush(Color.Parse("#E56B6F"));

            // Summary chip in top collapsed bar
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 9, 3),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Ellipse { Width = 7, Height = 7, Fill = statusBrush, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = friendlyName, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            chip[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            chip[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            _watchedFolderChips.Children.Add(chip);

            // Expanded folder management card
            var iconBadge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(7),
                Child = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.Folder, 17, "AccentBrush", 1.7)
            };
            iconBadge[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();

            var statusPill = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 1),
                Child = new TextBlock
                {
                    Text = exists ? "Ready" : "Missing",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = statusBrush
                }
            };
            statusPill[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();

            var pathBlock = new TextBlock { Text = folder.Path, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            pathBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 2,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = friendlyName, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                            statusPill
                        }
                    },
                    pathBlock
                }
            };

            var captured = folder;
            var openFolderBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Content = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.OpenFolderExternal, 13, "TextBrush", 1.8)
            };
            ToolTip.SetTip(openFolderBtn, "Open folder");
            openFolderBtn.Click += (_, _) => OpenPathInSystem(captured.Path);

            var excludeBtn = new Button { Content = "Exclude folder", Height = 30, Padding = new Thickness(10, 4), FontSize = 12 };
            excludeBtn.Click += async (_, _) => await RunAsync(async ct =>
            {
                await _catalog!.SetExclusionAsync(captured.Path, directory: true, excluded: true, ct);
                await RefreshWatchedFoldersAsync(ct);
                await LoadPageAsync(ct);
            });

            var removeBtn = new Button { Content = "Stop watching", Height = 30, Padding = new Thickness(10, 4), FontSize = 12 };
            removeBtn.Click += async (_, _) => await RunAsync(async ct =>
            {
                await _catalog!.RemoveFolderAsync(captured.Id, ct);
                await RefreshWatchedFoldersAsync(ct);
                await LoadPageAsync(ct);
            });

            var rowActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { openFolderBtn, excludeBtn, removeBtn }
            };

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 12,
                Children = { iconBadge, info, rowActions }
            };
            Grid.SetColumn(info, 1);
            Grid.SetColumn(rowActions, 2);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10),
                Child = rowGrid
            };
            card[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            _watchedFoldersCardsHost.Children.Add(card);
        }

        if (_watchedFolders.Count == 0)
        {
            var none = new TextBlock { Text = "No watched folders yet. Click Add folder to start scanning screenshots and clips.", FontSize = 12 };
            none[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            _watchedFoldersCardsHost.Children.Add(none);
        }
    }

    private async Task LoadPageAsync(CancellationToken ct)
    {
        var (cols, _, _) = ComputeGridMetrics();
        _currentPageSize = Math.Clamp(cols * RowsPerPage, 12, 60);

        var query = BuildCurrentQuery();
        var page = await _catalog!.GetPageAsync(query, _offset, _currentPageSize, ct);
        if (page.Items.Count == 0 && _offset > 0)
        {
            _offset = Math.Max(0, (page.TotalCount - 1) / _currentPageSize * _currentPageSize);
            page = await _catalog.GetPageAsync(query, _offset, _currentPageSize, ct);
        }
        ct.ThrowIfCancellationRequested();

        if (_lockedGameId is null && _gameFilter.ItemsSource is List<GameFilterChoice> currentGames && currentGames.Count <= 1)
        {
            var discovered = await _catalog.GetCaptureGamesAsync(ct);
            if (discovered.Count > 0)
            {
                _syncingFilters = true;
                try
                {
                    foreach (var d in discovered.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase))
                        currentGames.Add(new GameFilterChoice(d.Id, d.Title));
                    _gameFilter.ItemsSource = currentGames.ToList();
                    _gameFilter.SelectedIndex = 0;
                }
                finally { _syncingFilters = false; }
            }
        }

        DisposeThumbnails();
        _total = page.TotalCount;
        _rows = page.Items.Select(entry => new CaptureRow(entry)).ToArray();
        _list.ItemsSource = _rows;

        var totalPages = Math.Max(1, (int)Math.Ceiling(_total / (double)_currentPageSize));
        var currentPage = (_offset / _currentPageSize) + 1;
        _pageIndicator.Text = $"Page {currentPage} of {totalPages}";
        _subHeading.Text = _total == 0
            ? "Screenshots and video clips from your watched folders."
            : $"{_total:N0} captures indexed across {_watchedFolders.Count} watched folder(s).";
        _status.Text = _total == 0
            ? "No captures found."
            : $"Showing {_offset + 1:N0}–{_offset + _rows.Length:N0} of {_total:N0}";

        RenderCaptureCards();
        UpdateButtons();

        foreach (var row in _rows)
            _ = LoadRowThumbnailAsync(row);
    }

    private void RenderCaptureCards()
    {
        if (_closed) return;
        _gridWrap.Children.Clear();
        if (_rows.Length == 0)
        {
            _gridWrap.IsVisible = false;
            _emptyStateText.IsVisible = true;
            return;
        }

        _emptyStateText.IsVisible = false;
        _gridWrap.IsVisible = true;
        var (_, cardWidth, thumbHeight) = ComputeGridMetrics();

        for (var i = 0; i < _rows.Length; i++)
            _gridWrap.Children.Add(BuildCaptureCard(_rows[i], i, cardWidth, thumbHeight));
    }

    private Control BuildCaptureCard(CaptureRow row, int index, double cardWidth, double thumbHeight)
    {
        var placeholder = WindowsParityIcons.CreateStrokeBound(
            this,
            row.IsVideo ? WindowsParityIcons.VideoPlaceholder : WindowsParityIcons.ImagePlaceholder,
            32,
            "MutedBrush",
            1.5,
            0.35);

        var thumbImg = new Image { Stretch = Stretch.UniformToFill, Source = row.Thumbnail };
        if (row.Thumbnail is not null) placeholder.IsVisible = false;

        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CaptureRow.Thumbnail))
            {
                thumbImg.Source = row.Thumbnail;
                placeholder.IsVisible = row.Thumbnail is null;
            }
        };

        var stageChildren = new List<Control>
        {
            placeholder,
            thumbImg,
            new Border { VerticalAlignment = VerticalAlignment.Bottom, Height = 38, Background = CardVignetteBrush, IsHitTestVisible = false }
        };

        // Top-left CLIP or Missing pill
        if (row.IsMissing)
        {
            stageChildren.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(9, 9, 0, 0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5),
                Background = new SolidColorBrush(Color.Parse("#C88C2024")),
                Child = new TextBlock { Text = "Missing", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
            });
        }
        else if (row.IsVideo)
        {
            stageChildren.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(9, 9, 0, 0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5),
                Background = new SolidColorBrush(Color.Parse("#B9000000")),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        WindowsParityIcons.CreateFill(WindowsParityIcons.PlayTriangle, 7, Brushes.White),
                        new TextBlock { Text = row.TypeBadge, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
                    }
                }
            });

            // Centered 46x46 translucent circular play button (exact Windows design)
            var playCircle = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(23),
                Background = new SolidColorBrush(Color.Parse("#9C000000")),
                BorderBrush = new SolidColorBrush(Color.Parse("#87FFFFFF")),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = new Viewbox
                {
                    Width = 14,
                    Height = 17,
                    Margin = new Thickness(3, 0, 0, 0),
                    Child = WindowsParityIcons.CreateFill(WindowsParityIcons.PlayTriangle, 14, Brushes.White)
                }
            };
            stageChildren.Add(playCircle);
        }

        // Top-right 28x28 circular ⋯ menu button (appears on hover)
        var menuBtn = new Button
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 8, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.Parse("#B9101216")),
            BorderBrush = new SolidColorBrush(Color.Parse("#5AFFFFFF")),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            Content = new TextBlock { Text = "⋯", FontSize = 14, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var menu = BuildCaptureContextMenu(row, index);
        menuBtn.ContextMenu = menu;
        menuBtn.Click += (_, e) =>
        {
            e.Handled = true;
            menu.Open(menuBtn);
        };
        stageChildren.Add(menuBtn);

        var stage = new Border
        {
            Height = thumbHeight,
            ClipToBounds = true,
            Child = new Grid { Children = { } }
        };
        foreach (var child in stageChildren) ((Grid)stage.Child!).Children.Add(child);
        stage[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        // Metadata Footer
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (row.HasGameLink)
        {
            var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Opacity = row.Entry.IsSuggestedAssociation ? 0.55 : 1.0 };
            dot[!Shape.FillProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            titleRow.Children.Add(dot);
        }
        titleRow.Children.Add(new TextBlock
        {
            Text = row.DisplayTitle,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            MaxWidth = cardWidth - 36,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var detailBlock = new TextBlock
        {
            Text = row.Detail,
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        detailBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var footer = new StackPanel
        {
            Margin = new Thickness(12, 9, 12, 10),
            Children = { titleRow, detailBlock }
        };

        var card = new Border
        {
            Width = cardWidth,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Opacity = row.IsMissing ? 0.58 : 1.0,
            Cursor = new Cursor(StandardCursorType.Hand),
            ContextMenu = menu,
            Child = new StackPanel { Children = { stage, footer } }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        card.PointerEntered += (_, _) =>
        {
            card[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            card[!Border.BackgroundProperty] = this.GetResourceObservable("HoverBrush").ToBinding();
            menuBtn.Opacity = 0.96;
        };
        card.PointerExited += (_, _) =>
        {
            card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            menuBtn.Opacity = 0;
        };
        card.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
                ShowLightboxAt(index);
        };
        return card;
    }

    private ContextMenu BuildCaptureContextMenu(CaptureRow row, int index)
    {
        var openLightbox = new MenuItem { Header = row.IsVideo ? "Play clip" : "View image" };
        openLightbox.Click += (_, _) => ShowLightboxAt(index);

        var openFile = new MenuItem { Header = "Open file" };
        openFile.Click += (_, _) => OpenPathInSystem(row.Entry.Asset.LocalPath);

        var openFolder = new MenuItem { Header = "Open containing folder" };
        openFolder.Click += (_, _) =>
        {
            var dir = System.IO.Path.GetDirectoryName(row.Entry.Asset.LocalPath);
            if (!string.IsNullOrWhiteSpace(dir)) OpenPathInSystem(dir);
        };

        var remove = new MenuItem { Header = "Remove from catalog" };
        remove.Click += async (_, _) => await RunAsync(async ct =>
        {
            await _catalog!.RemoveFromCatalogAsync(row.Entry.Asset.Id, ct);
            await LoadPageAsync(ct);
        });

        var exclude = new MenuItem { Header = "Exclude file" };
        exclude.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(row.Entry.Asset.LocalPath)) return;
            await RunAsync(async ct =>
            {
                await _catalog!.SetExclusionAsync(row.Entry.Asset.LocalPath, directory: false, excluded: true, ct);
                await LoadPageAsync(ct);
            });
        };

        return new ContextMenu
        {
            ItemsSource = new object[] { openLightbox, openFile, openFolder, new Separator(), remove, exclude }
        };
    }

    private static void OpenPathInSystem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Process.Start(new ProcessStartInfo("xdg-open", path) { UseShellExecute = false }); }
        catch { }
    }

    private async Task LoadRowThumbnailAsync(CaptureRow row)
    {
        if (_closed || row.Entry.Asset is not { LocalPath: { } path } asset || !File.Exists(path)) return;
        var ct = _lifetime.Token;
        try
        {
            await _thumbGate.WaitAsync(ct);
            try
            {
                if (_closed) return;
                Bitmap? bmp = null;
                if (asset.Kind == GameMediaKind.PersonalClip)
                {
                    var cache = new LinuxMediaThumbnailCache(XdgPlatformPaths.Resolve().CacheDirectory);
                    var thumbPath = await cache.GetOrCreateThumbnailAsync(path, 360, 202, ct);
                    if (!_closed && thumbPath is not null && File.Exists(thumbPath))
                    {
                        using var s = File.OpenRead(thumbPath);
                        bmp = Bitmap.DecodeToWidth(s, 360);
                    }
                }
                else if (asset.Kind == GameMediaKind.PersonalScreenshot)
                {
                    bmp = await Task.Run(() =>
                    {
                        using var stream = File.OpenRead(path);
                        if (stream.Length > 64L * 1024 * 1024 || ReadImageSize(stream) is not { Width: > 0, Height: > 0 } size
                            || (long)size.Width * size.Height > 40_000_000) return null;
                        stream.Position = 0;
                        return Bitmap.DecodeToWidth(stream, Math.Min(size.Width, 360));
                    }, ct);
                }

                if (bmp is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed || !_rows.Contains(row)) { bmp.Dispose(); return; }
                        _ownedThumbnails.Add(bmp);
                        row.Thumbnail = bmp;
                    });
                }
            }
            finally { _thumbGate.Release(); }
        }
        catch { }
    }

    private void DisposeThumbnails()
    {
        foreach (var row in _rows) row.Thumbnail = null;
        foreach (var bmp in _ownedThumbnails) bmp.Dispose();
        _ownedThumbnails.Clear();
    }

    // --- Cinema Lightbox ---

    private void ShowLightboxAt(int index)
    {
        if (_rows.Length == 0) return;
        index = Math.Clamp(index, 0, _rows.Length - 1);
        _lightboxIndex = index;

        var row = _rows[index];
        var asset = row.Entry.Asset;
        var path = asset.LocalPath;

        ReleaseLightboxMedia();
        _lightboxOverlay.IsVisible = true;
        Find<Button>("LightboxCloseBtn").Focus();
        Find<TextBlock>("LightboxTitle").Text = row.DisplayTitle;
        Find<TextBlock>("LightboxMeta").Text = $"{index + 1} / {_rows.Length} · {row.Detail}";
        Find<Button>("LightboxPrevBtn").IsVisible = index > 0;
        Find<Button>("LightboxNextBtn").IsVisible = index < _rows.Length - 1;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _lightboxVideoError.Text = "Capture file is no longer available on disk.";
            _lightboxVideoError.IsVisible = true;
            _lightboxVideoHost.IsVisible = true;
            return;
        }

        if (asset.Kind == GameMediaKind.PersonalClip)
        {
            _lightboxImageHost.IsVisible = false;
            _imageZoomControls.IsVisible = false;
            _lightboxVideoHost.IsVisible = true;
            _videoControls.IsVisible = true;
            _lightboxVideoError.IsVisible = false;
            _lightboxVideo.SetSource(path);
            _lightboxVideo.SetVolume(_videoVolumeSlider.Value);
            _videoTimer.Start();
        }
        else
        {
            _lightboxVideoHost.IsVisible = false;
            _videoControls.IsVisible = false;
            _lightboxImageHost.IsVisible = true;
            _imageZoomControls.IsVisible = true;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length <= 64L * 1024 * 1024 && ReadImageSize(stream) is { Width: > 0, Height: > 0 } size
                    && (long)size.Width * size.Height <= 40_000_000)
                {
                    stream.Position = 0;
                    _lightboxBitmap = new Bitmap(stream);
                    _lightboxImage.Source = _lightboxBitmap;
                    _zoomFactor = 0;
                    ApplyZoom();
                }
            }
            catch (Exception ex)
            {
                _lightboxVideoError.Text = $"Could not load full-resolution image: {ex.Message}";
                _lightboxVideoError.IsVisible = true;
                _lightboxVideoHost.IsVisible = true;
            }
        }
    }

    private void ReleaseLightboxMedia()
    {
        _videoTimer.Stop();
        _lightboxVideo.SetSource(null);
        _lightboxImage.Source = null;
        _lightboxBitmap?.Dispose();
        _lightboxBitmap = null;
    }

    private void CloseLightbox()
    {
        ReleaseLightboxMedia();
        _lightboxOverlay.IsVisible = false;
        _lightboxIndex = -1;
    }

    private void ApplyZoom()
    {
        if (_lightboxBitmap is null) return;
        if (_zoomFactor <= 0)
        {
            _lightboxImage.Width = double.NaN;
            _lightboxImage.Height = double.NaN;
            _lightboxImage.Stretch = Stretch.Uniform;
            _zoomLabel.Text = "Fit";
        }
        else
        {
            _lightboxImage.Stretch = Stretch.Fill;
            _lightboxImage.Width = _lightboxBitmap.PixelSize.Width * _zoomFactor;
            _lightboxImage.Height = _lightboxBitmap.PixelSize.Height * _zoomFactor;
            _zoomLabel.Text = $"{Math.Round(_zoomFactor * 100)}%";
        }
    }

    private void AdjustZoom(double delta)
    {
        if (_lightboxBitmap is null) return;
        var current = _zoomFactor <= 0 ? 1.0 : _zoomFactor;
        _zoomFactor = Math.Clamp(current + delta, 0.25, 4.0);
        ApplyZoom();
    }

    private void UpdateVideoPlaybackUi()
    {
        if (_closed || !_lightboxOverlay.IsVisible || !_lightboxVideoHost.IsVisible) return;
        var pos = _lightboxVideo.Position;
        var dur = _lightboxVideo.Duration;
        if (pos is { } p && dur is > 0 and { } d)
        {
            _updatingSeekSlider = true;
            try
            {
                _videoSeekSlider.Maximum = d;
                _videoSeekSlider.Value = Math.Clamp(p, 0, d);
            }
            finally { _updatingSeekSlider = false; }
            _videoTimeLabel.Text = $"{FormatSeconds(p)} / {FormatSeconds(d)}";
        }
    }

    private static string FormatSeconds(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void LightboxPrevClicked(object? sender, RoutedEventArgs e) => ShowLightboxAt(_lightboxIndex - 1);
    private void LightboxNextClicked(object? sender, RoutedEventArgs e) => ShowLightboxAt(_lightboxIndex + 1);
    private void LightboxCloseClicked(object? sender, RoutedEventArgs e) => CloseLightbox();
    private void LightboxOpenFileClicked(object? sender, RoutedEventArgs e)
    {
        if (_lightboxIndex >= 0 && _lightboxIndex < _rows.Length)
            OpenPathInSystem(_rows[_lightboxIndex].Entry.Asset.LocalPath);
    }
    private void LightboxOpenFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (_lightboxIndex >= 0 && _lightboxIndex < _rows.Length)
            OpenPathInSystem(System.IO.Path.GetDirectoryName(_rows[_lightboxIndex].Entry.Asset.LocalPath));
    }

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => AdjustZoom(-0.25);
    private void ZoomInClicked(object? sender, RoutedEventArgs e) => AdjustZoom(0.25);
    private void ZoomFitClicked(object? sender, RoutedEventArgs e) { _zoomFactor = 0; ApplyZoom(); }
    private void ZoomActualClicked(object? sender, RoutedEventArgs e) { _zoomFactor = 1.0; ApplyZoom(); }
    private void VideoPlayPauseClicked(object? sender, RoutedEventArgs e) => _lightboxVideo.TogglePause();

    private void VideoSeekReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_updatingSeekSlider && _lightboxVideoHost.IsVisible)
            _lightboxVideo.Seek(_videoSeekSlider.Value);
    }

    // --- Toolbar & Filter Actions ---

    private async void TypePillClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || string.Equals(_selectedType, key, StringComparison.OrdinalIgnoreCase)) return;
        _selectedType = key;
        _offset = 0;
        UpdateTypePillStyles();
        if (_catalog is not null) await RunAsync(LoadPageAsync);
    }

    private async void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilters || _catalog is null || _closed) return;
        _offset = 0;
        UpdateClearFiltersVisibility();
        await RunAsync(LoadPageAsync);
    }

    private async void ClearFiltersClicked(object? sender, RoutedEventArgs e)
    {
        _syncingFilters = true;
        try
        {
            _selectedType = "all";
            if (_lockedGameId is null) _gameFilter.SelectedIndex = 0;
            _dateFilter.SelectedIndex = 0;
        }
        finally { _syncingFilters = false; }
        _offset = 0;
        UpdateTypePillStyles();
        if (_catalog is not null) await RunAsync(LoadPageAsync);
    }

    private void ToggleFoldersClicked(object? sender, RoutedEventArgs e)
    {
        _foldersExpanded = !_foldersExpanded;
        _watchedFoldersExpanded.IsVisible = _foldersExpanded;
        _toggleFoldersText.Text = _foldersExpanded ? "Hide" : "Manage folders";
        _toggleFoldersChevron.Data = Geometry.Parse(_foldersExpanded ? WindowsParityIcons.ChevronUp : WindowsParityIcons.ChevronDown);
    }

    private async void AddFolderClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var folders = await HostWindow.StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a capture folder", AllowMultiple = false });
        ct.ThrowIfCancellationRequested();
        if (folders.Count == 0) return;
        if (folders[0].TryGetLocalPath() is not { } path) throw new InvalidOperationException("Choose a local folder.");
        await _catalog!.AddFolderAsync(path, ct);
        await RefreshWatchedFoldersAsync(ct);
        _offset = 0;
        await LoadPageAsync(ct);
    });

    private async void RescanClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        _subHeading.Text = "Scanning watched folders…";
        await _catalog!.ScanAllAsync(ct);
        await RefreshWatchedFoldersAsync(ct);
        await LoadPageAsync(ct);
    });

    private async void PreviousClicked(object? sender, RoutedEventArgs e)
    {
        if (_offset == 0) return;
        await RunAsync(async ct => { _offset = Math.Max(0, _offset - _currentPageSize); await LoadPageAsync(ct); });
    }

    private async void NextClicked(object? sender, RoutedEventArgs e)
    {
        if (_offset + _currentPageSize >= _total) return;
        await RunAsync(async ct => { _offset += _currentPageSize; await LoadPageAsync(ct); });
    }

    private void CatalogChanged() => Dispatcher.UIThread.Post(async () => await RunAsync(LoadPageAsync));

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (_catalog is null || _closed || _busy) return;
        _busy = true;
        UpdateButtons();
        try { await work(_lifetime.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Personal captures", "The capture catalog could not be updated.", error);
            if (!_closed) _status.Text = error.Message;
        }
        finally
        {
            _busy = false;
            if (!_closed) UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        Find<Button>("RescanButton").IsEnabled = !_busy;
        Find<Button>("AddFolderButton").IsEnabled = !_busy;
        Find<Button>("PreviousButton").IsEnabled = !_busy && _offset > 0;
        Find<Button>("NextButton").IsEnabled = !_busy && _offset + _currentPageSize < _total;
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
