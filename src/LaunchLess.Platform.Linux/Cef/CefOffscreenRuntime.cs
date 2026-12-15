using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux.Cef;

#region Public Event & Input Models

public sealed record CefDirtyRect(int X, int Y, int Width, int Height);

public sealed class CefFrameUpdatedEventArgs(
    byte[] buffer,
    int width,
    int height,
    float deviceScaleFactor,
    bool isPopup,
    IReadOnlyList<CefDirtyRect> dirtyRects) : EventArgs
{
    /// <summary>Tightly packed BGRA8888 pixel data (<c>Width * Height * 4</c> bytes).</summary>
    public byte[] Buffer { get; } = buffer;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public float DeviceScaleFactor { get; } = deviceScaleFactor;
    public bool IsPopup { get; } = isPopup;
    public IReadOnlyList<CefDirtyRect> DirtyRects { get; } = dirtyRects;
}

public enum CefMouseButton
{
    Left = 0,
    Middle = 1,
    Right = 2
}

public enum CefKeyAction
{
    RawKeyDown = 0,
    KeyDown = 1,
    KeyUp = 2,
    Char = 3
}

[Flags]
public enum CefInputModifiers : uint
{
    None = 0,
    CapsLockOn = 1 << 0,
    ShiftDown = 1 << 1,
    ControlDown = 1 << 2,
    AltDown = 1 << 3,
    LeftMouseButton = 1 << 4,
    MiddleMouseButton = 1 << 5,
    RightMouseButton = 1 << 6,
    CommandDown = 1 << 7,
    NumLockOn = 1 << 8,
    IsKeyPad = 1 << 9,
    IsLeft = 1 << 10,
    IsRight = 1 << 11,
    AltGrDown = 1 << 12
}

public sealed record CefCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    bool Secure,
    bool HttpOnly,
    DateTimeOffset? ExpiresUtc,
    CefCookieSameSite SameSite = CefCookieSameSite.Unspecified);

public sealed class CefPopupRequestedEventArgs(Uri targetUrl, bool userGesture) : EventArgs
{
    public Uri TargetUrl { get; } = targetUrl;
    public bool UserGesture { get; } = userGesture;
}

public sealed class CefDownloadRequestedEventArgs(
    Uri url,
    string suggestedFileName,
    string mimeType,
    long totalBytes) : EventArgs
{
    public Uri Url { get; } = url;
    public string SuggestedFileName { get; } = suggestedFileName;
    public string MimeType { get; } = mimeType;
    public long TotalBytes { get; } = totalBytes;
}

public sealed class CefConsoleMessageEventArgs(int level, string message, string source, int line) : EventArgs
{
    public int Level { get; } = level;
    public string Message { get; } = message;
    public string Source { get; } = source;
    public int Line { get; } = line;
}

public sealed class CefNavigationStateChangedEventArgs(
    string currentUrl,
    string title,
    bool isLoading,
    bool canGoBack,
    bool canGoForward) : EventArgs
{
    public string CurrentUrl { get; } = currentUrl;
    public string Title { get; } = title;
    public bool IsLoading { get; } = isLoading;
    public bool CanGoBack { get; } = canGoBack;
    public bool CanGoForward { get; } = canGoForward;
}

public sealed record CefRuntimeOptions(
    string RootCacheDirectory,
    string? UserAgent = null,
    string? Locale = null,
    int RemoteDebuggingPort = 0,
    int FrameRate = 60,
    bool NoSandbox = true,
    CefLogSeverity LogSeverity = CefLogSeverity.Warning);

#endregion

#region ICefWebSession Contract

/// <summary>
/// Abstraction over an off-screen rendered CEF browser instance, enabling Avalonia UI binding and
/// deterministic unit testing of storefront web capture flows without requiring <c>libcef.so</c>.
/// </summary>
public interface ICefWebSession : IAsyncDisposable
{
    string SessionId { get; }
    string ProfileKey { get; }
    string CurrentUrl { get; }
    string Title { get; }
    bool IsLoading { get; }
    bool CanGoBack { get; }
    bool CanGoForward { get; }
    int Width { get; }
    int Height { get; }
    float DeviceScaleFactor { get; }
    bool IsDisposed { get; }

    event EventHandler<CefFrameUpdatedEventArgs>? FrameUpdated;
    event EventHandler<CefNavigationStateChangedEventArgs>? NavigationStateChanged;
    event EventHandler<CefPopupRequestedEventArgs>? PopupRequested;
    event EventHandler<CefDownloadRequestedEventArgs>? DownloadRequested;
    event EventHandler<CefConsoleMessageEventArgs>? ConsoleMessageReceived;

    void Navigate(string url);
    void Navigate(Uri uri);
    Task<bool> NavigateAndWaitAsync(Uri uri, TimeSpan? timeout = null, CancellationToken ct = default);
    void GoBack();
    void GoForward();
    void Reload(bool ignoreCache = false);
    void Stop();

    void Resize(int width, int height, float deviceScaleFactor = 1.0f);
    void SetHidden(bool hidden);
    void Invalidate();
    bool TryCopyLatestFrame(Span<byte> destination, out int width, out int height);

    void SendMouseMove(int x, int y, bool mouseLeave = false, CefInputModifiers modifiers = CefInputModifiers.None);
    void SendMouseButton(int x, int y, CefMouseButton button, bool isUp, int clickCount = 1, CefInputModifiers modifiers = CefInputModifiers.None);
    void SendMouseWheel(int x, int y, int deltaX, int deltaY, CefInputModifiers modifiers = CefInputModifiers.None);
    void SendKey(CefKeyAction action, int windowsKeyCode, int nativeKeyCode, char character = '\0', CefInputModifiers modifiers = CefInputModifiers.None, bool isSystemKey = false);
    void SendChar(char character, CefInputModifiers modifiers = CefInputModifiers.None);
    void CommitText(string text);
    void SetFocus(bool focused);
    void Copy();
    void Paste();
    void SelectAll();
    void Cut();
    void Undo();
    void Redo();

    Task ExecuteJavaScriptAsync(string script, string? scriptUrl = null, CancellationToken ct = default);
    Task<string?> EvaluateJavaScriptAsync(string expression, TimeSpan? timeout = null, CancellationToken ct = default);
    Task<IReadOnlyList<CefCookie>> GetCookiesAsync(string? url = null, bool includeHttpOnly = true, CancellationToken ct = default);
    Task<bool> SetCookieAsync(string url, CefCookie cookie, CancellationToken ct = default);
    Task<int> ClearCookiesAsync(string? url = null, string? cookieName = null, CancellationToken ct = default);
}

#endregion

#region CefOffscreenRuntime

/// <summary>
/// Lazy, on-demand CEF Off-Screen Rendering (OSR) runtime manager for Linux.
/// Works identically across Wayland, X11, and Gamescope with zero native window airspace issues.
/// </summary>
public sealed class CefOffscreenRuntime : IAsyncDisposable
{
    internal const string DefaultBrowserUserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36";

    private readonly XdgPlatformPaths _paths;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CefWebSession> _sessions = new(StringComparer.Ordinal);
    private sealed record BrowserRequestContext(nint Pointer, Task Ready);

    private readonly ConcurrentDictionary<string, BrowserRequestContext> _requestContexts = new(StringComparer.OrdinalIgnoreCase);

    private CefRuntimeLocation? _runtimeLocation;
    private CefNativeLibrary? _native;
    private CefMainArgsScope? _mainArgs;
    private nint _appPtr;
    private nint _browserProcessHandlerPtr;
    private CefRuntimeOptions _options;
    private Func<Action, Task>? _uiInvokeAsync;
    private Action<Action>? _uiPost;
    private IDisposable? _internalPump;
    private int _scheduledWorkPending;
    private int _inMessageLoopWork;
    private volatile bool _initialized;
    private volatile bool _disposed;
    private string? _lastInitError;

    public CefOffscreenRuntime(XdgPlatformPaths paths, CefRuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _options = options ?? new CefRuntimeOptions(Path.Combine(paths.CacheDirectory, "cef"));
    }

    /// <summary>
    /// Registers the host UI thread dispatcher (e.g. Avalonia Dispatcher.UIThread) so all single-threaded
    /// CEF lifecycle calls (cef_initialize, CreateBrowserSync, DoMessageLoopWork, cef_shutdown) run on the
    /// exact same thread as required by CEF_REQUIRE_UIT / OnInitThread.
    /// </summary>
    public void ConfigureUiThreadDispatcher(Func<Action, Task> invokeOnUiThread, Action<Action> postToUiThread)
    {
        ArgumentNullException.ThrowIfNull(invokeOnUiThread);
        ArgumentNullException.ThrowIfNull(postToUiThread);
        _uiInvokeAsync = invokeOnUiThread;
        _uiPost = postToUiThread;
    }

    internal bool IsInMessageLoopWork => Volatile.Read(ref _inMessageLoopWork) != 0;

    internal void PostToUiThread(Action action)
    {
        if (_uiPost is { } post) post(action);
        else action();
    }

    internal Task RunOnUiThreadAsync(Action action)
    {
        if (_uiInvokeAsync is { } invoke)
            return invoke(action);
        action();
        return Task.CompletedTask;
    }

    internal async Task<T> RunOnUiThreadAsync<T>(Func<T> func)
    {
        if (_uiInvokeAsync is { } invoke)
        {
            T result = default!;
            await invoke(() => result = func()).ConfigureAwait(false);
            return result;
        }
        return func();
    }

    internal void ScheduleExternalMessagePumpWork(long delayMs)
    {
        if (!_initialized || _disposed) return;
        if (delayMs <= 0)
        {
            if (Interlocked.Exchange(ref _scheduledWorkPending, 1) != 0) return;
            Action run = () =>
            {
                Interlocked.Exchange(ref _scheduledWorkPending, 0);
                DoMessageLoopWork();
            };
            if (_uiPost is { } post) post(run);
            else run();
            return;
        }

        var clamped = (int)Math.Clamp(delayMs, 1, 50);
        _ = Task.Delay(clamped).ContinueWith(_ =>
        {
            if (_disposed || !_initialized) return;
            if (_uiPost is { } post) post(DoMessageLoopWork);
            else DoMessageLoopWork();
        }, TaskScheduler.Default);
    }

    public CefRuntimeLocation? RuntimeLocation => _runtimeLocation ?? CefRuntimeInstaller.Detect(_paths);
    public bool IsAvailable => RuntimeLocation is not null;
    public bool IsInitialized => _initialized && !_disposed;
    public string RootCacheDirectory => _options.RootCacheDirectory;
    public string? LastInitializationError => _lastInitError;
    public int ActiveSessionCount => _sessions.Count;

    internal CefNativeLibrary? NativeLibrary => _native;
    internal CefRuntimeOptions Options => _options;

    /// <summary>
    /// Validates and resolves the isolated Chromium cache directory for a given storefront or profile key.
    /// Rejects path traversal or invalid characters.
    /// </summary>
    public string GetProfileCachePath(string profileKey)
    {
        var sanitized = ValidateProfileKey(profileKey);
        // Chromium only persists profiles directly under its user data directory.
        return Path.GetFullPath(Path.Combine(_options.RootCacheDirectory, "profile-" + sanitized));
    }

    private string GetLegacyProfileCachePath(string sanitizedProfile) =>
        Path.GetFullPath(Path.Combine(_options.RootCacheDirectory, "profiles", sanitizedProfile));

    public static string ValidateProfileKey(string profileKey)
    {
        if (string.IsNullOrWhiteSpace(profileKey))
            throw new ArgumentException("CEF profile key cannot be empty.", nameof(profileKey));
        var trimmed = profileKey.Trim();
        if (trimmed == "." || trimmed.Length > 80 || trimmed.Contains("..", StringComparison.Ordinal)
            || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw new ArgumentException($"Invalid CEF profile key '{profileKey}'.", nameof(profileKey));
        }
        return trimmed;
    }

    /// <summary>
    /// Lazily loads <c>libcef.so</c> and initializes CEF in off-screen rendering (windowless) mode with
    /// external message pump. Returns <c>false</c> cleanly if CEF is not installed or unavailable.
    /// </summary>
    public async Task<bool> EnsureInitializedAsync(CefRuntimeOptions? options = null, CancellationToken ct = default)
    {
        if (_disposed) return false;
        if (_initialized) return true;

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            if (_initialized) return true;
            if (options is not null) _options = options;

            if (!OperatingSystem.IsLinux())
            {
                _lastInitError = "CEF Linux OSR runtime can only initialize on Linux.";
                return false;
            }

            var location = CefRuntimeInstaller.Detect(_paths);
            if (location is null)
            {
                _lastInitError = "CEF runtime is not installed. Use CefRuntimeInstaller to install it on demand.";
                return false;
            }

            if (!CefNativeLibrary.TryLoad(location.LibCefPath, out var lib, out var loadError) || lib is null)
            {
                _lastInitError = loadError ?? "Failed to load libcef.so.";
                return false;
            }

            _runtimeLocation = location;
            _native = lib;

            Directory.CreateDirectory(_options.RootCacheDirectory);
            var defaultCache = Path.Combine(_options.RootCacheDirectory, "default");
            Directory.CreateDirectory(defaultCache);

            var initOk = await RunOnUiThreadAsync(() => InitializeNative(lib, location, defaultCache)).ConfigureAwait(false);
            if (!initOk)
            {
                _lastInitError = "cef_initialize returned failure (0).";
                await RunOnUiThreadAsync(CleanupFailedInit).ConfigureAwait(false);
                return false;
            }

            _lastInitError = null;
            _initialized = true;
            if (_uiPost is { } uiPost && _internalPump is null)
            {
                _internalPump = StartMessageLoopPump(uiPost);
            }
            return true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    private unsafe bool InitializeNative(CefNativeLibrary lib, CefRuntimeLocation location, string defaultCache)
    {
        var exePath = Environment.ProcessPath ?? "launchless";
        var subprocessPath = location.SubprocessExecutablePath ?? exePath;
        var fullRootCache = Path.GetFullPath(_options.RootCacheDirectory);
        var fullDefaultCache = Path.GetFullPath(defaultCache);
        var fullResources = Path.GetFullPath(location.ResourcesDirectory);
        var fullLocales = Path.GetFullPath(location.LocalesDirectory);

        _mainArgs = CefNativeHelpers.AllocMainArgs(exePath, []);
        var browserProcessHandler = CefNativeHelpers.AllocRefCounted<cef_browser_process_handler_t>(this);
        browserProcessHandler->on_schedule_message_pump_work = &OnScheduleMessagePumpWork;
        _browserProcessHandlerPtr = (nint)browserProcessHandler;

        var app = CefNativeHelpers.AllocRefCounted<cef_app_t>(this);
        app->on_before_command_line_processing = &OnBeforeCommandLineProcessing;
        app->get_browser_process_handler = &OnGetBrowserProcessHandler;
        _appPtr = (nint)app;

        var settings = new cef_settings_t
        {
            size = (nuint)sizeof(cef_settings_t),
            no_sandbox = _options.NoSandbox ? 1 : 0,
            multi_threaded_message_loop = 0,
            external_message_pump = 1,
            windowless_rendering_enabled = 1,
            command_line_args_disabled = 0,
            persist_session_cookies = 1,
            log_severity = _options.LogSeverity,
            log_items = CefLogItems.Default,
            remote_debugging_port = Math.Clamp(_options.RemoteDebuggingPort, 0, 65535),
            background_color = 0xFF14161A,
            disable_signal_handlers = 1
        };

        settings.browser_subprocess_path = CefNativeHelpers.CreateCefString(lib, subprocessPath);
        settings.cache_path = CefNativeHelpers.CreateCefString(lib, fullDefaultCache);
        settings.root_cache_path = CefNativeHelpers.CreateCefString(lib, fullRootCache);
        settings.resources_dir_path = CefNativeHelpers.CreateCefString(lib, fullResources);
        settings.locales_dir_path = CefNativeHelpers.CreateCefString(lib, fullLocales);
        settings.user_agent = CefNativeHelpers.CreateCefString(lib, _options.UserAgent ?? DefaultBrowserUserAgent);
        if (!string.IsNullOrWhiteSpace(_options.Locale))
            settings.locale = CefNativeHelpers.CreateCefString(lib, _options.Locale);

        try
        {
            var mainArgsCopy = _mainArgs.Args;
            // CEF C API adopts 1 reference to app inside cef_initialize; AddRef so our _appPtr stays valid until shutdown.
            CefNativeHelpers.AddRefNative(app);
            return lib.Initialize(&mainArgsCopy, &settings, app, nint.Zero) != 0;
        }
        finally
        {
            CefNativeHelpers.ClearCefString(lib, ref settings.browser_subprocess_path);
            CefNativeHelpers.ClearCefString(lib, ref settings.cache_path);
            CefNativeHelpers.ClearCefString(lib, ref settings.root_cache_path);
            CefNativeHelpers.ClearCefString(lib, ref settings.resources_dir_path);
            CefNativeHelpers.ClearCefString(lib, ref settings.locales_dir_path);
            CefNativeHelpers.ClearCefString(lib, ref settings.user_agent);
            CefNativeHelpers.ClearCefString(lib, ref settings.locale);
        }
    }

    private unsafe void CleanupFailedInit()
    {
        if (_appPtr != nint.Zero)
        {
            CefNativeHelpers.ReleaseNative((void*)_appPtr);
            _appPtr = nint.Zero;
        }
        if (_browserProcessHandlerPtr != nint.Zero)
        {
            CefNativeHelpers.ReleaseNative((void*)_browserProcessHandlerPtr);
            _browserProcessHandlerPtr = nint.Zero;
        }
        _mainArgs?.Dispose();
        _mainArgs = null;
        _native?.Dispose();
        _native = null;
    }

    /// <summary>
    /// Performs one iteration of CEF's message loop. Call periodically (~16ms when active, ~100ms idle)
    /// from the Avalonia UI thread or via <see cref="StartMessageLoopPump"/>.
    /// </summary>
    public unsafe void DoMessageLoopWork()
    {
        if (!_initialized || _disposed || _native is null) return;
        if (Interlocked.Exchange(ref _inMessageLoopWork, 1) != 0) return;
        try
        {
            _native.DoMessageLoopWork();
        }
        finally
        {
            Interlocked.Exchange(ref _inMessageLoopWork, 0);
        }
    }

    /// <summary>
    /// Starts an automatic adaptive timer pump that calls <see cref="DoMessageLoopWork"/> (or posts it to a
    /// supplied UI dispatcher action) at <paramref name="activeInterval"/> while sessions are open and
    /// <paramref name="idleInterval"/> when idle.
    /// </summary>
    public IDisposable StartMessageLoopPump(
        Action<Action>? marshalToUiThread = null,
        TimeSpan? activeInterval = null,
        TimeSpan? idleInterval = null)
    {
        var active = activeInterval ?? TimeSpan.FromMilliseconds(16);
        var idle = idleInterval ?? TimeSpan.FromMilliseconds(100);
        return new MessageLoopPump(this, marshalToUiThread, active, idle);
    }

    /// <summary>
    /// Creates an isolated off-screen browser session bound to <paramref name="profileKey"/>'s own
    /// <c>cef_request_context_t</c> and disk cache directory.
    /// </summary>
    public async Task<CefWebSession> CreateSessionAsync(
        string profileKey,
        Uri? initialUrl = null,
        int initialWidth = 1280,
        int initialHeight = 800,
        float deviceScaleFactor = 1.0f,
        Func<Uri, bool>? navigationFilter = null,
        CancellationToken ct = default)
    {
        var sanitizedProfile = ValidateProfileKey(profileKey);
        if (!await EnsureInitializedAsync(ct: ct).ConfigureAwait(false) || _native is null)
            throw new InvalidOperationException(_lastInitError ?? "CEF OSR runtime is not available.");

        var context = await RunOnUiThreadAsync(() => GetOrCreateRequestContext(sanitizedProfile)).ConfigureAwait(false);
        try
        {
            await context.Ready.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        catch
        {
            if (context.Ready.IsFaulted && _requestContexts.TryRemove(new KeyValuePair<string, BrowserRequestContext>(sanitizedProfile, context)))
            {
                try { await RunOnUiThreadAsync(() => ReleaseNativePtr(context.Pointer)).ConfigureAwait(false); }
                catch { }
            }
            throw;
        }

        return await RunOnUiThreadAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || !_requestContexts.TryGetValue(sanitizedProfile, out var current) || current != context)
                throw new InvalidOperationException("The CEF profile closed before the browser opened.");
            AddNativeRef(context.Pointer);
            var created = new CefWebSession(
                this,
                _native,
                sanitizedProfile,
                context.Pointer,
                Math.Max(1, initialWidth),
                Math.Max(1, initialHeight),
                Math.Clamp(deviceScaleFactor, 0.5f, 4.0f),
                navigationFilter);
            created.CreateNativeBrowser(initialUrl?.AbsoluteUri ?? "about:blank");
            _sessions[created.SessionId] = created;
            return created;
        }).ConfigureAwait(false);
    }

    internal void UnregisterSession(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private static unsafe void AddNativeRef(nint ptr) => CefNativeHelpers.AddRefNative((void*)ptr);

    private unsafe BrowserRequestContext GetOrCreateRequestContext(string sanitizedProfile)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_requestContexts.TryGetValue(sanitizedProfile, out var existing)) return existing;

        var lib = _native!;
        var cachePath = GetProfileCachePath(sanitizedProfile);
        var oldCachePath = GetLegacyProfileCachePath(sanitizedProfile);
        if (!Directory.Exists(cachePath) && Directory.Exists(oldCachePath))
            Directory.Move(oldCachePath, cachePath);
        Directory.CreateDirectory(cachePath);

        var ctxSettings = new cef_request_context_settings_t
        {
            size = (nuint)sizeof(cef_request_context_settings_t),
            persist_session_cookies = 1
        };
        ctxSettings.cache_path = CefNativeHelpers.CreateCefString(lib, cachePath);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = CefNativeHelpers.AllocRefCounted<cef_request_context_handler_t>(ready,
            _ => ready.TrySetException(new InvalidOperationException("CEF could not initialize the browser profile.")));
        handler->on_request_context_initialized = &OnRequestContextInitialized;

        try
        {
            var ctx = lib.CreateRequestContext(&ctxSettings, (nint)handler);
            if (ctx is null)
                throw new InvalidOperationException("CEF could not create the browser profile.");
            var context = new BrowserRequestContext((nint)ctx, ready.Task);
            _requestContexts[sanitizedProfile] = context;
            return context;
        }
        finally
        {
            CefNativeHelpers.ClearCefString(lib, ref ctxSettings.cache_path);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnRequestContextInitialized(cef_request_context_handler_t* self, cef_request_context_t* context)
    {
        try { CefNativeHelpers.GetOwner<TaskCompletionSource>(self)?.TrySetResult(); }
        finally { CefNativeHelpers.ReleaseNative(context); }
    }

    /// <summary>Closes any open sessions for <paramref name="profileKey"/> and removes its isolated cache folder.</summary>
    public async Task ClearProfileDataAsync(string profileKey, CancellationToken ct = default)
    {
        var sanitized = ValidateProfileKey(profileKey);
        foreach (var session in _sessions.Values.Where(s => string.Equals(s.ProfileKey, sanitized, StringComparison.OrdinalIgnoreCase)).ToArray())
            await session.DisposeAsync().ConfigureAwait(false);

        if (_requestContexts.TryRemove(sanitized, out var context))
            await RunOnUiThreadAsync(() => ReleaseNativePtr(context.Pointer)).ConfigureAwait(false);

        var path = GetProfileCachePath(sanitized);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        var legacyPath = GetLegacyProfileCachePath(sanitized);
        if (Directory.Exists(legacyPath))
            Directory.Delete(legacyPath, recursive: true);
    }

    private static unsafe void ReleaseNativePtr(nint ptr)
    {
        if (ptr != nint.Zero)
            CefNativeHelpers.ReleaseNative((void*)ptr);
    }

    /// <summary>
    /// Hides and closes active embedded browser sessions to reclaim Chromium renderer RAM when minimizing
    /// LaunchLess to the system tray. Subsequent views re-create sessions on demand.
    /// </summary>
    public void ReleaseMemoryForTray()
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            try
            {
                session.SetHidden(true);
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch { }
        }
        if (OperatingSystem.IsLinux())
            LinuxMemoryTrimmer.TrimWorkingSet();
    }

    public async Task ReleaseMemoryForTrayAsync(CancellationToken ct = default)
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                session.SetHidden(true);
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch { }
        }
        if (OperatingSystem.IsLinux())
            LinuxMemoryTrimmer.TrimWorkingSet();
    }

    public void Shutdown() => ShutdownAsync().GetAwaiter().GetResult();

    public async Task ShutdownAsync()
    {
        if (_disposed) return;
        await _initGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;

            _internalPump?.Dispose();
            _internalPump = null;

            foreach (var session in _sessions.Values.ToArray())
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
            _sessions.Clear();

            await RunOnUiThreadAsync(() =>
            {
                foreach (var kv in _requestContexts.ToArray())
                {
                    if (_requestContexts.TryRemove(kv.Key, out var context))
                        ReleaseNativePtr(context.Pointer);
                }

                ShutdownNative();
            }).ConfigureAwait(false);
        }
        finally
        {
            _initGate.Release();
        }
    }

    private unsafe void ShutdownNative()
    {
        if (_initialized && _native is not null)
        {
            for (var i = 0; i < 20; i++)
            {
                _native.DoMessageLoopWork();
                Thread.Sleep(5);
            }
            _native.Shutdown();
            _initialized = false;
        }

        if (_appPtr != nint.Zero)
        {
            CefNativeHelpers.ReleaseNative((void*)_appPtr);
            _appPtr = nint.Zero;
        }
        if (_browserProcessHandlerPtr != nint.Zero)
        {
            CefNativeHelpers.ReleaseNative((void*)_browserProcessHandlerPtr);
            _browserProcessHandlerPtr = nint.Zero;
        }
        _mainArgs?.Dispose();
        _mainArgs = null;
        _native?.Dispose();
        _native = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        _initGate.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_browser_process_handler_t* OnGetBrowserProcessHandler(cef_app_t* self)
    {
        try
        {
            var runtime = CefNativeHelpers.GetOwner<CefOffscreenRuntime>(self);
            if (runtime is null || runtime._browserProcessHandlerPtr == nint.Zero) return null;
            CefNativeHelpers.AddRefNative((void*)runtime._browserProcessHandlerPtr);
            return (cef_browser_process_handler_t*)runtime._browserProcessHandlerPtr;
        }
        catch
        {
            return null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnScheduleMessagePumpWork(cef_browser_process_handler_t* self, long delayMs)
    {
        try
        {
            var runtime = CefNativeHelpers.GetOwner<CefOffscreenRuntime>(self);
            runtime?.ScheduleExternalMessagePumpWork(delayMs);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnBeforeCommandLineProcessing(cef_app_t* self, cef_string_utf16_t* processType, cef_command_line_t* commandLine)
    {
        try
        {
            var runtime = CefNativeHelpers.GetOwner<CefOffscreenRuntime>(self);
            if (runtime?._native is null || commandLine is null || commandLine->append_switch is null) return;
            var lib = runtime._native;

            void AddSwitch(string name)
            {
                var s = CefNativeHelpers.CreateCefString(lib, name);
                try { commandLine->append_switch(commandLine, &s); }
                finally { CefNativeHelpers.ClearCefString(lib, ref s); }
            }

            void AddSwitchValue(string name, string value)
            {
                var n = CefNativeHelpers.CreateCefString(lib, name);
                var v = CefNativeHelpers.CreateCefString(lib, value);
                try { commandLine->append_switch_with_value(commandLine, &n, &v); }
                finally
                {
                    CefNativeHelpers.ClearCefString(lib, ref n);
                    CefNativeHelpers.ClearCefString(lib, ref v);
                }
            }

            // OSR on Linux Wayland/X11/Gamescope: disable GPU/zygote to avoid EGL/GBM crashes and fork() of CoreCLR.
            AddSwitch("disable-gpu");
            AddSwitch("disable-gpu-compositing");
            AddSwitch("disable-dev-shm-usage");
            AddSwitchValue("password-store", "basic");
            if (runtime._options.NoSandbox)
            {
                AddSwitch("no-sandbox");
                AddSwitch("no-zygote");
            }
            AddSwitchValue("ozone-platform", "headless");
        }
        catch { }
        finally
        {
            if (commandLine is not null)
                CefNativeHelpers.ReleaseNative(commandLine);
        }
    }

    private sealed class MessageLoopPump : IDisposable
    {
        private readonly CefOffscreenRuntime _runtime;
        private readonly Action<Action>? _marshal;
        private readonly TimeSpan _activeInterval;
        private readonly TimeSpan _idleInterval;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public MessageLoopPump(CefOffscreenRuntime runtime, Action<Action>? marshal, TimeSpan activeInterval, TimeSpan idleInterval)
        {
            _runtime = runtime;
            _marshal = marshal;
            _activeInterval = activeInterval;
            _idleInterval = idleInterval;
            _loopTask = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var delay = _runtime.ActiveSessionCount > 0 ? _activeInterval : _idleInterval;
                    await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
                    if (_runtime.IsInitialized)
                    {
                        if (_marshal is not null) _marshal(_runtime.DoMessageLoopWork);
                        else _runtime.DoMessageLoopWork();
                    }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
                catch { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _loopTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
            _cts.Dispose();
        }
    }
}

#endregion

#region CefWebSession

public sealed class CefWebSession : ICefWebSession
{
    private const string EvalBridgePrefix = "__LAUNCHLESS_CEF_EVAL__:";

    private readonly CefOffscreenRuntime _runtime;
    private readonly CefNativeLibrary _lib;
    private readonly Func<Uri, bool>? _navigationFilter;
    private readonly object _frameGate = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingEvals = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<TaskCompletionSource<bool>> _navigationWaiters = new();
    private readonly TaskCompletionSource _closeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private nint _requestContextPtr;
    private nint _clientPtr;
    private nint _renderHandlerPtr;
    private nint _loadHandlerPtr;
    private nint _displayHandlerPtr;
    private nint _lifeSpanHandlerPtr;
    private nint _requestHandlerPtr;
    private nint _downloadHandlerPtr;
    private nint _contextMenuHandlerPtr;
    private nint _dialogHandlerPtr;
    private nint _jsDialogHandlerPtr;
    private nint _permissionHandlerPtr;
    private nint _browserPtr;
    private int _handlersReleased;

    private byte[] _latestFrame = [];
    private int _latestFrameWidth;
    private int _latestFrameHeight;
    private volatile int _width;
    private volatile int _height;
    private float _deviceScaleFactor;
    private volatile string _currentUrl = "about:blank";
    private volatile string _title = string.Empty;
    private volatile bool _isLoading;
    private volatile bool _canGoBack;
    private volatile bool _canGoForward;
    private volatile bool _disposed;

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public string ProfileKey { get; }
    public string CurrentUrl => _currentUrl;
    public string Title => _title;
    public bool IsLoading => _isLoading;
    public bool CanGoBack => _canGoBack;
    public bool CanGoForward => _canGoForward;
    public int Width => _width;
    public int Height => _height;
    public float DeviceScaleFactor => Volatile.Read(ref _deviceScaleFactor);
    public bool IsDisposed => _disposed;

    public event EventHandler<CefFrameUpdatedEventArgs>? FrameUpdated;
    public event EventHandler<CefNavigationStateChangedEventArgs>? NavigationStateChanged;
    public event EventHandler<CefPopupRequestedEventArgs>? PopupRequested;
    public event EventHandler<CefDownloadRequestedEventArgs>? DownloadRequested;
    public event EventHandler<CefConsoleMessageEventArgs>? ConsoleMessageReceived;

    internal CefWebSession(
        CefOffscreenRuntime runtime,
        CefNativeLibrary lib,
        string profileKey,
        nint requestContextPtr,
        int width,
        int height,
        float deviceScaleFactor,
        Func<Uri, bool>? navigationFilter)
    {
        _runtime = runtime;
        _lib = lib;
        ProfileKey = profileKey;
        _requestContextPtr = requestContextPtr;
        _width = width;
        _height = height;
        _deviceScaleFactor = deviceScaleFactor;
        _navigationFilter = navigationFilter;
    }

    internal unsafe void CreateNativeBrowser(string initialUrl)
    {
        var renderHandler = CefNativeHelpers.AllocRefCounted<cef_render_handler_t>(this);
        renderHandler->get_root_screen_rect = &OnGetRootScreenRect;
        renderHandler->get_view_rect = &OnGetViewRect;
        renderHandler->get_screen_point = &OnGetScreenPoint;
        renderHandler->get_screen_info = &OnGetScreenInfo;
        renderHandler->on_popup_show = &OnPopupShow;
        renderHandler->on_popup_size = &OnPopupSize;
        renderHandler->on_paint = &OnPaint;
        renderHandler->start_dragging = &OnStartDragging;
        _renderHandlerPtr = (nint)renderHandler;

        var loadHandler = CefNativeHelpers.AllocRefCounted<cef_load_handler_t>(this);
        loadHandler->on_loading_state_change = &OnLoadingStateChange;
        loadHandler->on_load_end = &OnLoadEnd;
        loadHandler->on_load_error = &OnLoadError;
        _loadHandlerPtr = (nint)loadHandler;

        var displayHandler = CefNativeHelpers.AllocRefCounted<cef_display_handler_t>(this);
        displayHandler->on_address_change = &OnAddressChange;
        displayHandler->on_title_change = &OnTitleChange;
        displayHandler->on_console_message = &OnConsoleMessage;
        _displayHandlerPtr = (nint)displayHandler;

        var lifeSpanHandler = CefNativeHelpers.AllocRefCounted<cef_life_span_handler_t>(this);
        lifeSpanHandler->on_before_popup = &OnBeforePopup;
        lifeSpanHandler->on_after_created = &OnAfterCreated;
        lifeSpanHandler->on_before_close = &OnBeforeClose;
        _lifeSpanHandlerPtr = (nint)lifeSpanHandler;

        var requestHandler = CefNativeHelpers.AllocRefCounted<cef_request_handler_t>(this);
        requestHandler->on_before_browse = &OnBeforeBrowse;
        requestHandler->on_render_process_terminated = &OnRenderProcessTerminated;
        _requestHandlerPtr = (nint)requestHandler;

        var downloadHandler = CefNativeHelpers.AllocRefCounted<cef_download_handler_t>(this);
        downloadHandler->can_download = &OnCanDownload;
        downloadHandler->on_before_download = &OnBeforeDownload;
        _downloadHandlerPtr = (nint)downloadHandler;

        var contextMenuHandler = CefNativeHelpers.AllocRefCounted<cef_context_menu_handler_t>(this);
        contextMenuHandler->run_context_menu = &OnRunContextMenu;
        _contextMenuHandlerPtr = (nint)contextMenuHandler;

        var dialogHandler = CefNativeHelpers.AllocRefCounted<cef_dialog_handler_t>(this);
        dialogHandler->on_file_dialog = &OnFileDialog;
        _dialogHandlerPtr = (nint)dialogHandler;

        var jsDialogHandler = CefNativeHelpers.AllocRefCounted<cef_jsdialog_handler_t>(this);
        jsDialogHandler->on_jsdialog = &OnJsDialog;
        jsDialogHandler->on_before_unload_dialog = &OnBeforeUnloadDialog;
        _jsDialogHandlerPtr = (nint)jsDialogHandler;

        var permissionHandler = CefNativeHelpers.AllocRefCounted<cef_permission_handler_t>(this);
        permissionHandler->on_request_media_access_permission = &OnRequestMediaAccessPermission;
        permissionHandler->on_show_permission_prompt = &OnShowPermissionPrompt;
        _permissionHandlerPtr = (nint)permissionHandler;

        // Release child handlers only when CEF and CefWebSession have both dropped their last ref to client,
        // preventing use-after-free across UI/IO/renderer threads during asynchronous close_browser teardown.
        var client = CefNativeHelpers.AllocRefCounted<cef_client_t>(this, _ => ReleaseClientOwnedHandlers());
        client->get_context_menu_handler = &OnGetContextMenuHandler;
        client->get_dialog_handler = &OnGetDialogHandler;
        client->get_display_handler = &OnGetDisplayHandler;
        client->get_download_handler = &OnGetDownloadHandler;
        client->get_permission_handler = &OnGetPermissionHandler;
        client->get_jsdialog_handler = &OnGetJsDialogHandler;
        client->get_life_span_handler = &OnGetLifeSpanHandler;
        client->get_load_handler = &OnGetLoadHandler;
        client->get_render_handler = &OnGetRenderHandler;
        client->get_request_handler = &OnGetRequestHandler;
        _clientPtr = (nint)client;

        var windowInfo = new cef_window_info_t
        {
            size = (nuint)sizeof(cef_window_info_t),
            bounds = new cef_rect_t { x = 0, y = 0, width = _width, height = _height },
            windowless_rendering_enabled = 1,
            shared_texture_enabled = 0,
            external_begin_frame_enabled = 0,
            runtime_style = CefRuntimeStyle.Alloy
        };

        var browserSettings = new cef_browser_settings_t
        {
            size = (nuint)sizeof(cef_browser_settings_t),
            windowless_frame_rate = Math.Clamp(_runtime.Options.FrameRate, 15, 120),
            javascript = CefState.Enabled,
            local_storage = CefState.Enabled,
            webgl = CefState.Enabled,
            image_loading = CefState.Enabled,
            background_color = 0xFF14161A
        };

        var cefUrl = CefNativeHelpers.CreateCefString(_lib, initialUrl);
        try
        {
            CefNativeHelpers.AddRefNative(client);
            // CEF C API adopts 1 reference to request_context inside CreateBrowserSync; AddRef so our _requestContextPtr stays valid.
            if (_requestContextPtr != nint.Zero)
                CefNativeHelpers.AddRefNative((void*)_requestContextPtr);
            var browser = _lib.CreateBrowserSync(&windowInfo, client, &cefUrl, &browserSettings, nint.Zero, (cef_request_context_t*)_requestContextPtr);
            if (browser is null)
            {
                ReleaseAndZero(ref _requestContextPtr);
                ReleaseAndZero(ref _clientPtr);
                throw new InvalidOperationException("CEF failed to create off-screen browser instance.");
            }
            Volatile.Write(ref _browserPtr, (nint)browser);
            _currentUrl = initialUrl;
        }
        finally
        {
            CefNativeHelpers.ClearCefString(_lib, ref cefUrl);
        }
    }

    #region Navigation

    public void Navigate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        Navigate(uri.AbsoluteUri);
    }

    public unsafe void Navigate(string url)
    {
        if (_disposed || _browserPtr == nint.Zero || string.IsNullOrWhiteSpace(url)) return;
        var browser = (cef_browser_t*)_browserPtr;
        var frame = browser->get_main_frame(browser);
        if (frame is null) return;
        try
        {
            var cefUrl = CefNativeHelpers.CreateCefString(_lib, url);
            try { frame->load_url(frame, &cefUrl); }
            finally { CefNativeHelpers.ClearCefString(_lib, ref cefUrl); }
        }
        finally { CefNativeHelpers.ReleaseNative(frame); }
    }

    public async Task<bool> NavigateAndWaitAsync(Uri uri, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (_disposed) return false;
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigationWaiters.Enqueue(waiter);
        Navigate(uri);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        using var reg = linked.Token.Register(() => waiter.TrySetResult(false));
        return await waiter.Task.ConfigureAwait(false);
    }

    public unsafe void GoBack()
    {
        if (!_disposed && _browserPtr != nint.Zero)
        {
            var browser = (cef_browser_t*)_browserPtr;
            browser->go_back(browser);
        }
    }

    public unsafe void GoForward()
    {
        if (!_disposed && _browserPtr != nint.Zero)
        {
            var browser = (cef_browser_t*)_browserPtr;
            browser->go_forward(browser);
        }
    }

    public unsafe void Reload(bool ignoreCache = false)
    {
        if (_disposed || _browserPtr == nint.Zero) return;
        var browser = (cef_browser_t*)_browserPtr;
        if (ignoreCache) browser->reload_ignore_cache(browser);
        else browser->reload(browser);
    }

    public unsafe void Stop()
    {
        if (!_disposed && _browserPtr != nint.Zero)
        {
            var browser = (cef_browser_t*)_browserPtr;
            browser->stop_load(browser);
        }
    }

    #endregion

    #region Rendering & Input

    public unsafe void Resize(int width, int height, float deviceScaleFactor = 1.0f)
    {
        if (_disposed) return;
        var clampedW = Math.Max(1, width);
        var clampedH = Math.Max(1, height);
        var clampedScale = Math.Clamp(deviceScaleFactor, 0.5f, 4.0f);
        var scaleChanged = Math.Abs(Volatile.Read(ref _deviceScaleFactor) - clampedScale) > 0.001f;
        _width = clampedW;
        _height = clampedH;
        Volatile.Write(ref _deviceScaleFactor, clampedScale);

        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            if (scaleChanged && host->notify_screen_info_changed is not null)
                host->notify_screen_info_changed(host);
            if (host->was_resized is not null)
                host->was_resized(host);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void SetHidden(bool hidden)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            if (host->was_hidden is not null)
                host->was_hidden(host, hidden ? 1 : 0);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void Invalidate()
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            if (host->invalidate is not null)
                host->invalidate(host, CefPaintElementType.View);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public bool TryCopyLatestFrame(Span<byte> destination, out int width, out int height)
    {
        lock (_frameGate)
        {
            width = _latestFrameWidth;
            height = _latestFrameHeight;
            var required = width * height * 4;
            if (required <= 0 || _latestFrame.Length < required || destination.Length < required)
                return false;
            _latestFrame.AsSpan(0, required).CopyTo(destination);
            return true;
        }
    }

    public unsafe void SendMouseMove(int x, int y, bool mouseLeave = false, CefInputModifiers modifiers = CefInputModifiers.None)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            var evt = new cef_mouse_event_t { x = x, y = y, modifiers = (uint)modifiers };
            host->send_mouse_move_event(host, &evt, mouseLeave ? 1 : 0);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void SendMouseButton(int x, int y, CefMouseButton button, bool isUp, int clickCount = 1, CefInputModifiers modifiers = CefInputModifiers.None)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            var evt = new cef_mouse_event_t { x = x, y = y, modifiers = (uint)modifiers };
            host->send_mouse_click_event(host, &evt, (CefMouseButtonType)button, isUp ? 1 : 0, Math.Max(1, clickCount));
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void SendMouseWheel(int x, int y, int deltaX, int deltaY, CefInputModifiers modifiers = CefInputModifiers.None)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            var evt = new cef_mouse_event_t { x = x, y = y, modifiers = (uint)modifiers };
            host->send_mouse_wheel_event(host, &evt, deltaX, deltaY);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void SendKey(CefKeyAction action, int windowsKeyCode, int nativeKeyCode, char character = '\0',
        CefInputModifiers modifiers = CefInputModifiers.None, bool isSystemKey = false)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            var evt = new cef_key_event_t
            {
                size = (nuint)sizeof(cef_key_event_t),
                type = (CefKeyEventType)action,
                modifiers = (uint)modifiers,
                windows_key_code = windowsKeyCode,
                native_key_code = nativeKeyCode,
                is_system_key = isSystemKey ? 1 : 0,
                character = character,
                unmodified_character = character
            };
            host->send_key_event(host, &evt);
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public void SendChar(char character, CefInputModifiers modifiers = CefInputModifiers.None) =>
        SendKey(CefKeyAction.Char, character, character, character, modifiers);

    public unsafe void CommitText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var host = GetBrowserHost();
        if (host is null) return;
        try
        {
            var cefText = CefNativeHelpers.CreateCefString(_lib, text);
            var range = new cef_range_t { from = uint.MaxValue, to = uint.MaxValue };
            try { host->ime_commit_text(host, &cefText, &range, 0); }
            finally { CefNativeHelpers.ClearCefString(_lib, ref cefText); }
        }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void SetFocus(bool focused)
    {
        var host = GetBrowserHost();
        if (host is null) return;
        try { host->set_focus(host, focused ? 1 : 0); }
        finally { CefNativeHelpers.ReleaseNative(host); }
    }

    public unsafe void Copy() => WithFocusedFrame(frame => frame->copy(frame));
    public unsafe void Paste() => WithFocusedFrame(frame => frame->paste(frame));
    public unsafe void SelectAll() => WithFocusedFrame(frame => frame->select_all(frame));
    public unsafe void Cut() => WithFocusedFrame(frame => frame->cut(frame));
    public unsafe void Undo() => WithFocusedFrame(frame => frame->undo(frame));
    public unsafe void Redo() => WithFocusedFrame(frame => frame->redo(frame));

    private unsafe delegate void FrameAction(cef_frame_t* frame);
    private unsafe void WithFocusedFrame(FrameAction action)
    {
        if (_disposed || _browserPtr == nint.Zero) return;
        var browser = (cef_browser_t*)_browserPtr;
        var frame = browser->get_focused_frame is not null ? browser->get_focused_frame(browser) : null;
        if (frame is null && browser->get_main_frame is not null)
            frame = browser->get_main_frame(browser);
        if (frame is null) return;
        try { action(frame); }
        finally { CefNativeHelpers.ReleaseNative(frame); }
    }

    private unsafe cef_browser_host_t* GetBrowserHost()
    {
        var ptr = Volatile.Read(ref _browserPtr);
        if (_disposed || ptr == nint.Zero) return null;
        var browser = (cef_browser_t*)ptr;
        if (browser->is_valid is not null && browser->is_valid(browser) == 0)
            return null;
        return browser->get_host(browser);
    }

    #endregion

    #region JavaScript & Cookies

    public Task ExecuteJavaScriptAsync(string script, string? scriptUrl = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || string.IsNullOrEmpty(script)) return Task.CompletedTask;
        return _runtime.RunOnUiThreadAsync(() => ExecuteJavaScriptNative(script, scriptUrl));
    }

    private unsafe void ExecuteJavaScriptNative(string script, string? scriptUrl)
    {
        var ptr = Volatile.Read(ref _browserPtr);
        if (_disposed || ptr == nint.Zero || string.IsNullOrEmpty(script))
            return;
        var browser = (cef_browser_t*)ptr;
        if (browser->is_valid is not null && browser->is_valid(browser) == 0)
            return;
        var frame = browser->get_main_frame(browser);
        if (frame is null) return;
        try
        {
            var codeStr = CefNativeHelpers.CreateCefString(_lib, script);
            var urlStr = CefNativeHelpers.CreateCefString(_lib, scriptUrl ?? "about:launchless");
            try { frame->execute_java_script(frame, &codeStr, &urlStr, 0); }
            finally
            {
                CefNativeHelpers.ClearCefString(_lib, ref codeStr);
                CefNativeHelpers.ClearCefString(_lib, ref urlStr);
            }
        }
        finally { CefNativeHelpers.ReleaseNative(frame); }
    }

    /// <summary>
    /// Evaluates a JavaScript expression (supporting sync values and Promises) in the main frame and
    /// returns its JSON-serialized result via an authenticated, nonce-verified bridge.
    /// </summary>
    public async Task<string?> EvaluateJavaScriptAsync(string expression, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (_disposed || _browserPtr == nint.Zero || string.IsNullOrWhiteSpace(expression))
            return null;

        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingEvals[nonce] = tcs;

        var wrapper = $$"""
            (async () => {
              const __emit = (ok, val) => {
                try { console.debug({{JsonSerializer.Serialize(EvalBridgePrefix)}} + {{JsonSerializer.Serialize(nonce)}} + ':' + JSON.stringify({ ok, val })); }
                catch (_) {}
              };
              try {
                const __res = await ({{expression}});
                __emit(true, __res === undefined ? null : __res);
              } catch (e) {
                __emit(false, String(e && e.message ? e.message : e));
              }
            })();
            """;

        try
        {
            await ExecuteJavaScriptAsync(wrapper, "about:launchless-eval", ct).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
            using var reg = linked.Token.Register(() => tcs.TrySetResult(null));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingEvals.TryRemove(nonce, out _);
        }
    }

    internal bool TryHandleEvalBridgeConsoleMessage(string message)
    {
        if (!message.StartsWith(EvalBridgePrefix, StringComparison.Ordinal))
            return false;
        var rest = message.AsSpan(EvalBridgePrefix.Length);
        var sep = rest.IndexOf(':');
        if (sep <= 0) return true;
        var nonce = rest[..sep].ToString();
        var json = rest[(sep + 1)..].ToString();
        if (!_pendingEvals.TryRemove(nonce, out var tcs))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                && root.TryGetProperty("val", out var valEl))
            {
                tcs.TrySetResult(valEl.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => valEl.GetString(),
                    _ => valEl.GetRawText()
                });
            }
            else
            {
                tcs.TrySetResult(null);
            }
        }
        catch (JsonException)
        {
            tcs.TrySetResult(null);
        }
        return true;
    }

    public async Task<IReadOnlyList<CefCookie>> GetCookiesAsync(string? url = null, bool includeHttpOnly = true, CancellationToken ct = default)
    {
        if (_disposed) return [];
        var state = await _runtime.RunOnUiThreadAsync(() => BeginCookieVisitNative(url, includeHttpOnly)).ConfigureAwait(false);
        if (state is null) return [];
        using var reg = ct.Register(() => state.TaskSource.TrySetCanceled(ct));
        return await state.TaskSource.Task.ConfigureAwait(false);
    }

    private unsafe CookieVisitState? BeginCookieVisitNative(string? url, bool includeHttpOnly)
    {
        var manager = GetCookieManager();
        if (manager is null) return null;

        var state = new CookieVisitState();
        var visitor = CefNativeHelpers.AllocRefCounted<cef_cookie_visitor_t>(state, _ => state.Complete());
        visitor->visit = &OnVisitCookie;

        try
        {
            int started;
            if (string.IsNullOrWhiteSpace(url))
            {
                started = manager->visit_all_cookies(manager, visitor);
            }
            else
            {
                var cefUrl = CefNativeHelpers.CreateCefString(_lib, url);
                try { started = manager->visit_url_cookies(manager, &cefUrl, includeHttpOnly ? 1 : 0, visitor); }
                finally { CefNativeHelpers.ClearCefString(_lib, ref cefUrl); }
            }

            if (started == 0)
            {
                // CefCToCppRefCounted::Wrap already adopted & released visitor inside visit_*_cookies.
                return null;
            }
            return state;
        }
        finally
        {
            CefNativeHelpers.ReleaseNative(manager);
        }
    }

    public async Task<bool> SetCookieAsync(string url, CefCookie cookie, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(cookie);
        if (_disposed) return false;
        var tcs = await _runtime.RunOnUiThreadAsync(() => BeginSetCookieNative(url, cookie)).ConfigureAwait(false);
        if (tcs is null) return false;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private unsafe TaskCompletionSource<bool>? BeginSetCookieNative(string url, CefCookie cookie)
    {
        var manager = GetCookieManager();
        if (manager is null) return null;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = CefNativeHelpers.AllocRefCounted<cef_set_cookie_callback_t>(tcs, _ => tcs.TrySetResult(false));
        callback->on_complete = &OnSetCookieComplete;

        var cefUrl = CefNativeHelpers.CreateCefString(_lib, url);
        var cefCookie = new cef_cookie_t
        {
            size = (nuint)sizeof(cef_cookie_t),
            name = CefNativeHelpers.CreateCefString(_lib, cookie.Name),
            value = CefNativeHelpers.CreateCefString(_lib, cookie.Value),
            domain = CefNativeHelpers.CreateCefString(_lib, cookie.Domain),
            path = CefNativeHelpers.CreateCefString(_lib, string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path),
            secure = cookie.Secure ? 1 : 0,
            httponly = cookie.HttpOnly ? 1 : 0,
            has_expires = cookie.ExpiresUtc.HasValue ? 1 : 0,
            expires = CefNativeHelpers.ToCefBaseTime(cookie.ExpiresUtc),
            same_site = cookie.SameSite,
            priority = CefCookiePriority.Medium
        };

        try
        {
            var queued = manager->set_cookie(manager, &cefUrl, &cefCookie, callback);
            if (queued == 0)
            {
                // CefCToCppRefCounted::Wrap already adopted & released callback inside set_cookie.
                return null;
            }
            return tcs;
        }
        finally
        {
            CefNativeHelpers.ClearCefString(_lib, ref cefUrl);
            CefNativeHelpers.ClearCefString(_lib, ref cefCookie.name);
            CefNativeHelpers.ClearCefString(_lib, ref cefCookie.value);
            CefNativeHelpers.ClearCefString(_lib, ref cefCookie.domain);
            CefNativeHelpers.ClearCefString(_lib, ref cefCookie.path);
            CefNativeHelpers.ReleaseNative(manager);
        }
    }

    public async Task<int> ClearCookiesAsync(string? url = null, string? cookieName = null, CancellationToken ct = default)
    {
        if (_disposed) return 0;
        var tcs = await _runtime.RunOnUiThreadAsync(() => BeginClearCookiesNative(url, cookieName)).ConfigureAwait(false);
        if (tcs is null) return 0;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private unsafe TaskCompletionSource<int>? BeginClearCookiesNative(string? url, string? cookieName)
    {
        var manager = GetCookieManager();
        if (manager is null) return null;

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = CefNativeHelpers.AllocRefCounted<cef_delete_cookies_callback_t>(tcs, _ => tcs.TrySetResult(0));
        callback->on_complete = &OnDeleteCookiesComplete;

        var cefUrl = CefNativeHelpers.CreateCefString(_lib, url);
        var cefName = CefNativeHelpers.CreateCefString(_lib, cookieName);
        try
        {
            var queued = manager->delete_cookies(
                manager,
                string.IsNullOrWhiteSpace(url) ? null : &cefUrl,
                string.IsNullOrWhiteSpace(cookieName) ? null : &cefName,
                callback);
            if (queued == 0)
            {
                // CefCToCppRefCounted::Wrap already adopted & released callback inside delete_cookies.
                return null;
            }
            return tcs;
        }
        finally
        {
            CefNativeHelpers.ClearCefString(_lib, ref cefUrl);
            CefNativeHelpers.ClearCefString(_lib, ref cefName);
            CefNativeHelpers.ReleaseNative(manager);
        }
    }

    private unsafe cef_cookie_manager_t* GetCookieManager()
    {
        if (_requestContextPtr != nint.Zero)
        {
            var ctx = (cef_request_context_t*)_requestContextPtr;
            if (ctx->get_cookie_manager is not null)
                return ctx->get_cookie_manager(ctx, null);
        }
        return _lib.GetGlobalCookieManager(null);
    }

    private sealed class CookieVisitState
    {
        public List<CefCookie> Cookies { get; } = [];
        public TaskCompletionSource<IReadOnlyList<CefCookie>> TaskSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete() => TaskSource.TrySetResult(Cookies.ToArray());
    }

    #endregion

    #region Unmanaged CEF Callbacks

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_render_handler_t* OnGetRenderHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._renderHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_render_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_load_handler_t* OnGetLoadHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._loadHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_load_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_display_handler_t* OnGetDisplayHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._displayHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_display_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_life_span_handler_t* OnGetLifeSpanHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._lifeSpanHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_life_span_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_request_handler_t* OnGetRequestHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._requestHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_request_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_download_handler_t* OnGetDownloadHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._downloadHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_download_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_context_menu_handler_t* OnGetContextMenuHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._contextMenuHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_context_menu_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_dialog_handler_t* OnGetDialogHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._dialogHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_dialog_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_jsdialog_handler_t* OnGetJsDialogHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._jsDialogHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_jsdialog_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe cef_permission_handler_t* OnGetPermissionHandler(cef_client_t* self)
    {
        var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
        if (session is null) return null;
        var ptr = Volatile.Read(ref session._permissionHandlerPtr);
        if (ptr == nint.Zero) return null;
        CefNativeHelpers.AddRefNative((void*)ptr);
        return (cef_permission_handler_t*)ptr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnGetRootScreenRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (rect is null) return 0;
            rect->x = 0;
            rect->y = 0;
            rect->width = session is not null ? Math.Max(1, session._width) : 1280;
            rect->height = session is not null ? Math.Max(1, session._height) : 800;
            return 1;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnGetViewRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (rect is null) return;
            rect->x = 0;
            rect->y = 0;
            rect->width = session is not null ? Math.Max(1, session._width) : 1280;
            rect->height = session is not null ? Math.Max(1, session._height) : 800;
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnGetScreenPoint(cef_render_handler_t* self, cef_browser_t* browser, int viewX, int viewY, int* screenX, int* screenY)
    {
        try
        {
            if (screenX is not null) *screenX = viewX;
            if (screenY is not null) *screenY = viewY;
            return 1;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPopupShow(cef_render_handler_t* self, cef_browser_t* browser, int show)
    {
        if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPopupSize(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnStartDragging(cef_render_handler_t* self, cef_browser_t* browser, void* dragData, int allowedOps, int x, int y)
    {
        // Reject native OS drag sessions in headless OSR mode to avoid Aura/Ozone crashes.
        if (dragData is not null) CefNativeHelpers.ReleaseNative(dragData);
        if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnGetScreenInfo(cef_render_handler_t* self, cef_browser_t* browser, cef_screen_info_t* screenInfo)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null || screenInfo is null) return 0;
            if (screenInfo->size == 0)
                screenInfo->size = (nuint)sizeof(cef_screen_info_t);
            var rect = new cef_rect_t { x = 0, y = 0, width = Math.Max(1, session._width), height = Math.Max(1, session._height) };
            screenInfo->device_scale_factor = session.DeviceScaleFactor;
            screenInfo->depth = 32;
            screenInfo->depth_per_component = 8;
            screenInfo->is_monochrome = 0;
            screenInfo->rect = rect;
            screenInfo->available_rect = rect;
            return 1;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPaint(
        cef_render_handler_t* self,
        cef_browser_t* browser,
        CefPaintElementType type,
        nuint dirtyRectsCount,
        cef_rect_t* dirtyRects,
        void* buffer,
        int width,
        int height)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null || session._disposed || buffer is null || width <= 0 || height <= 0) return;

            var byteLength = checked(width * height * 4);
            var copy = new byte[byteLength];
            Marshal.Copy((nint)buffer, copy, 0, byteLength);

            var rects = new CefDirtyRect[(int)Math.Min(dirtyRectsCount, 64)];
            if (dirtyRects is not null)
            {
                for (var i = 0; i < rects.Length; i++)
                    rects[i] = new CefDirtyRect(dirtyRects[i].x, dirtyRects[i].y, dirtyRects[i].width, dirtyRects[i].height);
            }

            if (type == CefPaintElementType.View)
            {
                lock (session._frameGate)
                {
                    if (session._latestFrame.Length < byteLength)
                        session._latestFrame = new byte[byteLength];
                    Buffer.BlockCopy(copy, 0, session._latestFrame, 0, byteLength);
                    session._latestFrameWidth = width;
                    session._latestFrameHeight = height;
                }
            }

            session.FrameUpdated?.Invoke(session, new CefFrameUpdatedEventArgs(
                copy, width, height, session.DeviceScaleFactor, type == CefPaintElementType.Popup, rects));
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnLoadingStateChange(cef_load_handler_t* self, cef_browser_t* browser, int isLoading, int canGoBack, int canGoForward)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null) return;
            session._isLoading = isLoading != 0;
            session._canGoBack = canGoBack != 0;
            session._canGoForward = canGoForward != 0;
            session.RaiseNavigationChanged();
            if (isLoading == 0)
                session.CompleteNavigationWaiters(true);
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnLoadEnd(cef_load_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int httpStatusCode)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null || frame is null) return;
            if (frame->is_main is not null && frame->is_main(frame) != 0)
                session.CompleteNavigationWaiters(true);
        }
        catch { }
        finally
        {
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnLoadError(cef_load_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int errorCode, cef_string_utf16_t* errorText, cef_string_utf16_t* failedUrl)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null || frame is null) return;
            if (frame->is_main is not null && frame->is_main(frame) != 0)
                session.CompleteNavigationWaiters(false);
        }
        catch { }
        finally
        {
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAddressChange(cef_display_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_string_utf16_t* url)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null) return;
            if (frame is not null && frame->is_main is not null && frame->is_main(frame) == 0)
                return;
            session._currentUrl = CefNativeHelpers.ReadCefString(url);
            session.RaiseNavigationChanged();
        }
        catch { }
        finally
        {
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnTitleChange(cef_display_handler_t* self, cef_browser_t* browser, cef_string_utf16_t* title)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null) return;
            session._title = CefNativeHelpers.ReadCefString(title);
            session.RaiseNavigationChanged();
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnConsoleMessage(cef_display_handler_t* self, cef_browser_t* browser, int level, cef_string_utf16_t* message, cef_string_utf16_t* source, int line)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null) return 0;
            var text = CefNativeHelpers.ReadCefString(message);
            if (session.TryHandleEvalBridgeConsoleMessage(text))
                return 1; // Suppress internal eval bridge transport from browser console
            var src = CefNativeHelpers.ReadCefString(source);
            session.ConsoleMessageReceived?.Invoke(session, new CefConsoleMessageEventArgs(level, text, src, line));
            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnBeforePopup(
        cef_life_span_handler_t* self,
        cef_browser_t* browser,
        cef_frame_t* frame,
        int popupId,
        cef_string_utf16_t* targetUrl,
        cef_string_utf16_t* targetFrameName,
        CefWindowOpenDisposition targetDisposition,
        int userGesture,
        cef_popup_features_t* popupFeatures,
        cef_window_info_t* windowInfo,
        cef_client_t** client,
        cef_browser_settings_t* settings,
        nint* extraInfo,
        int* noJavascriptAccess)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null) return 1;
            var rawUrl = CefNativeHelpers.ReadCefString(targetUrl);
            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
                session.PopupRequested?.Invoke(session, new CefPopupRequestedEventArgs(uri, userGesture != 0));
            // Always cancel unmanaged native popup windows in OSR mode; Avalonia hosts handle popups via PopupRequested.
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAfterCreated(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnBeforeClose(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is not null)
            {
                session.CompleteNavigationWaiters(false);
                session._closeCompleted.TrySetResult();
            }
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnRenderProcessTerminated(
        cef_request_handler_t* self,
        cef_browser_t* browser,
        CefTerminationStatus status,
        int errorCode,
        cef_string_utf16_t* errorString)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            var message = CefNativeHelpers.ReadCefString(errorString);
            AppDiagnosticsLog.Warning("CefWebSession", $"CEF renderer terminated ({status}, code={errorCode}): {message}");
            session?.CompleteNavigationWaiters(false);
        }
        catch { }
        finally
        {
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnRunContextMenu(
        cef_context_menu_handler_t* self,
        cef_browser_t* browser,
        cef_frame_t* frame,
        void* parameters,
        void* model,
        cef_run_context_menu_callback_t* callback)
    {
        // Suppress native context menu creation in headless Ozone OSR mode (would crash on NULL parent window).
        try
        {
            if (callback is not null && callback->cancel is not null)
                callback->cancel(callback);
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (model is not null) CefNativeHelpers.ReleaseNative(model);
            if (parameters is not null) CefNativeHelpers.ReleaseNative(parameters);
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnFileDialog(
        cef_dialog_handler_t* self,
        cef_browser_t* browser,
        int mode,
        cef_string_utf16_t* title,
        cef_string_utf16_t* defaultFilePath,
        nint acceptFilters,
        nint acceptExtensions,
        nint acceptDescriptions,
        cef_file_dialog_callback_t* callback)
    {
        // Cancel native GTK file dialog inside headless Ozone OSR mode to avoid native crashes.
        try
        {
            if (callback is not null && callback->cancel is not null)
                callback->cancel(callback);
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnJsDialog(
        cef_jsdialog_handler_t* self,
        cef_browser_t* browser,
        cef_string_utf16_t* originUrl,
        int dialogType,
        cef_string_utf16_t* messageText,
        cef_string_utf16_t* defaultPromptText,
        cef_jsdialog_callback_t* callback,
        int* suppressMessage)
    {
        try
        {
            if (suppressMessage is not null) *suppressMessage = 1;
            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnBeforeUnloadDialog(
        cef_jsdialog_handler_t* self,
        cef_browser_t* browser,
        cef_string_utf16_t* messageText,
        int isReload,
        cef_jsdialog_callback_t* callback)
    {
        // Allow pages (such as Steam Chat) to close cleanly without native modal prompts.
        try
        {
            if (callback is not null && callback->cont is not null)
                callback->cont(callback, 1, null);
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnRequestMediaAccessPermission(
        cef_permission_handler_t* self,
        cef_browser_t* browser,
        cef_frame_t* frame,
        cef_string_utf16_t* requestingOrigin,
        uint requestedPermissions,
        cef_media_access_callback_t* callback)
    {
        try
        {
            if (callback is not null && callback->cancel is not null)
                callback->cancel(callback);
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnShowPermissionPrompt(
        cef_permission_handler_t* self,
        cef_browser_t* browser,
        ulong promptId,
        cef_string_utf16_t* requestingOrigin,
        uint requestedPermissions,
        cef_permission_prompt_callback_t* callback)
    {
        try
        {
            if (callback is not null && callback->cont is not null)
                callback->cont(callback, CefPermissionRequestResult.Deny);
            return 1;
        }
        catch
        {
            return 1;
        }
        finally
        {
            if (callback is not null) CefNativeHelpers.ReleaseNative(callback);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnBeforeBrowse(
        cef_request_handler_t* self,
        cef_browser_t* browser,
        cef_frame_t* frame,
        cef_request_t* request,
        int userGesture,
        int isRedirect)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session?._navigationFilter is null || request is null || request->get_url is null)
                return 0;
            // Only enforce storefront navigation policy on top-level frames so embedded auth/captcha iframes (reCAPTCHA, hCaptcha, Turnstile) load normally.
            if (frame is not null && frame->is_main is not null && frame->is_main(frame) == 0)
                return 0;
            var raw = CefNativeHelpers.ReadAndFreeUserFreeString(session._lib, request->get_url(request));
            if (string.Equals(raw, "about:blank", StringComparison.OrdinalIgnoreCase))
                return 0;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                return 1;
            return session._navigationFilter(uri) ? 0 : 1;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (request is not null) CefNativeHelpers.ReleaseNative(request);
            if (frame is not null) CefNativeHelpers.ReleaseNative(frame);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnCanDownload(cef_download_handler_t* self, cef_browser_t* browser, cef_string_utf16_t* url, cef_string_utf16_t* requestMethod)
    {
        if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnBeforeDownload(cef_download_handler_t* self, cef_browser_t* browser, cef_download_item_t* item, cef_string_utf16_t* suggestedName, nint callback)
    {
        try
        {
            var session = CefNativeHelpers.GetOwner<CefWebSession>(self);
            if (session is null || item is null) return 0;
            var urlStr = item->get_url is not null ? CefNativeHelpers.ReadAndFreeUserFreeString(session._lib, item->get_url(item)) : string.Empty;
            var fileName = CefNativeHelpers.ReadCefString(suggestedName);
            var mime = item->get_mime_type is not null ? CefNativeHelpers.ReadAndFreeUserFreeString(session._lib, item->get_mime_type(item)) : string.Empty;
            var total = item->get_total_bytes is not null ? item->get_total_bytes(item) : 0L;
            if (Uri.TryCreate(urlStr, UriKind.Absolute, out var uri))
                session.DownloadRequested?.Invoke(session, new CefDownloadRequestedEventArgs(uri, fileName, mime, total));
            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (callback != nint.Zero) CefNativeHelpers.ReleaseNative((void*)callback);
            if (item is not null) CefNativeHelpers.ReleaseNative(item);
            if (browser is not null) CefNativeHelpers.ReleaseNative(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnVisitCookie(cef_cookie_visitor_t* self, cef_cookie_t* cookie, int count, int total, int* deleteCookie)
    {
        try
        {
            var state = CefNativeHelpers.GetOwner<CookieVisitState>(self);
            if (state is null) return 0;
            if (cookie is not null)
            {
                state.Cookies.Add(new CefCookie(
                    Name: CefNativeHelpers.ReadCefString(&cookie->name),
                    Value: CefNativeHelpers.ReadCefString(&cookie->value),
                    Domain: CefNativeHelpers.ReadCefString(&cookie->domain),
                    Path: CefNativeHelpers.ReadCefString(&cookie->path),
                    Secure: cookie->secure != 0,
                    HttpOnly: cookie->httponly != 0,
                    ExpiresUtc: cookie->has_expires != 0 ? CefNativeHelpers.FromCefBaseTime(cookie->expires) : null,
                    SameSite: cookie->same_site));
            }
            if (count + 1 >= total)
                state.Complete();
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnSetCookieComplete(cef_set_cookie_callback_t* self, int success)
    {
        try
        {
            var tcs = CefNativeHelpers.GetOwner<TaskCompletionSource<bool>>(self);
            tcs?.TrySetResult(success != 0);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnDeleteCookiesComplete(cef_delete_cookies_callback_t* self, int numDeleted)
    {
        try
        {
            var tcs = CefNativeHelpers.GetOwner<TaskCompletionSource<int>>(self);
            tcs?.TrySetResult(Math.Max(0, numDeleted));
        }
        catch { }
    }

    private void RaiseNavigationChanged() =>
        NavigationStateChanged?.Invoke(this, new CefNavigationStateChangedEventArgs(_currentUrl, _title, _isLoading, _canGoBack, _canGoForward));

    private void CompleteNavigationWaiters(bool ok)
    {
        while (_navigationWaiters.TryDequeue(out var waiter))
            waiter.TrySetResult(ok);
    }

    #endregion

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.UnregisterSession(SessionId);

        foreach (var kv in _pendingEvals.ToArray())
        {
            if (_pendingEvals.TryRemove(kv.Key, out var tcs))
                tcs.TrySetResult(null);
        }
        CompleteNavigationWaiters(false);

        // Initiate close_browser on the UI thread (deferred via Post if currently inside DoMessageLoopWork
        // to avoid re-entrant CEF teardown crashes), then wait briefly for OnBeforeClose before releasing
        // browser/client references.
        var closeInitiated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void RunClose()
        {
            try { InitiateCloseOnUiThread(); }
            catch { }
            finally { closeInitiated.TrySetResult(); }
        }

        if (_runtime.IsInMessageLoopWork)
            _runtime.PostToUiThread(RunClose);
        else
            await _runtime.RunOnUiThreadAsync(RunClose).ConfigureAwait(false);

        await closeInitiated.Task.ConfigureAwait(false);

        if (Volatile.Read(ref _browserPtr) != nint.Zero)
        {
            try { await _closeCompleted.Task.WaitAsync(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }

        await _runtime.RunOnUiThreadAsync(ReleaseBrowserAndClientOnUiThread).ConfigureAwait(false);
    }

    private unsafe void InitiateCloseOnUiThread()
    {
        var ptr = Volatile.Read(ref _browserPtr);
        if (ptr == nint.Zero)
        {
            _closeCompleted.TrySetResult();
            return;
        }

        var browser = (cef_browser_t*)ptr;
        var host = browser->get_host is not null ? browser->get_host(browser) : null;
        if (host is not null)
        {
            try
            {
                if (host->set_focus is not null)
                    host->set_focus(host, 0);
                if (host->close_browser is not null)
                    host->close_browser(host, 1);
            }
            finally { CefNativeHelpers.ReleaseNative(host); }
        }
        else
        {
            _closeCompleted.TrySetResult();
        }
    }

    private unsafe void ReleaseBrowserAndClientOnUiThread()
    {
        ReleaseAndZero(ref _browserPtr);
        ReleaseAndZero(ref _requestContextPtr);
        // Releasing our reference to _clientPtr triggers ReleaseClientOwnedHandlers once CEF has also
        // dropped its final reference to cef_client_t after browser teardown completes.
        ReleaseAndZero(ref _clientPtr);
    }

    private void ReleaseClientOwnedHandlers()
    {
        if (Interlocked.Exchange(ref _handlersReleased, 1) != 0) return;
        ReleaseAndZero(ref _renderHandlerPtr);
        ReleaseAndZero(ref _loadHandlerPtr);
        ReleaseAndZero(ref _displayHandlerPtr);
        ReleaseAndZero(ref _lifeSpanHandlerPtr);
        ReleaseAndZero(ref _requestHandlerPtr);
        ReleaseAndZero(ref _downloadHandlerPtr);
        ReleaseAndZero(ref _contextMenuHandlerPtr);
        ReleaseAndZero(ref _dialogHandlerPtr);
        ReleaseAndZero(ref _jsDialogHandlerPtr);
        ReleaseAndZero(ref _permissionHandlerPtr);
    }

    private static unsafe void ReleaseAndZero(ref nint ptr)
    {
        var value = Interlocked.Exchange(ref ptr, nint.Zero);
        if (value != nint.Zero)
            CefNativeHelpers.ReleaseNative((void*)value);
    }
}

#endregion
