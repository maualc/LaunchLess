using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia.Controls;

/// <summary>
/// Reusable Chromium Embedded Framework (CEF) Off-Screen Rendering control for Avalonia.
/// Renders BGRA8888 frames onto an Avalonia <see cref="WriteableBitmap"/> with zero native window
/// airspace issues across Wayland, X11, Gamescope, Desktop, Console Mode, and In-Game Overlay.
/// </summary>
public sealed class LinuxWebViewControl : UserControl, IAsyncDisposable
{
    private static readonly ConditionalWeakTable<CefOffscreenRuntime, IDisposable> ActivePumps = new();

    private readonly CefOffscreenRuntime _cefRuntime;
    private readonly XdgPlatformPaths _paths;
    private readonly string _profileKey;
    private readonly Func<Uri, bool>? _navigationFilter;
    private readonly Image _surface;
    private readonly Border _installOverlay;
    private readonly ProgressBar _installProgress;
    private readonly TextBlock _installStatus;
    private readonly Button _installButton;
    private readonly Button _externalButton;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);

    private ICefWebSession? _session;
    private WriteableBitmap? _bitmap;
    private byte[] _stagingBuffer = [];
    private string _pendingUrl;
    private string _currentUrl;
    private string _pageTitle = string.Empty;
    private bool _isLoading;
    private bool _canGoBack;
    private bool _canGoForward;
    private int _frameRenderQueued;
    private int _lastPointerX;
    private int _lastPointerY;
    private bool _installing;
    private bool _disposed;

    public LinuxWebViewControl(
        CefOffscreenRuntime cefRuntime,
        XdgPlatformPaths? paths = null,
        string profileKey = "browser",
        string? initialUrl = null,
        Func<Uri, bool>? navigationFilter = null)
    {
        _cefRuntime = cefRuntime ?? throw new ArgumentNullException(nameof(cefRuntime));
        _paths = paths ?? XdgPlatformPaths.Resolve();
        _profileKey = CefOffscreenRuntime.ValidateProfileKey(string.IsNullOrWhiteSpace(profileKey) ? "browser" : profileKey);
        _navigationFilter = navigationFilter;
        _pendingUrl = string.IsNullOrWhiteSpace(initialUrl) ? "about:blank" : initialUrl.Trim();
        _currentUrl = _pendingUrl;

        Focusable = true;
        ClipToBounds = true;

        var palette = AvaloniaAppearanceService.Current;
        var canvasBrush = AvaloniaAppearanceService.Brush(palette, "CanvasBrush", "#14161A");
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1B1F27");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#2B313D");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");

        _surface = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = true
        };

        _installProgress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 8,
            IsVisible = false
        };

        _installStatus = new TextBlock
        {
            Text = "Optional ~140 MB Chromium component verified with SHA-256.",
            Foreground = mutedBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        _installButton = new Button
        {
            Content = "Download & Install CEF Runtime",
            Classes = { "accent" },
            Padding = new Thickness(16, 8)
        };
        _installButton.Click += async (_, _) => await InstallCefRuntimeAsync();

        _externalButton = new Button
        {
            Content = "Open in External Browser",
            Padding = new Thickness(14, 8)
        };
        _externalButton.Click += async (_, _) => await OpenInExternalBrowserAsync(_pendingUrl);

        var card = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(28, 24),
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Embedded Chromium Browser (CEF OSR)",
                        FontSize = 19,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = textBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = "The Chromium Embedded Framework (CEF) runtime is an optional ~140 MB off-screen browser component used for integrated storefronts, Steam Chat, and sign-in flows across Wayland, X11, and Gamescope.",
                        Foreground = mutedBrush,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center
                    },
                    _installProgress,
                    _installStatus,
                    new WrapPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        ItemSpacing = 10,
                        LineSpacing = 8,
                        Children = { _installButton, _externalButton }
                    }
                }
            }
        };

        _installOverlay = new Border
        {
            Background = canvasBrush,
            Child = card,
            IsVisible = !_cefRuntime.IsAvailable
        };

        var root = new Grid
        {
            Background = canvasBrush,
            Children = { _surface, _installOverlay }
        };

        Content = root;

        AttachedToVisualTree += OnAttachedToVisualTree;
        SizeChanged += OnViewportSizeChanged;
        GotFocus += OnWebViewGotFocus;
        LostFocus += OnWebViewLostFocus;
    }

    private void OnWebViewGotFocus(object? sender, EventArgs e)
    {
        if (_disposed || _installOverlay.IsVisible || _session is not { IsDisposed: false } session) return;
        try { session.SetFocus(true); } catch { }
    }

    private void OnWebViewLostFocus(object? sender, EventArgs e)
    {
        if (_disposed || _session is not { IsDisposed: false } session) return;
        try { session.SetFocus(false); } catch { }
    }

    [SupportedOSPlatform("linux")]
    public LinuxWebViewControl(
        AvaloniaCoreServices services,
        string profileKey = "browser",
        string? initialUrl = null,
        Func<Uri, bool>? navigationFilter = null)
        : this(
            (services ?? throw new ArgumentNullException(nameof(services))).CefRuntime,
            services.Platform.Paths as XdgPlatformPaths ?? XdgPlatformPaths.Resolve(),
            profileKey,
            initialUrl,
            navigationFilter)
    {
    }

    public string CurrentUrl => _session?.CurrentUrl ?? _currentUrl;
    public string PageTitle => _session?.Title ?? _pageTitle;
    public bool IsLoading => _session?.IsLoading ?? _isLoading;
    public bool CanGoBack => _session?.CanGoBack ?? _canGoBack;
    public bool CanGoForward => _session?.CanGoForward ?? _canGoForward;
    public ICefWebSession? Session => _session;

    public event EventHandler<CefNavigationStateChangedEventArgs>? NavigationStateChanged;
    public event EventHandler<CefPopupRequestedEventArgs>? PopupRequested;
    public event EventHandler<ICefWebSession>? SessionReady;
    public event EventHandler<bool>? EditableTextFieldFocusChanged;

    private const string EditableFieldMonitorScript = """
        (() => {
            if (window.__launchlessOskHooked) return;
            window.__launchlessOskHooked = true;
            let last = false;
            const isEditable = el => {
                if (!el || el.disabled || el.readOnly) return false;
                if (el instanceof HTMLTextAreaElement) return true;
                if (el instanceof HTMLInputElement)
                    return /^(text|search|email|password|tel|url|number)$/i.test(el.type || 'text');
                return Boolean(el.isContentEditable && (el.contentEditable === 'true' || el.contentEditable === 'plaintext-only'));
            };
            const report = active => {
                if (active === last) return;
                last = active;
                try { console.debug(active ? '__LL_OSK__:1' : '__LL_OSK__:0'); } catch {}
            };
            const probe = () => report(isEditable(document.activeElement));
            document.addEventListener('focusin', () => setTimeout(probe, 0), true);
            document.addEventListener('click', () => setTimeout(() => {
                if (isEditable(document.activeElement)) { last = false; report(true); }
                else report(false);
            }, 0), true);
            document.addEventListener('focusout', () => setTimeout(probe, 30), true);
        })();
        """;

    public void Navigate(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var normalized = NormalizeUrl(url);
        _pendingUrl = normalized;
        _currentUrl = normalized;
        if (_session is { IsDisposed: false } session)
        {
            session.Navigate(normalized);
        }
        else if (_cefRuntime.IsAvailable && !_disposed)
        {
            _ = EnsureSessionAsync();
        }
    }

    public void GoBack() => _session?.GoBack();
    public void GoForward() => _session?.GoForward();
    public void Reload() => _session?.Reload(ignoreCache: false);
    public void Reload(bool ignoreCache) => _session?.Reload(ignoreCache);
    public void Stop() => _session?.Stop();

    public void SetHidden(bool hidden) => _session?.SetHidden(hidden);

    #region Virtual Pointer & On-Screen Keyboard Injection (Console Mode / Overlay)

    public void InjectVirtualPointerMove(double x, double y)
    {
        if (_session is not { IsDisposed: false } session) return;
        var ix = ClampCoordinate(x, Bounds.Width);
        var iy = ClampCoordinate(y, Bounds.Height);
        _lastPointerX = ix;
        _lastPointerY = iy;
        session.SendMouseMove(ix, iy, mouseLeave: false, CefInputModifiers.None);
    }

    public void InjectVirtualClick(double x, double y, CefMouseButton button = CefMouseButton.Left, int clickCount = 1)
    {
        if (_session is not { IsDisposed: false } session) return;
        var ix = ClampCoordinate(x, Bounds.Width);
        var iy = ClampCoordinate(y, Bounds.Height);
        _lastPointerX = ix;
        _lastPointerY = iy;
        session.SetFocus(true);
        session.SendMouseMove(ix, iy, mouseLeave: false, CefInputModifiers.None);
        var pressedMod = button switch
        {
            CefMouseButton.Left => CefInputModifiers.LeftMouseButton,
            CefMouseButton.Middle => CefInputModifiers.MiddleMouseButton,
            CefMouseButton.Right => CefInputModifiers.RightMouseButton,
            _ => CefInputModifiers.None
        };
        session.SendMouseButton(ix, iy, button, isUp: false, Math.Max(1, clickCount), pressedMod);
        session.SendMouseButton(ix, iy, button, isUp: true, Math.Max(1, clickCount), CefInputModifiers.None);
    }

    public void InjectVirtualScroll(double x, double y, int deltaX, int deltaY)
    {
        if (_session is not { IsDisposed: false } session) return;
        var ix = ClampCoordinate(x, Bounds.Width);
        var iy = ClampCoordinate(y, Bounds.Height);
        session.SendMouseWheel(ix, iy, deltaX, deltaY, CefInputModifiers.None);
    }

    public void InjectText(string text)
    {
        if (string.IsNullOrEmpty(text) || _session is not { IsDisposed: false } session) return;
        session.SetFocus(true);
        var hasSurrogate = false;
        foreach (var ch in text)
        {
            if (char.IsSurrogate(ch)) { hasSurrogate = true; break; }
        }
        if (hasSurrogate)
        {
            session.CommitText(text);
        }
        else
        {
            foreach (var ch in text)
                session.SendChar(ch, CefInputModifiers.None);
        }
    }

    public void InjectVirtualKey(int windowsVirtualKey)
    {
        if (_session is not { IsDisposed: false } session) return;
        session.SetFocus(true);
        session.SendKey(CefKeyAction.RawKeyDown, windowsVirtualKey, 0, modifiers: CefInputModifiers.None);
        if (windowsVirtualKey == 0x0D)
            session.SendKey(CefKeyAction.Char, '\r', 0, '\r', CefInputModifiers.None);
        session.SendKey(CefKeyAction.KeyUp, windowsVirtualKey, 0, modifiers: CefInputModifiers.None);
    }

    #endregion

    public async Task<bool> EnsureSessionAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        if (_session is { IsDisposed: false }) return true;
        if (!_cefRuntime.IsAvailable)
        {
            Dispatcher.UIThread.Post(() => _installOverlay.IsVisible = true);
            return false;
        }

        try { await _initGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        try
        {
            if (_disposed) return false;
            if (_session is { IsDisposed: false }) return true;

            var (width, height, scale) = await Dispatcher.UIThread.InvokeAsync(ReadViewportMetrics);
            Uri.TryCreate(_pendingUrl, UriKind.Absolute, out var initialUri);

            _cefRuntime.ConfigureUiThreadDispatcher(
                action => Dispatcher.UIThread.InvokeAsync(action).GetTask(),
                action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));

            var created = await _cefRuntime.CreateSessionAsync(
                _profileKey,
                initialUri,
                width,
                height,
                scale,
                _navigationFilter,
                ct).ConfigureAwait(false);

            if (_disposed || ct.IsCancellationRequested)
            {
                try { await created.DisposeAsync().ConfigureAwait(false); } catch { }
                return false;
            }

            EnsureMessageLoopPumpStarted(_cefRuntime);

            created.FrameUpdated += OnSessionFrameUpdated;
            created.NavigationStateChanged += OnSessionNavigationStateChanged;
            created.PopupRequested += OnSessionPopupRequested;
            created.ConsoleMessageReceived += OnSessionConsoleMessageReceived;

            _session = created;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;
                _installOverlay.IsVisible = false;
                if (IsFocused) created.SetFocus(true);
                SessionReady?.Invoke(this, created);
            });
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return false;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxWebViewControl", "Failed to initialize CEF off-screen session.", ex);
            Dispatcher.UIThread.Post(() =>
            {
                _installStatus.Text = $"Could not start CEF runtime: {ex.Message}";
                _installOverlay.IsVisible = true;
            });
            return false;
        }
        finally
        {
            _initGate.Release();
        }
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_disposed) return;
        if (_cefRuntime.IsAvailable && _session is null)
            _ = EnsureSessionAsync(_lifetime.Token);
        else
            ForwardViewportSize();
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ForwardViewportSize();
    }

    private void ForwardViewportSize()
    {
        if (_session is not { IsDisposed: false } session) return;
        var (w, h, scale) = ReadViewportMetrics();
        if (w > 0 && h > 0)
            session.Resize(w, h, scale);
    }

    private (int Width, int Height, float Scale) ReadViewportMetrics()
    {
        var scale = (float)(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
        if (scale is <= 0.25f or > 4.0f) scale = 1.0f;
        var width = Bounds.Width > 1 ? (int)Math.Round(Bounds.Width) : 1280;
        var height = Bounds.Height > 1 ? (int)Math.Round(Bounds.Height) : 800;
        return (Math.Max(1, width), Math.Max(1, height), scale);
    }

    private void OnSessionFrameUpdated(object? sender, CefFrameUpdatedEventArgs e)
    {
        if (_disposed || Interlocked.Exchange(ref _frameRenderQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(RenderLatestFrame, DispatcherPriority.Render);
    }

    private void RenderLatestFrame()
    {
        Interlocked.Exchange(ref _frameRenderQueued, 0);
        if (_disposed || _session is not { IsDisposed: false } session) return;

        var width = session.Width;
        var height = session.Height;
        var scale = session.DeviceScaleFactor;
        if (width <= 0 || height <= 0) return;

        // First probe actual frame pixel dimensions using a staging copy so HiDPI frames match WriteableBitmap size.
        var pixelEstimate = Math.Max(width, 1) * Math.Max(height, 1) * 4;
        var scaledEstimate = (int)Math.Ceiling(width * Math.Max(1f, scale)) * (int)Math.Ceiling(height * Math.Max(1f, scale)) * 4;
        var required = Math.Max(pixelEstimate, scaledEstimate);
        if (_stagingBuffer.Length < required)
            _stagingBuffer = new byte[required];

        if (!session.TryCopyLatestFrame(_stagingBuffer, out var frameW, out var frameH) || frameW <= 0 || frameH <= 0)
        {
            if (frameW > 0 && frameH > 0)
            {
                var needed = checked(frameW * frameH * 4);
                if (_stagingBuffer.Length < needed)
                    _stagingBuffer = new byte[needed];
                if (!session.TryCopyLatestFrame(_stagingBuffer, out frameW, out frameH) || frameW <= 0 || frameH <= 0)
                    return;
            }
            else
            {
                return;
            }
        }

        var dpi = 96.0 * Math.Clamp(scale, 0.5f, 4.0f);
        if (_bitmap is null || _bitmap.PixelSize.Width != frameW || _bitmap.PixelSize.Height != frameH)
        {
            var old = _bitmap;
            _bitmap = new WriteableBitmap(
                new PixelSize(frameW, frameH),
                new Vector(dpi, dpi),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
            _surface.Source = _bitmap;
            old?.Dispose();
        }

        using (var fb = _bitmap.Lock())
        {
            var srcRowBytes = frameW * 4;
            if (fb.RowBytes == srcRowBytes)
            {
                Marshal.Copy(_stagingBuffer, 0, fb.Address, srcRowBytes * frameH);
            }
            else
            {
                var copyBytes = Math.Min(srcRowBytes, fb.RowBytes);
                for (var row = 0; row < frameH; row++)
                {
                    Marshal.Copy(_stagingBuffer, row * srcRowBytes, fb.Address + row * fb.RowBytes, copyBytes);
                }
            }
        }

        _surface.InvalidateVisual();
    }

    private void OnSessionNavigationStateChanged(object? sender, CefNavigationStateChangedEventArgs e)
    {
        _currentUrl = e.CurrentUrl;
        _pageTitle = e.Title;
        _isLoading = e.IsLoading;
        _canGoBack = e.CanGoBack;
        _canGoForward = e.CanGoForward;
        if (!e.IsLoading && _session is { IsDisposed: false } session
            && Uri.TryCreate(e.CurrentUrl, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            _ = session.ExecuteJavaScriptAsync(EditableFieldMonitorScript, "launchless://osk-monitor", _lifetime.Token);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                NavigationStateChanged?.Invoke(this, e);
        });
    }

    private void OnSessionConsoleMessageReceived(object? sender, CefConsoleMessageEventArgs e)
    {
        if (string.Equals(e.Message, "__LL_OSK__:1", StringComparison.Ordinal))
        {
            Dispatcher.UIThread.Post(() => { if (!_disposed) EditableTextFieldFocusChanged?.Invoke(this, true); });
        }
        else if (string.Equals(e.Message, "__LL_OSK__:0", StringComparison.Ordinal))
        {
            Dispatcher.UIThread.Post(() => { if (!_disposed) EditableTextFieldFocusChanged?.Invoke(this, false); });
        }
    }

    private void OnSessionPopupRequested(object? sender, CefPopupRequestedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                PopupRequested?.Invoke(this, e);
        });
    }

    #region Pointer, Keyboard, Focus & Clipboard Forwarding

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_disposed || TopLevel.GetTopLevel(this) is null || _session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        try
        {
            var pos = e.GetPosition(_surface);
            var x = ClampCoordinate(pos.X, Bounds.Width);
            var y = ClampCoordinate(pos.Y, Bounds.Height);
            _lastPointerX = x;
            _lastPointerY = y;
            var mods = ToCefModifiers(e.KeyModifiers, e.GetCurrentPoint(_surface).Properties);
            session.SendMouseMove(x, y, mouseLeave: false, mods);
        }
        catch { }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_disposed || TopLevel.GetTopLevel(this) is null || _session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        try
        {
            var mods = ToCefModifiers(e.KeyModifiers, e.GetCurrentPoint(_surface).Properties);
            session.SendMouseMove(_lastPointerX, _lastPointerY, mouseLeave: true, mods);
        }
        catch { }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_disposed || TopLevel.GetTopLevel(this) is null || _session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        try
        {
            Focus();
            session.SetFocus(true);

            var point = e.GetCurrentPoint(_surface);
            var pos = point.Position;
            var x = ClampCoordinate(pos.X, Bounds.Width);
            var y = ClampCoordinate(pos.Y, Bounds.Height);
            _lastPointerX = x;
            _lastPointerY = y;

            var button = MapPressedButton(point.Properties.PointerUpdateKind);
            if (button is null) return;

            var mods = ToCefModifiers(e.KeyModifiers, point.Properties);
            session.SendMouseButton(x, y, button.Value, isUp: false, Math.Clamp(e.ClickCount, 1, 3), mods);
            e.Handled = true;
        }
        catch { }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_disposed || TopLevel.GetTopLevel(this) is null || _session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        try
        {
            var point = e.GetCurrentPoint(_surface);
            var pos = point.Position;
            var x = ClampCoordinate(pos.X, Bounds.Width);
            var y = ClampCoordinate(pos.Y, Bounds.Height);
            _lastPointerX = x;
            _lastPointerY = y;

            var button = MapReleasedButton(point.Properties.PointerUpdateKind);
            if (button is null) return;

            var mods = ToCefModifiers(e.KeyModifiers, point.Properties);
            session.SendMouseButton(x, y, button.Value, isUp: true, clickCount: 1, mods);
            e.Handled = true;
        }
        catch { }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_disposed || TopLevel.GetTopLevel(this) is null || _session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        try
        {
            var pos = e.GetPosition(_surface);
            var x = ClampCoordinate(pos.X, Bounds.Width);
            var y = ClampCoordinate(pos.Y, Bounds.Height);
            var mods = ToCefModifiers(e.KeyModifiers, e.GetCurrentPoint(_surface).Properties);
            var deltaX = (int)Math.Round(e.Delta.X * 120.0);
            var deltaY = (int)Math.Round(e.Delta.Y * 120.0);
            session.SendMouseWheel(x, y, deltaX, deltaY, mods);
            e.Handled = true;
        }
        catch { }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            switch (e.Key)
            {
                case Key.C: session.Copy(); e.Handled = true; return;
                case Key.V: session.Paste(); e.Handled = true; return;
                case Key.X: session.Cut(); e.Handled = true; return;
                case Key.A: session.SelectAll(); e.Handled = true; return;
                case Key.Z when shift: session.Redo(); e.Handled = true; return;
                case Key.Z: session.Undo(); e.Handled = true; return;
                case Key.Y: session.Redo(); e.Handled = true; return;
            }
        }

        var mods = ToCefModifiers(e.KeyModifiers, null);
        var vk = MapKeyToWindowsVirtualKey(e.Key);
        if (vk != 0)
        {
            var scanCode = (int)(e.PlatformKeyInfo?.ScanCode ?? 0);
            session.SendKey(CefKeyAction.RawKeyDown, vk, scanCode, modifiers: mods);
            if (e.Key is Key.Enter or Key.Return)
                session.SendKey(CefKeyAction.Char, '\r', scanCode, '\r', mods);
            // Leave printable/OEM/dead keys unhandled so Avalonia always emits TextInput on X11 and Wayland.
            e.Handled = IsNonTextKey(e.Key, e.KeyModifiers);
        }
    }

    private static bool IsNonTextKey(Key key, KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Meta)) return true;
        if (modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Alt)) return true;
        return key is Key.Back or Key.Tab or Key.Return or Key.Enter or Key.Escape
            or Key.Delete or Key.Insert or Key.Left or Key.Right or Key.Up or Key.Down
            or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Pause or Key.CapsLock
            or (>= Key.F1 and <= Key.F12);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;

        var mods = ToCefModifiers(e.KeyModifiers, null);
        var vk = MapKeyToWindowsVirtualKey(e.Key);
        if (vk != 0)
        {
            session.SendKey(CefKeyAction.KeyUp, vk, (int)(e.PlatformKeyInfo?.ScanCode ?? 0), modifiers: mods);
            e.Handled = true;
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_session is not { IsDisposed: false } session || _installOverlay.IsVisible) return;
        if (string.IsNullOrEmpty(e.Text)) return;

        // Use CEF_KEYEVENT_CHAR for BMP characters (works reliably across main frames and cross-origin login iframes
        // such as Ubisoft/Rockstar/EA without triggering OSR ime_commit_text bugs); use CommitText for surrogate pairs.
        var hasSurrogate = false;
        foreach (var ch in e.Text)
        {
            if (char.IsSurrogate(ch)) { hasSurrogate = true; break; }
        }
        if (hasSurrogate)
        {
            session.CommitText(e.Text);
        }
        else
        {
            foreach (var ch in e.Text)
            {
                if (!char.IsControl(ch))
                    session.SendChar(ch, CefInputModifiers.None);
            }
        }

        e.Handled = true;
    }

    #endregion

    #region On-Demand CEF Runtime Installer & External Fallback

    private async Task InstallCefRuntimeAsync()
    {
        if (_installing || _disposed) return;
        _installing = true;
        _installButton.IsEnabled = false;
        _installProgress.IsVisible = true;
        _installProgress.Value = 0;
        _installStatus.Text = "Resolving latest stable Chromium Embedded Framework release…";

        try
        {
            using var installer = new CefRuntimeInstaller(_paths);
            var progress = new Progress<CefInstallProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _installProgress.Value = Math.Clamp(p.ProgressFraction * 100.0, 0, 100);
                _installStatus.Text = p.Message;
            }));

            var location = await installer.InstallAsync(descriptor: null, progress, _lifetime.Token);
            _installProgress.Value = 100;
            _installStatus.Text = $"CEF {location.Version ?? "runtime"} installed and verified. Starting browser…";

            if (!await EnsureSessionAsync(_lifetime.Token))
                _installButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            _installStatus.Text = "CEF installation cancelled.";
            _installButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxWebViewControl", "CEF on-demand installation failed.", ex);
            _installStatus.Text = $"Installation failed: {ex.Message}";
            _installButton.IsEnabled = true;
        }
        finally
        {
            _installing = false;
        }
    }

    private static async Task OpenInExternalBrowserAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return;

        if (OperatingSystem.IsLinux())
        {
            if (await XdgPortalClient.TryOpenUriAsync(uri.AbsoluteUri))
                return;
            try
            {
                using var proc = Process.Start(new ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false,
                    ArgumentList = { uri.AbsoluteUri }
                });
                return;
            }
            catch { }
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    #endregion

    private static void EnsureMessageLoopPumpStarted(CefOffscreenRuntime runtime)
    {
        ActivePumps.GetValue(runtime, static rt =>
            rt.StartMessageLoopPump(work => Dispatcher.UIThread.Post(work, DispatcherPriority.Background)));
    }

    private static string NormalizeUrl(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return "about:blank";
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute)
            && absolute.Scheme is "http" or "https" or "about")
            return absolute.AbsoluteUri;
        if (!trimmed.Contains(' ') && trimmed.Contains('.'))
            return "https://" + trimmed;
        return "https://duckduckgo.com/?q=" + Uri.EscapeDataString(trimmed);
    }

    private static int ClampCoordinate(double value, double bound)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
        var max = bound > 1 ? (int)Math.Round(bound) : 1;
        return Math.Clamp((int)Math.Round(value), 0, max);
    }

    private static CefMouseButton? MapPressedButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed => CefMouseButton.Left,
        PointerUpdateKind.MiddleButtonPressed => CefMouseButton.Middle,
        PointerUpdateKind.RightButtonPressed => CefMouseButton.Right,
        _ => null
    };

    private static CefMouseButton? MapReleasedButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonReleased => CefMouseButton.Left,
        PointerUpdateKind.MiddleButtonReleased => CefMouseButton.Middle,
        PointerUpdateKind.RightButtonReleased => CefMouseButton.Right,
        _ => null
    };

    private static CefInputModifiers ToCefModifiers(KeyModifiers keys, PointerPointProperties? pointer)
    {
        var mods = CefInputModifiers.None;
        if (keys.HasFlag(KeyModifiers.Shift)) mods |= CefInputModifiers.ShiftDown;
        if (keys.HasFlag(KeyModifiers.Control)) mods |= CefInputModifiers.ControlDown;
        if (keys.HasFlag(KeyModifiers.Alt)) mods |= CefInputModifiers.AltDown;
        if (keys.HasFlag(KeyModifiers.Meta)) mods |= CefInputModifiers.CommandDown;
        if (pointer is { } p)
        {
            if (p.IsLeftButtonPressed) mods |= CefInputModifiers.LeftMouseButton;
            if (p.IsMiddleButtonPressed) mods |= CefInputModifiers.MiddleMouseButton;
            if (p.IsRightButtonPressed) mods |= CefInputModifiers.RightMouseButton;
        }
        return mods;
    }

    private static int MapKeyToWindowsVirtualKey(Key key) => key switch
    {
        Key.Back => 0x08,
        Key.Tab => 0x09,
        Key.Return => 0x0D,
        Key.LeftShift or Key.RightShift => 0x10,
        Key.LeftCtrl or Key.RightCtrl => 0x11,
        Key.LeftAlt or Key.RightAlt => 0x12,
        Key.Pause => 0x13,
        Key.CapsLock => 0x14,
        Key.Escape => 0x1B,
        Key.Space => 0x20,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        Key.End => 0x23,
        Key.Home => 0x24,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.Insert => 0x2D,
        Key.Delete => 0x2E,
        >= Key.D0 and <= Key.D9 => 0x30 + (key - Key.D0),
        >= Key.A and <= Key.Z => 0x41 + (key - Key.A),
        >= Key.NumPad0 and <= Key.NumPad9 => 0x60 + (key - Key.NumPad0),
        Key.Multiply => 0x6A,
        Key.Add => 0x6B,
        Key.Subtract => 0x6D,
        Key.Decimal => 0x6E,
        Key.Divide => 0x6F,
        >= Key.F1 and <= Key.F12 => 0x70 + (key - Key.F1),
        Key.OemSemicolon => 0xBA,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        Key.OemQuestion => 0xBF,
        Key.OemTilde => 0xC0,
        Key.OemOpenBrackets => 0xDB,
        Key.OemPipe => 0xDC,
        Key.OemCloseBrackets => 0xDD,
        Key.OemQuotes => 0xDE,
        _ => 0
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        AttachedToVisualTree -= OnAttachedToVisualTree;
        SizeChanged -= OnViewportSizeChanged;
        GotFocus -= OnWebViewGotFocus;
        LostFocus -= OnWebViewLostFocus;

        try { _lifetime.Cancel(); } catch { }

        await _initGate.WaitAsync().ConfigureAwait(false);
        var session = Interlocked.Exchange(ref _session, null);
        _initGate.Release();

        try { _lifetime.Dispose(); } catch { }

        if (session is not null)
        {
            session.FrameUpdated -= OnSessionFrameUpdated;
            session.NavigationStateChanged -= OnSessionNavigationStateChanged;
            session.PopupRequested -= OnSessionPopupRequested;
            session.ConsoleMessageReceived -= OnSessionConsoleMessageReceived;
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }

        Dispatcher.UIThread.Post(() =>
        {
            _surface.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
        });
    }
}
