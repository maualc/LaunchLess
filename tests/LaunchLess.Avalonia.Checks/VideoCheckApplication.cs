using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using LaunchLess.App.Avalonia;

public sealed class VideoCheckApplication : Application
{
    private static string _fixture = "";

    public static int Check(string file)
    {
        _fixture = Uri.TryCreate(file, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : Path.GetFullPath(file);
        return AppBuilder.Configure<VideoCheckApplication>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { GlxRendererBlacklist = [] })
            .StartWithClassicDesktopLifetime([]);
    }

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var video = new VideoWindow("Linux video fixture", _fixture);
            var surface = video.FindControl<VideoSurface>("Surface")!;
            var started = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            lifetime.MainWindow = video;
            timer.Tick += (_, _) =>
            {
                if (surface.IsPlaying)
                {
                    timer.Stop();
                    Console.WriteLine("PASS: libmpv decoded and rendered video in Avalonia.");
                    lifetime.Shutdown();
                }
                else if (started.Elapsed > TimeSpan.FromSeconds(8))
                {
                    timer.Stop();
                    Console.Error.WriteLine(video.FindControl<TextBlock>("VideoStatus")?.Text ?? "The video did not start.");
                    lifetime.Shutdown(1);
                }
            };
            timer.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
