using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record LinuxConnectionsCallbacks(
    Func<Task>? RefreshSteamAsync = null,
    Func<Task>? OpenEpicAsync = null,
    Func<string, Task>? OpenStoreAsync = null,
    Func<Task>? OpenExternalImportAsync = null,
    Func<Task>? OnLibraryChangedAsync = null);

/// <summary>
/// Unified 11-card Connections hub for Linux (Avalonia), matching the agreed 1.0.0 structure:
/// 10 platforms in canonical order (Steam, Epic, GOG, Amazon, Battle.net, Xbox, EA, Ubisoft, Rockstar, itch.io)
/// plus Emulation Achievements (RetroAchievements) in its own section.
/// Supports full keyboard/gamepad navigation, honest Linux capability labels, real itch.io local/API sync,
/// and real RetroAchievements connection, Softcore/Hardcore preference, and ROM hash indexing.
/// </summary>
internal sealed class ConnectionsWindow : Window
{
    private readonly LibraryStore _store;
    private readonly ISecretProtector? _secrets;
    private readonly LinuxConnectionsCallbacks _callbacks;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string? _itchHomeOverride;
    private readonly ResolvedAppearancePalette _palette;

    private readonly StackPanel _platformsHost = new() { Spacing = 10 };
    private readonly StackPanel _raHost = new() { Spacing = 10 };
    private readonly TextBlock _statusText;
    private readonly List<Control> _gamepadStops = [];

    private TextBox? _itchKeyBox;
    private TextBox? _raUserBox;
    private TextBox? _raKeyBox;
    private ComboBox? _raModeBox;

    private string[] _renderedPlatformOrder = [];
    private bool _hasRetroAchievementsCard;
    private bool _busy;

    public IReadOnlyList<string> PlatformCardOrder => _renderedPlatformOrder;
    public bool HasRetroAchievementsCard => _hasRetroAchievementsCard;
    public int TotalCardCount => _renderedPlatformOrder.Length + (_hasRetroAchievementsCard ? 1 : 0);

    public ConnectionsWindow(
        LibraryStore store,
        ISecretProtector? secrets,
        LinuxConnectionsCallbacks? callbacks = null,
        ResolvedAppearancePalette? palette = null,
        HttpClient? httpClientOverride = null,
        string? itchHomeOverride = null)
    {
        _store = store;
        _secrets = secrets;
        _callbacks = callbacks ?? new LinuxConnectionsCallbacks();
        _ownsHttp = httpClientOverride is null;
        _http = httpClientOverride ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _itchHomeOverride = itchHomeOverride;
        _palette = palette ?? AvaloniaAppearanceService.Current;

        Title = Loc.T("UiConnections", "Connections");
        Width = 920;
        Height = 680;
        MinWidth = 680;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12
        };

        var header = new DockPanel();
        var refreshBtn = new Button { Content = Loc.T("UiRefresh", "Refresh") };
        refreshBtn.Click += async (_, _) => await RefreshAsync();
        DockPanel.SetDock(refreshBtn, Dock.Right);
        header.Children.Add(refreshBtn);

        var titleStack = new StackPanel { Spacing = 2 };
        titleStack.Children.Add(new TextBlock
        {
            Text = Loc.T("UiConnections", "Connections"),
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = Loc.T("UiConnectionsSubtitle", "Manage connected storefronts, local Linux launchers, itch.io, and RetroAchievements."),
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(titleStack);
        root.Children.Add(header);

        var scrollBody = new StackPanel { Spacing = 14 };
        scrollBody.Children.Add(new TextBlock
        {
            Text = "Platforms (10)",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = mutedBrush
        });
        scrollBody.Children.Add(_platformsHost);

        scrollBody.Children.Add(new TextBlock
        {
            Text = "Emulation achievements",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = mutedBrush,
            Margin = new Thickness(0, 8, 0, 0)
        });
        scrollBody.Children.Add(_raHost);

        var scroll = new ScrollViewer { Content = scrollBody };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = new DockPanel();
        var closeBtn = new Button { Content = "Close" };
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);

        _statusText = new TextBlock
        {
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        footer.Children.Add(_statusText);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await RefreshAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_itchKeyBox is not null) _itchKeyBox.Text = "";
        if (_raKeyBox is not null) _raKeyBox.Text = "";
        if (_ownsHttp) _http.Dispose();
        base.OnClosed(e);
    }

    internal async Task RefreshAsync()
    {
        var copyCounts = await _store.GetProviderCopyHealthCountsAsync();
        var attempts = await _store.GetLatestProviderSyncAttemptsAsync();
        var epicSession = await _store.GetEpicSessionAsync();
        var itchHasKey = _secrets is not null && await CreateItchClient().HasSavedKeyAsync();
        var raAccount = _secrets is not null ? await CreateRetroAchievementsService().GetSavedAccountAsync() : null;
        var raMode = _secrets is not null ? await CreateRetroAchievementsService().GetPreferredModeAsync() : AchievementMode.Softcore;

        _platformsHost.Children.Clear();
        _raHost.Children.Clear();
        _gamepadStops.Clear();

        var orderedIds = new List<string>(10);
        foreach (var provider in ConnectionProviderRegistry.All.Where(p => !p.Id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)))
        {
            orderedIds.Add(provider.Id);
            var library = await _store.GetAccountLibrarySummaryAsync(provider.Id);
            var counts = copyCounts.TryGetValue(provider.Id, out var c)
                ? c
                : new ProviderCopyCounts(0, library.ImportedGameCount, 0);
            attempts.TryGetValue(provider.Id, out var attempt);

            var (accountAvailable, connected, capabilityNote) = EvaluateLinuxCapability(
                provider.Id, library, epicSession is not null, itchHasKey);

            var health = ConnectionHealthSnapshotBuilder.Build(
                provider.Id,
                accountLibraryAvailable: accountAvailable,
                connected: connected,
                needsReconnect: false,
                isSyncing: false,
                library: library,
                counts: counts,
                lastAttempt: attempt);

            _platformsHost.Children.Add(BuildPlatformCard(provider, health, capabilityNote, connected));
        }

        _renderedPlatformOrder = orderedIds.ToArray();
        _raHost.Children.Add(BuildRetroAchievementsCard(raAccount, raMode));
        _hasRetroAchievementsCard = true;
    }

    internal async Task<AccountLibraryReport> ConnectItchAsync(string apiKey)
    {
        if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
        var report = await CreateItchClient().ConnectAndSyncAsync(apiKey);
        _statusText.Text = $"itch.io synced: {report.Total} games ({report.Added} new).";
        await RefreshAsync();
        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        return report;
    }

    internal async Task<InstalledImportReport> ScanLocalItchAsync()
    {
        var found = LinuxItchInstalledScanner.Scan(_itchHomeOverride);
        if (found.Count == 0)
        {
            _statusText.Text = "No local itch.io games found in butler.db.";
            return new InstalledImportReport(0, 0, 0, 0);
        }
        var report = await _store.UpsertInstalledGamesAsync(found);
        _statusText.Text = $"itch.io local scan: {report.AddedGames} added, {report.LinkedCopies} linked, {report.UpdatedCopies} updated.";
        await RefreshAsync();
        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        return report;
    }

    internal async Task DisconnectItchAsync()
    {
        if (_secrets is null) return;
        await CreateItchClient().DisconnectAsync();
        _statusText.Text = "itch.io account disconnected (installed games and history kept).";
        await RefreshAsync();
        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
    }

    internal async Task<AchievementAccount> ConnectRetroAchievementsAsync(string userName, string apiKey)
    {
        if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
        var account = await CreateRetroAchievementsService().ConnectAsync(userName, apiKey);
        _statusText.Text = $"RetroAchievements connected as {account.DisplayName}.";
        await RefreshAsync();
        return account;
    }

    internal async Task SetRetroAchievementsModeAsync(string mode)
    {
        if (_secrets is null) return;
        await CreateRetroAchievementsService().SetPreferredModeAsync(mode);
        _statusText.Text = $"RetroAchievements mode set to {mode}.";
        await RefreshAsync();
    }

    internal async Task<RetroAchievementsSyncSummary> SyncRetroAchievementsAsync(IReadOnlyCollection<int>? consoleIds = null)
    {
        if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
        var summary = await CreateRetroAchievementsService().SyncSummaryAndHashIndexAsync(consoleIds);
        _statusText.Text = $"RetroAchievements synced ({summary.Mode}): {summary.RecentGamesCount} recent games, {summary.IndexedHashesCount} ROM hashes indexed.";
        await RefreshAsync();
        return summary;
    }

    internal async Task DisconnectRetroAchievementsAsync()
    {
        if (_secrets is null) return;
        await CreateRetroAchievementsService().DisconnectAsync();
        _statusText.Text = "RetroAchievements disconnected.";
        await RefreshAsync();
    }

    internal async Task<int> RetireProviderImportsAsync(string provider)
    {
        var retired = await _store.RetireImportedProviderCopiesAsync(provider);
        _statusText.Text = $"Removed {retired} imported {provider} entries (history and local files preserved).";
        await RefreshAsync();
        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        return retired;
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var visible = _gamepadStops.Where(c => c.IsEnabled && c.IsEffectivelyVisible).ToArray();
        if (visible.Length == 0) return;
        var idx = Array.FindIndex(visible, c => c.IsKeyboardFocusWithin);
        switch (action)
        {
            case GamepadNavigationAction.Up or GamepadNavigationAction.Left:
                visible[Math.Clamp((idx < 0 ? 1 : idx) - 1, 0, visible.Length - 1)].Focus();
                break;
            case GamepadNavigationAction.Down or GamepadNavigationAction.Right:
                visible[Math.Clamp(idx + 1, 0, visible.Length - 1)].Focus();
                break;
            case GamepadNavigationAction.Play when idx >= 0 && visible[idx] is Button b:
                b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private Border BuildPlatformCard(
        ConnectionProviderDefinition provider,
        ConnectionHealthSnapshot health,
        string capabilityNote,
        bool connected)
    {
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");

        var card = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12)
        };

        var stack = new StackPanel { Spacing = 8 };
        var top = new DockPanel();
        var badge = new TextBlock
        {
            Text = FormatHealthState(health.HealthState),
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(badge, Dock.Right);
        top.Children.Add(badge);

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(StorefrontIconView.Create(provider.Id, 22, textBrush));
        titleRow.Children.Add(new TextBlock
        {
            Text = provider.Name,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        top.Children.Add(titleRow);
        stack.Children.Add(top);

        var summaryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(health.AccountLabel)) summaryParts.Add($"Account: {health.AccountLabel}");
        summaryParts.Add($"{health.InstalledCount} installed · {health.AccountLibraryCount} in library");
        if (health.LastValidSyncAtUtc is { } synced)
            summaryParts.Add($"Last sync {synced.ToLocalTime():g}");

        stack.Children.Add(new TextBlock
        {
            Text = string.Join("  ·  ", summaryParts),
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock
        {
            Text = capabilityNote,
            Foreground = mutedBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        switch (provider.Id)
        {
            case "Steam":
                actions.Children.Add(TrackButton("Sign in with Steam (OpenID)", async () =>
                {
                    if (!OperatingSystem.IsLinux()) return;
                    _statusText.Text = "Opening Steam OpenID sign-in in system browser (127.0.0.1 loopback)…";
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var steamId = await new LinuxLoopbackOAuthListener().AuthenticateSteamOpenIdAsync(cts.Token);
                    if (string.IsNullOrWhiteSpace(steamId))
                    {
                        _statusText.Text = "Steam OpenID sign-in was cancelled or timed out.";
                        return;
                    }
                    await _store.SetPreferenceAsync("steam.openid.id", steamId, CancellationToken.None);
                    _statusText.Text = $"Connected Steam OpenID account {steamId}.";
                    await RefreshAsync();
                }, accent: true));
                actions.Children.Add(TrackButton("Scan local Steam", async () =>
                {
                    if (_callbacks.RefreshSteamAsync is not null) await _callbacks.RefreshSteamAsync();
                    _statusText.Text = "Refreshed local Linux Steam library.";
                    await RefreshAsync();
                }));
                break;

            case "Epic":
                actions.Children.Add(TrackButton(connected ? "Manage Epic" : "Connect Epic", async () =>
                {
                    if (_callbacks.OpenEpicAsync is not null) await _callbacks.OpenEpicAsync();
                    await RefreshAsync();
                }, accent: true));
                break;

            case "GOG" or "Amazon":
                actions.Children.Add(TrackButton(connected ? $"Manage {provider.Name}" : $"Connect {provider.Name}", async () =>
                {
                    if (_callbacks.OpenStoreAsync is not null) await _callbacks.OpenStoreAsync(provider.Id);
                    await RefreshAsync();
                }, accent: true));
                break;

            case "Itch":
                var itchKey = new TextBox
                {
                    PlaceholderText = "itch.io API key (from itch.io/user/settings/api-keys)",
                    PasswordChar = '•',
                    MinWidth = 260
                };
                _itchKeyBox = itchKey;
                stack.Children.Add(itchKey);
                actions.Children.Add(TrackButton("Connect & sync", async () =>
                {
                    var key = itchKey.Text ?? "";
                    itchKey.Text = "";
                    await ConnectItchAsync(key);
                }, accent: true));
                if (connected)
                {
                    actions.Children.Add(TrackButton("Sync saved", async () =>
                    {
                        var report = await CreateItchClient().SyncSavedAsync();
                        _statusText.Text = $"itch.io synced: {report.Total} games ({report.Added} new).";
                        await RefreshAsync();
                    }));
                    actions.Children.Add(TrackButton("Disconnect", DisconnectItchAsync));
                }
                actions.Children.Add(TrackButton("Detect local (butler.db)", async () => { await ScanLocalItchAsync(); }));
                break;

            case "BattleNet" or "EA" or "Ubisoft" or "Rockstar":
                actions.Children.Add(TrackButton("Scan Wine/Proton prefixes", async () =>
                {
                    if (!OperatingSystem.IsLinux()) return;
                    var paths = XdgPlatformPaths.Resolve();
                    var prefixes = LinuxWineStoreScanner.DiscoverAllKnownPrefixes(paths);
                    var found = LinuxWineStoreScanner.DiscoverInPrefixes(prefixes)
                        .Where(g => g.Store.Equals(provider.Name, StringComparison.OrdinalIgnoreCase)
                            || g.Store.Equals(provider.Id, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (found.Length == 0)
                    {
                        _statusText.Text = $"No {provider.Name} installs found across {prefixes.Count} scanned Proton/Wine prefixes.";
                    }
                    else
                    {
                        var summary = await LinuxExternalLauncherDiscovery.ImportAsync(_store, found);
                        _statusText.Text = $"Imported {summary.Imported} {provider.Name} game(s) from prefixes ({summary.Skipped} skipped).";
                    }
                    await RefreshAsync();
                }, accent: true));
                actions.Children.Add(TrackButton("Detect via Lutris / Heroic", async () =>
                {
                    if (_callbacks.OpenExternalImportAsync is not null) await _callbacks.OpenExternalImportAsync();
                    await RefreshAsync();
                }));
                break;

            case "Xbox":
                actions.Children.Add(TrackButton("Open Xbox Cloud Gaming", async () =>
                {
                    if (!OperatingSystem.IsLinux() || !await XdgPortalClient.TryOpenUriAsync("https://www.xbox.com/play"))
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.xbox.com/play") { UseShellExecute = true }); }
                        catch { }
                    }
                    _statusText.Text = "Opened Xbox Cloud Gaming in your browser.";
                }));
                break;
        }

        if (health.AccountLibraryCount > 0 && provider.Id != "Steam")
        {
            actions.Children.Add(TrackButton("Remove imported", async () =>
            {
                await RetireProviderImportsAsync(provider.Id);
            }));
        }

        if (actions.Children.Count > 0) stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private Border BuildRetroAchievementsCard(AchievementAccount? account, string mode)
    {
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");

        var card = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12)
        };

        var stack = new StackPanel { Spacing = 8 };
        var top = new DockPanel();
        var badge = new TextBlock
        {
            Text = account is not null ? $"Connected ({mode})" : "Not connected",
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(badge, Dock.Right);
        top.Children.Add(badge);
        var raTitleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        raTitleRow.Children.Add(StorefrontIconView.Create("RetroAchievements", 22, textBrush));
        raTitleRow.Children.Add(new TextBlock
        {
            Text = ConnectionProviderRegistry.RetroAchievements.Name,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        top.Children.Add(raTitleRow);
        stack.Children.Add(top);

        stack.Children.Add(new TextBlock
        {
            Text = account is not null
                ? $"Account: {account.DisplayName} · Single LaunchLess platinum per main official set (Softcore/Hardcore tracked separately)."
                : "Connect your RetroAchievements username and Web API key to track emulated achievements and ROM hash indexes on Linux.",
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var inputs = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        _raUserBox = new TextBox
        {
            PlaceholderText = "RetroAchievements username",
            Text = account?.DisplayName ?? "",
            MinWidth = 190
        };
        _raKeyBox = new TextBox
        {
            PlaceholderText = "Web API key",
            PasswordChar = '•',
            MinWidth = 220
        };
        _raModeBox = new ComboBox
        {
            ItemsSource = new[] { AchievementMode.Softcore, AchievementMode.Hardcore },
            SelectedItem = mode,
            MinWidth = 120
        };
        _raModeBox.SelectionChanged += async (_, _) =>
        {
            if (_raModeBox.SelectedItem is string selected && !_busy)
                await RunSafeAsync(() => SetRetroAchievementsModeAsync(selected));
        };
        inputs.Children.Add(_raUserBox);
        inputs.Children.Add(_raKeyBox);
        inputs.Children.Add(_raModeBox);
        stack.Children.Add(inputs);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        actions.Children.Add(TrackButton(account is not null ? "Update connection" : "Connect", async () =>
        {
            var user = _raUserBox.Text ?? "";
            var key = _raKeyBox.Text ?? "";
            _raKeyBox.Text = "";
            await ConnectRetroAchievementsAsync(user, key);
        }, accent: true));

        if (account is not null)
        {
            actions.Children.Add(TrackButton("Sync activity & ROM hashes", async () =>
            {
                var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
                var consoles = games
                    .Where(g => g.Copies.Any(c => !c.IsRetired && c.Store == "Emulador"))
                    .Select(g => EmulationSystemCatalog.FindByKey(g.Platform)?.RaConsoleId ?? 0)
                    .Where(id => id > 0)
                    .Distinct()
                    .ToArray();
                await SyncRetroAchievementsAsync(consoles);
            }));
            actions.Children.Add(TrackButton("Disconnect", DisconnectRetroAchievementsAsync));
        }

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private Button TrackButton(string label, Func<Task> action, bool accent = false)
    {
        var btn = new Button { Content = label };
        if (accent) btn.Classes.Add("accent");
        btn.Click += async (_, _) => await RunSafeAsync(action);
        _gamepadStops.Add(btn);
        return btn;
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        try { await action(); }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Linux connections", error.Message);
            _statusText.Text = error.Message;
        }
        finally { _busy = false; }
    }

    private CrossPlatformItchClient CreateItchClient() => new(_http, _store, _secrets!);
    private CrossPlatformRetroAchievementsService CreateRetroAchievementsService() => new(_http, _store, _secrets!);

    private static (bool AccountAvailable, bool Connected, string Note) EvaluateLinuxCapability(
        string providerId,
        AccountLibrarySummary library,
        bool hasEpicSession,
        bool hasItchKey) => providerId switch
    {
        "Steam" => (true, library.IsActive, "Local Linux Steam detection (native, Flatpak, Snap) + Steam OpenID loopback sign-in."),
        "Epic" => (true, hasEpicSession, "Account sync and Legendary download/launch integration on Linux."),
        "GOG" => (true, library.IsActive, "Account sync and Gogdl download/launch integration on Linux."),
        "Amazon" => (true, library.IsActive, "Account sync and Nile download/launch integration on Linux."),
        "Itch" => (true, hasItchKey && library.IsActive, "Linux local butler.db detection + official itch.io API v2 account sync."),
        "BattleNet" or "EA" or "Ubisoft" or "Rockstar" => (false, false,
            "No native Linux client; scan local Wine/Proton prefixes (Steam compatdata, Bottles, Lutris, Heroic, LaunchLess)."),
        "Xbox" => (false, false,
            "Local Xbox UWP/MSIX installs are Windows-only; use Xbox Cloud Gaming in browser on Linux."),
        _ => (false, false, "Local detection only on Linux.")
    };

    private static string FormatHealthState(ConnectionHealthState state) => state switch
    {
        ConnectionHealthState.Connected => "Connected",
        ConnectionHealthState.LocalOnly => "Local only",
        ConnectionHealthState.Syncing => "Syncing",
        ConnectionHealthState.ReconnectRequired => "Reconnect required",
        ConnectionHealthState.Offline => "Offline",
        ConnectionHealthState.Partial => "Partial",
        ConnectionHealthState.RecoverableError => "Recoverable error",
        _ => "Not configured"
    };
}
