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

            var window = new LibraryWindow(request, disablePlugins);
            if (request.Minimized && request.ConsoleMode != true)
                window.WindowState = WindowState.Minimized;
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
