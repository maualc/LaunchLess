using Avalonia;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Linux;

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

        if (args is [LinuxSuspensionGuard.Command])
            return LinuxSuspensionGuard.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
        if (args.FirstOrDefault() == "--plugin-host")
            return PluginHostEntryPoint.Run(args);

        LinuxFontShaping.LoadBundledLibrary();
        var application = AppBuilder.Configure<LaunchLessApplication>().UsePlatformDetect();
        if (args.Contains("--software-rendering", StringComparer.Ordinal))
        {
            Environment.SetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE", "1");
            application.With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] })
                .With(new WaylandPlatformOptions { GlProfiles = [], UseDmabufSwapchain = false });
        }
        if (args.Contains("--wayland", StringComparer.Ordinal)
            || (!args.Contains("--prefer-x11", StringComparer.Ordinal)
                && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))))
            application.UseWayland();
        return application.StartWithClassicDesktopLifetime(args);
    }
}
