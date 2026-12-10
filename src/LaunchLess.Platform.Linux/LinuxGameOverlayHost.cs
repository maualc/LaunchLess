using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxGameOverlayHost : IGameOverlayHost, IAsyncDisposable
{
    private readonly Func<string, string?> _getEnvironment;
    private IAsyncDisposable? _portalShortcut;
    private CancellationTokenSource? _x11GrabCts;
    private Thread? _x11GrabThread;

    public LinuxGameOverlayHost(Func<string, string?>? getEnvironment = null) =>
        _getEnvironment = getEnvironment ?? Environment.GetEnvironmentVariable;

    public OverlayEnvironmentInfo DetectEnvironment()
    {
        if (!string.IsNullOrWhiteSpace(_getEnvironment("LAUNCHLESS_GAMESCOPE_SESSION"))
            || !string.IsNullOrWhiteSpace(_getEnvironment("GAMESCOPE_WAYLAND_DISPLAY")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "Gamescope",
                SupportsNativeOverlay: true,
                SupportsGlobalShortcuts: true,
                Summary: "Gamescope session active: native overlay and controller Guide trigger supported.");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("HYPRLAND_INSTANCE_SIGNATURE"))
            || !string.IsNullOrWhiteSpace(_getEnvironment("SWAYSOCK")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "Wayland-wlroots",
                SupportsNativeOverlay: true,
                SupportsGlobalShortcuts: true,
                Summary: "wlroots Wayland compositor detected: overlay layer rules and Guide / GlobalShortcuts supported.");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("WAYLAND_DISPLAY")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "Wayland-Desktop",
                SupportsNativeOverlay: false,
                SupportsGlobalShortcuts: true,
                Summary: "GNOME/KDE Wayland desktop: overlay uses clean focus handoff via Guide / GlobalShortcuts (enable per-game Gamescope for embedded overlay).");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("DISPLAY")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "X11",
                SupportsNativeOverlay: true,
                SupportsGlobalShortcuts: true,
                Summary: "X11 session detected: topmost _NET_WM_STATE_ABOVE overlay and XGrabKey / Guide trigger supported.");
        }

        return new OverlayEnvironmentInfo("Headless", false, false, "Headless display environment.");
    }

    public async Task<bool> RegisterGlobalShortcutAsync(string shortcutId, string description, string preferredTrigger, Action onActivated, CancellationToken ct = default)
    {
        await UnregisterGlobalShortcutsAsync(ct).ConfigureAwait(false);
        var env = DetectEnvironment();

        // 1. Prefer XDG Desktop Portal GlobalShortcuts (Wayland / Flatpak / KDE / Hyprland)
        _portalShortcut = await XdgPortalClient.TryBindGlobalShortcutAsync(shortcutId, description, preferredTrigger, onActivated, ct).ConfigureAwait(false);
        if (_portalShortcut is not null)
            return true;

        // 2. Fallback to native X11 XGrabKey (Shift+Tab) when running on X11
        if (env.SessionKind == "X11" && TryStartX11GrabKeyListener(onActivated))
            return true;

        return false;
    }

    public async Task UnregisterGlobalShortcutsAsync(CancellationToken ct = default)
    {
        var portal = Interlocked.Exchange(ref _portalShortcut, null);
        if (portal is not null)
        {
            try { await portal.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
        StopX11GrabKeyListener();
    }

    public async ValueTask DisposeAsync() => await UnregisterGlobalShortcutsAsync().ConfigureAwait(false);

    /// <summary>
    /// Marks an X11 window handle with Gamescope's STEAM_OVERLAY=1 atom when running under Gamescope/X11.
    /// </summary>
    public static bool TryApplyGamescopeOverlayHint(nint x11WindowHandle, bool enabled)
    {
        if (x11WindowHandle == 0 || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            return false;
        try
        {
            var display = XOpenDisplay(nint.Zero);
            if (display == nint.Zero) return false;
            try
            {
                var atom = XInternAtom(display, "STEAM_OVERLAY", onlyIfExists: false);
                if (atom == 0) return false;
                uint value = enabled ? 1u : 0u;
                const ulong xaCardinal = 6;
                const int propModeReplace = 0;
                _ = XChangeProperty(display, (nuint)x11WindowHandle, atom, (nuint)xaCardinal, 32, propModeReplace, ref value, 1);
                _ = XFlush(display);
                return true;
            }
            finally { _ = XCloseDisplay(display); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies X11 _NET_WM_STATE_ABOVE so the overlay stays on top of X11 game windows.
    /// </summary>
    public static bool TryApplyX11TopmostHint(nint x11WindowHandle, bool topmost)
    {
        if (x11WindowHandle == 0 || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            return false;
        try
        {
            var display = XOpenDisplay(nint.Zero);
            if (display == nint.Zero) return false;
            try
            {
                var wmState = XInternAtom(display, "_NET_WM_STATE", onlyIfExists: false);
                var wmAbove = XInternAtom(display, "_NET_WM_STATE_ABOVE", onlyIfExists: false);
                if (wmState == 0 || wmAbove == 0) return false;
                var atomArray = new[] { wmAbove };
                const ulong xaAtom = 4;
                const int propModeReplace = 0;
                if (topmost)
                    _ = XChangePropertyAtom(display, (nuint)x11WindowHandle, wmState, (nuint)xaAtom, 32, propModeReplace, atomArray, 1);
                else
                    _ = XDeleteProperty(display, (nuint)x11WindowHandle, wmState);
                _ = XFlush(display);
                return true;
            }
            finally { _ = XCloseDisplay(display); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies an empty X11 ShapeInput region so mouse/pointer events pass through a non-interactive HUD window.
    /// </summary>
    public static bool TryApplyX11ClickThrough(nint x11WindowHandle)
    {
        if (x11WindowHandle == 0 || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            return false;
        try
        {
            var display = XOpenDisplay(nint.Zero);
            if (display == nint.Zero) return false;
            try
            {
                const int shapeInput = 2;
                const int shapeSet = 0;
                const int unsorted = 0;
                XShapeCombineRectangles(display, (nuint)x11WindowHandle, shapeInput, 0, 0, nint.Zero, 0, shapeSet, unsorted);
                _ = XFlush(display);
                return true;
            }
            finally { _ = XCloseDisplay(display); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies compositor-native floating/pinned overlay rules on wlroots compositors (Hyprland / Sway).
    /// </summary>
    public async Task<bool> TryApplyWlrootsOverlayRuleAsync(string windowTitle = "LaunchLess Overlay", CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(_getEnvironment("HYPRLAND_INSTANCE_SIGNATURE")))
            return await RunCompositorCommandAsync("hyprctl", ["--batch", $"keyword windowrulev2 float,title:^({windowTitle})$; keyword windowrulev2 pin,title:^({windowTitle})$"], ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(_getEnvironment("SWAYSOCK")))
            return await RunCompositorCommandAsync("swaymsg", [$"for_window [title=\"{windowTitle}\"] floating enable, sticky enable"], ct).ConfigureAwait(false);
        return false;
    }

    public static bool IsWaylandClientLibraryAvailable()
    {
        try
        {
            var handle = NativeLibrary.Load("libwayland-client.so.0");
            NativeLibrary.Free(handle);
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private bool TryStartX11GrabKeyListener(Action onActivated)
    {
        if (string.IsNullOrWhiteSpace(_getEnvironment("DISPLAY"))) return false;
        try
        {
            var probe = XOpenDisplay(nint.Zero);
            if (probe == nint.Zero) return false;
            _ = XCloseDisplay(probe);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }

        _x11GrabCts = new CancellationTokenSource();
        var token = _x11GrabCts.Token;
        _x11GrabThread = new Thread(() => RunX11GrabLoop(onActivated, token))
        {
            IsBackground = true,
            Name = "LaunchLess-X11-OverlayGrab"
        };
        _x11GrabThread.Start();
        return true;
    }

    private void StopX11GrabKeyListener()
    {
        var cts = Interlocked.Exchange(ref _x11GrabCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _x11GrabThread = null;
    }

    private static void RunX11GrabLoop(Action onActivated, CancellationToken ct)
    {
        nint display = nint.Zero;
        try
        {
            display = XOpenDisplay(nint.Zero);
            if (display == nint.Zero) return;
            var root = XDefaultRootWindow(display);
            const ulong xkTab = 0xFF09;
            const uint shiftMask = 1;
            var keycode = XKeysymToKeycode(display, (nuint)xkTab);
            if (keycode == 0) return;

            _ = XGrabKey(display, keycode, shiftMask, root, ownerEvents: true, pointerMode: 1, keyboardMode: 1);
            _ = XFlush(display);

            var eventBuf = new byte[192];
            while (!ct.IsCancellationRequested)
            {
                if (XPending(display) > 0)
                {
                    _ = XNextEvent(display, eventBuf);
                    var eventType = BitConverter.ToInt32(eventBuf, 0);
                    if (eventType == 2) // KeyPress
                        onActivated();
                }
                else
                {
                    Thread.Sleep(30);
                }
            }

            _ = XUngrabKey(display, keycode, shiftMask, root);
            _ = XFlush(display);
        }
        catch { }
        finally
        {
            if (display != nint.Zero)
            {
                try { _ = XCloseDisplay(display); } catch { }
            }
        }
    }

    private static async Task<bool> RunCompositorCommandAsync(string tool, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var proc = Process.Start(start);
            if (proc is null) return false;
            await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint displayName);

    [DllImport("libX11.so.6")]
    private static extern nuint XDefaultRootWindow(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XKeysymToKeycode(nint display, nuint keysym);

    [DllImport("libX11.so.6")]
    private static extern int XGrabKey(nint display, int keycode, uint modifiers, nuint grabWindow, [MarshalAs(UnmanagedType.Bool)] bool ownerEvents, int pointerMode, int keyboardMode);

    [DllImport("libX11.so.6")]
    private static extern int XUngrabKey(nint display, int keycode, uint modifiers, nuint grabWindow);

    [DllImport("libX11.so.6")]
    private static extern int XPending(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XNextEvent(nint display, [Out] byte[] eventBuffer);

    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern nuint XInternAtom(nint display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(nint display, nuint window, nuint property, nuint type, int format, int mode, ref uint data, int nelements);

    [DllImport("libX11.so.6", EntryPoint = "XChangeProperty")]
    private static extern int XChangePropertyAtom(nint display, nuint window, nuint property, nuint type, int format, int mode, nuint[] data, int nelements);

    [DllImport("libX11.so.6")]
    private static extern int XDeleteProperty(nint display, nuint window, nuint property);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(nint display);

    [DllImport("libXext.so.6")]
    private static extern void XShapeCombineRectangles(
        nint display,
        nuint dest,
        int destKind,
        int xOff,
        int yOff,
        nint rectangles,
        int nRects,
        int op,
        int ordering);
}
