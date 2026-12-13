using Avalonia;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This LaunchLess executable targets Linux.");
            return 2;
        }

        if (CefRuntimeInstaller.TryRunSubprocess(args, out var cefExit))
            return cefExit;

        if (args is [LinuxSuspensionGuard.Command])
            return LinuxSuspensionGuard.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
        if (args.FirstOrDefault() == "--plugin-host")
            return PluginHostClient.ForwardToStandaloneHost(args);

        if (args.Contains("--gamescope", StringComparer.Ordinal))
            Environment.SetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION", "1");

        if (args.Contains("--portable", StringComparer.Ordinal))
        {
            var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
            var portableDir = !string.IsNullOrWhiteSpace(appImage) && Path.GetDirectoryName(appImage) is { Length: > 0 } dir
                ? dir
                : Environment.CurrentDirectory;
            Environment.SetEnvironmentVariable("LAUNCHLESS_PORTABLE_DIR", portableDir);
        }

        LinuxFontShaping.LoadBundledLibrary();
        var softwareRendering = args.Contains("--software-rendering", StringComparer.Ordinal);
        var waylandAvailable = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        var x11Available = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
        var isGnome = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?
            .Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase) == true;
        // GNOME places native Wayland top-level windows itself. XWayland lets the splash request the screen center.
        var centerOnGnome = isGnome && waylandAvailable && x11Available
            && Environment.GetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION") != "1";
        var useWayland = args.Contains("--wayland", StringComparer.Ordinal)
            || (waylandAvailable && !centerOnGnome && !args.Contains("--prefer-x11", StringComparer.Ordinal));

        var application = AppBuilder.Configure<LaunchLessApplication>().UsePlatformDetect();
        var x11Options = new X11PlatformOptions { WmClass = LaunchLessApplication.LinuxAppId };
#pragma warning disable AVALONIA_X11_FORCE_CSD
        x11Options.ForceDrawnDecorations = centerOnGnome && !useWayland;
#pragma warning restore AVALONIA_X11_FORCE_CSD
        if (softwareRendering)
        {
            Environment.SetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE", "1");
            x11Options.RenderingMode = [X11RenderingMode.Software];
            application.With(new WaylandPlatformOptions { GlProfiles = [], UseDmabufSwapchain = false });
        }
        else
        {
            // Give Skia's GPU texture cache enough headroom for fullscreen Console Mode heroes,
            // cached backdrops, and cover atlases without evicting and re-uploading textures every frame.
            application.With(new SkiaOptions { MaxGpuResourceSizeBytes = 256L * 1024 * 1024 });
        }
        application.With(x11Options);
        if (useWayland)
            application.UseWayland();
        return application.StartWithClassicDesktopLifetime(args);
    }
}
