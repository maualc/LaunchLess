using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;
using ShapePath = global::Avalonia.Controls.Shapes.Path;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class AddGameWindow : Window
{
    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly CoreMetadataImageStore? _sharedImageStore;
    private readonly CoreStoreGameDetailsService? _sharedStoreDetails;
    private readonly IBrush _surfaceBrush;
    private readonly IBrush _raisedBrush;
    private readonly IBrush _hoverBrush;
    private readonly IBrush _selectedBrush;
    private readonly IBrush _lineBrush;
    private readonly IBrush _mutedBrush;
    private readonly IBrush _textBrush;
    private readonly IBrush _accentBrush;
    private readonly TextBox _steamSearchBox;
    private readonly Button _steamSearchClearBtn;
    private readonly Button _steamSearchBtn;
    private readonly Border _steamResultsPanel;
    private readonly TranslateTransform _steamResultsTransform;
    private readonly TextBlock _steamResultsStatus;
    private readonly ScrollViewer _steamResultsScroll;
    private readonly StackPanel _steamResultsStrip;
    private readonly DispatcherTimer _searchDebounce;
    private readonly List<(Button Card, SteamStoreSearchMatch Match)> _matchCards = [];
    private readonly TextBox _steamAppIdBox;
    private readonly TextBox _titleBox;
    private readonly TextBox _exeBox;
    private readonly TextBox _argsBox;
    private readonly TextBox _workDirBox;
    private readonly TextBox _tagsBox;
    private readonly TextBox _descriptionBox;
    private readonly ComboBox _desktopEntryBox;
    private readonly TextBlock _status;
    private readonly Button _addBtn;

    private IReadOnlyList<LinuxDesktopGameEntry> _desktopEntries = [];
    private IReadOnlyList<SteamStoreSearchMatch> _steamMatches = [];
    private SteamStoreSearchMatch? _selectedSteamMatch;
    private CoreStoreDetails? _selectedSteamDetails;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _detailsCts;
    private bool _saving;

    public bool Added { get; private set; }
    public SteamAutofillMedia? DownloadedMedia { get; private set; }

    public AddGameWindow(
        LibraryStore store,
        XdgPlatformPaths paths,
        CoreMetadataImageStore? imageStore = null,
        CoreStoreGameDetailsService? storeDetails = null)
    {
        _store = store;
        _paths = paths;
        _sharedImageStore = imageStore;
        _sharedStoreDetails = storeDetails;

        var active = AvaloniaAppearanceService.Current;
        Title = Loc.T("UiAddLocalGame", "Add local game");
        Width = 660;
        MaxHeight = 780;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        _surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        _raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush");
        _hoverBrush = AvaloniaAppearanceService.Brush(active, "HoverBrush");
        _selectedBrush = AvaloniaAppearanceService.Brush(active, "SelectedBrush");
        _lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        _mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        _textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");
        _accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounce.Tick += async (_, _) =>
        {
            _searchDebounce.Stop();
            await SearchSteamAsync(_steamSearchBox?.Text);
        };

        _steamSearchBox = new TextBox
        {
            Height = 40,
            Padding = new Thickness(12, 0, 34, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            PlaceholderText = Loc.T("AddGameSteamSearchPlaceholder", "Search Steam to autofill metadata & art…")
        };
        _steamSearchBox.TextChanged += SteamSearchBox_TextChanged;
        _steamSearchBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _searchDebounce.Stop();
                await SearchSteamAsync(_steamSearchBox.Text);
                return;
            }
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(_steamSearchBox.Text))
            {
                e.Handled = true;
                _steamSearchBox.Text = string.Empty;
            }
        };

        _steamSearchClearBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
            IsVisible = false,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new ShapePath
            {
                Data = Geometry.Parse("M1,1 L9,9 M9,1 L1,9"),
                Width = 10,
                Height = 10,
                Stretch = Stretch.Uniform,
                Stroke = _mutedBrush,
                StrokeThickness = 1.4,
                StrokeLineCap = PenLineCap.Round
            }
        };
        _steamSearchClearBtn.Click += (_, _) =>
        {
            _steamSearchBox.Text = string.Empty;
            _steamSearchBox.Focus();
        };

        _steamSearchBtn = new Button
        {
            Width = 40,
            Height = 40,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new ShapePath
            {
                Data = Geometry.Parse("M6.5,1 A5.5,5.5 0 1 1 6.49,1 Z M10.6,10.6 L14.5,14.5"),
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                Stroke = _textBrush,
                StrokeThickness = 1.7,
                StrokeLineCap = PenLineCap.Round
            }
        };
        _steamSearchBtn.Click += async (_, _) =>
        {
            _searchDebounce.Stop();
            var query = string.IsNullOrWhiteSpace(_steamSearchBox.Text) ? _titleBox?.Text : _steamSearchBox.Text;
            if (!string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(_steamSearchBox.Text))
            {
                _steamSearchBox.Text = query.Trim();
                _searchDebounce.Stop();
            }
            await SearchSteamAsync(query);
        };

        _steamResultsStatus = new TextBlock
        {
            Foreground = _mutedBrush,
            FontSize = 12,
            Margin = new Thickness(2, 0, 2, 6),
            IsVisible = false
        };

        _steamResultsStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal
        };

        _steamResultsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsVisible = false,
            Content = _steamResultsStrip
        };
        _steamResultsScroll.PointerWheelChanged += (_, e) =>
        {
            var maxOffset = Math.Max(0, _steamResultsScroll.Extent.Width - _steamResultsScroll.Viewport.Width);
            if (maxOffset <= 0.5 || Math.Abs(e.Delta.Y) < 0.001) return;
            var nextX = Math.Clamp(_steamResultsScroll.Offset.X - e.Delta.Y * 48, 0, maxOffset);
            _steamResultsScroll.Offset = new Vector(nextX, _steamResultsScroll.Offset.Y);
            e.Handled = true;
        };

        _steamResultsTransform = new TranslateTransform(0, -8);
        var resultsGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        resultsGrid.Children.Add(_steamResultsStatus);
        Grid.SetRow(_steamResultsScroll, 1);
        resultsGrid.Children.Add(_steamResultsScroll);

        _steamResultsPanel = new Border
        {
            Background = _surfaceBrush,
            BorderBrush = _lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 10, 10, 8),
            IsVisible = false,
            Opacity = 0,
            RenderTransform = _steamResultsTransform,
            Child = resultsGrid
        };

        _steamAppIdBox = new TextBox { PlaceholderText = "e.g. 504230" };
        _titleBox = new TextBox { PlaceholderText = Loc.T("UiAddGameTitleLabel", "Game title") };
        _exeBox = new TextBox { PlaceholderText = "Absolute path to Linux binary, AppImage, or Windows .exe" };
        _argsBox = new TextBox { PlaceholderText = "Optional launch arguments" };
        _workDirBox = new TextBox { PlaceholderText = "Optional working directory" };
        _tagsBox = new TextBox { PlaceholderText = "Optional comma-separated tags" };
        _descriptionBox = new TextBox
        {
            PlaceholderText = Loc.T("UiAddGameDescriptionLabel", "Optional description (auto-filled when selecting from Steam)"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 68,
            MaxHeight = 110
        };
        _desktopEntryBox = new ComboBox { PlaceholderText = "Or pick a detected .desktop Linux game…", HorizontalAlignment = HorizontalAlignment.Stretch };
        _desktopEntryBox.SelectionChanged += (_, _) => ApplyDesktopEntry();
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = _mutedBrush };

        var browseBtn = new Button { Content = Loc.T("UiBrowse", "Browse…") };
        browseBtn.Click += async (_, _) => await BrowseExecutableAsync();
        var scanDesktopBtn = new Button { Content = Loc.T("UiAddGameScanDesktop", "Scan .desktop games") };
        scanDesktopBtn.Click += (_, _) => ScanDesktopEntries();
        _addBtn = new Button { Content = Loc.T("UiAddGameButton", "Add game"), Classes = { "accent" } };
        _addBtn.Click += async (_, _) => await SaveAsync();
        var cancelBtn = new Button { Content = Loc.T("UiCancel", "Cancel"), IsCancel = true };
        cancelBtn.Click += (_, _) => Close();

        var searchInputHost = new Grid();
        searchInputHost.Children.Add(_steamSearchBox);
        searchInputHost.Children.Add(_steamSearchClearBtn);

        var steamSearchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        steamSearchRow.Children.Add(searchInputHost);
        Grid.SetColumn(_steamSearchBtn, 1);
        steamSearchRow.Children.Add(_steamSearchBtn);

        var exeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        exeRow.Children.Add(_exeBox);
        Grid.SetColumn(browseBtn, 1);
        exeRow.Children.Add(browseBtn);

        var desktopRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        desktopRow.Children.Add(_desktopEntryBox);
        Grid.SetColumn(scanDesktopBtn, 1);
        desktopRow.Children.Add(scanDesktopBtn);

        var titleAndAppId = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1*"), ColumnSpacing = 10 };
        var titleCol = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = Loc.T("UiAddGameTitleLabel", "Title") }, _titleBox } };
        var appIdCol = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = Loc.T("UiAddGameSteamAppId", "Steam AppID (optional)") }, _steamAppIdBox } };
        titleAndAppId.Children.Add(titleCol);
        Grid.SetColumn(appIdCol, 1);
        titleAndAppId.Children.Add(appIdCol);

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(24, 18, 24, 20),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiAddGameTitle", "Add local or native Linux game"), FontSize = 20, FontWeight = FontWeight.SemiBold },
                    steamSearchRow,
                    _steamResultsPanel,
                    desktopRow,
                    titleAndAppId,
                    new TextBlock { Text = Loc.T("UiAddGameExecutableLabel", "Executable") }, exeRow,
                    new TextBlock { Text = Loc.T("UiAddGameArgsLabel", "Arguments") }, _argsBox,
                    new TextBlock { Text = Loc.T("UiAddGameWorkDirLabel", "Working directory") }, _workDirBox,
                    new TextBlock { Text = Loc.T("UiAddGameTagsLabel", "Tags") }, _tagsBox,
                    new TextBlock { Text = Loc.T("UiAddGameDescriptionLabel", "Description (optional)") }, _descriptionBox,
                    _status,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 10,
                        Children = { cancelBtn, _addBtn }
                    }
                }
            }
        };

        Closed += (_, _) =>
        {
            _searchDebounce.Stop();
            CancelAndDispose(ref _searchCts);
            CancelAndDispose(ref _detailsCts);
        };
    }

    private void SteamSearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var text = _steamSearchBox.Text ?? string.Empty;
        _steamSearchClearBtn.IsVisible = !string.IsNullOrEmpty(text);

        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            _searchDebounce.Stop();
            CancelAndDispose(ref _searchCts);
            ClearSteamResults();
            HideSteamResultsPanel();
            return;
        }

        if (trimmed.Length < 2)
        {
            _searchDebounce.Stop();
            return;
        }

        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private async Task SearchSteamAsync(string? rawQuery)
    {
        var query = rawQuery?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            CancelAndDispose(ref _searchCts);
            ClearSteamResults();
            HideSteamResultsPanel();
            return;
        }

        CancelAndDispose(ref _searchCts);
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        ShowSteamResultsPanel();
        SetSteamStatus(Loc.T("AddGameSteamSearching", "Searching Steam…"));

        try
        {
            using var search = new SteamStoreAppSearchService();
            var matches = await search.SearchMatchesAsync(query, limit: 10, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;

            ClearSteamResults();
            _steamMatches = matches;

            if (matches.Count == 0)
            {
                _steamResultsScroll.IsVisible = false;
                SetSteamStatus(Loc.T("AddGameSteamNoResults", "No matching Steam games found."));
                return;
            }

            for (var index = 0; index < matches.Count; index++)
            {
                var match = matches[index];
                var card = CreateSteamMatchCard(match, index, token);
                _matchCards.Add((card, match));
                _steamResultsStrip.Children.Add(card);
            }

            _steamResultsScroll.IsVisible = true;
            _steamResultsScroll.Offset = new Vector(0, 0);
            SetSteamStatus($"{matches.Count} Steam matches — select one to autofill");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;
            ClearSteamResults();
            _steamResultsScroll.IsVisible = false;
            SetSteamStatus($"Steam search failed: {ex.Message}");
        }
    }

    private Button CreateSteamMatchCard(SteamStoreSearchMatch match, int displayIndex, CancellationToken token)
    {
        var isSelected = _selectedSteamMatch?.AppId == match.AppId;

        var coverImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(160),
                    Easing = new CubicEaseOut()
                }
            }
        };

        var coverHost = new Border
        {
            Width = 92,
            Height = 130,
            CornerRadius = new CornerRadius(4),
            Background = _raisedBrush,
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = BuildInitials(match.Name),
                        Foreground = _mutedBrush,
                        FontSize = 18,
                        FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    coverImage
                }
            }
        };

        var titleText = new TextBlock
        {
            Text = match.Name,
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            MaxHeight = 32,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };

        var slideTransform = new TranslateTransform(0, 10);
        var card = new Button
        {
            Width = 104,
            Margin = new Thickness(0, 0, 10, 2),
            Padding = new Thickness(5),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = isSelected ? _selectedBrush : Brushes.Transparent,
            BorderBrush = isSelected ? _accentBrush : Brushes.Transparent,
            Foreground = _textBrush,
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Opacity = 0,
            RenderTransform = slideTransform,
            Content = new StackPanel
            {
                Children = { coverHost, titleText }
            }
        };

        card.PointerEntered += (_, _) =>
        {
            if (_selectedSteamMatch?.AppId == match.AppId) return;
            card.Background = _hoverBrush;
            card.BorderBrush = _lineBrush;
        };
        card.PointerExited += (_, _) =>
        {
            if (_selectedSteamMatch?.AppId == match.AppId) return;
            card.Background = Brushes.Transparent;
            card.BorderBrush = Brushes.Transparent;
        };
        card.Click += async (_, _) => await ApplySelectedSteamMatchAsync(match);

        var delay = TimeSpan.FromMilliseconds(Math.Min(displayIndex * 35, 210));
        var duration = TimeSpan.FromMilliseconds(220);
        card.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Delay = delay,
                Duration = duration,
                Easing = new CubicEaseOut()
            }
        };
        slideTransform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Delay = delay,
                Duration = duration,
                Easing = new CubicEaseOut()
            }
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            card.Opacity = 1;
            slideTransform.Y = 0;
        }, DispatcherPriority.Render);

        var candidates = match.EnumeratePortraitCoverUrls()
            .Append(match.HeaderImageUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        AvaloniaArtworkCache.LoadIntoImage(coverImage, candidates, decodeWidth: 200, onLoaded: ok =>
        {
            if (ok) coverImage.Opacity = 1;
        }, ct: token);

        return card;
    }

    private void UpdateCardSelectionVisuals()
    {
        var selectedAppId = _selectedSteamMatch?.AppId;
        foreach (var (card, match) in _matchCards)
        {
            var isSelected = selectedAppId.HasValue && match.AppId == selectedAppId.Value;
            card.Background = isSelected ? _selectedBrush : Brushes.Transparent;
            card.BorderBrush = isSelected ? _accentBrush : Brushes.Transparent;
        }
    }

    private void ClearSteamResults()
    {
        _steamMatches = [];
        _matchCards.Clear();
        _steamResultsStrip.Children.Clear();
    }

    private void ShowSteamResultsPanel()
    {
        if (_steamResultsPanel.IsVisible) return;
        _steamResultsPanel.Transitions = null;
        _steamResultsTransform.Transitions = null;
        _steamResultsPanel.Opacity = 0;
        _steamResultsTransform.Y = -10;
        _steamResultsPanel.IsVisible = true;

        _steamResultsPanel.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(200),
                Easing = new CubicEaseOut()
            }
        };
        _steamResultsTransform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = TimeSpan.FromMilliseconds(220),
                Easing = new CubicEaseOut()
            }
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!_steamResultsPanel.IsVisible) return;
            _steamResultsPanel.Opacity = 1;
            _steamResultsTransform.Y = 0;
        }, DispatcherPriority.Render);
    }

    private void HideSteamResultsPanel()
    {
        _steamResultsPanel.Transitions = null;
        _steamResultsTransform.Transitions = null;
        _steamResultsPanel.Opacity = 0;
        _steamResultsTransform.Y = -8;
        _steamResultsPanel.IsVisible = false;
        _steamResultsScroll.IsVisible = false;
        _steamResultsStatus.IsVisible = false;
        _steamResultsStatus.Text = string.Empty;
    }

    private void SetSteamStatus(string text)
    {
        _steamResultsStatus.Text = text;
        _steamResultsStatus.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    private static string BuildInitials(string name)
    {
        var words = name.Split([' ', '-', ':', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "?";
        if (words.Length == 1) return words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant();
        return string.Concat(char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0]));
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var previous = Interlocked.Exchange(ref cts, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private async Task ApplySelectedSteamMatchAsync(SteamStoreSearchMatch match)
    {
        _selectedSteamMatch = match;
        _selectedSteamDetails = null;
        UpdateCardSelectionVisuals();
        _titleBox.Text = match.Name;
        _steamAppIdBox.Text = match.AppId.ToString(CultureInfo.InvariantCulture);

        CancelAndDispose(ref _detailsCts);
        var cts = new CancellationTokenSource();
        _detailsCts = cts;
        var ct = cts.Token;

        SetSteamStatus($"Loading Steam details for {match.Name}…");
        try
        {
            CoreStoreDetails? details;
            if (_sharedStoreDetails is not null)
            {
                details = await _sharedStoreDetails.GetSteamDetailsAsync(match.AppId, ct);
            }
            else
            {
                using var svc = new CoreStoreGameDetailsService();
                details = await svc.GetSteamDetailsAsync(match.AppId, ct);
            }
            if (ct.IsCancellationRequested || !ReferenceEquals(_detailsCts, cts)) return;
            _selectedSteamDetails = details;
            if (details?.Fields.TryGetValue(GameMetadataField.Description, out var desc) == true
                && !string.IsNullOrWhiteSpace(desc))
            {
                _descriptionBox.Text = desc.Trim();
            }
            SetSteamStatus($"Autofilled from Steam: {match.Name}");
            _status.Text = $"Autofilled from Steam ({match.Name}, AppID {match.AppId}). Cover & hero art will be cached on save.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(_detailsCts, cts)) return;
            SetSteamStatus($"Selected {match.Name}");
            _status.Text = $"Selected {match.Name} (AppID {match.AppId}); details unavailable ({ex.Message}).";
        }
    }

    private void ScanDesktopEntries()
    {
        _desktopEntries = LinuxDesktopEntryScanner.Scan(_paths);
        _desktopEntryBox.ItemsSource = _desktopEntries.Select(e => $"{e.Name} ({e.Executable})").ToArray();
        _status.Text = _desktopEntries.Count == 0
            ? "No Game .desktop entries found in standard XDG application directories."
            : $"Detected {_desktopEntries.Count} Linux .desktop game(s).";
    }

    private void ApplyDesktopEntry()
    {
        var idx = _desktopEntryBox.SelectedIndex;
        if (idx < 0 || idx >= _desktopEntries.Count) return;
        var entry = _desktopEntries[idx];
        _titleBox.Text = entry.Name;
        _exeBox.Text = entry.Executable;
        _argsBox.Text = entry.Arguments;
        _workDirBox.Text = entry.WorkingDirectory ?? "";
        if (string.IsNullOrWhiteSpace(_steamSearchBox.Text))
            _steamSearchBox.Text = entry.Name;
    }

    private async Task BrowseExecutableAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose game executable",
            AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        _exeBox.Text = path;
        if (string.IsNullOrWhiteSpace(_titleBox.Text))
            _titleBox.Text = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(_workDirBox.Text))
            _workDirBox.Text = Path.GetDirectoryName(path) ?? "";
        if (string.IsNullOrWhiteSpace(_steamSearchBox.Text))
            _steamSearchBox.Text = _titleBox.Text;
    }

    private async Task SaveAsync()
    {
        if (_saving) return;
        var title = _titleBox.Text?.Trim() ?? "";
        var exe = _exeBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(exe))
        {
            _status.Text = "Both Title and Executable path are required.";
            return;
        }

        _saving = true;
        _addBtn.IsEnabled = false;
        var workDir = string.IsNullOrWhiteSpace(_workDirBox.Text) ? (Path.GetDirectoryName(exe) ?? "") : _workDirBox.Text.Trim();
        try
        {
            var isWindowsExe = string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase);
            var platform = isWindowsExe ? "Windows" : "Linux";
            var gameId = await _store.SaveGameAsync(new GameDraft(
                title,
                platform,
                exe,
                _argsBox.Text?.Trim() ?? "",
                workDir,
                null,
                _tagsBox.Text?.Trim() ?? "",
                ""));

            var hasAppId = uint.TryParse(_steamAppIdBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0;
            var description = _descriptionBox.Text?.Trim();

            if (hasAppId || !string.IsNullOrWhiteSpace(description))
            {
                _status.Text = hasAppId ? "Downloading & caching Steam cover and hero artwork…" : "Saving game metadata…";
                await ApplyMetadataAndArtworkAsync(gameId, hasAppId ? appId : null, description);
            }

            Added = true;
            Close();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
        finally
        {
            _saving = false;
            _addBtn.IsEnabled = true;
        }
    }

    private async Task ApplyMetadataAndArtworkAsync(long gameId, uint? appId, string? description)
    {
        var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
        var imageEdits = new Dictionary<MetadataImageRole, MetadataImageEdit>();
        var preparedImages = new Dictionary<MetadataImageRole, PreparedMetadataImage>();

        if (_selectedSteamDetails is { } details && appId is { } matchedAppId)
        {
            var appIdText = matchedAppId.ToString(CultureInfo.InvariantCulture);
            foreach (var (field, value) in details.Fields)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                fields[field] = new MetadataFieldEdit(MetadataChangeAction.Set, value, MetadataFieldSource.Steam, appIdText);
            }
        }
        if (!string.IsNullOrWhiteSpace(description))
        {
            fields[GameMetadataField.Description] = new MetadataFieldEdit(
                MetadataChangeAction.Set,
                description,
                appId.HasValue && _selectedSteamDetails is not null ? MetadataFieldSource.Steam : MetadataFieldSource.Manual,
                appId?.ToString(CultureInfo.InvariantCulture));
        }

        if (appId is { } steamAppId)
        {
            var match = _selectedSteamMatch is { } existing && existing.AppId == steamAppId
                ? existing
                : new SteamStoreSearchMatch(steamAppId, _titleBox.Text?.Trim() ?? "");

            var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            var ownsStore = _sharedImageStore is null;
            var imageStore = _sharedImageStore ?? new CoreMetadataImageStore(dataRoot);
            try
            {
                var cover = await TryDownloadFirstAsync(imageStore, match.EnumeratePortraitCoverUrls().Append(match.HeaderImageUrl), MetadataImageRole.Cover);
                var hero = await TryDownloadFirstAsync(imageStore, match.EnumerateHeroBannerUrls().Concat(match.EnumerateHeroFallbackUrls()), MetadataImageRole.Background);
                var logo = await TryDownloadFirstAsync(imageStore, match.EnumerateLogoUrls(), MetadataImageRole.Logo);

                DownloadedMedia = new SteamAutofillMedia(
                    steamAppId,
                    hero?.LocalPath,
                    hero?.ProviderUrl,
                    logo?.LocalPath,
                    logo?.ProviderUrl,
                    cover?.LocalPath);

                var appIdText = steamAppId.ToString(CultureInfo.InvariantCulture);
                if (cover is not null)
                {
                    preparedImages[MetadataImageRole.Cover] = cover;
                    imageEdits[MetadataImageRole.Cover] = new MetadataImageEdit(MetadataChangeAction.Set, ProviderUrl: cover.ProviderUrl, Source: MetadataFieldSource.Steam, ProviderId: appIdText);
                }
                if (hero is not null)
                {
                    preparedImages[MetadataImageRole.Background] = hero;
                    imageEdits[MetadataImageRole.Background] = new MetadataImageEdit(MetadataChangeAction.Set, ProviderUrl: hero.ProviderUrl, Source: MetadataFieldSource.Steam, ProviderId: appIdText);
                }
                if (logo is not null)
                {
                    preparedImages[MetadataImageRole.Logo] = logo;
                    imageEdits[MetadataImageRole.Logo] = new MetadataImageEdit(MetadataChangeAction.Set, ProviderUrl: logo.ProviderUrl, Source: MetadataFieldSource.Steam, ProviderId: appIdText);
                }
            }
            finally
            {
                if (ownsStore) imageStore.Dispose();
            }
        }

        if (fields.Count == 0 && imageEdits.Count == 0 && !appId.HasValue) return;

        var edit = new GameMetadataEdit(
            gameId,
            fields,
            imageEdits,
            ApproveAssociation: appId.HasValue,
            AssociatedProvider: appId.HasValue ? "Steam" : null,
            AssociatedExternalId: appId?.ToString(CultureInfo.InvariantCulture));
        var preview = await _store.CreateMetadataPreviewAsync([edit]);
        if (preview.Items.Count > 0)
        {
            await _store.SaveMetadataPreviewItemAsync(preview.Items[0], preview.LibraryIdentity, preparedImages);
        }
    }

    private static async Task<PreparedMetadataImage?> TryDownloadFirstAsync(
        CoreMetadataImageStore imageStore,
        IEnumerable<string> urls,
        MetadataImageRole role)
    {
        foreach (var raw in urls)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            try
            {
                return await imageStore.DownloadAndStoreAsync(uri, role, MetadataFieldSource.Steam);
            }
            catch
            {
                // Try next candidate URL.
            }
        }
        return null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
