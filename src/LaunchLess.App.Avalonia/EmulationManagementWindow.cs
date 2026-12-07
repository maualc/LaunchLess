using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-platform Avalonia hub for Linux emulation parity: BIOS verification, DuckStation/RetroArch readiness,
/// layered reversible configuration (Profile -> System -> Game), retro scraping review filters,
/// emulator save states (with compatibility, shared memory-card warnings, and direct resume), and OS evidence matrix.
/// </summary>
internal sealed class EmulationManagementWindow : Window
{
    private readonly LibraryStore _store;
    private readonly TabControl _tabs;
    private readonly ListBox _biosList;
    private readonly ComboBox _layerScopeCombo;
    private readonly TextBox _layerScopeKeyBox;
    private readonly ComboBox _layerAspectCombo;
    private readonly ListBox _layerResolvedList;
    private readonly ComboBox _reviewFilterCombo;
    private readonly ListBox _reviewList;
    private readonly ListBox _statesList;
    private readonly TextBlock _sharedTargetsText;
    private readonly ListBox _matrixList;
    private readonly TextBlock _statusText;

    private IReadOnlyList<RetroScrapingReviewItem> _reviewAll = [];
    private IReadOnlyList<(EmulatorSaveStateEntry Entry, SaveStateCompatibilityReport Compat, EmulatorProfile Profile, string RomPath)> _stateRows = [];

    public int SupportMatrixCount => _matrixList.ItemCount;
    public int RetroReviewVisibleCount => _reviewList.ItemCount;
    public int SaveStateCount => _statesList.ItemCount;

    public EmulationManagementWindow(LibraryStore store, ResolvedAppearancePalette? palette = null)
    {
        _store = store;
        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = "Emulation & save states";
        Width = 860;
        Height = 600;
        MinWidth = 680;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12
        };
        root.Children.Add(new TextBlock
        {
            Text = "Emulation, BIOS, layered settings & save states",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        });

        _biosList = StyledList(surfaceBrush, lineBrush);
        _layerScopeCombo = new ComboBox { Width = 140, ItemsSource = new[] { "Profile", "System", "Game" }, SelectedIndex = 0 };
        _layerScopeKeyBox = new TextBox { Width = 180, Text = "retroarch", PlaceholderText = "retroarch / snes / game:1" };
        _layerAspectCombo = new ComboBox { Width = 130, ItemsSource = new[] { "(Inherit)", "4:3", "16:9", "core" }, SelectedIndex = 0 };
        _layerResolvedList = StyledList(surfaceBrush, lineBrush);

        _reviewFilterCombo = new ComboBox
        {
            Width = 220,
            ItemsSource = new[] { "All", "No match", "Multiple editions", "Missing media", "Pending retry" },
            SelectedIndex = 0
        };
        _reviewFilterCombo.SelectionChanged += (_, _) => ApplyRetroReviewFilter();
        _reviewList = StyledList(surfaceBrush, lineBrush);

        _statesList = StyledList(surfaceBrush, lineBrush);
        _sharedTargetsText = new TextBlock { Foreground = accentBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _matrixList = StyledList(surfaceBrush, lineBrush);

        _tabs = new TabControl();
        _tabs.Items.Add(BuildBiosAndLayersTab(mutedBrush));
        _tabs.Items.Add(BuildRetroReviewTab(mutedBrush));
        _tabs.Items.Add(BuildSaveStatesTab(mutedBrush));
        _tabs.Items.Add(BuildSupportMatrixTab(mutedBrush));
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
        PopulateSupportMatrix();
        Opened += async (_, _) => await RefreshAllAsync();
    }

    internal async Task RefreshAllAsync()
    {
        await RefreshBiosAsync();
        await RefreshLayeredConfigAsync();
        await RefreshRetroReviewAsync();
        await RefreshSaveStatesAsync();
    }

    internal void SelectReviewFilter(RetroScrapingReviewFilter filter)
    {
        _reviewFilterCombo.SelectedIndex = filter switch
        {
            RetroScrapingReviewFilter.NoMatch => 1,
            RetroScrapingReviewFilter.MultipleEditions => 2,
            RetroScrapingReviewFilter.MissingMedia => 3,
            RetroScrapingReviewFilter.PendingRetry => 4,
            _ => 0
        };
        ApplyRetroReviewFilter();
    }

    internal async Task SaveLayerAsync(EmulatorConfigLayerScope scope, string key, string? aspectRatio, bool? fullscreen)
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var updated = EmulatorLayeredConfigService.SetLayer(doc, scope, key, new EmulatorLayerValues(null, aspectRatio, fullscreen));
        await EmulatorLayeredConfigService.SaveAsync(_store, updated);
        await RefreshLayeredConfigAsync();
        _statusText.Text = $"Saved {scope} layer ({key}).";
    }

    internal async Task RevertLayerAsync(EmulatorConfigLayerScope scope, string key)
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var updated = EmulatorLayeredConfigService.RevertLayer(doc, scope, key);
        await EmulatorLayeredConfigService.SaveAsync(_store, updated);
        await RefreshLayeredConfigAsync();
        _statusText.Text = $"Reverted {scope} layer ({key}).";
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Left:
                _tabs.SelectedIndex = Math.Max(0, _tabs.SelectedIndex - 1);
                break;
            case GamepadNavigationAction.Right:
                _tabs.SelectedIndex = Math.Min(_tabs.ItemCount - 1, _tabs.SelectedIndex + 1);
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private TabItem BuildBiosAndLayersTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var topBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var checkBios = new Button { Content = "Check local BIOS (MD5)", Classes = { "accent" } };
        checkBios.Click += async (_, _) => await RefreshBiosAsync();
        topBar.Children.Add(checkBios);
        grid.Children.Add(topBar);
        Grid.SetRow(_biosList, 1);
        grid.Children.Add(_biosList);

        var layerHeader = new TextBlock { Text = "Layered config (Profile → System → Game)", FontWeight = FontWeight.SemiBold, Foreground = muted };
        Grid.SetRow(layerHeader, 2);
        grid.Children.Add(layerHeader);

        var layerBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        layerBar.Children.Add(_layerScopeCombo);
        layerBar.Children.Add(_layerScopeKeyBox);
        layerBar.Children.Add(_layerAspectCombo);
        var saveLayer = new Button { Content = "Save layer" };
        saveLayer.Click += async (_, _) =>
        {
            var scope = _layerScopeCombo.SelectedIndex switch
            {
                1 => EmulatorConfigLayerScope.System,
                2 => EmulatorConfigLayerScope.Game,
                _ => EmulatorConfigLayerScope.Profile
            };
            var aspect = _layerAspectCombo.SelectedIndex <= 0 ? null : _layerAspectCombo.SelectedItem?.ToString();
            await SaveLayerAsync(scope, _layerScopeKeyBox.Text?.Trim() ?? "", aspect, null);
        };
        var revertLayer = new Button { Content = "Revert layer" };
        revertLayer.Click += async (_, _) =>
        {
            var scope = _layerScopeCombo.SelectedIndex switch
            {
                1 => EmulatorConfigLayerScope.System,
                2 => EmulatorConfigLayerScope.Game,
                _ => EmulatorConfigLayerScope.Profile
            };
            await RevertLayerAsync(scope, _layerScopeKeyBox.Text?.Trim() ?? "");
        };
        layerBar.Children.Add(saveLayer);
        layerBar.Children.Add(revertLayer);
        Grid.SetRow(layerBar, 3);
        grid.Children.Add(layerBar);

        Grid.SetRow(_layerResolvedList, 4);
        grid.Children.Add(_layerResolvedList);
        return new TabItem { Header = "BIOS & Config", Content = grid };
    }

    private TabItem BuildRetroReviewTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new WrapPanel { ItemSpacing = 8 };
        bar.Children.Add(_reviewFilterCombo);
        var refresh = new Button { Content = "Refresh retro review" };
        refresh.Click += async (_, _) => await RefreshRetroReviewAsync();
        bar.Children.Add(refresh);
        grid.Children.Add(bar);

        var hint = new TextBlock { Text = "Inspect region, variant, disc and missing media before applying retro metadata.", Foreground = muted, FontSize = 12 };
        Grid.SetRow(hint, 1);
        grid.Children.Add(hint);

        Grid.SetRow(_reviewList, 2);
        grid.Children.Add(_reviewList);
        return new TabItem { Header = "Retro review", Content = grid };
    }

    private TabItem BuildSaveStatesTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new WrapPanel { ItemSpacing = 8 };
        var refresh = new Button { Content = "Scan save states" };
        refresh.Click += async (_, _) => await RefreshSaveStatesAsync();
        var resume = new Button { Content = "Resume from state", Classes = { "accent" } };
        resume.Click += (_, _) => ResumeSelectedState();
        bar.Children.Add(refresh);
        bar.Children.Add(resume);
        grid.Children.Add(bar);

        Grid.SetRow(_sharedTargetsText, 1);
        grid.Children.Add(_sharedTargetsText);

        Grid.SetRow(_statesList, 2);
        grid.Children.Add(_statesList);

        var hint = new TextBlock
        {
            Text = "Direct state resume is enabled only when game, emulator format, core, and RetroAchievements mode are verified compatible.",
            Foreground = muted,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(hint, 3);
        grid.Children.Add(hint);
        return new TabItem { Header = "Save states", Content = grid };
    }

    private TabItem BuildSupportMatrixTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = "Emulator support and evidence level by operating system (synthetic vs real hardware).",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(_matrixList, 1);
        grid.Children.Add(_matrixList);
        return new TabItem { Header = "Support matrix", Content = grid };
    }

    private async Task RefreshBiosAsync()
    {
        var profiles = await _store.GetEmulatorProfilesAsync();
        var verifier = new BiosVerificationService();
        var rows = new List<string>();
        foreach (var system in new[] { "ps1", "ps2", "gba", "snes" })
        {
            foreach (var entry in verifier.VerifySystem(system, profiles))
                rows.Add($"[{system.ToUpperInvariant()}] {entry.Requirement.FileName} · {entry.Status}");
        }
        foreach (var duck in profiles.Where(DuckStationAdapterService.IsDuckStationProfile))
        {
            var report = DuckStationAdapterService.InspectReadiness(duck, "");
            rows.Add($"[DuckStation] {duck.Name} · Exe={report.ExecutablePresent} · PS1 BIOS={report.HasVerifiedPs1Bios} · {report.Capabilities.InEmulatorMenuHint}");
        }
        _biosList.ItemsSource = rows;
    }

    private async Task RefreshLayeredConfigAsync()
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var resolved = EmulatorLayeredConfigService.Resolve(doc, "retroarch", "snes", "game:1");
        _layerResolvedList.ItemsSource = resolved.Settings
            .Select(s => $"{s.DisplayName}: {s.EffectiveValue ?? "(default)"} · {s.InheritanceLabel}")
            .ToArray();
    }

    private async Task RefreshRetroReviewAsync()
    {
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var links = await RetroScrapingReviewService.LoadLocalMediaLinksAsync(_store);
        var snapshots = await _store.GetMetadataSnapshotsAsync(games.Select(g => g.Id));
        var items = new List<RetroScrapingReviewItem>();
        foreach (var game in games)
        {
            var emu = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Emulador");
            if (emu is null) continue;
            var edition = RetroScrapingReviewService.ParseEditionFromFileName(emu.ExternalId);
            var snapshot = snapshots.GetValueOrDefault(game.Id);
            var missing = new List<MetadataImageRole>();
            if (string.IsNullOrWhiteSpace(game.CoverPath) && snapshot?.Images.ContainsKey(MetadataImageRole.Cover) != true)
                missing.Add(MetadataImageRole.Cover);
            var confirmed = snapshot?.Associations.FirstOrDefault();
            links.TryGetValue(emu.ExternalId, out var local);
            items.Add(new RetroScrapingReviewItem(
                game.Id, emu.ExternalId, game.Platform, edition,
                RetroArcadeRelation.Standalone, null,
                confirmed is { Key: not null } ? 1 : 0,
                confirmed?.Key, confirmed?.Value.ExternalId,
                missing, null, local,
                snapshot?.Fields.Values.Any(f => f.IsManualOverride) == true));
        }
        _reviewAll = items;
        ApplyRetroReviewFilter();
    }

    private void ApplyRetroReviewFilter()
    {
        var filter = _reviewFilterCombo.SelectedIndex switch
        {
            1 => RetroScrapingReviewFilter.NoMatch,
            2 => RetroScrapingReviewFilter.MultipleEditions,
            3 => RetroScrapingReviewFilter.MissingMedia,
            4 => RetroScrapingReviewFilter.PendingRetry,
            _ => RetroScrapingReviewFilter.All
        };
        var filtered = RetroScrapingReviewService.FilterItems(_reviewAll, filter);
        _reviewList.ItemsSource = filtered.Select(item =>
        {
            var region = string.IsNullOrEmpty(item.Edition.Region) ? "" : $" [{item.Edition.Region}]";
            var variant = string.IsNullOrEmpty(item.Edition.Variant) ? "" : $" · {item.Edition.Variant}";
            var status = item.ConfirmedProviderId ?? "No match";
            return $"{item.Edition.CleanTitle}{region}{variant} ({item.SystemKey}) · {status}";
        }).ToArray();
    }

    private async Task RefreshSaveStatesAsync()
    {
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var rows = new List<(EmulatorSaveStateEntry, SaveStateCompatibilityReport, EmulatorProfile, string)>();
        var sharedNotices = new List<string>();
        foreach (var game in games)
        {
            foreach (var copy in game.SourceCopies.Where(c => !c.IsRetired && c.Store == "Emulador"))
            {
                var (emulated, profile, _) = await _store.ResolveEmulatedCopyAsync(copy);
                if (profile is null) continue;
                var detailed = EmulatorSaveManagerService.ScanSaveStatesDetailed(profile, emulated.ExternalId);
                foreach (var shared in detailed.SharedTargets)
                    sharedNotices.Add(shared.Description);
                var cfg = EmulatorConfigSyncService.ResolveConfigFilePath(profile);
                var hc = profile.PresetKey.Equals("retroarch", StringComparison.OrdinalIgnoreCase)
                    ? RetroArchUdpClient.ReadHardcoreModeFromConfig(cfg)
                    : RetroArchHardcoreMode.Disabled;
                foreach (var state in detailed.Assigned)
                {
                    var compat = EmulatorSaveManagerService.EvaluateCompatibility(state, profile, emulated.ExternalId, hc);
                    rows.Add((state, compat, profile, emulated.ExternalId));
                }
            }
        }
        _stateRows = rows;
        _statesList.ItemsSource = rows.Select(r =>
            $"{r.Item1.FileName} · {r.Item3.Name} · {(r.Item1.SlotNumber is { } s ? $"slot {s}" : "—")} · {r.Item2.Status}").ToArray();
        if (sharedNotices.Count > 0)
        {
            _sharedTargetsText.Text = "⚠ " + string.Join(" · ", sharedNotices.Distinct());
            _sharedTargetsText.IsVisible = true;
        }
        else
        {
            _sharedTargetsText.IsVisible = false;
        }
    }

    private void ResumeSelectedState()
    {
        if (_statesList.SelectedIndex < 0 || _statesList.SelectedIndex >= _stateRows.Count) return;
        var (entry, compat, profile, romPath) = _stateRows[_statesList.SelectedIndex];
        if (!compat.CanDirectResume)
        {
            _statusText.Text = compat.Reason;
            return;
        }
        var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ResumeStates");
        var args = EmulatorSaveManagerService.BuildResumeLaunchArguments(profile, romPath, entry, tempDir);
        if (args is null)
        {
            _statusText.Text = compat.Reason;
            return;
        }
        try
        {
            var psi = new ProcessStartInfo(profile.ExecutablePath)
            {
                WorkingDirectory = Path.GetDirectoryName(profile.ExecutablePath) ?? "",
                UseShellExecute = false
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            Process.Start(psi);
            _statusText.Text = $"Resuming {entry.FileName} in {profile.Name}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _statusText.Text = error.Message;
        }
    }

    private void PopulateSupportMatrix()
    {
        _matrixList.ItemsSource = EmulationSupportMatrix.Entries
            .Select(e => $"[{e.OperatingSystem}] {e.DisplayName} ({e.EvidenceLevel}) · LiveOverlay={YesNo(e.LiveOverlayActions)} · Shaders={YesNo(e.ReversibleShaders)} · Layers={YesNo(e.LayeredConfig)} · ResumeState={YesNo(e.DirectStateResume)} · {e.Notes}")
            .ToArray();
    }

    private static string YesNo(bool value) => value ? "Yes" : "No";

    private static ListBox StyledList(IBrush bg, IBrush border) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8)
    };
}
