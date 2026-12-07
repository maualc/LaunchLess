using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Full cross-platform Avalonia Metadata Manager for Linux:
/// 1) Per-field &amp; per-image metadata source priorities (PC and Emulation presets),
/// 2) Provider enable/disable toggles and encrypted credentials (IGDB, ScreenScraper, TheGamesDB),
/// 3) Interactive metadata &amp; artwork batch runner with live progress, preview, apply, resume, undo, and per-game search.
/// </summary>
internal sealed class MetadataSourcesWindow : Window
{
    private static readonly string[] DefaultPcProviders = ["Steam", "Epic", "IGDB", "ScreenScraper", "TheGamesDB"];
    private static readonly string[] DefaultEmulationProviders = ["ScreenScraper", "TheGamesDB", "IGDB", "Steam", "Epic"];
    private static readonly string[] ConfigurableProviders = ["Steam", "IGDB", "ScreenScraper", "TheGamesDB", "Epic"];

    private readonly LibraryStore _store;
    private readonly ISecretProtector? _secrets;
    private readonly IReadOnlyList<IGameMetadataProvider>? _providersOverride;
    private readonly CoreMetadataImageStore? _sharedImageStore;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly TabControl _tabs;

    // Tab 1: Source priorities
    private readonly ComboBox _contextCombo;
    private readonly ComboBox _slotCombo;
    private readonly ListBox _orderList;
    private readonly TextBlock _checkpointText;
    private readonly Button _clearCheckpointBtn;

    // Tab 2: Providers & credentials
    private readonly Dictionary<string, CheckBox> _providerChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBox _igdbClientIdBox;
    private readonly TextBox _igdbClientSecretBox;
    private readonly TextBlock _igdbStatusBadge;
    private readonly TextBox _ssUserBox;
    private readonly TextBox _ssPassBox;
    private readonly TextBox _ssDevIdBox;
    private readonly TextBox _ssDevPassBox;
    private readonly TextBlock _ssStatusBadge;
    private readonly TextBox _tgdbApiKeyBox;
    private readonly TextBlock _tgdbStatusBadge;

    // Tab 3: Batch apply / resume / undo & per-game search
    private readonly ComboBox _gameCombo;
    private readonly TextBox _searchQueryBox;
    private readonly ListBox _candidateList;
    private readonly ListBox _previewList;
    private readonly Button _runArtBatchBtn;
    private readonly Button _applyPreviewBtn;
    private readonly Button _undoBatchBtn;
    private readonly Button _resumeBatchBtn;
    private readonly ProgressBar _batchProgress;
    private readonly TextBlock _batchProgressLabel;
    private readonly TextBlock _statusText;

    private MetadataSourceRules _rules = MetadataSourceRules.Empty();
    private List<string> _currentOrder = [];
    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<IGameMetadataProvider> _activeProviders = [];
    private readonly List<IDisposable> _ownedDisposables = [];
    private IReadOnlyList<(IGameMetadataProvider Provider, MetadataCandidate Candidate)> _searchCandidates = [];
    private MetadataBatchPreview? _activePreview;
    private (string BatchId, string LibraryIdentity)? _lastAppliedBatch;
    private CancellationTokenSource? _batchCts;
    private bool _loadingProviders;

    public MetadataSourceRules CurrentRules => _rules;
    public int PreviewRowCount => _previewList.ItemCount;
    public bool CanUndoLastBatch => _lastAppliedBatch is not null;
    public bool AppliedChanges { get; private set; }

    public MetadataSourcesWindow(
        LibraryStore store,
        ResolvedAppearancePalette? palette = null,
        IReadOnlyList<IGameMetadataProvider>? providersOverride = null,
        ISecretProtector? secrets = null,
        CoreMetadataImageStore? imageStore = null)
    {
        _store = store;
        _providersOverride = providersOverride;
        _secrets = secrets;
        _sharedImageStore = imageStore;
        _activeProviders = providersOverride ?? [];

        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = Loc.T("UiMetadataTitle", "Metadata sources, credentials & batch manager");
        Width = 880;
        Height = 650;
        MinWidth = 680;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12
        };

        root.Children.Add(new TextBlock
        {
            Text = Loc.T("UiMetadataTitle", "Metadata sources, credentials & batch manager"),
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });

        // ---- Tab 1 controls ----
        _contextCombo = new ComboBox { Width = 170, ItemsSource = new[] { "PC", Loc.T("UiEmulation", "Emulation") }, SelectedIndex = 0 };
        _contextCombo.SelectionChanged += (_, _) => ReloadCurrentSlotOrder();
        var slots = Enum.GetValues<GameMetadataField>()
            .Where(f => f != GameMetadataField.UserRating)
            .Select(f => f.ToString())
            .Concat(Enum.GetValues<MetadataImageRole>().Select(r => r.ToString()))
            .ToArray();
        _slotCombo = new ComboBox { Width = 220, ItemsSource = slots, SelectedIndex = 0 };
        _slotCombo.SelectionChanged += (_, _) => ReloadCurrentSlotOrder();
        _orderList = StyledList(surfaceBrush, lineBrush);
        _checkpointText = new TextBlock { Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _clearCheckpointBtn = new Button { Content = "Clear pending batch", IsVisible = false };
        _clearCheckpointBtn.Click += async (_, _) =>
        {
            await MetadataBatchCheckpointService.ClearAsync(_store);
            await RefreshCheckpointAsync();
        };

        // ---- Tab 2 controls (Providers & Credentials) ----
        _igdbClientIdBox = new TextBox { PlaceholderText = "Twitch / IGDB Client ID" };
        _igdbClientSecretBox = new TextBox { PlaceholderText = "Twitch / IGDB Client Secret", PasswordChar = '•' };
        _igdbStatusBadge = new TextBlock { Foreground = mutedBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        _ssUserBox = new TextBox { PlaceholderText = "ScreenScraper username" };
        _ssPassBox = new TextBox { PlaceholderText = "ScreenScraper password", PasswordChar = '•' };
        _ssDevIdBox = new TextBox { PlaceholderText = "Optional Dev ID" };
        _ssDevPassBox = new TextBox { PlaceholderText = "Optional Dev Password", PasswordChar = '•' };
        _ssStatusBadge = new TextBlock { Foreground = mutedBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        _tgdbApiKeyBox = new TextBox { PlaceholderText = "TheGamesDB public API key", PasswordChar = '•' };
        _tgdbStatusBadge = new TextBlock { Foreground = mutedBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        // ---- Tab 3 controls (Batch & Search) ----
        _gameCombo = new ComboBox { Width = 260 };
        _gameCombo.SelectionChanged += async (_, _) => await InspectSelectedGameAsync();
        _searchQueryBox = new TextBox { Width = 220, PlaceholderText = "Search metadata title" };
        _candidateList = StyledList(surfaceBrush, lineBrush);
        _previewList = StyledList(surfaceBrush, lineBrush);
        _runArtBatchBtn = new Button { Content = Loc.T("UiMetadataRunArtBatch", "Run Metadata & Artwork Batch"), Classes = { "accent" } };
        _runArtBatchBtn.Click += async (_, _) => await RunMetadataAndArtworkBatchAsync();
        _applyPreviewBtn = new Button { Content = Loc.T("UiMetadataApplyPreview", "Apply preview"), Classes = { "accent" }, IsEnabled = false };
        _applyPreviewBtn.Click += async (_, _) => await ApplyActivePreviewAsync();
        _undoBatchBtn = new Button { Content = Loc.T("UiMetadataUndoBatch", "Undo last batch"), IsEnabled = false };
        _undoBatchBtn.Click += async (_, _) => await UndoLastBatchAsync();
        _resumeBatchBtn = new Button { Content = Loc.T("UiMetadataResumeBatch", "Resume pending batch"), IsVisible = false };
        _resumeBatchBtn.Click += async (_, _) => await ResumePendingBatchAsync();
        _batchProgress = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, IsVisible = false };
        _batchProgressLabel = new TextBlock { FontSize = 12, Foreground = mutedBrush, IsVisible = false, TextWrapping = TextWrapping.Wrap };

        _tabs = new TabControl();
        _tabs.Items.Add(BuildPrioritiesTab());
        _tabs.Items.Add(BuildProvidersAndCredentialsTab(surfaceBrush, lineBrush, mutedBrush));
        _tabs.Items.Add(BuildBatchAndSearchTab(mutedBrush));
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _statusText = new TextBlock { Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var closeBtn = new Button { Content = Loc.T("UiClose", "Close"), IsCancel = true, MinWidth = 100 };
        closeBtn.Click += (_, _) => Close();
        footer.Children.Add(_statusText);
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            _batchCts?.Cancel();
            _batchCts?.Dispose();
            DisposeOwnedProviders();
            _http.Dispose();
        };
    }

    private TabItem BuildPrioritiesTab()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(0, 8, 0, 0) };
        var selectors = new WrapPanel { ItemSpacing = 10, LineSpacing = 8 };
        selectors.Children.Add(_contextCombo);
        selectors.Children.Add(_slotCombo);
        grid.Children.Add(selectors);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        body.Children.Add(_orderList);
        var controls = new StackPanel { Spacing = 8 };
        var upBtn = new Button { Content = "Move up", MinWidth = 120 };
        upBtn.Click += (_, _) => MoveSelected(-1);
        var downBtn = new Button { Content = "Move down", MinWidth = 120 };
        downBtn.Click += (_, _) => MoveSelected(1);
        var saveBtn = new Button { Content = "Save order", Classes = { "accent" }, MinWidth = 120 };
        saveBtn.Click += async (_, _) => await SaveCurrentSlotAsync(resetToDefault: false);
        var resetBtn = new Button { Content = "Reset default", MinWidth = 120 };
        resetBtn.Click += async (_, _) => await SaveCurrentSlotAsync(resetToDefault: true);
        controls.Children.Add(upBtn);
        controls.Children.Add(downBtn);
        controls.Children.Add(saveBtn);
        controls.Children.Add(resetBtn);
        Grid.SetColumn(controls, 1);
        body.Children.Add(controls);
        Grid.SetRow(body, 1);
        grid.Children.Add(body);

        var cpRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        cpRow.Children.Add(_checkpointText);
        Grid.SetColumn(_clearCheckpointBtn, 1);
        cpRow.Children.Add(_clearCheckpointBtn);
        Grid.SetRow(cpRow, 2);
        grid.Children.Add(cpRow);

        return new TabItem { Header = Loc.T("UiMetadataTabPriorities", "Source priorities"), Content = grid };
    }

    private TabItem BuildProvidersAndCredentialsTab(IBrush surface, IBrush border, IBrush muted)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(0, 8, 0, 8) };

        // Enable / disable providers card
        var togglesWrap = new WrapPanel { ItemSpacing = 14, LineSpacing = 8 };
        foreach (var provider in ConfigurableProviders)
        {
            var cb = new CheckBox { Content = provider, IsChecked = true };
            var key = provider;
            cb.IsCheckedChanged += async (_, _) =>
            {
                if (_loadingProviders) return;
                await _store.SetPreferenceAsync(ProviderEnabledKey(key), cb.IsChecked == true ? "true" : "false");
                await RebuildProvidersAsync();
                _statusText.Text = $"{key} {(cb.IsChecked == true ? "enabled" : "disabled")}.";
            };
            _providerChecks[provider] = cb;
            togglesWrap.Children.Add(cb);
        }
        stack.Children.Add(SectionCard(surface, border, "Enabled metadata providers", togglesWrap));

        // IGDB card
        var igdbSave = new Button { Content = Loc.T("UiSave", "Save"), Classes = { "accent" } };
        igdbSave.Click += async (_, _) => await SaveIgdbCredentialsAsync();
        var igdbRemove = new Button { Content = Loc.T("UiRemove", "Remove") };
        igdbRemove.Click += async (_, _) => await RemoveIgdbCredentialsAsync();
        var igdbGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        igdbGrid.Children.Add(_igdbClientIdBox);
        Grid.SetColumn(_igdbClientSecretBox, 1);
        igdbGrid.Children.Add(_igdbClientSecretBox);
        var igdbActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { igdbSave, igdbRemove, _igdbStatusBadge } };
        stack.Children.Add(SectionCard(surface, border, "IGDB (Twitch Developer Client ID & Secret)", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Provides rich descriptions, genres, ratings, covers, hero banners, screenshots, and trailers.", Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap },
                igdbGrid,
                igdbActions
            }
        }));

        // ScreenScraper card
        var ssSave = new Button { Content = Loc.T("UiSave", "Save"), Classes = { "accent" } };
        ssSave.Click += async (_, _) => await SaveScreenScraperCredentialsAsync();
        var ssRemove = new Button { Content = Loc.T("UiRemove", "Remove") };
        ssRemove.Click += async (_, _) => await RemoveScreenScraperCredentialsAsync();
        var ssRow1 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        ssRow1.Children.Add(_ssUserBox);
        Grid.SetColumn(_ssPassBox, 1);
        ssRow1.Children.Add(_ssPassBox);
        var ssRow2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        ssRow2.Children.Add(_ssDevIdBox);
        Grid.SetColumn(_ssDevPassBox, 1);
        ssRow2.Children.Add(_ssDevPassBox);
        var ssActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { ssSave, ssRemove, _ssStatusBadge } };
        stack.Children.Add(SectionCard(surface, border, "ScreenScraper (Retro / ROM hash scraping)", new StackPanel
        {
            Spacing = 8,
            Children = { ssRow1, ssRow2, ssActions }
        }));

        // TheGamesDB card
        var tgdbSave = new Button { Content = Loc.T("UiSave", "Save"), Classes = { "accent" } };
        tgdbSave.Click += async (_, _) => await SaveTheGamesDbCredentialsAsync();
        var tgdbRemove = new Button { Content = Loc.T("UiRemove", "Remove") };
        tgdbRemove.Click += async (_, _) => await RemoveTheGamesDbCredentialsAsync();
        var tgdbActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { tgdbSave, tgdbRemove, _tgdbStatusBadge } };
        stack.Children.Add(SectionCard(surface, border, "TheGamesDB (API Key)", new StackPanel
        {
            Spacing = 8,
            Children = { _tgdbApiKeyBox, tgdbActions }
        }));

        return new TabItem { Header = Loc.T("UiMetadataTabProviders", "Providers & credentials"), Content = new ScrollViewer { Content = stack } };
    }

    private TabItem BuildBatchAndSearchTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };

        var batchBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        batchBar.Children.Add(_runArtBatchBtn);
        var fillEmptyBtn = new Button { Content = Loc.T("UiMetadataPreviewFill", "Preview batch (fill empty)") };
        fillEmptyBtn.Click += async (_, _) => await PrepareBatchPreviewAsync(fillOnly: true);
        var refreshAllBtn = new Button { Content = Loc.T("UiMetadataPreviewAll", "Preview batch (update all)") };
        refreshAllBtn.Click += async (_, _) => await PrepareBatchPreviewAsync(fillOnly: false);
        batchBar.Children.Add(fillEmptyBtn);
        batchBar.Children.Add(refreshAllBtn);
        batchBar.Children.Add(_resumeBatchBtn);
        batchBar.Children.Add(_applyPreviewBtn);
        batchBar.Children.Add(_undoBatchBtn);
        grid.Children.Add(batchBar);

        var progressStack = new StackPanel { Spacing = 4, Children = { _batchProgress, _batchProgressLabel } };
        Grid.SetRow(progressStack, 1);
        grid.Children.Add(progressStack);

        var searchBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        searchBar.Children.Add(_gameCombo);
        searchBar.Children.Add(_searchQueryBox);
        var searchBtn = new Button { Content = Loc.T("UiMetadataSearchProviders", "Search providers") };
        searchBtn.Click += async (_, _) => await SearchSelectedGameAsync();
        var useCandidateBtn = new Button { Content = Loc.T("UiMetadataPreviewCandidate", "Preview selected candidate") };
        useCandidateBtn.Click += async (_, _) => await PreviewSelectedCandidateAsync();
        searchBar.Children.Add(searchBtn);
        searchBar.Children.Add(useCandidateBtn);
        Grid.SetRow(searchBar, 2);
        grid.Children.Add(searchBar);

        Grid.SetRow(_candidateList, 3);
        grid.Children.Add(_candidateList);

        var previewLabel = new TextBlock { Text = "Preview & provenance (before → after)", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = muted };
        Grid.SetRow(previewLabel, 4);
        grid.Children.Add(previewLabel);

        Grid.SetRow(_previewList, 5);
        grid.Children.Add(_previewList);

        return new TabItem { Header = Loc.T("UiMetadataTabBatch", "Batch & Search"), Content = grid };
    }

    internal async Task LoadAsync()
    {
        _rules = await _store.GetMetadataSourceRulesAsync();
        ReloadCurrentSlotOrder();
        await LoadProviderTogglesAndCredentialsAsync();
        await RebuildProvidersAsync();
        _games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        _gameCombo.ItemsSource = _games.Select(g => g.Title).ToArray();
        if (_games.Count > 0) _gameCombo.SelectedIndex = 0;
        await RefreshCheckpointAsync();
    }

    private async Task LoadProviderTogglesAndCredentialsAsync()
    {
        _loadingProviders = true;
        try
        {
            var prefs = await _store.GetAllPreferencesAsync();
            foreach (var (name, cb) in _providerChecks)
            {
                cb.IsChecked = !string.Equals(prefs.GetValueOrDefault(ProviderEnabledKey(name)), "false", StringComparison.OrdinalIgnoreCase);
            }

            if (_secrets is { } secrets)
            {
                var igdb = new CoreIgdbCredentialStore(_store, secrets);
                var clientId = await igdb.GetClientIdAsync();
                _igdbClientIdBox.Text = clientId ?? "";
                _igdbStatusBadge.Text = await igdb.HasCredentialsAsync() ? "● Configured" : "○ Not configured";

                var retro = new RetroScraperCredentialStore(_store, secrets);
                var ss = await retro.GetScreenScraperAsync();
                _ssUserBox.Text = ss?.UserName ?? "";
                _ssDevIdBox.Text = ss?.DevId ?? "";
                _ssStatusBadge.Text = ss is not null ? $"● Configured ({ss.UserName})" : "○ Not configured";

                var tgdb = await retro.GetTheGamesDbAsync();
                _tgdbStatusBadge.Text = tgdb is not null ? "● Configured" : "○ Not configured";
            }
            else
            {
                _igdbStatusBadge.Text = "Secret storage unavailable in this session.";
                _ssStatusBadge.Text = "Secret storage unavailable in this session.";
                _tgdbStatusBadge.Text = "Secret storage unavailable in this session.";
            }
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
        finally
        {
            _loadingProviders = false;
        }
    }

    private async Task RebuildProvidersAsync()
    {
        if (_providersOverride is { Count: > 0 } && _secrets is null)
        {
            _activeProviders = _providersOverride;
            return;
        }

        DisposeOwnedProviders();
        var list = new List<IGameMetadataProvider>();
        if (_providersOverride is { Count: > 0 })
        {
            foreach (var p in _providersOverride)
            {
                if (IsProviderEnabled(p.Name))
                    list.Add(p);
            }
        }

        if (_secrets is { } secrets)
        {
            if (IsProviderEnabled("IGDB") && !list.Any(p => string.Equals(p.Name, "IGDB", StringComparison.OrdinalIgnoreCase)))
            {
                var igdbCreds = new CoreIgdbCredentialStore(_store, secrets);
                if (await igdbCreds.HasCredentialsAsync())
                {
                    var igdbProvider = new CoreIgdbMetadataProvider(igdbCreds, _http);
                    _ownedDisposables.Add(igdbProvider);
                    list.Add(igdbProvider);
                }
            }
            var retro = new RetroScraperCredentialStore(_store, secrets);
            if (IsProviderEnabled("ScreenScraper") && !list.Any(p => string.Equals(p.Name, "ScreenScraper", StringComparison.OrdinalIgnoreCase)))
                list.Add(new ScreenScraperMetadataProvider(_http, retro));
            if (IsProviderEnabled("TheGamesDB") && !list.Any(p => string.Equals(p.Name, "TheGamesDB", StringComparison.OrdinalIgnoreCase)))
                list.Add(new TheGamesDbMetadataProvider(_http, retro));
        }

        _activeProviders = list;
    }

    private bool IsProviderEnabled(string name) =>
        !_providerChecks.TryGetValue(name, out var cb) || cb.IsChecked != false;

    private async Task SaveIgdbCredentialsAsync()
    {
        if (_secrets is not { } secrets) { _statusText.Text = "Secret protector is unavailable."; return; }
        try
        {
            var creds = new CoreIgdbCredentialStore(_store, secrets);
            await creds.SaveAsync(_igdbClientIdBox.Text ?? "", _igdbClientSecretBox.Text ?? "");
            _igdbClientSecretBox.Text = "";
            _igdbStatusBadge.Text = "● Configured";
            await RebuildProvidersAsync();
            _statusText.Text = "Saved IGDB credentials securely.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task RemoveIgdbCredentialsAsync()
    {
        if (_secrets is not { } secrets) return;
        try
        {
            await new CoreIgdbCredentialStore(_store, secrets).RemoveAsync();
            _igdbClientIdBox.Text = "";
            _igdbClientSecretBox.Text = "";
            _igdbStatusBadge.Text = "○ Not configured";
            await RebuildProvidersAsync();
            _statusText.Text = "Removed IGDB credentials.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task SaveScreenScraperCredentialsAsync()
    {
        if (_secrets is not { } secrets) { _statusText.Text = "Secret protector is unavailable."; return; }
        try
        {
            var retro = new RetroScraperCredentialStore(_store, secrets);
            await retro.SaveScreenScraperAsync(new ScreenScraperCredentials(
                _ssUserBox.Text ?? "",
                _ssPassBox.Text ?? "",
                string.IsNullOrWhiteSpace(_ssDevIdBox.Text) ? null : _ssDevIdBox.Text,
                string.IsNullOrWhiteSpace(_ssDevPassBox.Text) ? null : _ssDevPassBox.Text));
            _ssPassBox.Text = "";
            _ssDevPassBox.Text = "";
            _ssStatusBadge.Text = $"● Configured ({_ssUserBox.Text?.Trim()})";
            await RebuildProvidersAsync();
            _statusText.Text = "Saved ScreenScraper credentials securely.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task RemoveScreenScraperCredentialsAsync()
    {
        if (_secrets is not { } secrets) return;
        try
        {
            await new RetroScraperCredentialStore(_store, secrets).RemoveScreenScraperAsync();
            _ssUserBox.Text = "";
            _ssPassBox.Text = "";
            _ssDevIdBox.Text = "";
            _ssDevPassBox.Text = "";
            _ssStatusBadge.Text = "○ Not configured";
            await RebuildProvidersAsync();
            _statusText.Text = "Removed ScreenScraper credentials.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task SaveTheGamesDbCredentialsAsync()
    {
        if (_secrets is not { } secrets) { _statusText.Text = "Secret protector is unavailable."; return; }
        try
        {
            await new RetroScraperCredentialStore(_store, secrets).SaveTheGamesDbAsync(_tgdbApiKeyBox.Text ?? "");
            _tgdbApiKeyBox.Text = "";
            _tgdbStatusBadge.Text = "● Configured";
            await RebuildProvidersAsync();
            _statusText.Text = "Saved TheGamesDB API key securely.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task RemoveTheGamesDbCredentialsAsync()
    {
        if (_secrets is not { } secrets) return;
        try
        {
            await new RetroScraperCredentialStore(_store, secrets).RemoveTheGamesDbAsync();
            _tgdbApiKeyBox.Text = "";
            _tgdbStatusBadge.Text = "○ Not configured";
            await RebuildProvidersAsync();
            _statusText.Text = "Removed TheGamesDB API key.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task RunMetadataAndArtworkBatchAsync()
    {
        if (_games.Count == 0) { _statusText.Text = "No games in library to process."; return; }
        if (_activeProviders.Count == 0)
        {
            _statusText.Text = "Configure at least one metadata provider in the Providers & credentials tab first.";
            return;
        }

        _batchCts?.Cancel();
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;

        _runArtBatchBtn.IsEnabled = false;
        _batchProgress.IsVisible = true;
        _batchProgress.IsIndeterminate = true;
        _batchProgressLabel.IsVisible = true;
        _batchProgressLabel.Text = $"Scanning {_games.Count} games across {_activeProviders.Count} provider(s)…";

        CoreMetadataImageStore? localStore = null;
        try
        {
            var imageStore = _sharedImageStore;
            if (imageStore is null)
            {
                var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
                localStore = new CoreMetadataImageStore(dataRoot);
                imageStore = localStore;
            }

            var engine = new CrossPlatformMetadataBatchEngine(_store, _activeProviders, imageStore);
            var slots = AllFieldAndImageSlots();
            var progress = new Progress<string>(msg =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _batchProgressLabel.Text = msg;
                    _statusText.Text = msg;
                });
            });

            var preview = await engine.CreateSourceBatchPreviewAsync(_games, slots, fillOnly: true, progress: progress, ct: ct);
            _activePreview = preview;
            RenderActivePreview();

            if (preview.ChangedGameCount == 0)
            {
                _statusText.Text = "Metadata & artwork batch complete: all games already up to date.";
                return;
            }

            _batchProgressLabel.Text = $"Downloading covers, hero banners & saving metadata for {preview.ChangedGameCount} game(s)…";
            var report = await engine.ApplyPreviewAsync(preview, ct);
            var undoId = preview.Items.FirstOrDefault(i => !string.IsNullOrEmpty(i.UndoBatchId))?.UndoBatchId;
            if (report.Applied > 0)
            {
                AppliedChanges = true;
                if (undoId is not null)
                {
                    _lastAppliedBatch = (undoId, preview.LibraryIdentity);
                    _undoBatchBtn.IsEnabled = true;
                }
            }
            _activePreview = null;
            _applyPreviewBtn.IsEnabled = false;
            var unchanged = report.Items.Count(i => i.State == MetadataApplyState.Unchanged);
            _statusText.Text = $"Batch complete: updated {report.Applied} game(s), unchanged {unchanged}, failed {report.Failed}, conflicts {report.Conflicts}.";
            await RefreshCheckpointAsync();
            await InspectSelectedGameAsync();
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = "Metadata & artwork batch cancelled.";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Batch error: {ex.Message}";
        }
        finally
        {
            localStore?.Dispose();
            _runArtBatchBtn.IsEnabled = true;
            _batchProgress.IsIndeterminate = false;
            _batchProgress.IsVisible = false;
            _batchProgressLabel.IsVisible = false;
        }
    }

    internal void MoveSelected(int delta)
    {
        var idx = _orderList.SelectedIndex;
        if (idx < 0 || idx >= _currentOrder.Count) return;
        var next = idx + delta;
        if (next < 0 || next >= _currentOrder.Count) return;
        (_currentOrder[idx], _currentOrder[next]) = (_currentOrder[next], _currentOrder[idx]);
        _orderList.ItemsSource = _currentOrder.ToArray();
        _orderList.SelectedIndex = next;
    }

    internal async Task SaveCurrentSlotAsync(bool resetToDefault)
    {
        if (_slotCombo.SelectedItem is not string slot) return;
        var pc = new Dictionary<string, string[]>(_rules.Pc, StringComparer.Ordinal);
        var emu = new Dictionary<string, string[]>(_rules.Emulation, StringComparer.Ordinal);
        var target = _contextCombo.SelectedIndex == 1 ? emu : pc;
        if (resetToDefault) target.Remove(slot);
        else target[slot] = _currentOrder.ToArray();

        _rules = new MetadataSourceRules(pc, emu);
        await _store.SaveMetadataSourceRulesAsync(_rules);
        ReloadCurrentSlotOrder();
        _statusText.Text = resetToDefault ? $"Default order restored for {slot}." : $"Saved priority for {slot}.";
    }

    internal async Task PrepareBatchPreviewAsync(bool fillOnly)
    {
        if (_games.Count == 0) { _statusText.Text = "No games in library to review."; return; }
        var slots = AllFieldAndImageSlots();
        var imageStore = GetOrCreateImageStore(out var owned);
        try
        {
            _activePreview = imageStore is not null
                ? await CrossPlatformMetadataBatchEngine.CreateSourceBatchPreviewAsync(_store, _games, _activeProviders, slots, fillOnly, imageStore)
                : await CrossPlatformMetadataBatchEngine.CreateSourceBatchPreviewAsync(_store, _games, _activeProviders, slots, fillOnly);
        }
        finally { owned?.Dispose(); }
        RenderActivePreview();
        await RefreshCheckpointAsync();
    }

    internal async Task ResumePendingBatchAsync()
    {
        var resumed = await CrossPlatformMetadataBatchEngine.ResumePendingBatchPreviewAsync(_store, _games, _activeProviders);
        if (resumed is null)
        {
            _statusText.Text = "No pending batch games to resume.";
            await RefreshCheckpointAsync();
            return;
        }
        _activePreview = resumed;
        RenderActivePreview();
        await RefreshCheckpointAsync();
    }

    internal async Task SearchSelectedGameAsync()
    {
        var idx = _gameCombo.SelectedIndex;
        if (idx < 0 || idx >= _games.Count) return;
        var game = _games[idx];
        var query = string.IsNullOrWhiteSpace(_searchQueryBox.Text) ? game.Title : _searchQueryBox.Text.Trim();
        var found = new List<(IGameMetadataProvider, MetadataCandidate)>();
        foreach (var provider in _activeProviders)
        {
            try
            {
                var results = await provider.SearchAsync(new MetadataSearchQuery(query, game.Platform));
                foreach (var c in results.Take(6)) found.Add((provider, c));
            }
            catch (MetadataProviderException) { }
        }
        _searchCandidates = found;
        _candidateList.ItemsSource = found.Select(pair =>
            $"[{pair.Item1.Name}] {pair.Item2.Title}{(pair.Item2.ReleaseDate is { } d ? $" ({d.Year})" : "")} · ID {pair.Item2.ExternalId}").ToArray();
        if (found.Count > 0) _candidateList.SelectedIndex = 0;
        _statusText.Text = found.Count == 0 ? "No candidates found across configured providers." : $"Found {found.Count} candidates.";
    }

    internal async Task PreviewSelectedCandidateAsync()
    {
        var gIdx = _gameCombo.SelectedIndex;
        var cIdx = _candidateList.SelectedIndex;
        if (gIdx < 0 || gIdx >= _games.Count || cIdx < 0 || cIdx >= _searchCandidates.Count) return;
        var game = _games[gIdx];
        var (provider, candidate) = _searchCandidates[cIdx];
        var detailed = await provider.GetDetailsAsync(candidate.ExternalId);
        var fields = Enum.GetValues<GameMetadataField>().Where(f => f != GameMetadataField.UserRating).ToHashSet();
        var imageStore = GetOrCreateImageStore(out var owned);
        try
        {
            var engine = new CrossPlatformMetadataBatchEngine(_store, _activeProviders, imageStore);
            _activePreview = await engine.CreateSingleCandidatePreviewAsync(game, provider, detailed, fields, overwriteManual: false);
        }
        finally { owned?.Dispose(); }
        RenderActivePreview();
    }

    internal async Task<MetadataApplyReport?> ApplyActivePreviewAsync()
    {
        if (_activePreview is not { } preview) return null;
        var imageStore = GetOrCreateImageStore(out var owned);
        MetadataApplyReport report;
        try
        {
            report = await CrossPlatformMetadataBatchEngine.ApplyPreviewAsync(_store, preview, imageStore);
        }
        finally { owned?.Dispose(); }

        var undoId = preview.Items.FirstOrDefault(i => !string.IsNullOrEmpty(i.UndoBatchId))?.UndoBatchId;
        if (report.Applied > 0)
        {
            AppliedChanges = true;
            if (undoId is not null)
            {
                _lastAppliedBatch = (undoId, preview.LibraryIdentity);
                _undoBatchBtn.IsEnabled = true;
            }
        }
        _activePreview = null;
        _applyPreviewBtn.IsEnabled = false;
        var unchanged = report.Items.Count(i => i.State == MetadataApplyState.Unchanged);
        _statusText.Text = $"Applied {report.Applied}, unchanged {unchanged}, conflicts {report.Conflicts}.";
        await InspectSelectedGameAsync();
        return report;
    }

    internal async Task<MetadataApplyReport?> UndoLastBatchAsync()
    {
        if (_lastAppliedBatch is not { } last) return null;
        var report = await CrossPlatformMetadataBatchEngine.UndoBatchAsync(_store, last.BatchId, last.LibraryIdentity);
        _lastAppliedBatch = null;
        _undoBatchBtn.IsEnabled = false;
        var unchanged = report.Items.Count(i => i.State == MetadataApplyState.Unchanged);
        _statusText.Text = $"Undone batch: restored {report.Applied}, unchanged {unchanged}.";
        await InspectSelectedGameAsync();
        return report;
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up:
                if (_orderList.ItemCount > 0) _orderList.SelectedIndex = Math.Max(0, _orderList.SelectedIndex - 1);
                break;
            case GamepadNavigationAction.Down:
                if (_orderList.ItemCount > 0) _orderList.SelectedIndex = Math.Min(_orderList.ItemCount - 1, _orderList.SelectedIndex + 1);
                break;
            case GamepadNavigationAction.Left: MoveSelected(-1); break;
            case GamepadNavigationAction.Right: MoveSelected(1); break;
            case GamepadNavigationAction.Play: _ = SaveCurrentSlotAsync(false); break;
            case GamepadNavigationAction.NextTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex + 1) % _tabs.ItemCount;
                break;
            case GamepadNavigationAction.PrevTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex - 1 + _tabs.ItemCount) % _tabs.ItemCount;
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private CoreMetadataImageStore? GetOrCreateImageStore(out CoreMetadataImageStore? owned)
    {
        if (_sharedImageStore is not null)
        {
            owned = null;
            return _sharedImageStore;
        }
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath));
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            owned = null;
            return null;
        }
        owned = new CoreMetadataImageStore(dataRoot);
        return owned;
    }

    private static HashSet<string> AllFieldAndImageSlots() =>
        Enum.GetValues<GameMetadataField>()
            .Where(f => f != GameMetadataField.UserRating)
            .Select(f => f.ToString())
            .Concat(Enum.GetValues<MetadataImageRole>().Select(r => r.ToString()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string ProviderEnabledKey(string provider) =>
        $"metadata.provider.{provider.ToLowerInvariant()}.enabled";

    private void DisposeOwnedProviders()
    {
        foreach (var d in _ownedDisposables)
        {
            try { d.Dispose(); } catch { }
        }
        _ownedDisposables.Clear();
    }

    private async Task InspectSelectedGameAsync()
    {
        var idx = _gameCombo.SelectedIndex;
        if (idx < 0 || idx >= _games.Count || _activePreview is not null) return;
        var game = _games[idx];
        var snap = await _store.GetMetadataSnapshotAsync(game.Id);
        var rows = new List<string>();
        foreach (var (field, val) in snap.Fields.Where(kv => !string.IsNullOrWhiteSpace(kv.Value.Value)))
        {
            var tag = val.IsManualOverride ? "manual" : val.PinnedProvider is { } p ? $"pinned: {p}" : val.SourceLabel;
            rows.Add($"{field}: {val.Value}  [{tag}]");
        }
        foreach (var (role, media) in snap.Images)
        {
            rows.Add($"Image/{role}: {Path.GetFileName(media.LocalPath)}  [{media.SourceLabel}]");
        }
        _previewList.ItemsSource = rows.Count > 0 ? rows : ["No saved metadata fields yet."];
    }

    private void RenderActivePreview()
    {
        if (_activePreview is null) { _applyPreviewBtn.IsEnabled = false; return; }
        var rows = new List<string>();
        foreach (var item in _activePreview.Items)
        {
            foreach (var diff in item.Fields)
                rows.Add($"{item.GameTitle} · {diff.SummaryText}");
            foreach (var img in item.Images)
                rows.Add($"{item.GameTitle} · {img.SummaryText}");
            if (!string.IsNullOrWhiteSpace(item.ReviewNote))
                rows.Add($"{item.GameTitle} · {item.ReviewNote}");
        }
        _previewList.ItemsSource = rows.Count > 0 ? rows : ["No changes proposed."];
        var changedCount = _activePreview.ChangedGameCount;
        _applyPreviewBtn.IsEnabled = changedCount > 0;
        _statusText.Text = $"Preview ready: {changedCount} games with changes.";
    }

    private void ReloadCurrentSlotOrder()
    {
        if (_slotCombo.SelectedItem is not string slot) return;
        var emulated = _contextCombo.SelectedIndex == 1;
        var defaults = emulated ? DefaultEmulationProviders : DefaultPcProviders;
        _currentOrder = _rules.GetOrder(emulated, slot).Concat(defaults).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _orderList.ItemsSource = _currentOrder.ToArray();
        if (_currentOrder.Count > 0) _orderList.SelectedIndex = 0;
    }

    private async Task RefreshCheckpointAsync()
    {
        var cp = await MetadataBatchCheckpointService.LoadAsync(_store);
        if (cp is null)
        {
            _checkpointText.Text = "No pending interrupted metadata batches.";
            _clearCheckpointBtn.IsVisible = false;
            _resumeBatchBtn.IsVisible = false;
        }
        else
        {
            _checkpointText.Text = $"Pending batch {cp.BatchId[..Math.Min(6, cp.BatchId.Length)]}: {cp.RemainingGameIds.Length} of {cp.TotalCount} games remaining.";
            _clearCheckpointBtn.IsVisible = true;
            _resumeBatchBtn.IsVisible = true;
        }
    }

    private static Border SectionCard(IBrush bg, IBrush border, string title, Control content) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14),
        Child = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14 },
                content
            }
        }
    };

    private static ListBox StyledList(IBrush bg, IBrush border) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8)
    };
}
