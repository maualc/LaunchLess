using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Windows;

namespace LaunchLess.Desktop;

internal static class Program
{
    internal static bool NoPluginsRequested { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Any(arg => string.Equals(arg, "--plugin-host", StringComparison.OrdinalIgnoreCase)))
            return PluginHostClient.ForwardToStandaloneHost(args);

        NoPluginsRequested = args.Any(arg =>
            string.Equals(arg, "--no-plugins", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "--safe-mode", StringComparison.OrdinalIgnoreCase));

        GameArtworkResolver.SetSteamDirectoryLocator(WindowsSteamInstallation.FindArtworkRoot);
        SteamInstallationScanner.SetRootLocator(WindowsSteamInstallation.ReadRegisteredRoot);
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
