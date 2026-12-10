using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LaunchLessApplication : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (OperatingSystem.IsLinux() && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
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
}
