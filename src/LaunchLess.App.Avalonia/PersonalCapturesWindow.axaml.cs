using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

internal sealed record CaptureRow(PersonalMediaCatalogEntry Entry)
{
    public string Title => Path.GetFileName(Entry.Asset.LocalPath) ?? "";
    public string Detail => string.Join(" · ", new[] { Entry.GameTitle, Entry.Asset.FileCreatedAtUtc?.ToLocalTime().ToString("d") }
        .Where(value => !string.IsNullOrEmpty(value)));
}

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class PersonalCapturesWindow : Window
{
    private const int PageSize = 100;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly PersonalMediaCatalogService? _catalog;
    private readonly PersonalMediaQuery _filter;
    private readonly ListBox _list;
    private readonly TextBlock _status;
    private Bitmap? _preview;
    private VideoWindow? _video;
    private int _offset;
    private int _total;
    private bool _busy;
    private bool _closed;

    public PersonalCapturesWindow() : this(null, null, null) { }

    internal PersonalCapturesWindow(PersonalMediaCatalogService? catalog, long? gameId, string? gameTitle)
    {
        _catalog = catalog;
        _filter = new(GameId: gameId);
        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("CapturesList");
        _status = Find<TextBlock>("CaptureStatus");
        if (gameTitle is not null) Find<TextBlock>("Heading").Text = gameTitle;
        Opened += (_, _) => _list.Focus();
    }

    internal bool IsInteractionActive => IsActive || _video?.IsActive == true;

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
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_catalog is not null) _catalog.CatalogChanged -= CatalogChanged;
        ClearPreview();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_video is { } video)
        {
            if (action == GamepadNavigationAction.Back) video.Close();
            else if (action == GamepadNavigationAction.Play) video.TogglePause();
            return;
        }
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Play: PlayClicked(null, new()); break;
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
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.Enter && _list.IsKeyboardFocusWithin) { e.Handled = true; PlayClicked(null, new()); }
        base.OnKeyDown(e);
    }

    internal static (int Width, int Height)? ReadImageSize(Stream stream)
    {
        using var codec = SKCodec.Create(new SKManagedStream(stream, disposeManagedStream: false));
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }

    private async Task LoadPageAsync(CancellationToken ct)
    {
        var old = (_list.SelectedItem as CaptureRow)?.Entry.Asset.Id;
        var page = await _catalog!.GetPageAsync(_filter, _offset, PageSize, ct);
        if (page.Items.Count == 0 && _offset > 0)
        {
            _offset = Math.Max(0, (page.TotalCount - 1) / PageSize * PageSize);
            page = await _catalog.GetPageAsync(_filter, _offset, PageSize, ct);
        }
        ct.ThrowIfCancellationRequested();
        _total = page.TotalCount;
        var rows = page.Items.Select(entry => new CaptureRow(entry)).ToArray();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(row => row.Entry.Asset.Id == old) ?? rows.FirstOrDefault();
        _status.Text = _total == 0 ? "No captures found. Add a folder to scan." : $"{_offset + 1:N0}–{_offset + rows.Length:N0} of {_total:N0}";
    }

    private async void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is null || _closed) return;
        ClearPreview();
        UpdateButtons();
        var row = _list.SelectedItem as CaptureRow;
        Find<TextBlock>("CaptureTitle").Text = row?.Title ?? "";
        if (row?.Entry.Asset is not { LocalPath: { } path } asset || !File.Exists(path)) return;
        try
        {
            if (asset.Kind == GameMediaKind.PersonalClip)
            {
                var cache = new LinuxMediaThumbnailCache(XdgPlatformPaths.Resolve().CacheDirectory);
                var thumb = await cache.GetOrCreateThumbnailAsync(path, 640, 360, CancellationToken.None);
                if (!_closed && thumb is not null && File.Exists(thumb))
                {
                    using var thumbStream = File.OpenRead(thumb);
                    _preview = Bitmap.DecodeToWidth(thumbStream, 640);
                    Find<Image>("Preview").Source = _preview;
                }
                return;
            }
            if (asset.Kind != GameMediaKind.PersonalScreenshot) return;
            using var stream = File.OpenRead(path);
            if (stream.Length > 64L * 1024 * 1024 || ReadImageSize(stream) is not { Width: > 0, Height: > 0 } size
                || (long)size.Width * size.Height > 40_000_000) return;
            stream.Position = 0;
            _preview = Bitmap.DecodeToWidth(stream, Math.Min(size.Width, 960));
            Find<Image>("Preview").Source = _preview;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("Personal captures", "The capture preview could not be decoded.", error);
        }
    }

    private void ClearPreview()
    {
        Find<Image>("Preview").Source = null;
        _preview?.Dispose();
        _preview = null;
    }

    private async void PlayClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _video is not null || _list.SelectedItem is not CaptureRow { Entry.Asset: { Kind: GameMediaKind.PersonalClip, LocalPath: { } path } } row
            || !File.Exists(path)) return;
        var video = new VideoWindow(row.Title, path);
        _video = video;
        try { await video.ShowDialog(this); }
        finally { _video = null; if (!_closed) _list.Focus(); }
    }

    private async void AddFolderClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a capture folder", AllowMultiple = false });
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
        Find<Button>("PlayButton").IsEnabled = !_busy && _list.SelectedItem is CaptureRow { Entry.Asset.Kind: GameMediaKind.PersonalClip };
        Find<Button>("HideButton").IsEnabled = !_busy && hasSelection;
        Find<Button>("RescanButton").IsEnabled = !_busy;
        Find<Button>("AddFolderButton").IsEnabled = !_busy;
        Find<Button>("PreviousButton").IsEnabled = !_busy && _offset > 0;
        Find<Button>("NextButton").IsEnabled = !_busy && _offset + PageSize < _total;
    }

    private void CaptureDoubleTapped(object? sender, TappedEventArgs e) => PlayClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
