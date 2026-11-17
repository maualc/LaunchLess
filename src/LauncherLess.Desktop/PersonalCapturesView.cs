using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public sealed class PersonalCapturesView : UserControl
{
    private const int PageSize = 40;
    private readonly LibraryStore _store;
    private readonly PersonalMediaCatalogService _catalog;
    private readonly PersonalMediaThumbnailService _thumbnails;
    private readonly Func<MediaAsset, IReadOnlyList<MediaAsset>, Task> _playVideo;
    private readonly ObservableCollection<CaptureRow> _rows = [];
    private readonly ObservableCollection<MediaWatchedFolder> _folders = [];
    private readonly List<(TextBlock Control, string Source)> _localizedText = [];
    private readonly ComboBox _typeFilter = new() { MinWidth = 125, Margin = new Thickness(0, 0, 10, 0) };
    private readonly ComboBox _gameFilter = new() { MinWidth = 200, Margin = new Thickness(0, 0, 10, 0) };
    private readonly ComboBox _dateFilter = new() { MinWidth = 145, Margin = new Thickness(0, 0, 10, 0) };
    private readonly ComboBox _association = new() { MinWidth = 230, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ListView _list = new() { ItemsSource = null, BorderThickness = new Thickness(0) };
    private readonly StackPanel _folderPanel = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _pageLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
    private readonly Button _previous = new() { Content = T("Previous page"), MinWidth = 105 };
    private readonly Button _next = new() { Content = T("Next page"), MinWidth = 105 };
    private readonly Button _associate = new() { Content = T("Associate selected"), MinWidth = 145 };
    private readonly Button _play = new() { Content = T("Play clip"), MinWidth = 105 };
    private readonly Button _openFile = new() { Content = T("Open file"), MinWidth = 90 };
    private readonly Button _openFolder = new() { Content = T("Open folder"), MinWidth = 100 };
    private readonly Button _remove = new() { Content = T("Remove from catalog"), MinWidth = 155 };
    private readonly Button _excludeFile = new() { Content = T("Exclude file"), MinWidth = 100 };
    private readonly Button _addFolder = new() { Content = T("Add folder"), MinWidth = 105 };
    private readonly Button _rescan = new() { Content = T("Rescan folders"), MinWidth = 120 };
    private readonly DispatcherTimer _catalogChangedTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IReadOnlyList<PersonalMediaGameOption> _games = [];
    private IReadOnlyList<GameChoice> _gameChoices = [];
    private int _page;
    private bool _loading;
    private bool _rescanning;
    private bool _updatingFilters;

    public PersonalCapturesView(LibraryStore store, PersonalMediaCatalogService catalog,
        Func<MediaAsset, IReadOnlyList<MediaAsset>, Task> playVideo)
    {
        _store = store;
        _catalog = catalog;
        _playVideo = playVideo;
        _thumbnails = new PersonalMediaThumbnailService(store);
        BuildLayout();
        _catalog.CatalogChanged += Catalog_CatalogChanged;
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        _catalogChangedTimer.Tick += CatalogChangedTimer_Tick;
        Loaded += View_Loaded;
        Unloaded += View_Unloaded;
        _previous.Click += async (_, _) => { if (_page > 0) { _page--; await LoadPageAsync(); } };
        _next.Click += async (_, _) => { _page++; await LoadPageAsync(); };
        _addFolder.Click += async (_, _) => await AddFolderAsync();
        _rescan.Click += async (_, _) => await RunRescanAsync();
        _associate.Click += async (_, _) => await AssociateSelectedAsync();
        _play.Click += async (_, _) => await PlaySelectedAsync();
        _openFile.Click += (_, _) => OpenSelectedFile();
        _openFolder.Click += (_, _) => OpenSelectedFolder();
        _remove.Click += async (_, _) => await RemoveSelectedAsync();
        _excludeFile.Click += async (_, _) => await ExcludeSelectedAsync();
        _list.SelectionChanged += List_SelectionChanged;
        _typeFilter.SelectionChanged += Filter_SelectionChanged;
        _gameFilter.SelectionChanged += Filter_SelectionChanged;
        _dateFilter.SelectionChanged += Filter_SelectionChanged;
        UpdateSelectionActions();
    }

    private void BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(26, 20, 26, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new StackPanel();
        title.Children.Add(LocalizedText("Captures", FontSize: 28, FontWeight: FontWeights.SemiBold));
        title.Children.Add(LocalizedText("Browse your screenshots and clips without moving the original files.", Foreground: Brush("MutedBrush"), Margin: new Thickness(0, 3, 0, 0)));
        header.Children.Add(title);
        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerButtons.Children.Add(Styled(_addFolder, "SecondaryButton"));
        headerButtons.Children.Add(Styled(_rescan, "PrimaryButton"));
        Grid.SetColumn(headerButtons, 1); header.Children.Add(headerButtons);
        root.Children.Add(header);

        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 9), VerticalAlignment = VerticalAlignment.Center };
        filters.Children.Add(LocalizedText("Type", VerticalAlignment: VerticalAlignment.Center, Margin: new Thickness(0, 0, 6, 0), Foreground: Brush("MutedBrush")));
        AddFilterOptions(_typeFilter, [("all", "All media"), ("images", "Images"), ("videos", "Videos")], "all"); filters.Children.Add(_typeFilter);
        filters.Children.Add(LocalizedText("Game", VerticalAlignment: VerticalAlignment.Center, Margin: new Thickness(2, 0, 6, 0), Foreground: Brush("MutedBrush")));
        filters.Children.Add(_gameFilter);
        filters.Children.Add(LocalizedText("Date", VerticalAlignment: VerticalAlignment.Center, Margin: new Thickness(2, 0, 6, 0), Foreground: Brush("MutedBrush")));
        AddFilterOptions(_dateFilter, [("any", "Any date"), ("7", "Last 7 days"), ("30", "Last 30 days"), ("365", "Last year")], "any"); filters.Children.Add(_dateFilter);
        Grid.SetRow(filters, 1); root.Children.Add(filters);

        var associationBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 9), VerticalAlignment = VerticalAlignment.Center };
        associationBar.Children.Add(LocalizedText("Link selected capture to", VerticalAlignment: VerticalAlignment.Center, Margin: new Thickness(0, 0, 7, 0), Foreground: Brush("MutedBrush")));
        associationBar.Children.Add(_association);
        associationBar.Children.Add(Styled(_associate, "SecondaryButton"));
        associationBar.Children.Add(Styled(_play, "PrimaryButton"));
        associationBar.Children.Add(Styled(_openFile, "SecondaryButton"));
        associationBar.Children.Add(Styled(_openFolder, "SecondaryButton"));
        associationBar.Children.Add(Styled(_remove, "SecondaryButton"));
        associationBar.Children.Add(Styled(_excludeFile, "SecondaryButton"));
        Grid.SetRow(associationBar, 2); root.Children.Add(associationBar);

        var folders = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        folders.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        folders.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        folders.Children.Add(LocalizedText("Watched folders", FontWeight: FontWeights.SemiBold, Foreground: Brush("MutedBrush"), Margin: new Thickness(0, 0, 0, 3)));
        var folderScroll = new ScrollViewer { Content = _folderPanel, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(folderScroll, 1); folders.Children.Add(folderScroll);
        Grid.SetRow(folders, 3); root.Children.Add(folders);

        _list.ItemTemplate = CreateCaptureTemplate();
        _list.SelectionMode = SelectionMode.Single;
        _list.SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
        _list.SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
        _list.SetValue(ScrollViewer.CanContentScrollProperty, true);
        _list.SetValue(VirtualizingPanel.ScrollUnitProperty, ScrollUnit.Item);
        Grid.SetRow(_list, 4); root.Children.Add(_list);

        var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 10, 0, 0) };
        var paging = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        paging.Children.Add(Styled(_previous, "SecondaryButton")); paging.Children.Add(_pageLabel); paging.Children.Add(Styled(_next, "SecondaryButton"));
        DockPanel.SetDock(paging, Dock.Right); footer.Children.Add(paging);
        footer.Children.Add(_status);
        Grid.SetRow(footer, 5); root.Children.Add(footer);
        Content = root;
    }

    private static DataTemplate CreateCaptureTemplate()
    {
        var root = new FrameworkElementFactory(typeof(Border));
        root.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        root.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
        root.SetValue(Border.PaddingProperty, new Thickness(8));
        var grid = new FrameworkElementFactory(typeof(DockPanel));
        grid.SetValue(FrameworkElement.HeightProperty, 104d);
        grid.SetValue(DockPanel.LastChildFillProperty, true);
        var thumbnailBorder = new FrameworkElementFactory(typeof(Border));
        thumbnailBorder.SetValue(Border.BackgroundProperty, new DynamicResourceExtension("RaisedBrush"));
        thumbnailBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        thumbnailBorder.SetValue(FrameworkElement.WidthProperty, 130d); thumbnailBorder.SetValue(FrameworkElement.HeightProperty, 84d);
        thumbnailBorder.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        thumbnailBorder.SetValue(DockPanel.DockProperty, Dock.Left);
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(Image.StretchProperty, Stretch.UniformToFill);
        image.SetValue(FrameworkElement.MarginProperty, new Thickness(4));
        image.SetBinding(Image.SourceProperty, new Binding(nameof(CaptureRow.Thumbnail)));
        thumbnailBorder.AppendChild(image);
        grid.AppendChild(thumbnailBorder);
        var info = new FrameworkElementFactory(typeof(StackPanel));
        info.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 5, 0, 0));
        var title = new FrameworkElementFactory(typeof(TextBlock)); title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        title.SetValue(TextBlock.FontSizeProperty, 15d); title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(CaptureRow.Title)));
        var metadata = new FrameworkElementFactory(typeof(TextBlock)); metadata.SetValue(TextBlock.MarginProperty, new Thickness(0, 5, 0, 0));
        metadata.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("MutedBrush")); metadata.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        metadata.SetBinding(TextBlock.TextProperty, new Binding(nameof(CaptureRow.Description)));
        var path = new FrameworkElementFactory(typeof(TextBlock)); path.SetValue(TextBlock.MarginProperty, new Thickness(0, 4, 0, 0));
        path.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("MutedBrush")); path.SetValue(TextBlock.FontSizeProperty, 11d);
        path.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis); path.SetBinding(TextBlock.TextProperty, new Binding(nameof(CaptureRow.Path)));
        info.AppendChild(title); info.AppendChild(metadata); info.AppendChild(path);
        grid.AppendChild(info); root.AppendChild(grid);
        return new DataTemplate(typeof(CaptureRow)) { VisualTree = root };
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        try { await RefreshFromNavigationAsync(); }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    public async Task RefreshFromNavigationAsync()
    {
        if (_rescanning) return;
        try
        {
            await _catalog.InitializeAsync();
            await LoadGameChoicesAsync();
            await RefreshFoldersAsync();
            await RunRescanAsync();
        }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    private void View_Unloaded(object sender, RoutedEventArgs e) => _catalogChangedTimer.Stop();

    private void Catalog_CatalogChanged() => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (IsVisible) _catalogChangedTimer.Start();
    }));

    private async void CatalogChangedTimer_Tick(object? sender, EventArgs e)
    {
        _catalogChangedTimer.Stop();
        if (!_loading && IsVisible) await LoadPageAsync();
    }

    private async Task LoadGameChoicesAsync()
    {
        var previousGameId = (_gameFilter.SelectedItem as GameChoice)?.Id;
        var previousAssociationId = (_association.SelectedItem as GameChoice)?.Id;
        _updatingFilters = true;
        try
        {
            _games = await _catalog.GetGamesAsync();
            var duplicateTitles = _games.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _gameChoices = new[] { new GameChoice(null, T("All games")) }.Concat(_games.Select(game => new GameChoice(game.Id,
                duplicateTitles.Contains(game.Title) ? $"{game.Title} · {game.Platform} · #{game.Id}" : game.Title))).ToArray();
            _gameFilter.ItemsSource = _gameChoices;
            _gameFilter.SelectedItem = _gameChoices.FirstOrDefault(choice => choice.Id == previousGameId) ?? _gameChoices[0];
            _association.ItemsSource = _gameChoices.Skip(1).ToArray();
            _association.DisplayMemberPath = nameof(GameChoice.Title);
            _association.SelectedItem = _gameChoices.Skip(1).FirstOrDefault(choice => choice.Id == previousAssociationId);
        }
        finally { _updatingFilters = false; }
    }

    private async Task RefreshFoldersAsync()
    {
        var folders = await _catalog.GetFoldersAsync();
        _folderPanel.Children.Clear();
        foreach (var folder in folders.Where(item => item.IsEnabled))
        {
            var card = new Border { Background = Brush("RaisedBrush"), CornerRadius = new CornerRadius(5), Padding = new Thickness(9, 5, 6, 5), Margin = new Thickness(0, 0, 8, 0) };
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = $"{folder.Path} · {T(folder.LastScanStatus)}", MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(label);
            var exclude = NewButton(T("Exclude folder"), async () => await RunActionAsync(async () => { await _catalog.SetExclusionAsync(folder.Path, true, true); await RefreshFoldersAsync(); await LoadPageAsync(); }));
            exclude.Margin = new Thickness(8, 0, 0, 0); row.Children.Add(exclude);
            var remove = NewButton(T("Stop watching"), async () => await RunActionAsync(async () => { await _catalog.RemoveFolderAsync(folder.Id); await RefreshFoldersAsync(); }));
            remove.Margin = new Thickness(5, 0, 0, 0); row.Children.Add(remove);
            card.Child = row; _folderPanel.Children.Add(card);
        }
        if (_folderPanel.Children.Count == 0) _folderPanel.Children.Add(new TextBlock { Text = T("No watched folders. Add a folder to start indexing."), Foreground = Brush("MutedBrush"), Margin = new Thickness(0, 4, 0, 4) });
    }

    private async Task RunRescanAsync()
    {
        if (_rescanning) return;
        _rescanning = true;
        _rescan.IsEnabled = false;
        try
        {
            SetStatus(T("Scanning watched folders…"));
            await _catalog.ScanAllAsync();
            await RefreshFoldersAsync();
            await LoadPageAsync();
        }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally { _rescan.IsEnabled = true; _rescanning = false; }
    }

    private async Task LoadPageAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            var page = await _catalog.GetPageAsync(BuildQuery(), _page * PageSize, PageSize + 1);
            var items = page.Items.Take(PageSize).ToArray();
            var totalPages = Math.Max(1, (page.TotalCount + PageSize - 1) / PageSize);
            if (_page >= totalPages) _page = totalPages - 1;
            _rows.Clear();
            foreach (var entry in items) _rows.Add(new CaptureRow(entry));
            _list.ItemsSource = _rows;
            _pageLabel.Text = LocalizationService.Format("Page {0} of {1}", _page + 1, totalPages);
            _previous.IsEnabled = _page > 0;
            _next.IsEnabled = _page + 1 < totalPages;
            SetStatus(LocalizationService.Format("{0} captures indexed", page.TotalCount));
            _ = LoadThumbnailsAsync(_rows.ToArray());
            UpdateSelectionActions();
        }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally { _loading = false; }
    }

    private async Task LoadThumbnailsAsync(IReadOnlyList<CaptureRow> rows)
    {
        using var semaphore = new SemaphoreSlim(2, 2);
        await Task.WhenAll(rows.Select(async row =>
        {
            await semaphore.WaitAsync();
            try
            {
                var image = await _thumbnails.GetThumbnailAsync(row.Entry.Asset, 180);
                if (image is not null) await Dispatcher.InvokeAsync(() => row.Thumbnail = image);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            finally { semaphore.Release(); }
        }));
    }

    private PersonalMediaQuery BuildQuery()
    {
        var type = (_typeFilter.SelectedItem as FilterChoice)?.Value ?? "all";
        var gameId = (_gameFilter.SelectedItem as GameChoice)?.Id;
        var period = (_dateFilter.SelectedItem as FilterChoice)?.Value ?? "any";
        DateTimeOffset? from = period == "any" ? null : DateTimeOffset.UtcNow.AddDays(-int.Parse(period, System.Globalization.CultureInfo.InvariantCulture));
        return new PersonalMediaQuery(type, gameId, from, null);
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && !_updatingFilters) { _page = 0; await LoadPageAsync(); }
    }

    private async void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e))); return; }
        foreach (var (control, source) in _localizedText) control.Text = T(source);
        _addFolder.Content = T("Add folder"); _rescan.Content = T("Rescan folders"); _associate.Content = T("Associate selected"); _play.Content = T("Play clip");
        _openFile.Content = T("Open file"); _openFolder.Content = T("Open folder"); _remove.Content = T("Remove from catalog"); _excludeFile.Content = T("Exclude file");
        _previous.Content = T("Previous page"); _next.Content = T("Next page");
        var gameId = (_gameFilter.SelectedItem as GameChoice)?.Id;
        var associationId = (_association.SelectedItem as GameChoice)?.Id;
        _updatingFilters = true;
        try
        {
            RefreshFilterOptions(_typeFilter); RefreshFilterOptions(_dateFilter);
            _games = await _catalog.GetGamesAsync();
            var duplicateTitles = _games.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _gameChoices = new[] { new GameChoice(null, T("All games")) }.Concat(_games.Select(game => new GameChoice(game.Id,
                duplicateTitles.Contains(game.Title) ? $"{game.Title} · {game.Platform} · #{game.Id}" : game.Title))).ToArray();
            _gameFilter.ItemsSource = _gameChoices; _gameFilter.SelectedItem = _gameChoices.FirstOrDefault(choice => choice.Id == gameId) ?? _gameChoices[0];
            _association.ItemsSource = _gameChoices.Skip(1).ToArray(); _association.SelectedItem = _gameChoices.FirstOrDefault(choice => choice.Id == associationId);
        }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally { _updatingFilters = false; }
        if (IsLoaded) { await RefreshFoldersAsync(); await LoadPageAsync(); }
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_list.SelectedItem is CaptureRow selected)
        {
            var gameId = selected.Entry.GameId ?? selected.Entry.SuggestedGameId;
            _association.SelectedItem = _games.FirstOrDefault(game => game.Id == gameId) is { } game
                ? _association.Items.Cast<GameChoice>().FirstOrDefault(choice => choice.Id == game.Id) : null;
        }
        UpdateSelectionActions();
    }

    private async Task AddFolderAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("Choose a folder containing screenshots or clips") };
        var owner = Window.GetWindow(this);
        if ((owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog()) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        await RunActionAsync(async () => { await _catalog.AddFolderAsync(dialog.FolderName); await RefreshFoldersAsync(); await LoadPageAsync(); });
    }

    private async Task AssociateSelectedAsync()
    {
        if (_list.SelectedItem is not CaptureRow selected) return;
        var gameId = (_association.SelectedItem as GameChoice)?.Id;
        await RunActionAsync(async () => { await _catalog.AssociateAsync(selected.Entry.Asset.Id, gameId); await LoadPageAsync(); });
    }

    private async Task PlaySelectedAsync()
    {
        if (_list.SelectedItem is not CaptureRow selected || selected.Entry.Asset.Kind != GameMediaKind.PersonalClip) return;
        var collection = _rows.Select(row => row.Entry.Asset)
            .Where(asset => asset.Kind == GameMediaKind.PersonalClip && asset.Availability == MediaAvailability.LocalReady)
            .ToArray();
        await RunActionAsync(() => _playVideo(selected.Entry.Asset, collection));
    }

    private async Task RemoveSelectedAsync()
    {
        if (_list.SelectedItem is not CaptureRow selected) return;
        await RunActionAsync(async () => { await _catalog.RemoveFromCatalogAsync(selected.Entry.Asset.Id); await LoadPageAsync(); });
    }

    private async Task ExcludeSelectedAsync()
    {
        if (_list.SelectedItem is not CaptureRow selected || string.IsNullOrWhiteSpace(selected.Entry.Asset.LocalPath)) return;
        await RunActionAsync(async () => { await _catalog.SetExclusionAsync(selected.Entry.Asset.LocalPath, false, true); await RefreshFoldersAsync(); await LoadPageAsync(); });
    }

    private void OpenSelectedFile()
    {
        if (_list.SelectedItem is not CaptureRow selected || string.IsNullOrWhiteSpace(selected.Entry.Asset.LocalPath)) return;
        try { Process.Start(new ProcessStartInfo(selected.Entry.Asset.LocalPath) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetStatus(error.Message, true); }
    }

    private void OpenSelectedFolder()
    {
        if (_list.SelectedItem is not CaptureRow selected || string.IsNullOrWhiteSpace(selected.Entry.Asset.LocalPath)) return;
        try
        {
            var explorer = new ProcessStartInfo("explorer.exe");
            explorer.ArgumentList.Add("/select," + selected.Entry.Asset.LocalPath);
            Process.Start(explorer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetStatus(error.Message, true); }
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    private void UpdateSelectionActions()
    {
        var selected = _list.SelectedItem is CaptureRow;
        _association.IsEnabled = selected;
        _associate.IsEnabled = selected;
        _play.IsEnabled = _list.SelectedItem is CaptureRow { Entry.Asset.Kind: GameMediaKind.PersonalClip } clip
            && VideoPlaybackMediaResolver.TryApprove(clip.Entry.Asset, out _, out _);
        _openFile.IsEnabled = selected;
        _openFolder.IsEnabled = selected;
        _remove.IsEnabled = selected;
        _excludeFile.IsEnabled = selected;
    }

    private void SetStatus(string value, bool error = false)
    {
        _status.Text = value;
        _status.Foreground = error ? Brush("ErrorBrush") : Brush("MutedBrush");
    }

    private void AddFilterOptions(ComboBox combo, IReadOnlyList<(string Value, string Title)> choices, string selected)
    {
        combo.ItemsSource = choices.Select(choice => new FilterChoice(choice.Value, T(choice.Title), choice.Title)).ToArray();
        combo.DisplayMemberPath = nameof(FilterChoice.Title);
        combo.SelectedValuePath = nameof(FilterChoice.Value);
        combo.SelectedValue = selected;
    }

    private void RefreshFilterOptions(ComboBox combo)
    {
        if (combo.ItemsSource is not IEnumerable<FilterChoice> choices) return;
        var selected = (combo.SelectedItem as FilterChoice)?.Value;
        combo.ItemsSource = choices.Select(choice => choice with { Title = T(choice.Source) }).ToArray();
        combo.SelectedValue = selected;
    }

    private TextBlock LocalizedText(string source, FontWeight? FontWeight = null, double? FontSize = null,
        Brush? Foreground = null, Thickness? Margin = null, VerticalAlignment? VerticalAlignment = null)
    {
        var text = new TextBlock { Text = T(source) };
        if (FontWeight.HasValue) text.FontWeight = FontWeight.Value;
        if (FontSize.HasValue) text.FontSize = FontSize.Value;
        if (Foreground is not null) text.Foreground = Foreground;
        if (Margin.HasValue) text.Margin = Margin.Value;
        if (VerticalAlignment.HasValue) text.VerticalAlignment = VerticalAlignment.Value;
        _localizedText.Add((text, source));
        return text;
    }

    private Button Styled(Button button, string styleKey)
    {
        button.Style = (Style)FindResource(styleKey);
        button.Margin = new Thickness(0, 0, 7, 0);
        return button;
    }

    private Button NewButton(string content, Action action)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(6, 2, 6, 2), MinHeight = 27,
            Style = FindResource("SecondaryButton") as Style,
            ToolTip = content, IsTabStop = true
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static string T(string source) => LocalizationService.Translate(source);
    private Brush Brush(string key) => (Brush)FindResource(key);

    public void Dispose()
    {
        _catalog.CatalogChanged -= Catalog_CatalogChanged;
        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        _catalogChangedTimer.Stop();
        _catalogChangedTimer.Tick -= CatalogChangedTimer_Tick;
        Loaded -= View_Loaded;
        Unloaded -= View_Unloaded;
    }

    private sealed record FilterChoice(string Value, string Title, string Source);
    private sealed record GameChoice(long? Id, string Title)
    {
        public override string ToString() => Title;
    }

    private sealed class CaptureRow : INotifyPropertyChanged
    {
        public CaptureRow(PersonalMediaCatalogEntry entry)
        {
            Entry = entry;
            var date = entry.Asset.FileCreatedAtUtc ?? entry.Asset.FileModifiedAtUtc ?? entry.Asset.CreatedAtUtc;
            Title = System.IO.Path.GetFileName(entry.Asset.LocalPath) ?? T("Unknown file");
            Description = $"{T(entry.Asset.Kind == GameMediaKind.PersonalClip ? "Video" : "Image")} · {date.ToLocalTime():g} · {FormatBytes(entry.Asset.SizeBytes)}"
                + (entry.GameTitle is null ? "" : $" · {T(entry.IsSuggestedAssociation ? "Suggested game" : "Game")}: {entry.GameTitle}");
            Path = entry.Asset.LocalPath ?? "";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public PersonalMediaCatalogEntry Entry { get; }
        public string Title { get; }
        public string Description { get; }
        public string Path { get; }
        private BitmapSource? _thumbnail;
        public BitmapSource? Thumbnail { get => _thumbnail; set { _thumbnail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail))); } }

        private static string FormatBytes(long? value) => value switch
        {
            null => T("Size unavailable"),
            < 1024 => $"{value.Value:N0} B",
            < 1024 * 1024 => $"{value.Value / 1024d:N1} KB",
            < 1024L * 1024 * 1024 => $"{value.Value / 1024d / 1024d:N1} MB",
            _ => $"{value.Value / 1024d / 1024d / 1024d:N1} GB"
        };
    }
}
