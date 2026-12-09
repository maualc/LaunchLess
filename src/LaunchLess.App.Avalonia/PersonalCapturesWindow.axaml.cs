using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    public string Title => Path.GetFileName(Entry.Asset.LocalPath) ?? "";
    public bool IsVideo => Entry.Asset.Kind == GameMediaKind.PersonalClip;
    public string TypeBadge => IsVideo ? FormatDurationBadge(Entry.Asset.DurationMilliseconds) : "IMAGE";
    public string Detail => string.Join(" · ", new[]
    {
        Entry.GameTitle,
        Entry.Asset.FileCreatedAtUtc?.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)
    }.Where(value => !string.IsNullOrEmpty(value)));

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
        return ts.TotalHours >= 1 ? $"▶ {(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"▶ {ts.Minutes:00}:{ts.Seconds:00}";
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class PersonalCapturesWindow : Window
{
    private const int PageSize = 100;

    private sealed record TypeFilterChoice(string TypeValue, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record GameFilterChoice(long? GameId, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly TypeFilterChoice[] TypeChoices =
    [
        new("all", "All captures"),
        new("images", "Screenshots only"),
        new("videos", "Video clips only")
    ];

    private readonly CancellationTokenSource _lifetime = new();
    private readonly PersonalMediaCatalogService? _catalog;
    private readonly long? _lockedGameId;
    private readonly ListBox _list;
    private readonly ComboBox _typeFilter;
    private readonly ComboBox _gameFilter;
    private readonly TextBlock _status;
    private readonly Border _lightboxOverlay;
    private readonly ScrollViewer _lightboxImageHost;
    private readonly Image _lightboxImage;
    private readonly Grid _lightboxVideoHost;
    private readonly VideoSurface _lightboxVideo;
    private readonly TextBlock _lightboxVideoError;
    private readonly WrapPanel _imageZoomControls;
    private readonly Grid _videoControls;
    private readonly Slider _videoSeekSlider;
    private readonly Slider _videoVolumeSlider;
    private readonly TextBlock _videoTimeLabel;
    private readonly TextBlock _zoomLabel;
    private readonly DispatcherTimer _videoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private readonly List<Bitmap> _ownedThumbnails = [];
    private CaptureRow[] _rows = [];
    private Bitmap? _lightboxBitmap;
    private double _zoomFactor; // 0 = Fit, >0 = explicit zoom multiplier
    private int _lightboxIndex = -1;
    private int _offset;
    private int _total;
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
        _list = Find<ListBox>("CapturesList");
        _typeFilter = Find<ComboBox>("TypeFilterBox");
        _gameFilter = Find<ComboBox>("GameFilterBox");
        _status = Find<TextBlock>("CaptureStatus");
        _lightboxOverlay = Find<Border>("LightboxOverlay");
        _lightboxImageHost = Find<ScrollViewer>("LightboxImageHost");
        _lightboxImage = Find<Image>("LightboxImage");
        _lightboxVideoHost = Find<Grid>("LightboxVideoHost");
        _lightboxVideo = Find<VideoSurface>("LightboxVideo");
        _lightboxVideoError = Find<TextBlock>("LightboxVideoError");
        _imageZoomControls = Find<WrapPanel>("ImageZoomControls");
        _videoControls = Find<Grid>("VideoControls");
        _videoSeekSlider = Find<Slider>("VideoSeekSlider");
        _videoVolumeSlider = Find<Slider>("VideoVolumeSlider");
        _videoTimeLabel = Find<TextBlock>("VideoTimeLabel");
        _zoomLabel = Find<TextBlock>("ZoomLabel");

        _syncingFilters = true;
        try
        {
            _typeFilter.ItemsSource = TypeChoices;
            _typeFilter.SelectedIndex = 0;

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
        }
        finally { _syncingFilters = false; }

        if (gameTitle is not null) Find<TextBlock>("Heading").Text = gameTitle;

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

        Opened += (_, _) => _list.Focus();
    }

    internal bool IsInteractionActive => IsActive;

    internal Window? EmbeddedHostWindow { get; set; }
    private Window HostWindow => EmbeddedHostWindow ?? this;
    internal void ActivateEmbedded() => OnOpened(EventArgs.Empty);
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_catalog is null) return;
        _catalog.CatalogChanged += CatalogChanged;
        await RunAsync(async ct =>
        {
            await _catalog.ScanAllAsync(ct);
            await LoadPageAsync(ct);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _videoTimer.Stop();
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
            case GamepadNavigationAction.Play: OpenLightboxClicked(null, new()); break;
            case GamepadNavigationAction.Search: AddFolderClicked(null, new()); break;
            case GamepadNavigationAction.QuickMenu: RescanClicked(null, new()); break;
            case GamepadNavigationAction.Left: PreviousClicked(null, new()); break;
            case GamepadNavigationAction.Right: NextClicked(null, new()); break;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down when _list.ItemCount > 0:
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _list.ItemCount - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
                _list.Focus();
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_lightboxOverlay.IsVisible)
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseLightbox(); return; }
            if (e.Key == Key.Left) { e.Handled = true; ShowLightboxAt(_lightboxIndex - 1); return; }
            if (e.Key == Key.Right) { e.Handled = true; ShowLightboxAt(_lightboxIndex + 1); return; }
            if (e.Key == Key.Space && _lightboxVideoHost.IsVisible) { e.Handled = true; _lightboxVideo.TogglePause(); return; }
            if (e.Key is Key.OemPlus or Key.Add && _lightboxImageHost.IsVisible) { e.Handled = true; AdjustZoom(0.25); return; }
            if (e.Key is Key.OemMinus or Key.Subtract && _lightboxImageHost.IsVisible) { e.Handled = true; AdjustZoom(-0.25); return; }
            base.OnKeyDown(e);
            return;
        }

        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.Enter && _list.IsKeyboardFocusWithin) { e.Handled = true; OpenLightboxClicked(null, new()); }
        base.OnKeyDown(e);
    }

    internal static (int Width, int Height)? ReadImageSize(Stream stream)
    {
        using var codec = SKCodec.Create(new SKManagedStream(stream, disposeManagedStream: false));
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }

    private PersonalMediaQuery BuildCurrentQuery()
    {
        var type = (_typeFilter.SelectedItem as TypeFilterChoice)?.TypeValue ?? "all";
        var gameId = _lockedGameId ?? (_gameFilter.SelectedItem as GameFilterChoice)?.GameId;
        return new PersonalMediaQuery(Type: type, GameId: gameId);
    }

    private async Task LoadPageAsync(CancellationToken ct)
    {
        var old = (_list.SelectedItem as CaptureRow)?.Entry.Asset.Id;
        var query = BuildCurrentQuery();
        var page = await _catalog!.GetPageAsync(query, _offset, PageSize, ct);
        if (page.Items.Count == 0 && _offset > 0)
        {
            _offset = Math.Max(0, (page.TotalCount - 1) / PageSize * PageSize);
            page = await _catalog.GetPageAsync(query, _offset, PageSize, ct);
        }
        ct.ThrowIfCancellationRequested();

        // Populate game filter dynamically from discovered entries if no game list was pre-supplied
        if (_lockedGameId is null && _gameFilter.ItemsSource is List<GameFilterChoice> currentGames && currentGames.Count <= 1)
        {
            var discovered = page.Items
                .Where(item => item.GameId is > 0 && !string.IsNullOrWhiteSpace(item.GameTitle))
                .DistinctBy(item => item.GameId!.Value)
                .OrderBy(item => item.GameTitle, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            if (discovered.Length > 0)
            {
                _syncingFilters = true;
                try
                {
                    foreach (var d in discovered)
                        currentGames.Add(new GameFilterChoice(d.GameId!.Value, d.GameTitle!));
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
        _list.SelectedItem = _rows.FirstOrDefault(row => row.Entry.Asset.Id == old) ?? _rows.FirstOrDefault();
        _status.Text = _total == 0 ? "No captures found. Add a folder to scan." : $"{_offset + 1:N0}–{_offset + _rows.Length:N0} of {_total:N0}";
        UpdateButtons();

        foreach (var row in _rows)
            _ = LoadRowThumbnailAsync(row);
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
                    var thumbPath = await cache.GetOrCreateThumbnailAsync(path, 320, 180, ct);
                    if (!_closed && thumbPath is not null && File.Exists(thumbPath))
                    {
                        using var s = File.OpenRead(thumbPath);
                        bmp = Bitmap.DecodeToWidth(s, 320);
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
                        return Bitmap.DecodeToWidth(stream, Math.Min(size.Width, 320));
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

    // --- Lightbox Implementation ---

    private void OpenLightboxClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _rows.Length) return;
        ShowLightboxAt(_list.SelectedIndex);
    }

    private void ShowLightboxAt(int index)
    {
        if (_rows.Length == 0) return;
        index = Math.Clamp(index, 0, _rows.Length - 1);
        _lightboxIndex = index;
        _list.SelectedIndex = index;

        var row = _rows[index];
        var asset = row.Entry.Asset;
        var path = asset.LocalPath;

        ReleaseLightboxMedia();
        _lightboxOverlay.IsVisible = true;
        Find<TextBlock>("LightboxTitle").Text = row.Title;
        Find<TextBlock>("LightboxMeta").Text = $"{index + 1} / {_rows.Length} · {row.Detail}";
        Find<Button>("LightboxPrevBtn").IsEnabled = index > 0;
        Find<Button>("LightboxNextBtn").IsEnabled = index < _rows.Length - 1;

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
        if (!_closed) _list.Focus();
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
        _lightboxVideo.CheckPlaybackError();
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

    // --- Catalog Actions ---

    private async void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilters || _catalog is null || _closed) return;
        _offset = 0;
        await RunAsync(LoadPageAsync);
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is not null && !_closed) UpdateButtons();
    }

    private async void AddFolderClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var folders = await HostWindow.StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a capture folder", AllowMultiple = false });
        ct.ThrowIfCancellationRequested();
        if (folders.Count == 0) return;
        if (folders[0].TryGetLocalPath() is not { } path) throw new InvalidOperationException("Choose a local folder.");
        await _catalog!.AddFolderAsync(path, ct);
        _offset = 0;
        await LoadPageAsync(ct);
    });

    private async void HideClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not CaptureRow { Entry.Asset.LocalPath: { } path }) return;
        await RunAsync(async ct =>
        {
            await _catalog!.SetExclusionAsync(path, directory: false, excluded: true, ct);
            await LoadPageAsync(ct);
        });
    }

    private async void RescanClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        await _catalog!.ScanAllAsync(ct);
        await LoadPageAsync(ct);
    });

    private async void PreviousClicked(object? sender, RoutedEventArgs e)
    {
        if (_offset == 0) return;
        await RunAsync(async ct => { _offset = Math.Max(0, _offset - PageSize); await LoadPageAsync(ct); });
    }

    private async void NextClicked(object? sender, RoutedEventArgs e)
    {
        if (_offset + PageSize >= _total) return;
        await RunAsync(async ct => { _offset += PageSize; await LoadPageAsync(ct); });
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
        var hasSelection = _list.SelectedItem is CaptureRow;
        Find<Button>("OpenLightboxButton").IsEnabled = !_busy && hasSelection;
        Find<Button>("HideButton").IsEnabled = !_busy && hasSelection;
        Find<Button>("RescanButton").IsEnabled = !_busy;
        Find<Button>("AddFolderButton").IsEnabled = !_busy;
        Find<Button>("PreviousButton").IsEnabled = !_busy && _offset > 0;
        Find<Button>("NextButton").IsEnabled = !_busy && _offset + PageSize < _total;
    }

    private void CaptureDoubleTapped(object? sender, TappedEventArgs e) => OpenLightboxClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
