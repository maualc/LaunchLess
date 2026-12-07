using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LaunchLess-themed RSS/Atom feed manager for toggling built-in feeds, adding custom feed URLs,
/// testing feeds live, and removing feeds.
/// </summary>
public sealed class NewsFeedManagerWindow : Window
{
    private readonly LibraryStore _store;
    private readonly StackPanel _builtInPanel;
    private readonly ListBox _customFeedsList;
    private readonly TextBox _customUrlBox;
    private readonly CheckBox _showAllLanguagesBox;
    private readonly TextBlock _statusText;
    private readonly List<(NewsFeedSource Source, CheckBox Box)> _builtInChecks = [];
    private readonly List<string> _customUrls = [];
    private readonly CancellationTokenSource _closing = new();
    private bool _busy;
    private bool _closed;

    public bool Changed { get; private set; }

    public NewsFeedManagerWindow(LibraryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));

        Title = "Manage news feeds";
        Width = 760;
        Height = 620;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _builtInPanel = new StackPanel { Spacing = 6 };
        _customFeedsList = new ListBox { MaxHeight = 140 };
        _customFeedsList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();

        _customUrlBox = new TextBox
        {
            PlaceholderText = "https://example.com/rss.xml (RSS or Atom feed URL)",
            MaxLength = 2048
        };
        _showAllLanguagesBox = new CheckBox { Content = "Show built-in feeds for all languages" };
        _showAllLanguagesBox.IsCheckedChanged += (_, _) => RebuildBuiltInCheckboxes();

        _statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var testBtn = new Button { Content = "Test feed" };
        testBtn.Click += async (_, _) => await TestCustomFeedAsync();
        var addBtn = new Button { Content = "Add feed", Classes = { "accent" } };
        addBtn.Click += (_, _) => AddCustomFeed();
        var removeBtn = new Button { Content = "Remove selected" };
        removeBtn.Click += (_, _) => RemoveSelectedCustomFeed();
        var resetBtn = new Button { Content = "Restore defaults" };
        resetBtn.Click += (_, _) => RestoreDefaults();

        var customInputGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8
        };
        customInputGrid.Children.Add(_customUrlBox);
        Grid.SetColumn(testBtn, 1);
        customInputGrid.Children.Add(testBtn);
        Grid.SetColumn(addBtn, 2);
        customInputGrid.Children.Add(addBtn);

        var builtInCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(12),
            Child = new ScrollViewer
            {
                MaxHeight = 230,
                Content = _builtInPanel
            }
        };

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        cancelBtn.Click += (_, _) => Close();
        var saveBtn = new Button { Content = "Save feeds", Classes = { "accent" }, IsDefault = true, MinWidth = 112 };
        saveBtn.Click += async (_, _) => await SaveAsync();

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        footer.Children.Add(resetBtn);
        var rightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelBtn, saveBtn }
        };
        Grid.SetColumn(rightButtons, 2);
        footer.Children.Add(rightButtons);

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto"),
            RowSpacing = 12
        };

        var headerStack = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "Manage RSS & Atom news feeds", FontSize = 22, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = $"Select up to {NewsFeedService.MaximumFeeds} news sources from the catalog or add your own custom RSS/Atom feed URLs.",
                    Opacity = 0.8,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        root.Children.Add(headerStack);

        Grid.SetRow(_showAllLanguagesBox, 1);
        root.Children.Add(_showAllLanguagesBox);

        var mainContent = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Built-in gaming feeds", FontWeight = FontWeight.SemiBold },
                builtInCard,
                new TextBlock { Text = "Custom RSS / Atom feeds", FontWeight = FontWeight.SemiBold },
                customInputGrid,
                _customFeedsList,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { removeBtn } }
            }
        };
        var scroll = new ScrollViewer { Content = mainContent };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        Grid.SetRow(_statusText, 3);
        root.Children.Add(_statusText);

        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await LoadCurrentFeedsAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        base.OnKeyDown(e);
    }

    private HashSet<string> _selectedBuiltInUrls = new(StringComparer.OrdinalIgnoreCase);

    private async Task LoadCurrentFeedsAsync()
    {
        try
        {
            var saved = await _store.GetPreferenceAsync(NewsFeedCatalog.PreferenceKey, _closing.Token);
            IReadOnlyList<string> activeUrls;
            try
            {
                activeUrls = saved is null
                    ? NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
                    : NewsFeedService.ParseFeedUrls(saved);
            }
            catch
            {
                activeUrls = NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode);
            }

            _selectedBuiltInUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _customUrls.Clear();

            var knownUrls = NewsFeedCatalog.All.Select(s => s.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var url in activeUrls)
            {
                if (knownUrls.Contains(url))
                    _selectedBuiltInUrls.Add(url);
                else if (!_customUrls.Contains(url, StringComparer.OrdinalIgnoreCase))
                    _customUrls.Add(url);
            }

            RebuildBuiltInCheckboxes();
            RefreshCustomList();
            UpdateCountStatus();
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private void RebuildBuiltInCheckboxes()
    {
        foreach (var (src, box) in _builtInChecks)
        {
            if (box.IsChecked == true) _selectedBuiltInUrls.Add(src.Url);
            else _selectedBuiltInUrls.Remove(src.Url);
        }

        _builtInChecks.Clear();
        _builtInPanel.Children.Clear();

        var sources = _showAllLanguagesBox.IsChecked == true
            ? NewsFeedCatalog.All
            : NewsFeedCatalog.For(LocalizationService.CurrentCode);

        foreach (var group in sources.GroupBy(s => s.Group))
        {
            var header = new TextBlock
            {
                Text = group.Key.ToString(),
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 2)
            };
            header[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            _builtInPanel.Children.Add(header);

            foreach (var source in group)
            {
                var langTag = _showAllLanguagesBox.IsChecked == true ? $" [{source.Language.ToUpperInvariant()}]" : "";
                var box = new CheckBox
                {
                    Content = $"{source.Name}{langTag} · {source.Url}",
                    IsChecked = _selectedBuiltInUrls.Contains(source.Url)
                };
                var captured = source;
                box.IsCheckedChanged += (_, _) =>
                {
                    if (box.IsChecked == true) _selectedBuiltInUrls.Add(captured.Url);
                    else _selectedBuiltInUrls.Remove(captured.Url);
                    UpdateCountStatus();
                };
                _builtInChecks.Add((source, box));
                _builtInPanel.Children.Add(box);
            }
        }
    }

    private void RefreshCustomList()
    {
        _customFeedsList.ItemsSource = _customUrls.ToArray();
    }

    private List<string> CollectAllSelectedUrls()
    {
        foreach (var (src, box) in _builtInChecks)
        {
            if (box.IsChecked == true) _selectedBuiltInUrls.Add(src.Url);
            else _selectedBuiltInUrls.Remove(src.Url);
        }
        return _selectedBuiltInUrls
            .Concat(_customUrls)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void UpdateCountStatus()
    {
        var count = CollectAllSelectedUrls().Count;
        _statusText.Text = count > NewsFeedService.MaximumFeeds
            ? $"Too many feeds selected ({count}/{NewsFeedService.MaximumFeeds}). Disable or remove {count - NewsFeedService.MaximumFeeds} feed(s) before saving."
            : $"{count} / {NewsFeedService.MaximumFeeds} feed(s) active.";
    }

    private void AddCustomFeed()
    {
        var raw = _customUrlBox.Text?.Trim() ?? "";
        if (!NewsFeedService.TryValidateFeedUrl(raw, out var uri))
        {
            _statusText.Text = "Enter a valid public HTTP(S) RSS or Atom feed URL.";
            return;
        }
        var normalized = uri.AbsoluteUri;
        if (CollectAllSelectedUrls().Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _statusText.Text = "That feed URL is already in your list.";
            return;
        }
        if (CollectAllSelectedUrls().Count >= NewsFeedService.MaximumFeeds)
        {
            _statusText.Text = $"You can enable at most {NewsFeedService.MaximumFeeds} feeds at once.";
            return;
        }
        _customUrls.Add(normalized);
        _customUrlBox.Text = "";
        RefreshCustomList();
        UpdateCountStatus();
    }

    private void RemoveSelectedCustomFeed()
    {
        if (_customFeedsList.SelectedItem is not string selected) return;
        _customUrls.RemoveAll(u => string.Equals(u, selected, StringComparison.OrdinalIgnoreCase));
        RefreshCustomList();
        UpdateCountStatus();
    }

    private void RestoreDefaults()
    {
        _selectedBuiltInUrls = NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _customUrls.Clear();
        RebuildBuiltInCheckboxes();
        RefreshCustomList();
        UpdateCountStatus();
        _statusText.Text = "Restored default feeds for the current language (click Save feeds to apply).";
    }

    private async Task TestCustomFeedAsync()
    {
        if (_busy) return;
        var raw = _customUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw) && _customFeedsList.SelectedItem is string sel)
            raw = sel;
        if (!NewsFeedService.TryValidateFeedUrl(raw, out var uri))
        {
            _statusText.Text = "Enter or select a valid public HTTP(S) feed URL to test.";
            return;
        }

        _busy = true;
        _statusText.Text = $"Testing {uri.Host}…";
        try
        {
            using var service = new NewsFeedService();
            var articles = await service.RefreshAsync([uri.AbsoluteUri], _closing.Token);
            if (_closed) return;
            _statusText.Text = articles.Count > 0
                ? $"Feed OK: '{articles[0].FeedTitle}' returned {articles.Count} article(s). Latest: \"{articles[0].Title}\""
                : "Connected to feed, but 0 parseable RSS/Atom articles were returned.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) _statusText.Text = $"Feed test failed: {ex.Message}";
        }
        finally { _busy = false; }
    }

    private async Task SaveAsync()
    {
        if (_busy) return;
        var urls = CollectAllSelectedUrls();
        if (urls.Count > NewsFeedService.MaximumFeeds)
        {
            _statusText.Text = $"Select at most {NewsFeedService.MaximumFeeds} feeds.";
            return;
        }
        try
        {
            var payload = string.Join(Environment.NewLine, urls);
            if (urls.Count > 0) _ = NewsFeedService.ParseFeedUrls(payload);
            await _store.SetPreferenceAsync(NewsFeedCatalog.PreferenceKey, payload, _closing.Token);
            Changed = true;
            Close();
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }
}
