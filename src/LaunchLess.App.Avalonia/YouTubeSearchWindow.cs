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
    private readonly ListBox _resultsList;
    private readonly VideoSurface _surface;
    private readonly LinuxYouTubeStreamResolver _resolver = new();
    private IReadOnlyList<YouTubeSearchResult> _results = [];

    public YouTubeSearchWindow(string? initialQueryOrUrl = null)
    {
        Title = "YouTube Trailer Search & Player";
        Width = 860;
        Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _urlBox = new TextBox
        {
            PlaceholderText = "Search trailers (e.g. 'Hollow Knight trailer') or paste YouTube URL / 11-char ID",
            Text = initialQueryOrUrl ?? ""
        };
        var searchBtn = new Button { Content = "Search / Play", Classes = { "accent" } };
        searchBtn.Click += async (_, _) => await SearchOrPlayAsync();
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        _status = new TextBlock
        {
            Text = _resolver.IsYtDlpAvailable
                ? "yt-dlp detected. Enter a search query, YouTube URL, or video ID to play inline via libmpv."
                : "yt-dlp was not found on PATH. Install yt-dlp to search and play YouTube trailers inline.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        _resultsList = new ListBox { MaxHeight = 140, IsVisible = false };
        _resultsList.SelectionChanged += async (_, _) =>
        {
            var idx = _resultsList.SelectedIndex;
            if (idx >= 0 && idx < _results.Count)
                await PlayTargetAsync(_results[idx].VideoId, _results[idx].Title);
        };

        _surface = new VideoSurface { MinHeight = 320 };
        var surfaceBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#08090B")),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = _surface
        };

        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_urlBox, 0);
        Grid.SetColumn(searchBtn, 1);
        Grid.SetColumn(closeBtn, 2);
        topRow.Children.Add(_urlBox);
        topRow.Children.Add(searchBtn);
        topRow.Children.Add(closeBtn);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 10, Margin = new Thickness(20) };
        Grid.SetRow(topRow, 0);
        Grid.SetRow(_status, 1);
        Grid.SetRow(_resultsList, 2);
        Grid.SetRow(surfaceBorder, 3);
        layout.Children.Add(topRow);
        layout.Children.Add(_status);
        layout.Children.Add(_resultsList);
        layout.Children.Add(surfaceBorder);
        Content = layout;
    }

    private async Task SearchOrPlayAsync()
    {
        var input = _urlBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(input))
        {
            _status.Text = "Enter a YouTube search query, URL, or 11-character video ID.";
            return;
        }
        if (LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl(input, out _))
        {
            await PlayTargetAsync(input, input);
            return;
        }

        _status.Text = $"Searching YouTube for \"{input}\" via yt-dlp…";
        _results = await _resolver.SearchAsync(input, 8);
        _resultsList.ItemsSource = _results.Select(r => r.DisplayLine).ToArray();
        _resultsList.IsVisible = _results.Count > 0;
        if (_results.Count == 0)
        {
            _status.Text = _resolver.IsYtDlpAvailable
                ? "No YouTube trailer results found for this query."
                : "Install yt-dlp on PATH to search YouTube trailers.";
            return;
        }
        _status.Text = $"Found {_results.Count} results. Select one to play inline via libmpv.";
        _resultsList.SelectedIndex = 0;
    }

    private async Task PlayTargetAsync(string urlOrId, string label)
    {
        _status.Text = $"Resolving stream for {label}…";
        var stream = await _resolver.ResolvePlayableStreamAsync(urlOrId);
        if (stream is null)
        {
            _status.Text = _resolver.IsYtDlpAvailable
                ? "Could not resolve a playable video stream for this YouTube link."
                : "Install yt-dlp on PATH to resolve YouTube streams.";
            return;
        }
        _status.Text = $"Playing: {label}";
        _surface.SetSource(stream.AbsoluteUri);
    }
}
