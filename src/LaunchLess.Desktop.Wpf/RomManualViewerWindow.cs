using LaunchLess.Desktop.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LaunchLess.Desktop;

/// <summary>
/// Native LaunchLess local PDF manual viewer powered by Windows.Data.Pdf (zero external dependencies).
/// Supports keyboard navigation (Left/Right/PageUp/PageDown/+/-/Esc) and full theme integration.
/// </summary>
public sealed class RomManualViewerWindow : Window
{
    private readonly string _pdfPath;
    private readonly Image _pageImage = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _pageStatus = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;
    private readonly Button _zoomOutBtn;
    private readonly Button _zoomInBtn;
    private readonly ScrollViewer _scrollViewer;
    private readonly ControllerInputService? _controllerInput;
    private PdfDocument? _document;
    private uint _currentPage;
    private double _zoom = 1.0;
    private bool _disposed;

    public RomManualViewerWindow(Window? owner, string pdfPath, string gameTitle)
    {
        if (owner is { IsLoaded: true }) Owner = owner;
        _pdfPath = Path.GetFullPath(pdfPath);

        Title = $"Manual · {gameTitle}";
        Width = 920;
        Height = 760;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = owner is { IsLoaded: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: true, allowMaximize: true);
        if (owner is not null) DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);

        _prevBtn = MakeButton("← Anterior", async () => await GoToPageAsync(_currentPage > 0 ? _currentPage - 1 : 0));
        _nextBtn = MakeButton("Siguiente →", async () => await GoToPageAsync(_document is not null && _currentPage + 1 < _document.PageCount ? _currentPage + 1 : _currentPage));
        _zoomOutBtn = MakeButton("−", async () => { _zoom = Math.Max(0.6, _zoom - 0.2); await RenderCurrentPageAsync(); });
        _zoomInBtn = MakeButton("+", async () => { _zoom = Math.Min(2.4, _zoom + 0.2); await RenderCurrentPageAsync(); });
        var closeBtn = MakeButton("Cerrar", () => Close());
        closeBtn.IsCancel = true;

        var toolbar = new DockPanel { Margin = new Thickness(16, 12, 16, 10) };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(_prevBtn);
        left.Children.Add(_nextBtn);
        left.Children.Add(_zoomOutBtn);
        left.Children.Add(_zoomInBtn);
        DockPanel.SetDock(left, Dock.Left);
        toolbar.Children.Add(left);

        DockPanel.SetDock(closeBtn, Dock.Right);
        toolbar.Children.Add(closeBtn);
        _pageStatus.HorizontalAlignment = HorizontalAlignment.Center;
        toolbar.Children.Add(_pageStatus);

        _scrollViewer = new ScrollViewer
        {
            Content = _pageImage,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(16, 0, 16, 16)
        };

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        root.Children.Add(_scrollViewer);
        Content = root;

        try
        {
            _controllerInput = new ControllerInputService(SdlGamepadBackend.AcquireShared())
            {
                OwnsFocus = () => IsActive && IsVisible,
                BackgroundReturnEnabled = false
            };
            _controllerInput.Action += HandleGamepadAction;
            _controllerInput.Sampled += HandleGamepadSample;
        }
        catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException)
        {
            _controllerInput = null;
        }

        Loaded += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(LoadDocumentAsync, "RomManualViewer", msg => _pageStatus.Text = msg);
        Closed += (_, _) =>
        {
            _disposed = true;
            _document = null;
            if (_controllerInput is not null)
            {
                _controllerInput.Action -= HandleGamepadAction;
                _controllerInput.Sampled -= HandleGamepadSample;
                _controllerInput.Dispose();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Right or Key.PageDown or Key.Space)
            {
                e.Handled = true;
                if (_document is not null && _currentPage + 1 < _document.PageCount)
                    _ = AppDiagnosticsLog.RunSafelyAsync(() => GoToPageAsync(_currentPage + 1), "RomManualViewer");
            }
            else if (e.Key is Key.Left or Key.PageUp)
            {
                e.Handled = true;
                if (_currentPage > 0)
                    _ = AppDiagnosticsLog.RunSafelyAsync(() => GoToPageAsync(_currentPage - 1), "RomManualViewer");
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void HandleGamepadAction(ControllerAction action)
    {
        if (_disposed) return;
        switch (action)
        {
            case ControllerAction.Right or ControllerAction.Next or ControllerAction.RightTrigger:
                if (_document is not null && _currentPage + 1 < _document.PageCount)
                    _ = AppDiagnosticsLog.RunSafelyAsync(() => GoToPageAsync(_currentPage + 1), "RomManualViewer");
                break;
            case ControllerAction.Left or ControllerAction.Previous or ControllerAction.LeftTrigger:
                if (_currentPage > 0)
                    _ = AppDiagnosticsLog.RunSafelyAsync(() => GoToPageAsync(_currentPage - 1), "RomManualViewer");
                break;
            case ControllerAction.Up:
                _scrollViewer.ScrollToVerticalOffset(Math.Max(0, _scrollViewer.VerticalOffset - 90));
                break;
            case ControllerAction.Down:
                _scrollViewer.ScrollToVerticalOffset(_scrollViewer.VerticalOffset + 90);
                break;
            case ControllerAction.Search: // Y / Triangle -> Zoom in
                _zoom = Math.Min(2.4, _zoom + 0.2);
                _ = AppDiagnosticsLog.RunSafelyAsync(RenderCurrentPageAsync, "RomManualViewer");
                break;
            case ControllerAction.Context: // X / Square -> Zoom out
                _zoom = Math.Max(0.6, _zoom - 0.2);
                _ = AppDiagnosticsLog.RunSafelyAsync(RenderCurrentPageAsync, "RomManualViewer");
                break;
            case ControllerAction.Back:
                Close();
                break;
        }
    }

    private void HandleGamepadSample(ControllerSample sample)
    {
        if (_disposed) return;
        const short deadzone = 7000;
        if (Math.Abs(sample.RightY) > deadzone)
        {
            var delta = (sample.RightY / 32768.0) * 18.0;
            _scrollViewer.ScrollToVerticalOffset(Math.Max(0, _scrollViewer.VerticalOffset + delta));
        }
        if (Math.Abs(sample.RightX) > deadzone)
        {
            var deltaX = (sample.RightX / 32768.0) * 18.0;
            _scrollViewer.ScrollToHorizontalOffset(Math.Max(0, _scrollViewer.HorizontalOffset + deltaX));
        }
    }

    private Button MakeButton(string text, Func<Task> action)
    {
        var btn = new Button { Content = text, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        btn.SetResourceReference(StyleProperty, "SecondaryButton");
        btn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(action, "RomManualViewer", msg => _pageStatus.Text = msg);
        return btn;
    }

    private Button MakeButton(string text, Action action)
    {
        var btn = new Button { Content = text, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        btn.SetResourceReference(StyleProperty, "SecondaryButton");
        btn.Click += (_, _) => action();
        return btn;
    }

    private async Task LoadDocumentAsync()
    {
        if (!File.Exists(_pdfPath))
        {
            _pageStatus.Text = "No se encontró el archivo PDF del manual.";
            return;
        }

        _pageStatus.Text = "Cargando manual PDF…";
        var file = await StorageFile.GetFileFromPathAsync(_pdfPath);
        _document = await PdfDocument.LoadFromFileAsync(file);
        if (_disposed) return;

        _currentPage = 0;
        await RenderCurrentPageAsync();
    }

    private async Task GoToPageAsync(uint pageIndex)
    {
        if (_document is null || _disposed) return;
        _currentPage = Math.Min(pageIndex, _document.PageCount > 0 ? _document.PageCount - 1 : 0);
        await RenderCurrentPageAsync();
    }

    private async Task RenderCurrentPageAsync()
    {
        if (_document is null || _document.PageCount == 0 || _disposed) return;
        var bitmap = await RenderPdfPageAsync(_document, _currentPage, (uint)(900 * _zoom));
        if (_disposed) return;
        _pageImage.Source = bitmap;
        _pageStatus.Text = $"Página {_currentPage + 1} de {_document.PageCount} · {(int)Math.Round(_zoom * 100)}%";
        _prevBtn.IsEnabled = _currentPage > 0;
        _nextBtn.IsEnabled = _currentPage + 1 < _document.PageCount;
        _scrollViewer.ScrollToTop();
    }

    public static async Task<BitmapImage?> RenderPdfPageFromFileAsync(string pdfPath, uint pageIndex, uint renderWidth = 420)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath)) return null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath));
            var doc = await PdfDocument.LoadFromFileAsync(file);
            if (doc.PageCount == 0 || pageIndex >= doc.PageCount) return null;
            return await RenderPdfPageAsync(doc, pageIndex, renderWidth);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            AppDiagnosticsLog.Warning("RomManualViewer", $"Failed rendering PDF page {pageIndex} from '{pdfPath}'", ex);
            return null;
        }
    }

    public static async Task<uint> GetPdfPageCountAsync(string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath)) return 0;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath));
            var doc = await PdfDocument.LoadFromFileAsync(file);
            return doc.PageCount;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            AppDiagnosticsLog.Warning("RomManualViewer", $"Failed reading PDF page count from '{pdfPath}'", ex);
            return 0;
        }
    }

    private static async Task<BitmapImage> RenderPdfPageAsync(PdfDocument document, uint pageIndex, uint destinationWidth)
    {
        using var page = document.GetPage(pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions { DestinationWidth = Math.Clamp(destinationWidth, 240u, 2200u) };
        await page.RenderToStreamAsync(stream, options);
        stream.Seek(0);

        using var managed = new MemoryStream();
        await stream.AsStreamForRead().CopyToAsync(managed);
        managed.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = managed;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
