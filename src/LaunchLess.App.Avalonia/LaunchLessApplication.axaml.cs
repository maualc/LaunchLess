using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LaunchLessApplication : Application
{
    public const string LinuxAppId = "io.github.maualc.LaunchLess";

    public override void Initialize()
    {
        Name = LinuxAppId;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (OperatingSystem.IsLinux() && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            EnsureLinuxDesktopIconRegistered();
            var args = desktop.Args ?? [];
            var request = LinuxActivationRequest.FromArguments(args);
            if (request.Gamescope)
                Environment.SetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION", "1");

            var disablePlugins = args.Contains("--no-plugins", StringComparer.Ordinal) || request.SafeMode;
            try
            {
                var paths = XdgPlatformPaths.Resolve();
                _ = LinuxSuspensionGuard.RecoverOrphanedPausedProcesses(paths.RuntimeDirectory);
            }
            catch { }

            if (request.Minimized && request.ConsoleMode != true)
            {
                // Minimized/tray launch skips the splash preload window (matching Windows --tray).
                var window = new LibraryWindow(request, disablePlugins);
                window.WindowState = WindowState.Minimized;
                desktop.MainWindow = window;
            }
            else
            {
                // Open the Startup Preload / Profile Picker window first so local caches, library,
                // appearance, friends, and visible artwork are prepared before LibraryWindow is revealed.
                desktop.MainWindow = StartupProfileWindow.CreateStartupHost(request, disablePlugins, desktop);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void EnsureLinuxDesktopIconRegistered()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FLATPAK_ID"))) return;
            var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(xdgDataHome))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(home)) return;
                xdgDataHome = Path.Combine(home, ".local", "share");
            }

            var iconDir = Path.Combine(xdgDataHome, "icons", "hicolor", "256x256", "apps");
            var iconPath = Path.Combine(iconDir, $"{LinuxAppId}.png");
            Directory.CreateDirectory(iconDir);
            if (!File.Exists(iconPath))
            {
                using var asset = AssetLoader.Open(new Uri("avares://LaunchLess.App.Avalonia/Assets/launchless-logo.png"));
                using var output = File.Create(iconPath);
                asset.CopyTo(output);
            }

            var appsDir = Path.Combine(xdgDataHome, "applications");
            var desktopPath = Path.Combine(appsDir, $"{LinuxAppId}.desktop");
            if (!File.Exists(desktopPath))
            {
                Directory.CreateDirectory(appsDir);
                var exe = Environment.GetEnvironmentVariable("APPIMAGE")
                    ?? Environment.ProcessPath
                    ?? "launchless";
                var execLine = exe.Contains(' ') ? $"\"{exe}\"" : exe;
                var content = string.Join('\n',
                [
                    "[Desktop Entry]",
                    "Type=Application",
                    "Name=LaunchLess",
                    "Comment=Organize and launch your game library",
                    $"Exec={execLine}",
                    $"Icon={iconPath}",
                    "Terminal=false",
                    "Categories=Game;",
                    $"StartupWMClass={LinuxAppId}",
                    "StartupNotify=true",
                    ""
                ]);
                File.WriteAllText(desktopPath, content);
            }
        }
        catch { }
    }
}
