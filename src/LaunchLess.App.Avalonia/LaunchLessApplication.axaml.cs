using Avalonia;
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
            desktop.MainWindow = new LibraryWindow(LinuxActivationRequest.FromArguments(desktop.Args ?? []));

        base.OnFrameworkInitializationCompleted();
    }
}
