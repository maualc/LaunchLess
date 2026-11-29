using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

// Console's Captures screen: the screenshots and clips found in the watched folders as a grid of previews, newest first. Accept opens a
// screenshot in the viewer or plays a clip, X (or a right click) opens the options of the capture, and the picture in focus glows behind the page.
public partial class ControllerWindow
{
    private const int CapturePageSize = 24;
    // Every loaded preview stays in memory while the screen is open: the newest ones are listed, and the filters narrow a longer catalog.
    private const int CaptureMaximumLoaded = 150;
    private const int CaptureThumbnailSize = 420;
    private const double CaptureGap = 16;
    private const double CaptureTargetWidth = 300;
    private const double CaptureHeroTargetLight = .085;
    private const double CaptureHeroMinimumOpacity = .14;
    private const double CaptureHeroMaximumOpacity = .5;
    private const string CaptureClipTag = "console-capture-clip";
    private const string CaptureMissingTag = "console-capture-missing";

    // The date and what follows it in a file name ("Desktop 2026.11.12 - 19.20.01", Steam's "20261116201512_1"), which is not the name of the game.
    private static readonly Regex CaptureDateTail = new(@"[\s_\-.]*(?:\d{4}[.\-_]\d{2}[.\-_]\d{2}|\d{1,2}[.\-_/]\d{1,2}[.\-_/]\d{4}|\d{8,}).*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> GenericCaptureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "screenshot", "screenshots", "screen", "capture", "captures", "clip", "clips", "video", "videos", "image", "images",
        "thumbnails", "remote", "recording", "recordings", "nvidia", "pictures"
    };
    private static readonly Brush CaptureFootShade = FrozenCaptureBrush(new LinearGradientBrush(new GradientStopCollection
    {
        new(Color.FromArgb(0, 0, 0, 0), 0), new(Color.FromArgb(215, 0, 0, 0), 1)
    }, 90));
    private static readonly Brush CaptureCardSurface = FrozenCaptureBrush(new SolidColorBrush(Color.FromArgb(120, 12, 15, 21)));
    private static ControlTemplate? _captureCardTemplate;

    private readonly PersonalMediaThumbnailService? _personalCaptureThumbnails;
    private readonly List<PersonalMediaCatalogEntry> _captureEntries = [];
    private readonly List<CaptureCard> _captureCards = [];
    private readonly Dictionary<FrameworkElement, CaptureCard> _captureCardsByElement = [];
    private readonly Dictionary<string, BitmapSource> _captureThumbnails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _captureTypeChips = new(StringComparer.Ordinal);
    private readonly List<Button> _captureControls = [];
    private readonly DispatcherTimer _captureHeroTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private IReadOnlyList<PersonalMediaGameOption> _captureFilterGames = [];
    private WrapPanel? _captureGrid;
    private TextBlock? _captureSummary;
    private TextBlock? _captureNote;
    private TextBlock? _captureMore;
    private Button? _captureGameChip;
    private TextBlock? _captureGameValue;
    private Button? _captureDateChip;
    private TextBlock? _captureDateValue;
    private BitmapSource? _captureHeroSource;
    private double _captureHeroOpacity = CaptureHeroMaximumOpacity;
    private string _captureType = "all";
    private string _capturePeriod = "any";
    private long? _captureGame;
    private string _captureSignature = "";
    private int _captureTotal;
    private int _captureColumns = 4;
    private int _captureFocusIndex;
    private int _captureLoadVersion;
    private int _captureGridVersion;
    private bool _captureAppending;
    private bool _captureHeroHooked;

    private static Brush FrozenCaptureBrush(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private sealed record CaptureCard(PersonalMediaCatalogEntry Entry, Button Button, Image Picture, FrameworkElement Placeholder, string Title);

    private void RenderPersonalCaptures()
    {
        ShowHomePageBackground(null);
        _captureHeroSource = null;
        if (!_captureHeroHooked)
        {
            _captureHeroHooked = true;
            _captureHeroTimer.Tick += (_, _) => { _captureHeroTimer.Stop(); ShowCaptureHero(); };
            Closed += (_, _) => _captureHeroTimer.Stop();
        }
        _captureHeroTimer.Stop();
        _captureCards.Clear(); _captureCardsByElement.Clear(); _captureTypeChips.Clear(); _captureControls.Clear();

        var titles = new StackPanel();
        var title = Text("MediaSectionTitle", 36);
        title.Margin = new Thickness(0, 8, 0, 2);
        titles.Children.Add(title);
        _captureSummary = new TextBlock { FontSize = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        _captureSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titles.Children.Add(_captureSummary);
        _body.Children.Add(titles);

        // one row of buttons, so the focus reaches every one of them sideways: what is shown (all, screenshots or clips, then the game and
        // the date) at the left, and the folders at the right
        var controls = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var filters = new WrapPanel();
        foreach (var (value, key) in new[] { ("all", "CapturesFilterAll"), ("images", "CapturesFilterImages"), ("videos", "CapturesFilterVideos") })
        {
            var chip = CaptureChip(key, () => SetCaptureType(value), _captureType == value);
            _captureTypeChips[value] = chip;
            filters.Children.Add(chip);
        }
        (_captureGameChip, _captureGameValue) = CaptureSelectorChip("CapturesGameLabel", OpenCaptureGameSelector);
        (_captureDateChip, _captureDateValue) = CaptureSelectorChip("CapturesDateLabel", OpenCaptureDateSelector);
        filters.Children.Add(_captureGameChip);
        filters.Children.Add(_captureDateChip);
        controls.Children.Add(filters);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 0, 0, 0) };
        tools.Children.Add(CaptureChip("Add folder", () => _ = Safe(AddPersonalCaptureFolderAsync), selected: false));
        tools.Children.Add(CaptureChip("Rescan folders", () => _ = Safe(() => LoadPersonalCapturesAsync(scan: true, removeDeletedClips: true)), selected: false));
        tools.Children.Add(CaptureChip("CapturesFoldersButton", () => _ = Safe(ShowCaptureFoldersAsync), selected: false));
        Grid.SetColumn(tools, 1);
        controls.Children.Add(tools);
        _body.Children.Add(controls);
        _captureControls.AddRange(filters.Children.OfType<Button>());
        _captureControls.AddRange(tools.Children.OfType<Button>());
        UpdateCaptureSelectors();

        _captureNote = new TextBlock { FontSize = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 12, 0, 8), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        _captureNote.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _body.Children.Add(_captureNote);
        _captureGrid = new WrapPanel { Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        _body.Children.Add(_captureGrid);
        _captureMore = new TextBlock { FontSize = 17, Margin = new Thickness(2, 0, 0, 16), HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        _captureMore.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _body.Children.Add(_captureMore);

        PopulateCaptureGrid(null);
        UpdateCaptureSummary(loading: _captureEntries.Count == 0 && _captureSignature.Length == 0);
    }

    // ---- moving the focus ----

    // WPF's own search would jump from a card to a button above and to the right of it, so the grid and the buttons above it are walked
    // here: the cards by rows and columns, the buttons in the order they are drawn. Up from the buttons goes to the navigation as usual.
    private bool TryMoveCaptureFocus(ControllerAction action)
    {
        if (_screen != "Capturas" || _modal is not null || _detail is not null) return false;
        if (System.Windows.Input.Keyboard.FocusedElement is not FrameworkElement focused) return false;
        FrameworkElement? target = null;
        if (_captureCardsByElement.TryGetValue(focused, out var card))
        {
            var columns = Math.Max(1, _captureColumns);
            var count = _captureCards.Count;
            var index = _captureCards.IndexOf(card);
            var column = index % columns;
            switch (action)
            {
                case ControllerAction.Left when column > 0: target = _captureCards[index - 1].Button; break;
                case ControllerAction.Right when column < columns - 1 && index + 1 < count: target = _captureCards[index + 1].Button; break;
                case ControllerAction.Down when index + columns < count: target = _captureCards[index + columns].Button; break;
                // a last row that is shorter than the one above: down goes to its last card
                case ControllerAction.Down when index / columns < (count - 1) / columns: target = _captureCards[count - 1].Button; break;
                case ControllerAction.Up when index >= columns: target = _captureCards[index - columns].Button; break;
                case ControllerAction.Up:
                    target = NearestCaptureElement(CaptureControls(), card.Button);
                    if (target is null) return false;
                    break;
            }
        }
        else if (CaptureControls().Contains(focused))
        {
            var controls = CaptureControls();
            var position = controls.IndexOf(focused);
            switch (action)
            {
                case ControllerAction.Left when position > 0: target = controls[position - 1]; break;
                case ControllerAction.Right when position < controls.Count - 1: target = controls[position + 1]; break;
                case ControllerAction.Down:
                    target = NearestCaptureElement(_captureCards.Take(Math.Max(1, _captureColumns)).Select(item => (FrameworkElement)item.Button).ToList(), focused);
                    break;
                case ControllerAction.Up: return false;
            }
        }
        else return false;
        if (target is not null && target.IsVisible && target.Focus()) BringConsoleFocusIntoView(target);
        return true;
    }

    // The buttons above the grid, left to right and then row by row if the window is too narrow for one row.
    private List<FrameworkElement> CaptureControls() =>
        _captureControls.Where(button => button.IsVisible && button.IsEnabled)
            .OrderBy(button => Math.Round(button.TranslatePoint(new Point(), _body).Y / 8)).ThenBy(button => button.TranslatePoint(new Point(), _body).X)
            .Cast<FrameworkElement>().ToList();

    // The element whose centre is the closest to the one of the origin, sideways.
    private FrameworkElement? NearestCaptureElement(IReadOnlyList<FrameworkElement> candidates, FrameworkElement origin)
    {
        double Centre(FrameworkElement element) => element.TranslatePoint(new Point(element.ActualWidth / 2, 0), _body).X;
        var centre = Centre(origin);
        return candidates.Where(element => element.IsVisible).OrderBy(element => Math.Abs(Centre(element) - centre)).FirstOrDefault();
    }

    // ---- the chips of the header and the filters ----

    private Button CaptureChip(string label, Action action, bool selected)
    {
        var chip = Button(label, action);
        chip.FontSize = 19;
        chip.MinHeight = 46;
        chip.Padding = new Thickness(18, 6, 18, 6);
        chip.Margin = new Thickness(0, 0, 10, 10);
        chip.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
        ApplyCaptureChipState(chip, selected);
        return chip;
    }

    private static void ApplyCaptureChipState(Button chip, bool selected)
    {
        chip.SetResourceReference(ForegroundProperty, selected ? "AccentBrush" : "TextBrush");
        chip.SetResourceReference(BackgroundProperty, selected ? "SelectedBrush" : "RaisedBrush");
        chip.SetResourceReference(BorderBrushProperty, selected ? "AccentBrush" : "LineBrush");
    }

    // A chip that names what it filters by and shows the choice, "Game: All games ▾", and opens the list of choices.
    private (Button Chip, TextBlock Value) CaptureSelectorChip(string titleKey, Action open)
    {
        var chip = CaptureChip(titleKey, open, selected: false);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var label = new TextBlock { Text = LocalizationService.Translate(titleKey) + ":", FontSize = 19, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var value = new TextBlock { FontSize = 19, FontWeight = FontWeights.SemiBold, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var arrow = new TextBlock { Text = "▾", FontSize = 16, Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        row.Children.Add(label); row.Children.Add(value); row.Children.Add(arrow);
        chip.Content = row;
        return (chip, value);
    }

    private IReadOnlyList<(string Id, string Label)> CaptureGameOptions()
    {
        var duplicates = _captureFilterGames.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new[] { ("all", LocalizationService.Translate("CapturesAllGames")) }
            .Concat(_captureFilterGames.Select(game => (game.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                duplicates.Contains(game.Title) ? $"{game.Title} · {game.Platform}" : game.Title))).ToArray();
    }

    private static IReadOnlyList<(string Id, string Label)> CaptureDateOptions() =>
    [
        ("any", TCapture("Any date")), ("7", TCapture("Last 7 days")), ("30", TCapture("Last 30 days")), ("365", TCapture("Last year"))
    ];

    private void UpdateCaptureSelectors()
    {
        if (_captureGameValue is not null)
        {
            var selected = CaptureGameOptions().FirstOrDefault(option => option.Id == (_captureGame?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all"));
            _captureGameValue.Text = selected.Label ?? LocalizationService.Translate("CapturesAllGames");
        }
        if (_captureDateValue is not null)
            _captureDateValue.Text = CaptureDateOptions().First(option => option.Id == _capturePeriod).Label;
        if (_captureGameChip is not null) AutomationProperties.SetName(_captureGameChip, LocalizationService.Translate("CapturesGameLabel") + ": " + _captureGameValue?.Text);
        if (_captureDateChip is not null) AutomationProperties.SetName(_captureDateChip, LocalizationService.Translate("CapturesDateLabel") + ": " + _captureDateValue?.Text);
    }

    private void OpenCaptureGameSelector()
    {
        var current = _captureGame?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all";
        OpenCaptureSelector(_captureGameChip, "CapturesGameLabel", CaptureGameOptions(), current, id =>
        {
            _captureGame = id == "all" ? null : long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
            FilterCapturesChanged();
        });
    }

    private void OpenCaptureDateSelector() =>
        OpenCaptureSelector(_captureDateChip, "CapturesDateLabel", CaptureDateOptions(), _capturePeriod, id => { _capturePeriod = id; FilterCapturesChanged(); });

    private void OpenCaptureSelector(Button? anchor, string titleKey, IReadOnlyList<(string Id, string Label)> options, string selectedId, Action<string> chosen)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(titleKey, 30));
        Button? selectedOption = null;
        foreach (var option in options)
        {
            var isSelected = option.Id == selectedId;
            var optionButton = Button(option.Label + (isSelected ? "  ✓" : ""), () => { Dismiss(); chosen(option.Id); }, translate: false);
            optionButton.MinHeight = 64;
            optionButton.Tag = "selector-option-" + option.Id;
            AutomationProperties.SetName(optionButton, option.Label);
            if (isSelected) selectedOption = optionButton;
            panel.Children.Add(optionButton);
        }
        ShowSelectorPopup(panel, anchor, selectedOption);
    }

    private void SetCaptureType(string type)
    {
        if (_captureType == type) return;
        _captureType = type;
        FilterCapturesChanged();
    }

    private void FilterCapturesChanged()
    {
        foreach (var (value, chip) in _captureTypeChips) ApplyCaptureChipState(chip, value == _captureType);
        UpdateCaptureSelectors();
        _captureEntries.Clear();
        _captureSignature = "";
        _captureTotal = 0;
        PopulateCaptureGrid(null);
        UpdateCaptureSummary(loading: true);
        _ = Safe(() => LoadPersonalCapturesAsync(scan: false));
    }

    // ---- reading the catalog ----

    private PersonalMediaQuery BuildCaptureQuery()
    {
        DateTimeOffset? from = _capturePeriod == "any" ? null
            : DateTimeOffset.UtcNow.AddDays(-int.Parse(_capturePeriod, System.Globalization.CultureInfo.InvariantCulture));
        return new PersonalMediaQuery(_captureType, _captureGame, from, null);
    }

    private async Task LoadPersonalCapturesAsync(bool scan, bool removeDeletedClips = false)
    {
        var catalog = _personalMediaCatalog;
        if (_closed || catalog is null) return;
        var version = ++_captureLoadVersion;
        try
        {
            await catalog.InitializeAsync();
            if (scan)
            {
                if (_screen == "Capturas") UpdateCaptureSummary(scanning: true);
                await catalog.ScanAllAsync(removeDeletedClips: removeDeletedClips);
            }
            var games = await catalog.GetCaptureGamesAsync();
            if (_captureGame is { } wanted && games.All(game => game.Id != wanted)) _captureGame = null;
            var count = Math.Clamp(_captureEntries.Count, CapturePageSize, CaptureMaximumLoaded);
            var (entries, total) = await FetchCapturePagesAsync(catalog, count);
            if (_closed || version != _captureLoadVersion || _screen != "Capturas") return;

            _captureFilterGames = games;
            UpdateCaptureSelectors();
            _captureTotal = total;
            var signature = CaptureSignature(entries, total);
            var focusedAsset = FocusedCaptureAsset();
            _captureEntries.Clear();
            _captureEntries.AddRange(entries);
            if (signature != _captureSignature || _captureCards.Count != entries.Count)
            {
                _captureSignature = signature;
                PopulateCaptureGrid(focusedAsset);
            }
            UpdateCaptureSummary();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (!_closed)
        {
            if (_screen == "Capturas") SetCaptureNote(error.Message);
        }
    }

    // What the grid shows: when this is the same after a reload, the cards stay as they are.
    private static string CaptureSignature(IEnumerable<PersonalMediaCatalogEntry> entries, int total) =>
        string.Join('|', entries.Select(entry => $"{entry.Asset.Id}:{entry.Asset.Availability}:{entry.GameId}:{entry.GameTitle}:{entry.Asset.LocalPath}")) + "#" + total;

    private static async Task<(List<PersonalMediaCatalogEntry> Entries, int Total)> FetchCapturePagesAsync(
        PersonalMediaCatalogService catalog, PersonalMediaQuery query, int count)
    {
        var entries = new List<PersonalMediaCatalogEntry>();
        var total = 0;
        while (true)
        {
            var take = Math.Min(100, Math.Max(1, count - entries.Count));
            var page = await catalog.GetPageAsync(query, entries.Count, take);
            total = page.TotalCount;
            entries.AddRange(page.Items);
            if (entries.Count >= count || page.Items.Count < take || entries.Count >= total) break;
        }
        return (entries, total);
    }

    private Task<(List<PersonalMediaCatalogEntry> Entries, int Total)> FetchCapturePagesAsync(PersonalMediaCatalogService catalog, int count) =>
        FetchCapturePagesAsync(catalog, BuildCaptureQuery(), count);

    // The next pictures are read when the focus gets near the end of what is loaded.
    private async Task AppendCapturesAsync()
    {
        var catalog = _personalMediaCatalog;
        if (_closed || catalog is null || _captureAppending || _captureEntries.Count >= Math.Min(_captureTotal, CaptureMaximumLoaded) || _screen != "Capturas") return;
        _captureAppending = true;
        var version = _captureLoadVersion;
        try
        {
            var page = await catalog.GetPageAsync(BuildCaptureQuery(), _captureEntries.Count, Math.Min(CapturePageSize, CaptureMaximumLoaded - _captureEntries.Count));
            if (_closed || version != _captureLoadVersion || _screen != "Capturas" || page.Items.Count == 0) return;
            var known = _captureEntries.Select(entry => entry.Asset.Id).ToHashSet(StringComparer.Ordinal);
            var fresh = page.Items.Where(entry => known.Add(entry.Asset.Id)).ToArray();
            _captureEntries.AddRange(fresh);
            _captureTotal = page.TotalCount;
            _captureSignature = CaptureSignature(_captureEntries, _captureTotal);
            if (_captureGrid is { } grid)
            {
                var (width, height, _) = CaptureCardMetrics();
                var added = new List<CaptureCard>();
                foreach (var entry in fresh)
                {
                    var card = CreateCaptureCard(entry, width, height);
                    grid.Children.Add(card.Button);
                    _captureCards.Add(card);
                    _captureCardsByElement[card.Button] = card;
                    added.Add(card);
                }
                _ = LoadCaptureThumbnailsAsync(added, _captureGridVersion);
            }
            UpdateCaptureSummary();
        }
        catch (Exception) when (!_closed) { }
        finally { _captureAppending = false; }
    }

    // ---- the grid ----

    private (double Width, double Height, int Columns) CaptureCardMetrics()
    {
        var available = (_bodyScroll.ViewportWidth > 0 ? _bodyScroll.ViewportWidth : Math.Max(480, Width - 80)) - FocusOutlineClearance * 2 - 4;
        var columns = Math.Clamp((int)((available + CaptureGap) / (CaptureTargetWidth + CaptureGap)), 3, 6);
        var width = Math.Floor((available + CaptureGap) / columns - CaptureGap);
        return (width, Math.Round(width * 9 / 16), columns);
    }

    private string? FocusedCaptureAsset() =>
        System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused && _captureCardsByElement.TryGetValue(focused, out var card)
            ? card.Entry.Asset.Id : null;

    private void PopulateCaptureGrid(string? focusAsset)
    {
        if (_captureGrid is not { } grid) return;
        var previousIndex = _captureFocusIndex;
        var (width, height, columns) = CaptureCardMetrics();
        _captureColumns = columns;
        grid.Width = columns * (width + CaptureGap);
        grid.Children.Clear();
        _captureCards.Clear();
        _captureCardsByElement.Clear();
        foreach (var entry in _captureEntries)
        {
            var card = CreateCaptureCard(entry, width, height);
            grid.Children.Add(card.Button);
            _captureCards.Add(card);
            _captureCardsByElement[card.Button] = card;
        }
        _ = LoadCaptureThumbnailsAsync(_captureCards.ToArray(), ++_captureGridVersion);
        if (focusAsset is null) return;
        if (_captureCards.Count == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closed || _screen != "Capturas" || _modal is not null) return;
                var fallback = CaptureControls().FirstOrDefault();
                if (fallback is not null && fallback.Focus()) BringConsoleFocusIntoView(fallback);
            }));
            return;
        }
        // the picture that had the focus keeps it, or its neighbour when it is gone
        var target = _captureCards.FirstOrDefault(card => card.Entry.Asset.Id == focusAsset)
            ?? _captureCards[Math.Clamp(previousIndex, 0, _captureCards.Count - 1)];
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && _screen == "Capturas" && _modal is null && target.Button.IsVisible) target.Button.Focus();
        }));
    }

    private static ControlTemplate CaptureCardTemplate()
    {
        if (_captureCardTemplate is not null) return _captureCardTemplate;
        var template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        template.Seal();
        return _captureCardTemplate = template;
    }

    private CaptureCard CreateCaptureCard(PersonalMediaCatalogEntry entry, double width, double height)
    {
        var asset = entry.Asset;
        var clip = asset.Kind == GameMediaKind.PersonalClip;
        var missing = asset.Availability != MediaAvailability.LocalReady;
        var (title, linked) = CaptureSource(entry);
        var date = asset.FileCreatedAtUtc ?? asset.FileModifiedAtUtc ?? asset.CreatedAtUtc;
        var when = ActivityAgoLabel(date);
        var description = $"{title} · {TCapture(clip ? "Video" : "Image")} · {when}";

        var surface = new Grid { Background = CaptureCardSurface };
        // until the picture is there a screenshot shows a mark of its own; a clip already has the play button
        var placeholder = new Grid { IsHitTestVisible = false };
        if (!clip)
        {
            var glyph = ControllerIcons.Create("Capturas", Math.Max(28, height * .24));
            glyph.Opacity = .38;
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.VerticalAlignment = VerticalAlignment.Center;
            placeholder.Children.Add(glyph);
        }
        surface.Children.Add(placeholder);
        var picture = new Image { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        surface.Children.Add(picture);

        if (clip)
        {
            var play = ControllerIcons.Create("Jugar", 22);
            play.Fill = Brushes.White;
            play.Margin = new Thickness(4, 0, 0, 0);
            surface.Children.Add(new Border
            {
                Width = 56, Height = 56, CornerRadius = new CornerRadius(28), IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), BorderThickness = new Thickness(1.5),
                Child = play
            });
        }

        var lines = new StackPanel();
        lines.Children.Add(new TextBlock
        {
            Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis, Opacity = linked ? 1 : .88
        });
        lines.Children.Add(new TextBlock
        {
            Text = missing ? TCapture("Missing") : when, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255))
        });
        surface.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false, Padding = new Thickness(12, 30, 12, 9),
            Background = CaptureFootShade, Child = lines
        });

        var button = new Button
        {
            Template = CaptureCardTemplate(), Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, CaptureGap, CaptureGap), HorizontalAlignment = HorizontalAlignment.Left,
            FocusVisualStyle = null, Cursor = missing ? Cursors.Arrow : Cursors.Hand, Opacity = missing ? .55 : 1,
            Content = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = surface },
            Tag = missing ? CaptureMissingTag : clip ? CaptureClipTag
                : new ConsoleViewerPicture(asset.LocalPath ?? "", $"{title} · {date.ToLocalTime():g}")
        };
        ToolTipService.SetIsEnabled(button, false);
        AutomationProperties.SetName(button, description);
        var card = new CaptureCard(entry, button, picture, placeholder, title);
        button.Click += (_, _) => ActivateCaptureCard(card);
        button.GotKeyboardFocus += (_, _) => CaptureCardFocused(card);
        button.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Apps) return;
            ShowCaptureOptions(card);
            e.Handled = true;
        };
        return card;
    }

    private void CaptureCardFocused(CaptureCard card)
    {
        BringConsoleFocusIntoView(card.Button);
        var index = _captureCards.IndexOf(card);
        if (index < 0) return;
        _captureFocusIndex = index;
        ScheduleCaptureHero();
        if (index >= _captureCards.Count - _captureColumns * 2 && _captureEntries.Count < Math.Min(_captureTotal, CaptureMaximumLoaded)) _ = Safe(AppendCapturesAsync);
    }

    // What a capture is called: its game, or what its file name or folder says it is ("Desktop", a game's name, a Steam app).
    private (string Title, bool IsGame) CaptureSource(PersonalMediaCatalogEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.GameTitle)) return (entry.GameTitle!, true);
        if (string.IsNullOrWhiteSpace(entry.Asset.LocalPath)) return (TCapture("Unassigned"), false);
        var path = entry.Asset.LocalPath;
        var name = CaptureDateTail.Replace(System.IO.Path.GetFileNameWithoutExtension(path), "").Trim(' ', '_', '-', '.');
        if (name.Length > 1 && !name.All(char.IsDigit) && !GenericCaptureNames.Contains(name)) return (name, false);
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        // Steam keeps its pictures in remote\<app id>\screenshots
        for (var index = segments.Length - 2; index > 0; index--)
            if (segments[index - 1].Equals("remote", StringComparison.OrdinalIgnoreCase) && segments[index].All(char.IsDigit))
                return (LocalizationService.FormatKey("CapturesSteamApp", segments[index]), false);
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path));
        if (!string.IsNullOrWhiteSpace(folder) && !GenericCaptureNames.Contains(folder)) return (folder, false);
        return (TCapture("Unassigned"), false);
    }

    // ---- previews ----

    private async Task LoadCaptureThumbnailsAsync(IReadOnlyList<CaptureCard> cards, int version)
    {
        var service = _personalCaptureThumbnails;
        if (service is null || cards.Count == 0) return;
        using var gate = new SemaphoreSlim(3, 3);
        await Task.WhenAll(cards.Select(async card =>
        {
            var asset = card.Entry.Asset;
            if (_captureThumbnails.TryGetValue(asset.Id, out var cached))
            {
                ApplyCaptureThumbnail(card, cached, version);
                return;
            }
            await gate.WaitAsync();
            try
            {
                if (_closed || version != _captureGridVersion) return;
                var image = await service.GetThumbnailAsync(asset, CaptureThumbnailSize, _discoveryCancellation.Token);
                if (image is null || _closed) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    _captureThumbnails[asset.Id] = image;
                    ApplyCaptureThumbnail(card, image, version);
                });
            }
            // a picture that cannot be read leaves the card with its mark
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ControllerWindow.PersonalCaptures", "ControllerWindow.PersonalCaptures suppressed exception", diagnosticError); }
            finally { gate.Release(); }
        }));
    }

    private void ApplyCaptureThumbnail(CaptureCard card, BitmapSource image, int version)
    {
        if (_closed || !_captureCardsByElement.ContainsKey(card.Button)) return;
        card.Picture.Source = image;
        card.Placeholder.Visibility = Visibility.Collapsed;
        card.Picture.Opacity = 1;
        AnimateHomeScreenshotEntrance(card.Picture, Math.Max(0, _captureCards.IndexOf(card)) % 8);
        if (ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, card.Button)) ScheduleCaptureHero();
    }

    // The picture in focus glows behind the page once the focus rests on it.
    private void ScheduleCaptureHero()
    {
        _captureHeroTimer.Stop();
        _captureHeroTimer.Start();
    }

    private void ShowCaptureHero()
    {
        if (_closed || _screen != "Capturas" || _modal is not null || _detail is not null) return;
        if (System.Windows.Input.Keyboard.FocusedElement is not FrameworkElement focused
            || !_captureCardsByElement.TryGetValue(focused, out var card)) return;
        // a capture without a picture (a clip Windows draws no frame of) leaves the plain background
        var source = card.Picture.Source as BitmapSource;
        if (ReferenceEquals(_captureHeroSource, source)) return;
        _captureHeroSource = source;
        _captureHeroOpacity = source is null ? CaptureHeroMaximumOpacity : CaptureHeroOpacityFor(source);
        ShowHomePageBackground(source);
    }

    // A bright screenshot would light the page up and a dark one would barely show: the opacity is set from the average brightness of the
    // picture so that every capture glows with about the same light.
    private static double CaptureHeroOpacityFor(BitmapSource source)
    {
        try
        {
            var scale = Math.Min(1, 24d / Math.Max(1, source.PixelWidth));
            var small = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            if (width <= 0 || height <= 0) return CaptureHeroMaximumOpacity;
            var pixels = new byte[width * height * 4];
            converted.CopyPixels(pixels, width * 4, 0);
            double total = 0;
            for (var index = 0; index < pixels.Length; index += 4)
                total += (pixels[index + 2] * .2126 + pixels[index + 1] * .7152 + pixels[index] * .0722) / 255d;
            var brightness = total / (width * height);
            return Math.Clamp(CaptureHeroTargetLight / Math.Max(.01, brightness), CaptureHeroMinimumOpacity, CaptureHeroMaximumOpacity);
        }
        catch (Exception) { return CaptureHeroMaximumOpacity; }
    }

    // ---- the text under the header ----

    private void SetCaptureNote(string message)
    {
        if (_captureNote is null) return;
        _captureNote.Text = message;
        _captureNote.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    // loading: the first read of the catalog (or of a filter) is on its way; scanning: the folders are being read again.
    private void UpdateCaptureSummary(bool loading = false, bool scanning = false)
    {
        if (_captureSummary is null) return;
        var filtered = _captureType != "all" || _captureGame is not null || _capturePeriod != "any";
        if (_captureEntries.Count == 0)
        {
            _captureSummary.Text = LocalizationService.Translate("CapturesSubtitleEmpty");
            SetCaptureNote(scanning ? TCapture("Scanning watched folders…") : loading ? LocalizationService.Translate("CapturesLoading")
                : LocalizationService.Translate(filtered ? "CapturesNoMatch" : "CapturesEmpty"));
        }
        else
        {
            var kind = _captureType switch { "images" => "Screenshots", "videos" => "Clips", _ => "All" };
            var label = LocalizationService.FormatKey(_captureTotal == 1 ? $"CapturesCount{kind}One" : $"CapturesCount{kind}", _captureTotal);
            // a scan going on does not move the grid: it is said next to the count
            _captureSummary.Text = LocalizationService.FormatKey("CapturesSummary", label) + (scanning ? " · " + TCapture("Scanning watched folders…") : "");
            SetCaptureNote("");
        }
        if (_captureMore is not null)
        {
            var more = _captureEntries.Count > 0 && _captureEntries.Count < _captureTotal;
            _captureMore.Visibility = more ? Visibility.Visible : Visibility.Collapsed;
            if (more)
                _captureMore.Text = LocalizationService.FormatKey(_captureEntries.Count >= CaptureMaximumLoaded ? "CapturesShowingLimit" : "CapturesShowing",
                    _captureEntries.Count, _captureTotal);
        }
    }

    // Leaving the screen lets go of the previews and the list: they are read again, quickly, the next time.
    private void ReleaseCaptures()
    {
        _captureHeroTimer.Stop();
        ++_captureLoadVersion;
        ++_captureGridVersion;
        _captureEntries.Clear();
        _captureCards.Clear();
        _captureCardsByElement.Clear();
        _captureThumbnails.Clear();
        _captureSignature = "";
        _captureTotal = 0;
        _captureGrid = null;
        if (_captureHeroSource is not null)
        {
            _captureHeroSource = null;
            ShowHomePageBackground(null);
        }
    }

    // ---- opening, playing and the options of a capture ----

    private void ActivateCaptureCard(CaptureCard card)
    {
        if (card.Button.Tag is ConsoleViewerPicture) { OpenScreenshotFromCard(card.Button); return; }
        if (card.Button.Tag is CaptureClipTag) _ = Safe(() => PlayPersonalCaptureAsync(card.Entry));
    }

    private bool TryShowCaptureOptions()
    {
        if (System.Windows.Input.Keyboard.FocusedElement is not FrameworkElement focused
            || !_captureCardsByElement.TryGetValue(focused, out var card)) return false;
        ShowCaptureOptions(card);
        return true;
    }

    private void ShowCaptureOptions(CaptureCard card)
    {
        if (_closed || _modal is not null || _personalMediaCatalog is not { } catalog) return;
        var entry = card.Entry;
        var asset = entry.Asset;
        var panel = new StackPanel();
        if (asset.Kind == GameMediaKind.PersonalClip)
            panel.Children.Add(AsyncButton("Play clip", async () => { Dismiss(); await PlayPersonalCaptureAsync(entry); }));
        panel.Children.Add(AsyncButton("CapturesLinkGame", async () => { await ShowCaptureLinkPickerAsync(card); }));
        if (entry.GameId is not null)
            panel.Children.Add(AsyncButton("CapturesUnlinkGame", async () => { Dismiss(); await catalog.AssociateAsync(asset.Id, null); }));
        panel.Children.Add(Button("Open file", () => { Dismiss(); OpenPersonalCaptureFile(asset); }));
        panel.Children.Add(Button("Open folder", () => { Dismiss(); OpenPersonalCaptureFolder(asset); }));
        panel.Children.Add(AsyncButton("Remove from catalog", async () => { Dismiss(); await catalog.RemoveFromCatalogAsync(asset.Id); }));
        panel.Children.Add(AsyncButton("Exclude file", async () =>
        {
            Dismiss();
            if (asset.LocalPath is { } path) await catalog.SetExclusionAsync(path, false, true);
        }));
        ShowActionMenu(panel, card.Button);
    }

    private async Task ShowCaptureLinkPickerAsync(CaptureCard card)
    {
        if (_personalMediaCatalog is not { } catalog) return;
        var games = await catalog.GetGamesAsync();
        var asset = card.Entry.Asset;
        var currentId = card.Entry.GameId ?? card.Entry.SuggestedGameId;
        var duplicates = games.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var panel = new StackPanel();
        panel.Children.Add(Text("CapturesLinkTitle", 30));
        var file = RawText(card.Title, 19);
        file.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(file);
        Button? current = null;
        foreach (var game in games)
        {
            var label = duplicates.Contains(game.Title) ? $"{game.Title} · {game.Platform}" : game.Title;
            var isCurrent = game.Id == currentId;
            var option = RawAsyncButton(label + (isCurrent ? "  ✓" : ""), async () => { Dismiss(); await catalog.AssociateAsync(asset.Id, game.Id); });
            option.MinHeight = 60;
            AutomationProperties.SetName(option, label);
            if (isCurrent) current = option;
            panel.Children.Add(option);
        }
        ShowModal(panel);
        if (current is not null)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closed || !current.IsVisible) return;
                current.Focus();
                BringConsoleFocusIntoView(current);
            }));
    }

    private async Task PlayPersonalCaptureAsync(PersonalMediaCatalogEntry entry)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (_videoPlayback is null || entry.Asset.Kind != GameMediaKind.PersonalClip) return;
        if (!VideoPlaybackMediaResolver.TryApprove(entry.Asset, out _, out _))
        {
            _notice.Text = LocalizationService.Translate("CapturesClipUnavailable");
            return;
        }
        var clips = _captureEntries.Select(item => item.Asset)
            .Where(asset => asset.Kind == GameMediaKind.PersonalClip && asset.Availability == MediaAvailability.LocalReady)
            .ToArray();
        // the video opens where a screenshot does, over the dimmed page, and says what it is like the viewer does
        var bounds = CaptureVideoBounds();
        var backdrop = ShowCaptureVideoBackdrop();
        try { await _videoPlayback.PlayAsync(entry.Asset, clips, this, window => ConfigureCaptureVideoWindow(window, bounds, backdrop)); }
        catch { HideCaptureVideoBackdrop(backdrop); throw; }
    }

    // The area a screenshot takes in the viewer, on the screen.
    private Rect? CaptureVideoBounds()
    {
        var rootWidth = _root.ActualWidth;
        var rootHeight = _root.ActualHeight;
        if (rootWidth < 320 || rootHeight < 240 || PresentationSource.FromVisual(_root) is not { } source) return null;
        var width = Math.Min(rootWidth * ViewerWindowShare, rootHeight * ViewerWindowShare * ViewerPictureAspect);
        var height = width / ViewerPictureAspect;
        var corner = _root.PointToScreen(new Point((rootWidth - width) / 2, (rootHeight - height) / 2));
        var scaled = source.CompositionTarget.TransformFromDevice.Transform(corner);
        return new Rect(scaled, new Size(width, height));
    }

    private Border ShowCaptureVideoBackdrop()
    {
        var backdrop = new Border { Background = new SolidColorBrush(Color.FromArgb(214, 0, 0, 0)), Tag = "console-video-backdrop" };
        _root.Children.Add(backdrop);
        return backdrop;
    }

    private void HideCaptureVideoBackdrop(Border backdrop) => _root.Children.Remove(backdrop);

    private void ConfigureCaptureVideoWindow(VideoPlayerWindow window, Rect? bounds, Border backdrop)
    {
        if (bounds is { } area) window.UseBounds(area);
        window.CaptionProvider = CaptureVideoCaption;
        window.NeighbourAvailable = (asset, direction) => CaptureNeighbour(asset, direction) is not null;
        window.NavigateNeighbour = (asset, direction) => NavigateCaptureVideoAsync(window, asset, direction);
        window.Closed += (_, _) =>
        {
            HideCaptureVideoBackdrop(backdrop);
            if (_closed || _screen != "Capturas" || window.CurrentAsset is not { } last) return;
            // the focus goes back to the capture that was last on the screen
            if (_captureCards.FirstOrDefault(card => card.Entry.Asset.Id == last.Id) is { } card && card.Button.IsVisible && _modal is null) card.Button.Focus();
        };
    }

    private (string Title, string? Subtitle) CaptureVideoCaption(MediaAsset asset)
    {
        var index = _captureEntries.FindIndex(item => item.Asset.Id == asset.Id);
        if (index < 0) return (Path.GetFileNameWithoutExtension(asset.LocalPath) ?? "", null);
        var entry = _captureEntries[index];
        var date = asset.FileCreatedAtUtc ?? asset.FileModifiedAtUtc ?? asset.CreatedAtUtc;
        return (CaptureSource(entry).Title, $"{TCapture("Video")} · {ActivityAgoLabel(date)} · {index + 1}/{_captureEntries.Count}");
    }

    // The capture next to this one in the grid (a clip or a screenshot), if there is one that can be shown.
    private MediaAsset? CaptureNeighbour(MediaAsset current, int direction)
    {
        var index = _captureEntries.FindIndex(item => item.Asset.Id == current.Id);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= _captureEntries.Count) return null;
        var asset = _captureEntries[target].Asset;
        return asset.Availability == MediaAvailability.LocalReady ? asset : null;
    }

    // Previous and next in the player go through the captures: another clip plays in place, a screenshot closes the player and opens in the viewer.
    private async Task NavigateCaptureVideoAsync(VideoPlayerWindow window, MediaAsset current, int direction)
    {
        if (CaptureNeighbour(current, direction) is not { } target) return;
        if (target.Kind == GameMediaKind.PersonalClip)
        {
            var playlistIndex = window.IndexOfAsset(target.Id);
            if (playlistIndex >= 0) await window.MoveToIndexAsync(playlistIndex);
            return;
        }
        var card = _captureCards.FirstOrDefault(item => item.Entry.Asset.Id == target.Id);
        window.Close();
        await Dispatcher.InvokeAsync(() =>
        {
            if (_closed || _screen != "Capturas" || card is null || !card.Button.IsVisible || _modal is not null) return;
            card.Button.Focus();
            OpenScreenshotFromCard(card.Button);
        }, DispatcherPriority.Loaded);
    }

    private void OpenPersonalCaptureFile(MediaAsset asset)
    {
        if (asset.LocalPath is not { } path) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { _notice.Text = error.Message; }
    }

    private void OpenPersonalCaptureFolder(MediaAsset asset)
    {
        if (asset.LocalPath is not { } path) return;
        try { var explorer = new ProcessStartInfo("explorer.exe"); explorer.ArgumentList.Add("/select," + path); Process.Start(explorer); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { _notice.Text = error.Message; }
    }

    // ---- the folders that are read ----

    private async Task ShowCaptureFoldersAsync()
    {
        if (_personalMediaCatalog is not { } catalog) return;
        var folders = (await catalog.GetFoldersAsync()).Where(folder => folder.IsEnabled).ToArray();
        var panel = new StackPanel();
        panel.Children.Add(Text("Watched folders", 30));
        var help = Text("CapturesFoldersHelp", 19);
        help.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(help);
        if (folders.Length == 0) panel.Children.Add(Text("No watched folders. Add a folder to start indexing.", 20));
        foreach (var folder in folders)
        {
            var path = RawText(folder.Path, 20);
            path.Margin = new Thickness(0, 14, 0, 0);
            panel.Children.Add(path);
            var status = RawText(TCapture(folder.LastScanStatus), 16);
            status.Margin = new Thickness(0, 0, 0, 6);
            status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(status);
            var actions = new WrapPanel();
            actions.Children.Add(AsyncButton("Stop watching", async () =>
            {
                await catalog.RemoveFolderAsync(folder.Id);
                await ShowCaptureFoldersAsync();
                await LoadPersonalCapturesAsync(scan: false);
            }));
            actions.Children.Add(AsyncButton("Exclude folder", async () =>
            {
                await catalog.SetExclusionAsync(folder.Path, true, true);
                await ShowCaptureFoldersAsync();
            }));
            panel.Children.Add(actions);
        }
        ShowModal(panel);
    }

    private async Task AddPersonalCaptureFolderAsync()
    {
        if (_personalMediaCatalog is not { } catalog) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = TCapture("Choose a folder containing screenshots or clips")
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        await catalog.AddFolderAsync(dialog.FolderName);
        await LoadPersonalCapturesAsync(scan: false);
    }

    private void PersonalMediaCatalogChanged()
    {
        if (_closed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closed && _screen == "Capturas") _ = Safe(() => LoadPersonalCapturesAsync(scan: false));
        }));
    }

    private static string TCapture(string value) => LocalizationService.Translate(value);
}
