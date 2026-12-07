using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Full cross-platform Avalonia Metadata Manager for Linux:
/// 1) Per-field metadata source priorities (PC and Emulation presets),
/// 2) Interactive batch preview, apply, resume pending batch, and transactional batch undo,
/// 3) Per-game provenance inspection and provider candidate search/apply.
/// </summary>
internal sealed class MetadataSourcesWindow : Window
{
    private static readonly string[] DefaultPcProviders = ["Steam", "Epic", "IGDB", "ScreenScraper", "TheGamesDB"];
    private static readonly string[] DefaultEmulationProviders = ["ScreenScraper", "TheGamesDB", "IGDB", "Steam", "Epic"];

    private readonly LibraryStore _store;
    private readonly IReadOnlyList<IGameMetadataProvider> _providers;
    private readonly TabControl _tabs;

    // Tab 1: Source priorities
    private readonly ComboBox _contextCombo;
    private readonly ComboBox _slotCombo;
    private readonly ListBox _orderList;
    private readonly TextBlock _checkpointText;
    private readonly Button _clearCheckpointBtn;

    // Tab 2: Batch apply / resume / undo & per-game search
    private readonly ComboBox _gameCombo;
    private readonly TextBox _searchQueryBox;
    private readonly ListBox _candidateList;
    private readonly ListBox _previewList;
    private readonly Button _applyPreviewBtn;
    private readonly Button _undoBatchBtn;
    private readonly Button _resumeBatchBtn;
    private readonly TextBlock _statusText;

    private MetadataSourceRules _rules = MetadataSourceRules.Empty();
    private List<string> _currentOrder = [];
    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<(IGameMetadataProvider Provider, MetadataCandidate Candidate)> _searchCandidates = [];
    private MetadataBatchPreview? _activePreview;
    private (string BatchId, string LibraryIdentity)? _lastAppliedBatch;

    public MetadataSourceRules CurrentRules => _rules;
    public int PreviewRowCount => _previewList.ItemCount;
    public bool CanUndoLastBatch => _lastAppliedBatch is not null;

    public MetadataSourcesWindow(
        LibraryStore store,
        ResolvedAppearancePalette? palette = null,
        IReadOnlyList<IGameMetadataProvider>? providersOverride = null)
    {
        _store = store;
        _providers = providersOverride ?? [];
        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = "Metadata sources & batch manager";
        Width = 820;
        Height = 600;
        MinWidth = 640;
        MinHeight = 480;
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
            Text = "Metadata sources, batch preview & undo",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });

        // ---- Tab 1 controls ----
        _contextCombo = new ComboBox { Width = 170, ItemsSource = new[] { "PC", "Emulation" }, SelectedIndex = 0 };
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

        // ---- Tab 2 controls ----
        _gameCombo = new ComboBox { Width = 260 };
        _gameCombo.SelectionChanged += async (_, _) => await InspectSelectedGameAsync();
        _searchQueryBox = new TextBox { Width = 220, PlaceholderText = "Search metadata title" };
        _candidateList = StyledList(surfaceBrush, lineBrush);
        _previewList = StyledList(surfaceBrush, lineBrush);
        _applyPreviewBtn = new Button { Content = "Apply preview", Classes = { "accent" }, IsEnabled = false };
        _applyPreviewBtn.Click += async (_, _) => await ApplyActivePreviewAsync();
        _undoBatchBtn = new Button { Content = "Undo last batch", IsEnabled = false };
        _undoBatchBtn.Click += async (_, _) => await UndoLastBatchAsync();
        _resumeBatchBtn = new Button { Content = "Resume pending batch", IsVisible = false };
        _resumeBatchBtn.Click += async (_, _) => await ResumePendingBatchAsync();

        _tabs = new TabControl();
        _tabs.Items.Add(BuildPrioritiesTab());
        _tabs.Items.Add(BuildBatchAndSearchTab(mutedBrush));
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _statusText = new TextBlock { Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var closeBtn = new Button { Content = "Close", IsCancel = true, MinWidth = 100 };
        closeBtn.Click += (_, _) => Close();
        footer.Children.Add(_statusText);
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await LoadAsync();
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

        return new TabItem { Header = "Source priorities", Content = grid };
    }

    private TabItem BuildBatchAndSearchTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };

        var batchBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var fillEmptyBtn = new Button { Content = "Preview batch (fill empty)" };
        fillEmptyBtn.Click += async (_, _) => await PrepareBatchPreviewAsync(fillOnly: true);
        var refreshAllBtn = new Button { Content = "Preview batch (update all)" };
        refreshAllBtn.Click += async (_, _) => await PrepareBatchPreviewAsync(fillOnly: false);
        batchBar.Children.Add(fillEmptyBtn);
        batchBar.Children.Add(refreshAllBtn);
        batchBar.Children.Add(_resumeBatchBtn);
        batchBar.Children.Add(_applyPreviewBtn);
        batchBar.Children.Add(_undoBatchBtn);
        grid.Children.Add(batchBar);

        var searchBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        searchBar.Children.Add(_gameCombo);
        searchBar.Children.Add(_searchQueryBox);
        var searchBtn = new Button { Content = "Search providers" };
        searchBtn.Click += async (_, _) => await SearchSelectedGameAsync();
        var useCandidateBtn = new Button { Content = "Preview selected candidate" };
        useCandidateBtn.Click += async (_, _) => await PreviewSelectedCandidateAsync();
        searchBar.Children.Add(searchBtn);
        searchBar.Children.Add(useCandidateBtn);
        Grid.SetRow(searchBar, 1);
        grid.Children.Add(searchBar);

        Grid.SetRow(_candidateList, 2);
        grid.Children.Add(_candidateList);

        var previewLabel = new TextBlock { Text = "Preview & provenance (before → after)", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = muted };
        Grid.SetRow(previewLabel, 3);
        grid.Children.Add(previewLabel);

        Grid.SetRow(_previewList, 4);
        grid.Children.Add(_previewList);

        return new TabItem { Header = "Batch & Search", Content = grid };
    }

    internal async Task LoadAsync()
    {
        _rules = await _store.GetMetadataSourceRulesAsync();
        ReloadCurrentSlotOrder();
        _games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        _gameCombo.ItemsSource = _games.Select(g => g.Title).ToArray();
        if (_games.Count > 0) _gameCombo.SelectedIndex = 0;
        await RefreshCheckpointAsync();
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
        var slots = Enum.GetValues<GameMetadataField>()
            .Where(f => f != GameMetadataField.UserRating)
            .Select(f => f.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _activePreview = await CrossPlatformMetadataBatchEngine.CreateSourceBatchPreviewAsync(
            _store, _games, _providers, slots, fillOnly);
        RenderActivePreview();
        await RefreshCheckpointAsync();
    }

    internal async Task ResumePendingBatchAsync()
    {
        var resumed = await CrossPlatformMetadataBatchEngine.ResumePendingBatchPreviewAsync(_store, _games, _providers);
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
        foreach (var provider in _providers)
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
        _activePreview = await CrossPlatformMetadataBatchEngine.CreateSingleCandidatePreviewAsync(
            _store, game, provider, detailed, fields, overwriteManual: false);
        RenderActivePreview();
    }

    internal async Task<MetadataApplyReport?> ApplyActivePreviewAsync()
    {
        if (_activePreview is not { } preview) return null;
        var report = await CrossPlatformMetadataBatchEngine.ApplyPreviewAsync(_store, preview);
        var undoId = preview.Items.FirstOrDefault(i => !string.IsNullOrEmpty(i.UndoBatchId))?.UndoBatchId;
        if (report.Applied > 0 && undoId is not null)
        {
            _lastAppliedBatch = (undoId, preview.LibraryIdentity);
            _undoBatchBtn.IsEnabled = true;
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
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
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

    private static ListBox StyledList(IBrush bg, IBrush border) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8)
    };
}
