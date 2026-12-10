using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LaunchLess.App.Avalonia;

public sealed class VideoCheckApplication : Application
{
    private static string _fixture = "";
    private static bool _steamDescription;

    public static int Check(string file, bool steamDescription = false)
    {
        _steamDescription = steamDescription;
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
            Window window;
            VideoSurface[] surfaces;
            if (_steamDescription)
            {
                var host = new StackPanel();
                SteamHtmlDescriptionRenderer.Render(host, File.ReadAllText(_fixture), null, CancellationToken.None);
                surfaces = host.GetVisualDescendants().OfType<VideoSurface>().ToArray();
                window = new Window { Width = 900, Height = 650, Content = new ScrollViewer { Content = host } };
            }
            else
            {
                window = new VideoWindow("Linux video fixture", _fixture);
                surfaces = [window.FindControl<VideoSurface>("Surface")!];
            }
            var started = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            lifetime.MainWindow = window;
            var pending = surfaces.ToHashSet();
            VideoSurface? currentClip = null;
            timer.Tick += (_, _) =>
            {
                pending.RemoveWhere(surface => surface.IsEffectivelyVisible && surface.Bounds.Width > 0 && surface.IsPlaying);
                if (surfaces.Length > 0 && pending.Count == 0)
                {
                    timer.Stop();
                    Console.WriteLine($"PASS: libmpv decoded and rendered {surfaces.Length} video(s) in Avalonia.");
                    lifetime.Shutdown();
                }
                else if (started.Elapsed > TimeSpan.FromSeconds(_steamDescription ? 45 : 15))
                {
                    timer.Stop();
                    var status = (window as VideoWindow)?.FindControl<TextBlock>("VideoStatus")?.Text;
                    Console.Error.WriteLine(string.IsNullOrEmpty(status)
                        ? $"Played {surfaces.Length - pending.Count} of {surfaces.Length} videos."
                        : status);
                    lifetime.Shutdown(1);
                }
                else if (_steamDescription && surfaces.FirstOrDefault(pending.Contains) is { } nextClip && currentClip != nextClip)
                {
                    currentClip = nextClip;
                    currentClip.BringIntoView();
                }
            };
            timer.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
