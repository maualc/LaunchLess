using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public sealed record PersonalCaptureOpenRequest(
    MediaAsset Selected,
    IReadOnlyList<MediaAsset> AllItems,
    Func<MediaAsset, (string Title, string? Subtitle)> CaptionProvider);

public sealed partial class PersonalCapturesView : UserControl, IDisposable
{
    private const double GridGap = 14;
    private const double ScrollbarGutter = 12;
    private const double TargetCardWidth = 236;
    private const int MinColumns = 2;
    private const int MaxColumns = 7;
    private const int RowsPerPage = 6;
    private const int ThumbnailDecodeWidth = 420;

    private static readonly Regex CaptureDateTail = new(
        @"(?:[\s._-]+(?:\d{4}[-._]\d{2}[-._]\d{2}|\d{8}))(?:[\s._-]+\d{2}[-._]\d{2}(?:[-._]\d{2})?)?(?:[\s._-]+\d+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> GenericCaptureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "screenshot", "screenshots", "capture", "captures", "clip", "clips", "video", "videos",
        "recording", "recordings", "replay", "replays", "desktop", "image", "images", "img", "vid",
        "captura", "capturas", "pantalla", "screen", "media", "remote", "userdata"
    };

    private static readonly Brush ClipScrimBrush = Freeze(new LinearGradientBrush(
        Color.FromArgb(0, 0, 0, 0), Color.FromArgb(115, 0, 0, 0), 90));

    private static readonly Brush ReadyDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(76, 209, 128)));
    private static readonly Brush MissingDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(229, 107, 111)));

    private readonly LibraryStore _store;
    private readonly PersonalMediaCatalogService _catalog;
    private readonly PersonalMediaThumbnailService _thumbnails;
    private readonly Func<PersonalCaptureOpenRequest, Task> _openCapture;

    private readonly TextBlock _headerTitle = new() { FontSize = 26, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _headerSubtitle = new() { FontSize = 13, Margin = new Thickness(0, 3, 0, 0) };
    private readonly Button _addFolder = new();
    private readonly Button _rescan = new();

    private readonly Button _filterAll = new();
    private readonly Button _filterImages = new();
    private readonly Button _filterVideos = new();
    private readonly TextBlock _gameFilterLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _gameFilter = new() { MinWidth = 190, MaxWidth = 250, Height = 34 };
    private readonly TextBlock _dateFilterLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 8, 0) };
    private readonly ComboBox _dateFilter = new() { MinWidth = 140, Height = 34 };
    private readonly Button _clearFilters = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(10, 0, 0, 0) };

    private readonly Border _foldersCard = new() { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 14) };
    private readonly TextBlock _foldersTitle = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _foldersCount = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _foldersSummaryChips = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _foldersToggle = new();
    private readonly Border _foldersExpandedHost = new() { BorderThickness = new Thickness(0, 1, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Grid _foldersGrid = new();
    private readonly TextBlock _foldersHelper = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };

    private readonly ScrollViewer _gridScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Grid _cardsGrid = new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 0, ScrollbarGutter, 4)
    };
    private readonly Border _emptyState = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(24, 48, 24, 48) };
    private readonly TextBlock _emptyText = new() { FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };

    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly TextBlock _pageLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0), FontSize = 12.5 };
    private readonly Button _previous = new() { MinWidth = 104 };
    private readonly Button _next = new() { MinWidth = 104 };

    private readonly DispatcherTimer _catalogChangedTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _resizeReloadTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };

    private IReadOnlyList<PersonalMediaGameOption> _games = [];
    private IReadOnlyList<GameChoice> _gameChoices = [];
    private IReadOnlyList<MediaWatchedFolder> _watchedFolders = [];
    private IReadOnlyList<PersonalMediaCatalogEntry> _pageEntries = [];
    private readonly List<CardVisual> _cards = [];
    private readonly Dictionary<string, BitmapSource> _thumbCache = new(StringComparer.Ordinal);

    private string _typeFilterValue = "all";
    private int _columns = 4;
    private double _cardWidth = 250;
    private double _thumbHeight = 141;
    private int _page;
    private int _totalCount;
    private bool _foldersExpanded;
    private bool _loading;
    private bool _rescanning;
    private bool _updatingFilters;
    private int _loadVersion;
    private bool _disposed;

    public PersonalCapturesView(LibraryStore store, PersonalMediaCatalogService catalog,
        Func<PersonalCaptureOpenRequest, Task> openCapture)
    {
        _store = store;
        _catalog = catalog;
        _openCapture = openCapture;
        _thumbnails = new PersonalMediaThumbnailService(store);

        BuildLayout();
        ApplyLocalization();

        _catalog.CatalogChanged += Catalog_CatalogChanged;
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        _catalogChangedTimer.Tick += CatalogChangedTimer_Tick;
        _resizeReloadTimer.Tick += ResizeReloadTimer_Tick;
        Loaded += View_Loaded;
        Unloaded += View_Unloaded;

        _addFolder.Click += async (_, _) => await AddFolderAsync();
        _rescan.Click += async (_, _) => await RunRescanAsync();
        _filterAll.Click += async (_, _) => await SetTypeFilterAsync("all");
        _filterImages.Click += async (_, _) => await SetTypeFilterAsync("images");
        _filterVideos.Click += async (_, _) => await SetTypeFilterAsync("videos");
        _clearFilters.Click += async (_, _) => await ClearFiltersAsync();
        _foldersToggle.Click += (_, _) => ToggleFoldersExpanded();
        _previous.Click += async (_, _) => { if (_page > 0) { _page--; await LoadPageAsync(); } };
        _next.Click += async (_, _) => { _page++; await LoadPageAsync(); };
        _gameFilter.SelectionChanged += Filter_SelectionChanged;
        _dateFilter.SelectionChanged += Filter_SelectionChanged;

        _gridScroll.SizeChanged += GridScroll_SizeChanged;
        _gridScroll.ScrollChanged += GridScroll_ScrollChanged;
    }

    internal int CurrentColumns => _columns;
    internal int CurrentPageSize => _columns * RowsPerPage;
    internal double CurrentCardWidth => _cardWidth;
    internal bool AreFoldersExpanded => _foldersExpanded;
    internal int VisibleCardCount => _cards.Count;

    public static (int Columns, double CardWidth, double ThumbHeight) CalculateGridMetrics(double availableWidth, double gap = GridGap)
    {
        var width = Math.Max(gap * (MinColumns - 1), availableWidth);
        var columns = Math.Clamp((int)Math.Floor((width + gap) / (TargetCardWidth + gap)), MinColumns, MaxColumns);
        var cardWidth = (width - gap * (columns - 1)) / columns;
        var thumbHeight = Math.Round(cardWidth * 9d / 16d);
        return (columns, cardWidth, thumbHeight);
    }

    public static string FriendlyFolderName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.TrimEnd('\\', '/');
        var segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i].Equals("userdata", StringComparison.OrdinalIgnoreCase) && i + 1 < segments.Length && segments[i + 1].All(char.IsDigit))
                return LocalizationService.FormatKey("CapturesFolderSteamAccount", segments[i + 1]);
            if (segments[i].Equals("760", StringComparison.OrdinalIgnoreCase) && i + 1 < segments.Length && segments[i + 1].Equals("remote", StringComparison.OrdinalIgnoreCase))
                return LocalizationService.TranslateKey("CapturesFolderSteam");
        }
        var leaf = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? trimmed : leaf;
    }

    private void BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(28, 22, 28, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Filter toolbar
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Watched folders
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Grid
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer

        // ---- 1. Header ----
        var header = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _headerTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _headerSubtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titleStack.Children.Add(_headerTitle);
        titleStack.Children.Add(_headerSubtitle);
        header.Children.Add(titleStack);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        StyleButton(_addFolder, "SecondaryButton", new Thickness(0, 0, 8, 0));
        StyleButton(_rescan, "PrimaryButton", new Thickness(0));
        headerActions.Children.Add(_addFolder);
        headerActions.Children.Add(_rescan);
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);
        root.Children.Add(header);

        // ---- 2. Unified Filter Bar (edge-to-edge symmetric) ----
        var filterBar = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var typePillGroup = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center
        };
        typePillGroup.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        typePillGroup.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var typePills = new StackPanel { Orientation = Orientation.Horizontal };
        ConfigureTypePill(_filterAll, "all");
        ConfigureTypePill(_filterImages, "images");
        ConfigureTypePill(_filterVideos, "videos");
        typePills.Children.Add(_filterAll);
        typePills.Children.Add(_filterImages);
        typePills.Children.Add(_filterVideos);
        typePillGroup.Child = typePills;
        filterBar.Children.Add(typePillGroup);

        var rightFilters = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _gameFilterLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _dateFilterLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        rightFilters.Children.Add(_gameFilterLabel);
        rightFilters.Children.Add(_gameFilter);
        rightFilters.Children.Add(_dateFilterLabel);
        rightFilters.Children.Add(_dateFilter);
        StyleButton(_clearFilters, "SecondaryButton", new Thickness(10, 0, 0, 0));
        _clearFilters.Padding = new Thickness(10, 5, 10, 5);
        _clearFilters.MinHeight = 34;
        rightFilters.Children.Add(_clearFilters);
        Grid.SetColumn(rightFilters, 2);
        filterBar.Children.Add(rightFilters);
        Grid.SetRow(filterBar, 1);
        root.Children.Add(filterBar);

        AddDateFilterOptions();

        // ---- 3. Watched Folders Manager ----
        _foldersCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _foldersCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var foldersStack = new StackPanel();
        var foldersTopBar = new Grid { Margin = new Thickness(14, 9, 10, 9), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        foldersTopBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foldersTopBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foldersTopBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foldersTopBar.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null) return;
            ToggleFoldersExpanded();
        };

        var foldersHeading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var folderIcon = CreateVectorIcon("M3,6 H9 L11,8 H21 V18 H3 Z", 15, "AccentBrush", strokeThickness: 1.7);
        folderIcon.Margin = new Thickness(0, 0, 8, 0);
        _foldersTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var countBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        countBadge.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        _foldersCount.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        countBadge.Child = _foldersCount;
        foldersHeading.Children.Add(folderIcon);
        foldersHeading.Children.Add(_foldersTitle);
        foldersHeading.Children.Add(countBadge);
        foldersTopBar.Children.Add(foldersHeading);

        Grid.SetColumn(_foldersSummaryChips, 1);
        foldersTopBar.Children.Add(_foldersSummaryChips);

        StyleButton(_foldersToggle, "SecondaryButton", new Thickness(10, 0, 0, 0));
        _foldersToggle.Padding = new Thickness(10, 4, 10, 4);
        _foldersToggle.MinHeight = 28;
        _foldersToggle.FontSize = 12;
        Grid.SetColumn(_foldersToggle, 2);
        foldersTopBar.Children.Add(_foldersToggle);
        foldersStack.Children.Add(foldersTopBar);

        _foldersExpandedHost.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var expandedBody = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
        expandedBody.Children.Add(_foldersGrid);
        _foldersHelper.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        expandedBody.Children.Add(_foldersHelper);
        _foldersExpandedHost.Child = expandedBody;
        foldersStack.Children.Add(_foldersExpandedHost);

        _foldersCard.Child = foldersStack;
        Grid.SetRow(_foldersCard, 2);
        root.Children.Add(_foldersCard);

        // ---- 4. Symmetric Responsive Capture Grid ----
        var gridHost = new Grid();
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _emptyState.Child = _emptyText;
        _gridScroll.Content = _cardsGrid;
        gridHost.Children.Add(_gridScroll);
        gridHost.Children.Add(_emptyState);
        Grid.SetRow(gridHost, 3);
        root.Children.Add(gridHost);

        // ---- 5. Symmetric Footer ----
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_status);

        var paging = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        StyleButton(_previous, "SecondaryButton", new Thickness(0));
        _pageLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        StyleButton(_next, "SecondaryButton", new Thickness(0));
        paging.Children.Add(_previous);
        paging.Children.Add(_pageLabel);
        paging.Children.Add(_next);
        Grid.SetColumn(paging, 1);
        footer.Children.Add(paging);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;
        UpdateTypePillVisuals();
    }

    private void ConfigureTypePill(Button button, string value)
    {
        button.Tag = value;
        button.MinHeight = 28;
        button.Padding = new Thickness(13, 4, 13, 4);
        button.Margin = new Thickness(0);
        button.Cursor = Cursors.Hand;
        button.FontSize = 12.5;
        button.BorderThickness = new Thickness(0);
        button.FocusVisualStyle = null;
        button.Template = CreatePillTemplate();
    }

    private static ControlTemplate CreatePillTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "PillBorder";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.92, "PillBorder"));
        template.Triggers.Add(hover);
        template.Seal();
        return template;
    }

    private void UpdateTypePillVisuals()
    {
        foreach (var pill in new[] { _filterAll, _filterImages, _filterVideos })
        {
            var active = string.Equals(pill.Tag as string, _typeFilterValue, StringComparison.Ordinal);
            if (active)
            {
                pill.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
                pill.SetResourceReference(Control.ForegroundProperty, "AccentTextBrush");
                pill.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                pill.Background = Brushes.Transparent;
                pill.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
                pill.FontWeight = FontWeights.Normal;
            }
        }
        UpdateClearFiltersVisibility();
    }

    private void UpdateClearFiltersVisibility()
    {
        var hasFilter = _typeFilterValue != "all"
            || (_gameFilter.SelectedItem as GameChoice)?.Id is not null
            || ((_dateFilter.SelectedItem as FilterChoice)?.Value ?? "any") != "any";
        _clearFilters.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddDateFilterOptions()
    {
        var selected = (_dateFilter.SelectedItem as FilterChoice)?.Value ?? "any";
        _updatingFilters = true;
        try
        {
            var choices = new (string Value, string Source)[]
            {
                ("any", "Any date"),
                ("7", "Last 7 days"),
                ("30", "Last 30 days"),
                ("365", "Last year")
            };
            _dateFilter.ItemsSource = choices.Select(c => new FilterChoice(c.Value, T(c.Source), c.Source)).ToArray();
            _dateFilter.DisplayMemberPath = nameof(FilterChoice.Title);
            _dateFilter.SelectedValuePath = nameof(FilterChoice.Value);
            _dateFilter.SelectedValue = selected;
        }
        finally { _updatingFilters = false; }
    }

    private void ApplyLocalization()
    {
        _headerTitle.Text = TK("MediaSectionTitle");
        _addFolder.Content = CreateButtonContent("M12,5 V19 M5,12 H19", T("Add folder"), 13);
        _rescan.Content = CreateButtonContent("M20,12 A8,8 0 1 1 17.5,6.2 M20,4 V9 H15", T("Rescan folders"), 13);
        AutomationProperties.SetName(_addFolder, T("Add folder"));
        AutomationProperties.SetName(_rescan, T("Rescan folders"));

        _filterAll.Content = TK("CapturesFilterAll");
        _filterImages.Content = TK("CapturesFilterImages");
        _filterVideos.Content = TK("CapturesFilterVideos");
        _gameFilterLabel.Text = TK("CapturesGameLabel");
        _dateFilterLabel.Text = TK("CapturesDateLabel");
        _clearFilters.Content = TK("CapturesClearFilters");

        _foldersTitle.Text = T("Watched folders");
        _foldersHelper.Text = TK("CapturesFoldersHelp");
        UpdateFoldersToggleLabel();

        _previous.Content = TK("CapturesPreviousPage");
        _next.Content = TK("CapturesNextPage");

        AddDateFilterOptions();
        UpdateHeaderSubtitle();
    }

    private void UpdateFoldersToggleLabel()
    {
        var label = _foldersExpanded ? TK("CapturesHideFolders") : TK("CapturesManageFolders");
        var chevron = _foldersExpanded ? "M6,15 L12,9 L18,15" : "M6,9 L12,15 L18,9";
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var icon = CreateVectorIcon(chevron, 11, null, strokeThickness: 2);
        icon.Margin = new Thickness(6, 1, 0, 0);
        icon.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = _foldersToggle });
        panel.Children.Add(icon);
        _foldersToggle.Content = panel;
        AutomationProperties.SetName(_foldersToggle, label);
    }

    private void ToggleFoldersExpanded()
    {
        _foldersExpanded = !_foldersExpanded;
        _foldersExpandedHost.Visibility = _foldersExpanded ? Visibility.Visible : Visibility.Collapsed;
        _foldersSummaryChips.Visibility = _foldersExpanded ? Visibility.Collapsed : Visibility.Visible;
        UpdateFoldersToggleLabel();
        if (_foldersExpanded) RebuildExpandedFoldersGrid();
    }

    private void UpdateHeaderSubtitle()
    {
        if (_totalCount <= 0)
        {
            _headerSubtitle.Text = TK("CapturesSubtitleEmpty");
            return;
        }
        var kind = _typeFilterValue switch { "images" => "Screenshots", "videos" => "Clips", _ => "All" };
        var countLabel = LocalizationService.FormatKey(_totalCount == 1 ? $"CapturesCount{kind}One" : $"CapturesCount{kind}", _totalCount);
        _headerSubtitle.Text = LocalizationService.FormatKey("CapturesSummary", countLabel)
            + (_rescanning ? " · " + T("Scanning watched folders…") : "");
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyLocalization();
        UpdateGridMetricsFromViewport(triggerReloadIfChanged: false);
        try { await RefreshFromNavigationAsync(); }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    public async Task RefreshFromNavigationAsync()
    {
        if (_rescanning || _disposed) return;
        try
        {
            ApplyLocalization();
            await _catalog.InitializeAsync();
            await LoadGameChoicesAsync();
            await RefreshFoldersAsync();
            await RunRescanAsync();
        }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    private void View_Unloaded(object sender, RoutedEventArgs e)
    {
        _catalogChangedTimer.Stop();
        _resizeReloadTimer.Stop();
    }

    private void Catalog_CatalogChanged() => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (!_disposed && IsVisible) _catalogChangedTimer.Start();
    }));

    private async void CatalogChangedTimer_Tick(object? sender, EventArgs e)
    {
        _catalogChangedTimer.Stop();
        if (_disposed || !IsVisible) return;
        if (_loading)
        {
            _catalogChangedTimer.Start();
            return;
        }
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            await RefreshFoldersAsync();
            await LoadPageAsync();
        }, "PersonalCaptures");
    }

    private void GridScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1) return;
        UpdateGridMetricsFromViewport(triggerReloadIfChanged: IsLoaded);
        if (_foldersExpanded) RebuildExpandedFoldersGrid();
    }

    private void GridScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.ViewportWidthChange) > 0.5)
            UpdateGridMetricsFromViewport(triggerReloadIfChanged: IsLoaded);
    }

    internal void ApplyViewportWidthForLayout(double viewportWidth)
    {
        var previousColumns = _columns;
        var (columns, cardWidth, thumbHeight) = CalculateGridMetrics(viewportWidth);
        _columns = columns;
        _cardWidth = cardWidth;
        _thumbHeight = thumbHeight;

        if (columns != previousColumns && _pageEntries.Count > 0)
        {
            RebuildCardsGrid();
        }
        else
        {
            for (var column = 0; column < _cardsGrid.ColumnDefinitions.Count; column += 2)
                _cardsGrid.ColumnDefinitions[column].Width = new GridLength(_cardWidth);
            foreach (var card in _cards) card.ThumbnailHost.Height = _thumbHeight;
        }
    }

    private void UpdateGridMetricsFromViewport(bool triggerReloadIfChanged)
    {
        var viewport = _gridScroll.ViewportWidth;
        if (viewport <= ScrollbarGutter) return;

        var previousColumns = _columns;
        ApplyViewportWidthForLayout(viewport - ScrollbarGutter);
        if (triggerReloadIfChanged && _columns != previousColumns)
        {
            _resizeReloadTimer.Stop();
            _resizeReloadTimer.Start();
        }
    }

    private async void ResizeReloadTimer_Tick(object? sender, EventArgs e)
    {
        _resizeReloadTimer.Stop();
        if (!_disposed && !_loading && IsVisible)
            await AppDiagnosticsLog.RunSafelyAsync(LoadPageAsync, "PersonalCaptures");
    }

    private async Task LoadGameChoicesAsync()
    {
        var previousGameId = (_gameFilter.SelectedItem as GameChoice)?.Id;
        _updatingFilters = true;
        try
        {
            _games = await _catalog.GetGamesAsync();
            var duplicateTitles = _games.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _gameChoices = new[] { new GameChoice(null, TK("CapturesAllGames")) }
                .Concat(_games.Select(game => new GameChoice(game.Id,
                    duplicateTitles.Contains(game.Title) ? $"{game.Title} · {game.Platform}" : game.Title)))
                .ToArray();
            _gameFilter.ItemsSource = _gameChoices;
            _gameFilter.SelectedItem = _gameChoices.FirstOrDefault(choice => choice.Id == previousGameId) ?? _gameChoices[0];
        }
        finally { _updatingFilters = false; }
    }

    private PersonalMediaQuery BuildQuery()
    {
        var gameId = (_gameFilter.SelectedItem as GameChoice)?.Id;
        var period = (_dateFilter.SelectedItem as FilterChoice)?.Value ?? "any";
        DateTimeOffset? from = period == "any" ? null : DateTimeOffset.UtcNow.AddDays(-int.Parse(period, CultureInfo.InvariantCulture));
        return new PersonalMediaQuery(_typeFilterValue, gameId, from, null);
    }

    private async Task SetTypeFilterAsync(string value)
    {
        if (string.Equals(_typeFilterValue, value, StringComparison.Ordinal)) return;
        _typeFilterValue = value;
        UpdateTypePillVisuals();
        _page = 0;
        await LoadPageAsync();
    }

    private async Task ClearFiltersAsync()
    {
        _updatingFilters = true;
        try
        {
            _typeFilterValue = "all";
            if (_gameChoices.Count > 0) _gameFilter.SelectedItem = _gameChoices[0];
            _dateFilter.SelectedValue = "any";
        }
        finally { _updatingFilters = false; }
        UpdateTypePillVisuals();
        _page = 0;
        await LoadPageAsync();
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _updatingFilters) return;
        UpdateClearFiltersVisibility();
        _page = 0;
        await AppDiagnosticsLog.RunSafelyAsync(LoadPageAsync, "PersonalCaptures");
    }

    private async void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }
        ApplyLocalization();
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            await LoadGameChoicesAsync();
            if (IsLoaded)
            {
                await RefreshFoldersAsync();
                await LoadPageAsync();
            }
        }, "PersonalCaptures");
    }

    private async Task AddFolderAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("Choose a folder containing screenshots or clips") };
        var owner = Window.GetWindow(this);
        if ((owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog()) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        await RunActionAsync(async () =>
        {
            await _catalog.AddFolderAsync(dialog.FolderName);
            await RefreshFoldersAsync();
            await LoadPageAsync();
        });
    }

    private void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetStatus(error.Message, true); }
    }

    private void OpenContainingFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path))
        {
            OpenDirectory(System.IO.Path.GetDirectoryName(path));
            return;
        }
        try
        {
            var explorer = new ProcessStartInfo("explorer.exe");
            explorer.ArgumentList.Add("/select," + path);
            Process.Start(explorer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetStatus(error.Message, true); }
    }

    private void OpenDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetStatus(error.Message, true); }
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { SetStatus(error.Message, true); }
    }

    private void SetStatus(string value, bool error = false)
    {
        _status.Text = value;
        _status.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
    }

    private (string Title, bool IsGame) ResolveDisplayTitle(PersonalMediaCatalogEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.GameTitle)) return (entry.GameTitle!, true);
        if (string.IsNullOrWhiteSpace(entry.Asset.LocalPath)) return (T("Unassigned"), false);

        var path = entry.Asset.LocalPath;
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var cleaned = CaptureDateTail.Replace(stem, "").Trim(' ', '_', '-', '.');
        if (cleaned.Length > 1 && !cleaned.All(char.IsDigit) && !GenericCaptureNames.Contains(cleaned))
            return (cleaned, false);

        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = segments.Length - 2; i > 0; i--)
        {
            if (segments[i - 1].Equals("remote", StringComparison.OrdinalIgnoreCase) && segments[i].All(char.IsDigit))
                return (LocalizationService.FormatKey("CapturesSteamApp", segments[i]), false);
        }

        if (!string.IsNullOrWhiteSpace(stem)) return (stem, false);
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path));
        return !string.IsNullOrWhiteSpace(folder) ? (folder, false) : (T("Unassigned"), false);
    }

    private static string TranslateFolderStatus(string status) =>
        string.Equals(status, "Scanning", StringComparison.OrdinalIgnoreCase)
            ? TK("CapturesStatusScanning")
            : T(status);

    private Brush FolderStatusBrush(string status)
    {
        if (string.Equals(status, "Ready", StringComparison.OrdinalIgnoreCase)) return ReadyDotBrush;
        if (string.Equals(status, "Missing", StringComparison.OrdinalIgnoreCase)) return MissingDotBrush;
        return TryFindResource("AccentBrush") as Brush ?? Brushes.Gold;
    }

    private static string FormatBytes(long? value) => value switch
    {
        null => T("Size unavailable"),
        < 1024 => $"{value.Value:N0} B",
        < 1024 * 1024 => $"{value.Value / 1024d:N1} KB",
        < 1024L * 1024 * 1024 => $"{value.Value / 1024d / 1024d:N1} MB",
        _ => $"{value.Value / 1024d / 1024d / 1024d:N1} GB"
    };

    private void StyleButton(Button button, string styleKey, Thickness margin)
    {
        button.SetResourceReference(StyleProperty, styleKey);
        button.Margin = margin;
    }

    private static StackPanel CreateButtonContent(string iconData, string label, double iconSize)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconData),
            Width = iconSize, Height = iconSize,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        path.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Control.Foreground))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        row.Children.Add(path);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static System.Windows.Shapes.Path CreateVectorIcon(string data, double size, string? strokeBrushKey, double strokeThickness = 1.8)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = size, Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (strokeBrushKey is not null) path.SetResourceReference(Shape.StrokeProperty, strokeBrushKey);
        return path;
    }

    private static TControl? FindAncestor<TControl>(DependencyObject current) where TControl : DependencyObject
    {
        while (current is not null)
        {
            if (current is TControl match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static TBrush Freeze<TBrush>(TBrush brush) where TBrush : Freezable
    {
        brush.Freeze();
        return brush;
    }

    private static string T(string source) => LocalizationService.Translate(source);
    private static string TK(string key) => LocalizationService.TranslateKey(key);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _catalog.CatalogChanged -= Catalog_CatalogChanged;
        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        _catalogChangedTimer.Stop();
        _catalogChangedTimer.Tick -= CatalogChangedTimer_Tick;
        _resizeReloadTimer.Stop();
        _resizeReloadTimer.Tick -= ResizeReloadTimer_Tick;
        Loaded -= View_Loaded;
        Unloaded -= View_Unloaded;
        _thumbCache.Clear();
    }

    private sealed record FilterChoice(string Value, string Title, string Source);
    private sealed record GameChoice(long? Id, string Title)
    {
        public override string ToString() => Title;
    }

    private sealed record CardVisual(
        PersonalMediaCatalogEntry Entry,
        Button Root,
        Grid ThumbnailHost,
        Image Image,
        UIElement Placeholder);
}
