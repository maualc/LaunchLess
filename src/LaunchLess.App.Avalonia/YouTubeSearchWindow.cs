using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class YouTubeSearchWindow : Window
{
    private readonly TextBox _urlBox;
    private readonly TextBlock _status;
    private readonly VideoSurface _surface;
    private readonly LinuxYouTubeStreamResolver _resolver = new();

    public YouTubeSearchWindow(string? initialQueryOrUrl = null)
    {
        Title = "YouTube Trailer Player";
        Width = 760;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _urlBox = new TextBox
        {
            PlaceholderText = "Paste YouTube URL or 11-character video ID",
            Text = initialQueryOrUrl ?? ""
        };
        var playBtn = new Button { Content = "Play trailer", Classes = { "accent" } };
        playBtn.Click += async (_, _) => await PlayAsync();
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        _status = new TextBlock
        {
            Text = _resolver.IsYtDlpAvailable
                ? "yt-dlp detected. Enter a YouTube trailer URL or ID to play via embedded libmpv."
                : "yt-dlp was not found on PATH. Install yt-dlp to play YouTube trailers inline.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        _surface = new VideoSurface { MinHeight = 320 };

        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_urlBox, 0);
        Grid.SetColumn(playBtn, 1);
        Grid.SetColumn(closeBtn, 2);
        topRow.Children.Add(_urlBox);
        topRow.Children.Add(playBtn);
        topRow.Children.Add(closeBtn);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 12, Margin = new Thickness(20) };
        Grid.SetRow(topRow, 0);
        Grid.SetRow(_status, 1);
        Grid.SetRow(_surface, 2);
        layout.Children.Add(topRow);
        layout.Children.Add(_status);
        layout.Children.Add(_surface);
        Content = layout;
    }

    private async Task PlayAsync()
    {
        var input = _urlBox.Text?.Trim() ?? "";
        if (!LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl(input, out _))
        {
            _status.Text = "Enter a valid youtube.com / youtu.be URL or 11-character video ID.";
            return;
        }
        _status.Text = "Resolving stream with yt-dlp…";
        var stream = await _resolver.ResolvePlayableStreamAsync(input);
        if (stream is null)
        {
            _status.Text = _resolver.IsYtDlpAvailable
                ? "Could not resolve a playable video stream for this YouTube link."
                : "Install yt-dlp on PATH to resolve YouTube streams.";
            return;
        }
        _status.Text = "Playing via libmpv.";
        _surface.SetSource(stream.AbsoluteUri);
    }
}
