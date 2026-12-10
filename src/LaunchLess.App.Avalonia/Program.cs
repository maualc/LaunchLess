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
        var application = AppBuilder.Configure<LaunchLessApplication>().UsePlatformDetect();
        if (args.Contains("--software-rendering", StringComparer.Ordinal))
        {
            Environment.SetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE", "1");
            application.With(new X11PlatformOptions { WmClass = "io.github.maualc.LaunchLess", RenderingMode = [X11RenderingMode.Software] })
                .With(new WaylandPlatformOptions { GlProfiles = [], UseDmabufSwapchain = false });
        }
        else
        {
            application.With(new X11PlatformOptions { WmClass = "io.github.maualc.LaunchLess" });
        }
        if (args.Contains("--wayland", StringComparer.Ordinal)
            || (!args.Contains("--prefer-x11", StringComparer.Ordinal)
                && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))))
            application.UseWayland();
        return application.StartWithClassicDesktopLifetime(args);
    }
}
