using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class AddGameWindow : Window
{
    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly CoreMetadataImageStore? _sharedImageStore;
    private readonly CoreStoreGameDetailsService? _sharedStoreDetails;
    private readonly TextBox _steamSearchBox;
    private readonly Button _steamSearchBtn;
    private readonly ListBox _steamResultsList;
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
        MaxHeight = 760;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");

        _steamSearchBox = new TextBox { PlaceholderText = Loc.T("UiAddGameSearchSteamPlaceholder", "Type a game title to search Steam Store…") };
        _steamSearchBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SearchSteamAsync();
            }
        };
        _steamSearchBtn = new Button { Content = Loc.T("UiSearch", "Search") };
        _steamSearchBtn.Click += async (_, _) => await SearchSteamAsync();

        _steamResultsList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MaxHeight = 140,
            IsVisible = false
        };
        _steamResultsList.SelectionChanged += async (_, _) => await ApplySelectedSteamMatchAsync();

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
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = mutedBrush };

        var browseBtn = new Button { Content = Loc.T("UiBrowse", "Browse…") };
        browseBtn.Click += async (_, _) => await BrowseExecutableAsync();
        var scanDesktopBtn = new Button { Content = Loc.T("UiAddGameScanDesktop", "Scan .desktop games") };
        scanDesktopBtn.Click += (_, _) => ScanDesktopEntries();
        _addBtn = new Button { Content = Loc.T("UiAddGameButton", "Add game"), Classes = { "accent" } };
        _addBtn.Click += async (_, _) => await SaveAsync();
        var cancelBtn = new Button { Content = Loc.T("UiCancel", "Cancel"), IsCancel = true };
        cancelBtn.Click += (_, _) => Close();

        var steamSearchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        steamSearchRow.Children.Add(_steamSearchBox);
        Grid.SetColumn(_steamSearchBtn, 1);
        steamSearchRow.Children.Add(_steamSearchBtn);

        var steamCard = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiAddGameSearchSteam", "Search Steam Store (autofill metadata & art)"), FontWeight = FontWeight.SemiBold },
                    steamSearchRow,
                    _steamResultsList
                }
            }
        };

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
                Margin = new Thickness(20),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiAddGameTitle", "Add local or native Linux game"), FontSize = 20, FontWeight = FontWeight.SemiBold },
                    steamCard,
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
            _detailsCts?.Cancel();
            _detailsCts?.Dispose();
        };
    }

    private async Task SearchSteamAsync()
    {
        var query = (_steamSearchBox.Text ?? _titleBox.Text)?.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            _status.Text = "Enter a title to search on Steam.";
            return;
        }

        _steamSearchBtn.IsEnabled = false;
        _status.Text = $"Searching Steam Store for \"{query}\"…";
        try
        {
            using var search = new SteamStoreAppSearchService();
            _steamMatches = await search.SearchMatchesAsync(query, limit: 10);
            _steamResultsList.ItemsSource = _steamMatches
                .Select(m => $"{m.Name}  (AppID {m.AppId})")
                .ToArray();
            _steamResultsList.IsVisible = _steamMatches.Count > 0;
            _status.Text = _steamMatches.Count == 0
                ? "No matching Steam games found."
                : $"Found {_steamMatches.Count} Steam game(s). Select one to autofill title, description & artwork.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Steam search failed: {ex.Message}";
        }
        finally
        {
            _steamSearchBtn.IsEnabled = true;
        }
    }

    private async Task ApplySelectedSteamMatchAsync()
    {
        var idx = _steamResultsList.SelectedIndex;
        if (idx < 0 || idx >= _steamMatches.Count) return;
        var match = _steamMatches[idx];
        _selectedSteamMatch = match;
        _selectedSteamDetails = null;
        _titleBox.Text = match.Name;
        _steamAppIdBox.Text = match.AppId.ToString(CultureInfo.InvariantCulture);

        _detailsCts?.Cancel();
        _detailsCts?.Dispose();
        _detailsCts = new CancellationTokenSource();
        var ct = _detailsCts.Token;

        _status.Text = $"Loading Steam details for {match.Name}…";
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
            if (ct.IsCancellationRequested) return;
            _selectedSteamDetails = details;
            if (details?.Fields.TryGetValue(GameMetadataField.Description, out var desc) == true
                && !string.IsNullOrWhiteSpace(desc))
            {
                _descriptionBox.Text = desc.Trim();
            }
            _status.Text = $"Autofilled from Steam ({match.Name}, AppID {match.AppId}). Cover & hero art will be cached on save.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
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
