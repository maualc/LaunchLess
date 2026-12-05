using Avalonia;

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

        var application = AppBuilder.Configure<LaunchLessApplication>().UsePlatformDetect();
        if (args.Contains("--wayland", StringComparer.Ordinal))
            application.UseWayland();
        return application.StartWithClassicDesktopLifetime(args);
    }
}
