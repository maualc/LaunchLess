using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Integrated LaunchLess manual viewer supporting PDF manuals (rasterized on demand via
/// <c>pdftoppm</c>, with <c>mutool draw</c> and <c>gs</c> fallbacks, cached in a temporary
/// session folder cleaned up on close) and local image manuals (.png/.jpg/.jpeg/.webp).
/// Includes keyboard &amp; gamepad navigation and an external viewer fallback.
/// </summary>
internal sealed partial class RomManualViewerWindow : Window
{
    private enum PdfBackendKind
    {
        None,
        Pdftoppm,
        Mutool,
        Ghostscript
    }

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private readonly string _manualPath;
    private readonly bool _isImageManual;
    private readonly string _tempSessionDir;
    private readonly CancellationTokenSource _cts = new();

    private readonly Image _pageImage = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ScrollViewer _scrollViewer;
    private readonly Border _fallbackPanel;
    private readonly TextBlock _fallbackMessage;
    private readonly TextBlock _pageStatus;
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;
    private readonly Button _zoomOutBtn;
    private readonly Button _zoomInBtn;
    private readonly Button _fitWidthBtn;
    private readonly Button _externalBtn;

    private PdfBackendKind _pdfBackend = PdfBackendKind.None;
    private string? _pdfBackendExecutable;
    private int _currentPage = 1;
    private int? _totalPages;
    private double _zoom = 1.0;
    private bool _fitWidth = true;
    private bool _disposed;
    private Bitmap? _currentBitmap;
    private readonly Dictionary<(int Page, int Dpi), string> _renderedPageCache = new();

    public RomManualViewerWindow(string manualPath, string gameTitle, ResolvedAppearancePalette? palette = null)
    {
        _manualPath = Path.GetFullPath(manualPath);
        _isImageManual = ImageExtensions.Contains(Path.GetExtension(_manualPath));
        _tempSessionDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ManualViewer", Guid.NewGuid().ToString("N"));

        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = string.IsNullOrWhiteSpace(gameTitle) ? "Manual" : $"Manual · {gameTitle}";
        Width = 960;
        Height = 760;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");

        _prevBtn = new Button { Content = "← Prev", MinWidth = 84 };
        _prevBtn.Click += async (_, _) => await GoToPageAsync(_currentPage - 1);

        _nextBtn = new Button { Content = "Next →", MinWidth = 84 };
        _nextBtn.Click += async (_, _) => await GoToPageAsync(_currentPage + 1);

        _zoomOutBtn = new Button { Content = "−", MinWidth = 38 };
        _zoomOutBtn.Click += async (_, _) => await AdjustZoomAsync(-0.2);

        _zoomInBtn = new Button { Content = "+", MinWidth = 38 };
        _zoomInBtn.Click += async (_, _) => await AdjustZoomAsync(0.2);

        _fitWidthBtn = new Button { Content = "Fit Width", MinWidth = 86 };
        _fitWidthBtn.Click += async (_, _) => await ToggleFitWidthAsync();

        _externalBtn = new Button { Content = "Open Externally" };
        _externalBtn.Click += (_, _) => OpenInExternalViewer();

        var closeBtn = new Button { Content = "Close", IsCancel = true, MinWidth = 84 };
        closeBtn.Click += (_, _) => Close();

        _pageStatus = new TextBlock
        {
            Text = "Loading manual…",
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };

        var toolbarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(16, 12, 16, 10)
        };

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        leftBar.Children.Add(_prevBtn);
        leftBar.Children.Add(_nextBtn);
        leftBar.Children.Add(_zoomOutBtn);
        leftBar.Children.Add(_zoomInBtn);
        leftBar.Children.Add(_fitWidthBtn);
        toolbarGrid.Children.Add(leftBar);

        Grid.SetColumn(_pageStatus, 1);
        toolbarGrid.Children.Add(_pageStatus);

        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        rightBar.Children.Add(_externalBtn);
        rightBar.Children.Add(closeBtn);
        Grid.SetColumn(rightBar, 2);
        toolbarGrid.Children.Add(rightBar);

        _scrollViewer = new ScrollViewer
        {
            Content = _pageImage,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(16, 0, 16, 10)
        };
        _scrollViewer.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty && _fitWidth)
                ApplyImageDisplaySize();
        };

        _fallbackMessage = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Foreground = textBrush,
            MaxWidth = 540
        };
        var fallbackOpenBtn = new Button
        {
            Content = "Open in External PDF Viewer",
            Classes = { "accent" },
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0)
        };
        fallbackOpenBtn.Click += (_, _) => OpenInExternalViewer();

        _fallbackPanel = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "PDF preview unavailable",
                        FontSize = 18,
                        FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Foreground = textBrush
                    },
                    _fallbackMessage,
                    fallbackOpenBtn
                }
            }
        };

        var contentHost = new Grid();
        contentHost.Children.Add(_scrollViewer);
        contentHost.Children.Add(_fallbackPanel);

        var footerHint = new TextBlock
        {
            Text = "Keys: ←/→ or PgUp/PgDn change page · ↑/↓ scroll · +/− zoom · 0 fit width · Esc close",
            Foreground = mutedBrush,
            FontSize = 12,
            Margin = new Thickness(16, 0, 16, 12)
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        root.Children.Add(toolbarGrid);
        Grid.SetRow(contentHost, 1);
        root.Children.Add(contentHost);
        Grid.SetRow(footerHint, 2);
        root.Children.Add(footerHint);

        Content = root;
        Opened += async (_, _) => await InitializeAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
        _pageImage.Source = null;
        _currentBitmap?.Dispose();
        _currentBitmap = null;
        CleanupTempSessionDir();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key is Key.Right or Key.PageDown)
        {
            e.Handled = true;
            _ = GoToPageAsync(_currentPage + 1);
            return;
        }
        if (e.Key is Key.Left or Key.PageUp)
        {
            e.Handled = true;
            _ = GoToPageAsync(_currentPage - 1);
            return;
        }
        if (e.Key == Key.Up)
        {
            e.Handled = true;
            ScrollBy(0, -100);
            return;
        }
        if (e.Key == Key.Down)
        {
            e.Handled = true;
            ScrollBy(0, 100);
            return;
        }
        if (e.Key is Key.OemPlus or Key.Add)
        {
            e.Handled = true;
            _ = AdjustZoomAsync(0.2);
            return;
        }
        if (e.Key is Key.OemMinus or Key.Subtract)
        {
            e.Handled = true;
            _ = AdjustZoomAsync(-0.2);
            return;
        }
        if (e.Key is Key.D0 or Key.NumPad0)
        {
            e.Handled = true;
            _ = ToggleFitWidthAsync();
            return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_disposed) return;
        switch (action)
        {
            case GamepadNavigationAction.Right or GamepadNavigationAction.NextTab or GamepadNavigationAction.PageDown:
                _ = GoToPageAsync(_currentPage + 1);
                break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.PrevTab or GamepadNavigationAction.PageUp:
                _ = GoToPageAsync(_currentPage - 1);
                break;
            case GamepadNavigationAction.Up:
                ScrollBy(0, -120);
                break;
            case GamepadNavigationAction.Down:
                ScrollBy(0, 120);
                break;
            case GamepadNavigationAction.Search:
                _ = AdjustZoomAsync(0.2);
                break;
            case GamepadNavigationAction.QuickMenu or GamepadNavigationAction.Overlay:
                _ = AdjustZoomAsync(-0.2);
                break;
            case GamepadNavigationAction.Play:
                _ = ToggleFitWidthAsync();
                break;
            case GamepadNavigationAction.Back:
                Close();
                break;
        }
    }

    private void ScrollBy(double deltaX, double deltaY)
    {
        var current = _scrollViewer.Offset;
        _scrollViewer.Offset = new Vector(Math.Max(0, current.X + deltaX), Math.Max(0, current.Y + deltaY));
    }

    private async Task InitializeAsync()
    {
        if (!File.Exists(_manualPath))
        {
            ShowFallback($"Manual file was not found:\n{_manualPath}");
            return;
        }

        if (_isImageManual)
        {
            _totalPages = 1;
            _currentPage = 1;
            _prevBtn.IsVisible = false;
            _nextBtn.IsVisible = false;
            await LoadImageFileAsync(_manualPath);
            UpdateNavigationState();
            return;
        }

        var (backend, exe) = await Task.Run(DetectPdfBackend, _cts.Token);
        if (_disposed) return;
        _pdfBackend = backend;
        _pdfBackendExecutable = exe;

        if (_pdfBackend == PdfBackendKind.None || string.IsNullOrWhiteSpace(_pdfBackendExecutable))
        {
            ShowFallback(
                "No local PDF rasterizer (pdftoppm, mutool, or gs) was found on PATH.\n" +
                "Install poppler-utils, mupdf-tools, or ghostscript for inline PDF rendering, or open this manual externally.");
            return;
        }

        Directory.CreateDirectory(_tempSessionDir);
        _totalPages = await DetectPdfPageCountAsync(_manualPath, _cts.Token);
        if (_disposed) return;

        _currentPage = 1;
        await RenderCurrentPdfPageAsync();
    }

    private async Task GoToPageAsync(int targetPage)
    {
        if (_disposed || _isImageManual) return;
        if (targetPage < 1) return;
        if (_totalPages.HasValue && targetPage > _totalPages.Value) return;
        if (targetPage == _currentPage && _currentBitmap is not null) return;

        _currentPage = targetPage;
        await RenderCurrentPdfPageAsync();
    }

    private async Task AdjustZoomAsync(double delta)
    {
        if (_disposed) return;
        _fitWidth = false;
        _zoom = Math.Clamp(Math.Round(_zoom + delta, 2), 0.5, 2.5);
        if (_isImageManual)
        {
            ApplyImageDisplaySize();
            UpdateNavigationState();
        }
        else if (_pdfBackend != PdfBackendKind.None)
        {
            await RenderCurrentPdfPageAsync();
        }
    }

    private async Task ToggleFitWidthAsync()
    {
        if (_disposed) return;
        _fitWidth = !_fitWidth;
        if (_fitWidth) _zoom = 1.0;
        if (_isImageManual)
        {
            ApplyImageDisplaySize();
            UpdateNavigationState();
        }
        else if (_pdfBackend != PdfBackendKind.None)
        {
            await RenderCurrentPdfPageAsync();
        }
    }

    private async Task RenderCurrentPdfPageAsync()
    {
        if (_disposed || _pdfBackend == PdfBackendKind.None || string.IsNullOrWhiteSpace(_pdfBackendExecutable))
            return;

        var dpi = _fitWidth ? 150 : Math.Clamp((int)Math.Round(150 * _zoom), 90, 300);
        var cacheKey = (_currentPage, dpi);
        _pageStatus.Text = $"Rendering page {_currentPage}{(_totalPages.HasValue ? $" / {_totalPages.Value}" : "")}…";
        SetNavButtonsEnabled(false);

        try
        {
            if (!_renderedPageCache.TryGetValue(cacheKey, out var renderedPng) || !File.Exists(renderedPng))
            {
                renderedPng = await RasterizePdfPageAsync(_pdfBackend, _pdfBackendExecutable, _manualPath, _currentPage, dpi, _tempSessionDir, _cts.Token);
                if (_disposed) return;
                if (renderedPng is null || !File.Exists(renderedPng))
                {
                    if (_currentPage > 1 && !_totalPages.HasValue)
                    {
                        _totalPages = _currentPage - 1;
                        _currentPage = _totalPages.Value;
                        UpdateNavigationState();
                        return;
                    }
                    ShowFallback($"Could not render page {_currentPage} of '{Path.GetFileName(_manualPath)}'.");
                    return;
                }
                _renderedPageCache[cacheKey] = renderedPng;
            }

            await LoadImageFileAsync(renderedPng);
            if (_disposed) return;
            _fallbackPanel.IsVisible = false;
            _scrollViewer.IsVisible = true;
            _scrollViewer.Offset = new Vector(0, 0);
            UpdateNavigationState();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed) ShowFallback($"Failed to render PDF page: {ex.Message}");
        }
    }

    private async Task LoadImageFileAsync(string imagePath)
    {
        var bitmap = await Task.Run(() =>
        {
            using var stream = File.OpenRead(imagePath);
            return new Bitmap(stream);
        }, _cts.Token);

        if (_disposed)
        {
            bitmap.Dispose();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var previous = _currentBitmap;
            _currentBitmap = bitmap;
            _pageImage.Source = bitmap;
            previous?.Dispose();
            ApplyImageDisplaySize();
        });
    }

    private void ApplyImageDisplaySize()
    {
        if (_currentBitmap is null) return;
        var pixelSize = _currentBitmap.PixelSize;
        if (pixelSize.Width <= 0 || pixelSize.Height <= 0) return;

        if (_fitWidth)
        {
            var viewportWidth = Math.Max(320, _scrollViewer.Bounds.Width - 28);
            var scale = viewportWidth / pixelSize.Width;
            _pageImage.Width = viewportWidth;
            _pageImage.Height = pixelSize.Height * scale;
        }
        else
        {
            _pageImage.Width = pixelSize.Width * _zoom;
            _pageImage.Height = pixelSize.Height * _zoom;
        }
    }

    private void UpdateNavigationState()
    {
        var zoomLabel = _fitWidth ? "Fit Width" : $"{(int)Math.Round(_zoom * 100)}%";
        if (_isImageManual)
        {
            _pageStatus.Text = $"{Path.GetFileName(_manualPath)} · {zoomLabel}";
            _prevBtn.IsEnabled = false;
            _nextBtn.IsEnabled = false;
        }
        else
        {
            var totalLabel = _totalPages.HasValue ? _totalPages.Value.ToString(CultureInfo.InvariantCulture) : "?";
            _pageStatus.Text = $"Page {_currentPage} / {totalLabel} · {zoomLabel}";
            _prevBtn.IsEnabled = _currentPage > 1;
            _nextBtn.IsEnabled = !_totalPages.HasValue || _currentPage < _totalPages.Value;
        }
        _zoomOutBtn.IsEnabled = _currentBitmap is not null;
        _zoomInBtn.IsEnabled = _currentBitmap is not null;
        _fitWidthBtn.IsEnabled = _currentBitmap is not null;
    }

    private void SetNavButtonsEnabled(bool enabled)
    {
        _prevBtn.IsEnabled = enabled;
        _nextBtn.IsEnabled = enabled;
        _zoomOutBtn.IsEnabled = enabled;
        _zoomInBtn.IsEnabled = enabled;
        _fitWidthBtn.IsEnabled = enabled;
    }

    private void ShowFallback(string message)
    {
        _scrollViewer.IsVisible = false;
        _fallbackMessage.Text = message;
        _fallbackPanel.IsVisible = true;
        _pageStatus.Text = Path.GetFileName(_manualPath);
        SetNavButtonsEnabled(false);
    }

    private void OpenInExternalViewer()
    {
        if (!File.Exists(_manualPath))
        {
            _pageStatus.Text = "Manual file not found.";
            return;
        }
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(_manualPath);
                Process.Start(psi)?.Dispose();
            }
            else
            {
                Process.Start(new ProcessStartInfo(_manualPath) { UseShellExecute = true })?.Dispose();
            }
            _pageStatus.Text = $"Opened externally: {Path.GetFileName(_manualPath)}";
        }
        catch (Exception ex)
        {
            _pageStatus.Text = $"Could not open external viewer: {ex.Message}";
        }
    }

    private void CleanupTempSessionDir()
    {
        try
        {
            if (Directory.Exists(_tempSessionDir))
                Directory.Delete(_tempSessionDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning("RomManualViewer", $"Could not clean temp manual cache '{_tempSessionDir}'.", ex);
        }
    }

    private static (PdfBackendKind Backend, string? Executable) DetectPdfBackend()
    {
        if (LocateOnPath("pdftoppm") is { } pdftoppm) return (PdfBackendKind.Pdftoppm, pdftoppm);
        if (LocateOnPath("mutool") is { } mutool) return (PdfBackendKind.Mutool, mutool);
        if (LocateOnPath("gs") is { } gs) return (PdfBackendKind.Ghostscript, gs);
        if (OperatingSystem.IsWindows() && LocateOnPath("gswin64c") is { } gswin) return (PdfBackendKind.Ghostscript, gswin);
        return (PdfBackendKind.None, null);
    }

    private static async Task<int?> DetectPdfPageCountAsync(string pdfPath, CancellationToken ct)
    {
        if (LocateOnPath("pdfinfo") is { } pdfinfo)
        {
            var output = await RunToolCaptureOutputAsync(pdfinfo, [pdfPath], ct);
            if (output is not null)
            {
                var match = PagesLineRegex().Match(output);
                if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages) && pages > 0)
                    return pages;
            }
        }

        if (LocateOnPath("mutool") is { } mutool)
        {
            var output = await RunToolCaptureOutputAsync(mutool, ["info", pdfPath], ct);
            if (output is not null)
            {
                var match = PagesLineRegex().Match(output);
                if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages) && pages > 0)
                    return pages;
            }
        }

        if (LocateOnPath("gs") is { } gs)
        {
            var escaped = pdfPath.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            var output = await RunToolCaptureOutputAsync(gs, ["-q", "-dNODISPLAY", "-c", $"({escaped}) (r) file runpdfbegin pdfpagecount = quit"], ct);
            if (output is not null && int.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages) && pages > 0)
                return pages;
        }

        return null;
    }

    private static async Task<string?> RasterizePdfPageAsync(
        PdfBackendKind backend,
        string executable,
        string pdfPath,
        int pageNumber,
        int dpi,
        string outputDir,
        CancellationToken ct)
    {
        var pageStr = pageNumber.ToString(CultureInfo.InvariantCulture);
        var dpiStr = dpi.ToString(CultureInfo.InvariantCulture);
        var outPrefix = Path.Combine(outputDir, $"page_{pageNumber}_{dpi}");
        var outPng = outPrefix + ".png";

        IReadOnlyList<string> args = backend switch
        {
            PdfBackendKind.Pdftoppm => ["-png", "-r", dpiStr, "-f", pageStr, "-l", pageStr, "-singlefile", pdfPath, outPrefix],
            PdfBackendKind.Mutool => ["draw", "-F", "png", "-r", dpiStr, "-o", outPng, pdfPath, pageStr],
            PdfBackendKind.Ghostscript => ["-q", "-dNOPAUSE", "-dBATCH", "-sDEVICE=png16m", $"-r{dpiStr}", $"-dFirstPage={pageStr}", $"-dLastPage={pageStr}", $"-sOutputFile={outPng}", pdfPath],
            _ => []
        };

        var exitCode = await RunToolAsync(executable, args, ct);
        return exitCode == 0 && File.Exists(outPng) ? outPng : null;
    }

    private static async Task<int> RunToolAsync(string executable, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return -1;
        var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
        await Task.WhenAll(stdout, stderr, proc.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static async Task<string?> RunToolCaptureOutputAsync(string executable, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, proc.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return proc.ExitCode == 0 ? await stdout.ConfigureAwait(false) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? LocateOnPath(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, command);
            if (File.Exists(candidate)) return candidate;
            if (OperatingSystem.IsWindows() && !command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var exeCandidate = candidate + ".exe";
                if (File.Exists(exeCandidate)) return exeCandidate;
            }
        }
        return null;
    }

    [GeneratedRegex(@"Pages:\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PagesLineRegex();
}
