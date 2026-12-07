using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxGameOverlayHost : IGameOverlayHost
{
    private readonly Func<string, string?> _getEnvironment;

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
                Summary: "Gamescope session active: native overlay and controller Guide+Start trigger supported.");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("HYPRLAND_INSTANCE_SIGNATURE"))
            || !string.IsNullOrWhiteSpace(_getEnvironment("SWAYSOCK")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "Wayland-wlroots",
                SupportsNativeOverlay: true,
                SupportsGlobalShortcuts: true,
                Summary: "wlroots Wayland compositor detected: overlay layer and Guide+Start / GlobalShortcuts supported.");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("WAYLAND_DISPLAY")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "Wayland-Desktop",
                SupportsNativeOverlay: false,
                SupportsGlobalShortcuts: true,
                Summary: "GNOME/KDE Wayland desktop: overlay uses clean focus handoff via Guide+Start / GlobalShortcuts (enable per-game Gamescope for embedded overlay).");
        }

        if (!string.IsNullOrWhiteSpace(_getEnvironment("DISPLAY")))
        {
            return new OverlayEnvironmentInfo(
                SessionKind: "X11",
                SupportsNativeOverlay: true,
                SupportsGlobalShortcuts: true,
                Summary: "X11 session detected: topmost _NET_WM_STATE_ABOVE overlay and Guide+Start / shortcut trigger supported.");
        }

        return new OverlayEnvironmentInfo("Headless", false, false, "Headless display environment.");
    }

    public async Task<bool> RegisterGlobalShortcutAsync(string shortcutId, string description, string preferredTrigger, Action onActivated, CancellationToken ct = default)
    {
        var session = await XdgPortalClient.TryCreateGlobalShortcutsSessionAsync(ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(session);
    }

    public Task UnregisterGlobalShortcutsAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Marks an X11 window handle with Gamescope's STEAM_OVERLAY=1 atom when running under Gamescope/X11.
    /// Safe no-op on pure Wayland or if libX11 is unavailable.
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

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint displayName);

    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern nuint XInternAtom(nint display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(nint display, nuint window, nuint property, nuint type, int format, int mode, ref uint data, int nelements);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(nint display);
}
