using LauncherLess.Desktop.Services.Media;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class ControllerWindow
{
    private const int ConsoleCapturePageSize = 12;
    private readonly PersonalMediaThumbnailService? _personalCaptureThumbnails;
    private readonly List<PersonalMediaCatalogEntry> _personalCaptureItems = [];
    private readonly WrapPanel _personalCaptureFolders = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 14) };
    private readonly WrapPanel _personalCaptureFiltersPanel = new() { Margin = new Thickness(0, 2, 0, 4) };
    private readonly WrapPanel _personalCaptureActionsPanel = new();
    private readonly WrapPanel _personalCapturePagerPanel = new() { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 5, 0, 0) };
    private readonly TextBlock _personalCaptureStatus = new() { FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12) };
    private readonly TextBlock _personalCapturePageLabel = new() { FontSize = 17, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
    private readonly ComboBox _personalCaptureType = new() { MinWidth = 145, Margin = new Thickness(0, 0, 12, 10), FontSize = 18 };
    private readonly ComboBox _personalCaptureGameFilter = new() { MinWidth = 250, Margin = new Thickness(0, 0, 12, 10), FontSize = 18 };
    private readonly ComboBox _personalCaptureDate = new() { MinWidth = 165, Margin = new Thickness(0, 0, 12, 10), FontSize = 18 };
    private readonly ComboBox _personalCaptureAssociate = new() { MinWidth = 280, Margin = new Thickness(0, 0, 12, 10), FontSize = 18 };
    private readonly Button _personalCapturePlayButton = new() { Content = LocalizationService.Translate("Play clip"), MinHeight = 54, Margin = new Thickness(0, 0, 10, 10) };
    private readonly Button _personalCaptureOpenButton = new() { Content = LocalizationService.Translate("Open file"), MinHeight = 54, Margin = new Thickness(0, 0, 10, 10) };
    private readonly Button _personalCaptureFolderButton = new() { Content = LocalizationService.Translate("Open folder"), MinHeight = 54, Margin = new Thickness(0, 0, 10, 10) };
    private readonly Button _personalCaptureRemoveButton = new() { Content = LocalizationService.Translate("Remove from catalog"), MinHeight = 54, Margin = new Thickness(0, 0, 10, 10) };
    private readonly Button _personalCaptureExcludeButton = new() { Content = LocalizationService.Translate("Exclude file"), MinHeight = 54, Margin = new Thickness(0, 0, 10, 10) };
    private UniformGrid? _personalCaptureGrid;
    private IReadOnlyList<PersonalMediaGameOption> _personalCaptureGames = [];
    private PersonalMediaCatalogEntry? _selectedPersonalCapture;
    private int _personalCapturePage;
    private bool _personalCaptureLoading;
    private bool _personalCaptureFiltersHooked;
    private bool _configuringPersonalCaptureFilters;
    private bool _personalCaptureButtonsHooked;

    private void RenderPersonalCaptures()
    {
        _personalCapturePlayButton.Content = TCapture("Play clip");
        _personalCaptureOpenButton.Content = TCapture("Open file");
        _personalCaptureFolderButton.Content = TCapture("Open folder");
        _personalCaptureRemoveButton.Content = TCapture("Remove from catalog");
        _personalCaptureExcludeButton.Content = TCapture("Exclude file");
        _body.Children.Add(Text("Captures", 34));
        _body.Children.Add(Text("Browse personal screenshots and clips. Source files stay in their original folders.", 19));

        var commandRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        commandRow.Children.Add(Button("Add folder", () => _ = Safe(AddPersonalCaptureFolderAsync)));
        commandRow.Children.Add(Button("Rescan folders", () => _ = Safe(() => LoadPersonalCapturesAsync(scan: true))));
        _body.Children.Add(commandRow);

        var filters = _personalCaptureFiltersPanel;
        filters.Children.Clear();
        _configuringPersonalCaptureFilters = true;
        var selectedType = (_personalCaptureType.SelectedItem as CaptureFilterChoice)?.Value ?? "all";
        _personalCaptureType.ItemsSource = new[] { new CaptureFilterChoice("all", TCapture("All media")), new CaptureFilterChoice("images", TCapture("Images")), new CaptureFilterChoice("videos", TCapture("Videos")) };
        _personalCaptureType.DisplayMemberPath = nameof(CaptureFilterChoice.Label);
        _personalCaptureType.SelectedItem = _personalCaptureType.Items.OfType<CaptureFilterChoice>().FirstOrDefault(item => item.Value == selectedType);
        _personalCaptureGameFilter.DisplayMemberPath = nameof(CaptureGameChoice.Label);
        var selectedDate = (_personalCaptureDate.SelectedItem as CaptureFilterChoice)?.Value ?? "any";
        _personalCaptureDate.ItemsSource = new[] { new CaptureFilterChoice("any", TCapture("Any date")), new CaptureFilterChoice("7", TCapture("Last 7 days")), new CaptureFilterChoice("30", TCapture("Last 30 days")), new CaptureFilterChoice("365", TCapture("Last year")) };
        _personalCaptureDate.DisplayMemberPath = nameof(CaptureFilterChoice.Label);
        _personalCaptureDate.SelectedItem = _personalCaptureDate.Items.OfType<CaptureFilterChoice>().FirstOrDefault(item => item.Value == selectedDate);
        if (_personalCaptureGames.Count > 0)
        {
            var selectedGameId = (_personalCaptureGameFilter.SelectedItem as CaptureGameChoice)?.Id;
            var associationId = (_personalCaptureAssociate.SelectedItem as CaptureGameChoice)?.Id;
            var duplicates = _personalCaptureGames.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var options = new[] { new CaptureGameChoice(null, TCapture("All games"), null) }
                .Concat(_personalCaptureGames.Select(game => new CaptureGameChoice(game.Id,
                    duplicates.Contains(game.Title) ? $"{game.Title} · {game.Platform} · #{game.Id}" : game.Title, game.SteamCopyId))).ToArray();
            _personalCaptureGameFilter.ItemsSource = options;
            _personalCaptureGameFilter.SelectedItem = options.FirstOrDefault(option => option.Id == selectedGameId) ?? options[0];
            _personalCaptureAssociate.ItemsSource = options.Skip(1).ToArray();
            _personalCaptureAssociate.SelectedItem = options.FirstOrDefault(option => option.Id == associationId);
        }
        _personalCaptureAssociate.DisplayMemberPath = nameof(CaptureGameChoice.Label);
        filters.Children.Add(_personalCaptureType); filters.Children.Add(_personalCaptureGameFilter); filters.Children.Add(_personalCaptureDate);
        filters.Children.Add(_personalCaptureAssociate);
        filters.Children.Add(Button("Associate selected", () => _ = Safe(AssociatePersonalCaptureAsync)));
        _configuringPersonalCaptureFilters = false;
        if (!_personalCaptureFiltersHooked)
        {
            _personalCaptureType.SelectionChanged += PersonalCaptureFilterChanged;
            _personalCaptureGameFilter.SelectionChanged += PersonalCaptureFilterChanged;
            _personalCaptureDate.SelectionChanged += PersonalCaptureFilterChanged;
            _personalCaptureFiltersHooked = true;
        }
        if (!_personalCaptureButtonsHooked)
        {
            _personalCapturePlayButton.Click += async (_, _) => await Safe(PlayPersonalCaptureAsync);
            _personalCaptureOpenButton.Click += (_, _) => OpenPersonalCaptureFile();
            _personalCaptureFolderButton.Click += (_, _) => OpenPersonalCaptureFolder();
            _personalCaptureRemoveButton.Click += async (_, _) => await Safe(RemovePersonalCaptureAsync);
            _personalCaptureExcludeButton.Click += async (_, _) => await Safe(ExcludePersonalCaptureAsync);
            _personalCaptureButtonsHooked = true;
        }
        _body.Children.Add(filters);

        _body.Children.Add(new TextBlock { Text = TCapture("Watched folders"), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 0) });
        _personalCaptureFolders.Children.Clear(); _body.Children.Add(_personalCaptureFolders);
        _personalCaptureStatus.Text = TCapture("Select Rescan folders to index configured locations.");
        _personalCaptureStatus.Foreground = Brushes.White; _body.Children.Add(_personalCaptureStatus);
        _personalCaptureGrid = new UniformGrid { Columns = 3, Rows = 4, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var entry in _personalCaptureItems) _personalCaptureGrid.Children.Add(CreatePersonalCaptureCard(entry));
        _body.Children.Add(_personalCaptureGrid);

        var actions = _personalCaptureActionsPanel;
        actions.Children.Clear();
        actions.Children.Add(_personalCapturePlayButton); actions.Children.Add(_personalCaptureOpenButton); actions.Children.Add(_personalCaptureFolderButton);
        actions.Children.Add(_personalCaptureRemoveButton); actions.Children.Add(_personalCaptureExcludeButton);
        _body.Children.Add(actions);
        var pager = _personalCapturePagerPanel;
        pager.Children.Clear();
        pager.Children.Add(Button("Previous page", () => { if (_personalCapturePage > 0) { _personalCapturePage--; _ = Safe(() => LoadPersonalCapturesAsync(scan: false)); } }));
        pager.Children.Add(_personalCapturePageLabel);
        pager.Children.Add(Button("Next page", () => { _personalCapturePage++; _ = Safe(() => LoadPersonalCapturesAsync(scan: false)); }));
        _body.Children.Add(pager);
        if (_personalCaptureItems.Count > 0) _ = LoadPersonalCaptureThumbnailsAsync(_personalCaptureItems.ToArray(), _generation);
    }

    private async Task LoadPersonalCapturesAsync(bool scan)
    {
        var catalog = _personalMediaCatalog;
        if (_closed || catalog is null || _personalCaptureLoading) return;
        _personalCaptureLoading = true;
        var generation = _generation;
        try
        {
            await catalog.InitializeAsync();
            if (_personalCaptureGames.Count == 0)
            {
                _personalCaptureGames = await catalog.GetGamesAsync();
                var duplicateTitles = _personalCaptureGames.GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var choices = new[] { new CaptureGameChoice(null, TCapture("All games"), null) }
                    .Concat(_personalCaptureGames.Select(game => new CaptureGameChoice(game.Id,
                        duplicateTitles.Contains(game.Title) ? $"{game.Title} · {game.Platform} · #{game.Id}" : game.Title, game.SteamCopyId))).ToArray();
                _configuringPersonalCaptureFilters = true;
                _personalCaptureGameFilter.ItemsSource = choices;
                _personalCaptureGameFilter.SelectedIndex = 0;
                _personalCaptureAssociate.ItemsSource = choices.Skip(1).ToArray();
                _configuringPersonalCaptureFilters = false;
            }
            if (scan)
            {
                SetPersonalCaptureStatus(TCapture("Scanning watched folders…"));
                await catalog.ScanAllAsync();
            }
            await LoadPersonalCaptureFoldersAsync();
            var type = (_personalCaptureType.SelectedItem as CaptureFilterChoice)?.Value ?? "all";
            var gameId = (_personalCaptureGameFilter.SelectedItem as CaptureGameChoice)?.Id;
            var period = (_personalCaptureDate.SelectedItem as CaptureFilterChoice)?.Value ?? "any";
            DateTimeOffset? from = period == "any" ? null : DateTimeOffset.UtcNow.AddDays(-int.Parse(period, System.Globalization.CultureInfo.InvariantCulture));
            var page = await catalog.GetPageAsync(new PersonalMediaQuery(type, gameId, from), _personalCapturePage * ConsoleCapturePageSize, ConsoleCapturePageSize);
            if (_closed || generation != _generation || _screen != "Capturas") return;
            var totalPages = Math.Max(1, (page.TotalCount + ConsoleCapturePageSize - 1) / ConsoleCapturePageSize);
            if (_personalCapturePage >= totalPages)
            {
                _personalCapturePage = totalPages - 1;
                page = await catalog.GetPageAsync(new PersonalMediaQuery(type, gameId, from), _personalCapturePage * ConsoleCapturePageSize, ConsoleCapturePageSize);
            }
            _personalCaptureItems.Clear(); _personalCaptureItems.AddRange(page.Items);
            _personalCaptureGrid?.Children.Clear();
            if (_personalCaptureGrid is not null)
            {
                foreach (var entry in _personalCaptureItems) _personalCaptureGrid.Children.Add(CreatePersonalCaptureCard(entry));
            }
            _personalCapturePageLabel.Text = TCapture("Page") + $" {_personalCapturePage + 1} / {totalPages}";
            SetPersonalCaptureStatus(page.TotalCount == 0 ? TCapture("No captures found. Add a folder or rescan watched folders.")
                : LocalizationService.Format("{0} captures indexed", page.TotalCount));
            _ = LoadPersonalCaptureThumbnailsAsync(_personalCaptureItems.ToArray(), generation);
            UpdatePersonalCaptureActions();
        }
        catch (Exception error) { SetPersonalCaptureStatus(error.Message, true); }
        finally { _personalCaptureLoading = false; }
    }

    private Button CreatePersonalCaptureCard(PersonalMediaCatalogEntry entry)
    {
        var button = Button("", () => SelectPersonalCapture(entry));
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.MinHeight = 174;
        button.Margin = new Thickness(5);
        var card = new StackPanel { Margin = new Thickness(5) };
        var preview = new Grid { Height = 92, Margin = new Thickness(0, 0, 0, 7) };
        var fallback = new TextBlock { Text = TCapture(entry.Asset.Kind == GameMediaKind.PersonalClip ? "Video thumbnail unavailable" : "Image preview unavailable"),
            FontSize = 15, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
        var image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        preview.Children.Add(fallback); preview.Children.Add(image); card.Children.Add(preview);
        card.Children.Add(new TextBlock { Text = Path.GetFileName(entry.Asset.LocalPath), FontSize = 17, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis });
        var date = entry.Asset.FileCreatedAtUtc ?? entry.Asset.FileModifiedAtUtc ?? entry.Asset.CreatedAtUtc;
        var description = (entry.GameTitle is null ? TCapture("Unassigned") : entry.GameTitle)
            + " · " + date.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
        card.Children.Add(new TextBlock { Text = description, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.Gainsboro });
        button.Content = card;
        button.Tag = new CaptureCardContent(entry, image, fallback);
        if (_selectedPersonalCapture?.Asset.Id == entry.Asset.Id) button.BorderBrush = Brushes.White;
        return button;
    }

    private async Task LoadPersonalCaptureThumbnailsAsync(IReadOnlyList<PersonalMediaCatalogEntry> entries, int generation)
    {
        if (_personalCaptureThumbnails is null || _personalCaptureGrid is null) return;
        using var semaphore = new SemaphoreSlim(2, 2);
        await Task.WhenAll(entries.Select(async entry =>
        {
            await semaphore.WaitAsync();
            try
            {
                var image = await _personalCaptureThumbnails.GetThumbnailAsync(entry.Asset, 220, _discoveryCancellation.Token);
                if (image is not null) await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || generation != _generation) return;
                    var card = _personalCaptureGrid.Children.OfType<Button>().Select(button => button.Tag as CaptureCardContent)
                        .FirstOrDefault(item => item?.Entry.Asset.Id == entry.Asset.Id);
                    if (card is null) return;
                    card.Image.Source = image; card.Image.Visibility = Visibility.Visible; card.Fallback.Visibility = Visibility.Collapsed;
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OperationCanceledException) { }
            finally { semaphore.Release(); }
        }));
    }

    private void SelectPersonalCapture(PersonalMediaCatalogEntry entry)
    {
        _selectedPersonalCapture = entry;
        var gameId = entry.GameId ?? entry.SuggestedGameId;
        _personalCaptureAssociate.SelectedItem = _personalCaptureGames.FirstOrDefault(game => game.Id == gameId) is { } game
            ? _personalCaptureAssociate.Items.OfType<CaptureGameChoice>().FirstOrDefault(item => item.Id == game.Id) : null;
        foreach (var button in _personalCaptureGrid?.Children.OfType<Button>() ?? [])
            button.BorderBrush = (button.Tag as CaptureCardContent)?.Entry.Asset.Id == entry.Asset.Id ? Brushes.White : Brushes.Transparent;
        UpdatePersonalCaptureActions();
    }

    private async Task LoadPersonalCaptureFoldersAsync()
    {
        if (_personalMediaCatalog is null) return;
        try
        {
            var folders = await _personalMediaCatalog.GetFoldersAsync();
            if (_screen != "Capturas") return;
            _personalCaptureFolders.Children.Clear();
            foreach (var folder in folders.Where(item => item.IsEnabled))
            {
                _personalCaptureFolders.Children.Add(Button(TCapture("Stop watching") + " · " + folder.Path,
                    () => _ = Safe(async () => { await _personalMediaCatalog.RemoveFolderAsync(folder.Id); await LoadPersonalCaptureFoldersAsync(); })));
                _personalCaptureFolders.Children.Add(Button(TCapture("Exclude folder"), () => _ = Safe(async () =>
                {
                    await _personalMediaCatalog.SetExclusionAsync(folder.Path, true, true);
                    await LoadPersonalCaptureFoldersAsync();
                    await LoadPersonalCapturesAsync(scan: false);
                })));
            }
            if (_personalCaptureFolders.Children.Count == 0)
                _personalCaptureFolders.Children.Add(Text("No watched folders. Add a folder to start indexing.", 16));
        }
        catch (Exception error) { SetPersonalCaptureStatus(error.Message, true); }
    }

    private async Task AddPersonalCaptureFolderAsync()
    {
        if (_personalMediaCatalog is null) return;
        using var dialog = new Forms.FolderBrowserDialog { Description = TCapture("Choose a folder containing screenshots or clips"), UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (dialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
        await _personalMediaCatalog.AddFolderAsync(dialog.SelectedPath);
        await LoadPersonalCapturesAsync(scan: false);
    }

    private async Task AssociatePersonalCaptureAsync()
    {
        if (_personalMediaCatalog is null || _selectedPersonalCapture is null) return;
        var gameId = (_personalCaptureAssociate.SelectedItem as CaptureGameChoice)?.Id;
        await _personalMediaCatalog.AssociateAsync(_selectedPersonalCapture.Asset.Id, gameId);
        await LoadPersonalCapturesAsync(scan: false);
    }

    private async Task RemovePersonalCaptureAsync()
    {
        if (_personalMediaCatalog is null || _selectedPersonalCapture is null) return;
        await _personalMediaCatalog.RemoveFromCatalogAsync(_selectedPersonalCapture.Asset.Id);
        _selectedPersonalCapture = null;
        await LoadPersonalCapturesAsync(scan: false);
    }

    private async Task ExcludePersonalCaptureAsync()
    {
        if (_personalMediaCatalog is null || _selectedPersonalCapture?.Asset.LocalPath is not { } path) return;
        await _personalMediaCatalog.SetExclusionAsync(path, false, true);
        _selectedPersonalCapture = null;
        await LoadPersonalCapturesAsync(scan: false);
    }

    private void OpenPersonalCaptureFile()
    {
        if (_selectedPersonalCapture?.Asset.LocalPath is not { } path) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetPersonalCaptureStatus(error.Message, true); }
    }

    private async Task PlayPersonalCaptureAsync()
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (_videoPlayback is null || _selectedPersonalCapture is null
            || _selectedPersonalCapture.Asset.Kind != GameMediaKind.PersonalClip) return;
        var clips = _personalCaptureItems.Select(entry => entry.Asset)
            .Where(asset => asset.Kind == GameMediaKind.PersonalClip && asset.Availability == MediaAvailability.LocalReady)
            .ToArray();
        await _videoPlayback.PlayAsync(_selectedPersonalCapture.Asset, clips, this);
    }

    private void OpenPersonalCaptureFolder()
    {
        if (_selectedPersonalCapture?.Asset.LocalPath is not { } path) return;
        try { var explorer = new ProcessStartInfo("explorer.exe"); explorer.ArgumentList.Add("/select," + path); Process.Start(explorer); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { SetPersonalCaptureStatus(error.Message, true); }
    }

    private void UpdatePersonalCaptureActions()
    {
        var hasSelection = _selectedPersonalCapture is not null;
        _personalCapturePlayButton.IsEnabled = _videoPlayback is not null
            && _selectedPersonalCapture is { Asset.Kind: GameMediaKind.PersonalClip } selected
            && VideoPlaybackMediaResolver.TryApprove(selected.Asset, out _, out _);
        _personalCaptureAssociate.IsEnabled = hasSelection;
        _personalCaptureOpenButton.IsEnabled = hasSelection; _personalCaptureFolderButton.IsEnabled = hasSelection;
        _personalCaptureRemoveButton.IsEnabled = hasSelection; _personalCaptureExcludeButton.IsEnabled = hasSelection;
    }

    private void PersonalCaptureFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_configuringPersonalCaptureFilters || _screen != "Capturas" || _personalCaptureLoading) return;
        _personalCapturePage = 0;
        _ = Safe(() => LoadPersonalCapturesAsync(scan: false));
    }

    private void PersonalMediaCatalogChanged()
    {
        if (_closed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closed && _screen == "Capturas") _ = Safe(() => LoadPersonalCapturesAsync(scan: false));
        }));
    }

    private void SetPersonalCaptureStatus(string message, bool error = false)
    {
        _personalCaptureStatus.Text = message;
        _personalCaptureStatus.Foreground = error ? Brushes.OrangeRed : Brushes.White;
    }

    private static string TCapture(string value) => LocalizationService.Translate(value);

    private sealed record CaptureFilterChoice(string Value, string Label);
    private sealed record CaptureGameChoice(long? Id, string Label, long? SteamCopyId);
    private sealed record CaptureCardContent(PersonalMediaCatalogEntry Entry, Image Image, TextBlock Fallback);
}
