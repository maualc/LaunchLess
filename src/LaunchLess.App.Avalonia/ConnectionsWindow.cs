using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia;

internal sealed record LinuxConnectionsCallbacks(
    Func<Task>? RefreshSteamAsync = null,
    Func<Task>? OpenEpicAsync = null,
    Func<string, Task>? OpenStoreAsync = null,
    Func<string, Task>? DisconnectStoreAsync = null,
    Func<Task>? OpenExternalImportAsync = null,
    Func<Task>? OnLibraryChangedAsync = null);

/// <summary>
/// Unified Connections hub for Linux (Avalonia), matching full Desktop parity:
/// 10 platforms in canonical order (Steam, Epic, GOG, Amazon, Battle.net, Xbox, EA, Ubisoft, Rockstar, itch.io),
/// Emulation Achievements (RetroAchievements), and Metadata API credentials (IGDB, ScreenScraper, TheGamesDB),
/// wired to CoreSteamIntegrationService, LinuxXboxAccountClient, CefStorefrontWebCapture, and CoreSyncCoordinator.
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
    private readonly object? _coreServicesBox;

    private readonly Grid _platformsHost = new();
    private readonly List<Control> _platformCards = [];
    private int _platformColumns = 2;
    private readonly StackPanel _raHost = new() { Spacing = 10 };
    private readonly StackPanel _metadataHost = new() { Spacing = 10 };
    private readonly TextBlock _statusText;
    private readonly TextBlock _achievementSyncStatusText;

    private TextBox? _steamApiKeyBox;
    private TextBox? _steamIdBox;
    private TextBox? _itchKeyBox;
    private TextBox? _raUserBox;
    private TextBox? _raKeyBox;
    private ComboBox? _raModeBox;
    private TextBox? _igdbClientIdBox;
    private TextBox? _igdbSecretBox;
    private TextBox? _ssUserBox;
    private TextBox? _ssPassBox;
    private TextBox? _ssDevIdBox;
    private TextBox? _ssDevPassBox;
    private TextBox? _tgdbKeyBox;

    private string[] _renderedPlatformOrder = [];
    private bool _hasRetroAchievementsCard;
    private bool _busy;
    private readonly ProgressBar _progress = new() { Height = 3, IsVisible = false };
    private readonly StackPanel _feedback = new() { Spacing = 6, Margin = new Thickness(30, 8, 30, 14), IsVisible = false };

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
        : this(store, secrets, callbacks, palette, httpClientOverride, itchHomeOverride, coreServicesBox: null)
    {
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public ConnectionsWindow(
        LibraryStore store,
        ISecretProtector? secrets,
        LinuxConnectionsCallbacks? callbacks,
        ResolvedAppearancePalette? palette,
        HttpClient? httpClientOverride,
        string? itchHomeOverride,
        AvaloniaCoreServices? coreServices)
        : this(store, secrets, callbacks, palette, httpClientOverride, itchHomeOverride, (object?)coreServices)
    {
    }

    private ConnectionsWindow(
        LibraryStore store,
        ISecretProtector? secrets,
        LinuxConnectionsCallbacks? callbacks,
        ResolvedAppearancePalette? palette,
        HttpClient? httpClientOverride,
        string? itchHomeOverride,
        object? coreServicesBox)
    {
        _store = store;
        _secrets = secrets;
        _callbacks = callbacks ?? new LinuxConnectionsCallbacks();
        _ownsHttp = httpClientOverride is null;
        _http = httpClientOverride ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _itchHomeOverride = itchHomeOverride;
        _palette = palette ?? AvaloniaAppearanceService.Current;
        _coreServicesBox = coreServicesBox;

        Title = Loc.T("UiConnections", "Connections");
        Width = 980;
        Height = 740;
        MinWidth = 700;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");

        var titleStack = new StackPanel { Spacing = 5 };
        titleStack.Children.Add(new TextBlock
        {
            Text = Loc.T("UiConnections", "Connections"),
            FontSize = 30,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = Loc.T("UiConnectionsSubtitle", "Connect your libraries to collect games, hours and achievements in the local profile."),
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });

        _platformsHost.Margin = new Thickness(-7, 22, -7, 0);

        // Windows-matching bottom Achievements Sync card (DesktopConnectionsView.xaml:23-39)
        _achievementSyncStatusText = new TextBlock
        {
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            IsVisible = false
        };
        var syncAllAchBtn = new Button
        {
            Content = Loc.T("UiSyncAllAchievements", "Sync all achievements"),
            Classes = { "accent" },
            Padding = new Thickness(14, 8)
        };
        var cancelSyncBtn = new Button
        {
            Content = Loc.T("UiCancel", "Cancel"),
            Padding = new Thickness(14, 8),
            IsEnabled = false
        };
        CancellationTokenSource? syncAllCts = null;
        syncAllAchBtn.Click += async (_, _) =>
        {
            if (_busy) return;
            syncAllCts?.Dispose();
            syncAllCts = new CancellationTokenSource();
            cancelSyncBtn.IsEnabled = true;
            syncAllAchBtn.IsEnabled = false;
            try { await RunSafeAsync(() => SyncAllAchievementsAsync(syncAllCts.Token)); }
            finally
            {
                syncAllAchBtn.IsEnabled = true;
                cancelSyncBtn.IsEnabled = false;
                syncAllCts?.Dispose();
                syncAllCts = null;
            }
        };
        cancelSyncBtn.Click += (_, _) =>
        {
            try { syncAllCts?.Cancel(); } catch { }
        };

        var achievementsCard = new Border
        {
            Background = surfaceBrush,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(20),
            Margin = new Thickness(0, 22, 0, 0),
            Child = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiAchievements", "Achievements"), FontSize = 19, FontWeight = FontWeight.SemiBold, Foreground = textBrush },
                    new TextBlock
                    {
                        Text = "Synchronize achievements, friends, and libraries across all connected accounts.",
                        Foreground = mutedBrush,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 10)
                    },
                    new Border
                    {
                        Background = raisedBrush,
                        BorderBrush = lineBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(14),
                        Child = new StackPanel
                        {
                            Children =
                            {
                                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { syncAllAchBtn, cancelSyncBtn } },
                                _achievementSyncStatusText
                            }
                        }
                    }
                }
            }
        };

        var extraIntegrationsExpander = new Expander
        {
            Header = "Emulation achievements & Metadata APIs (RetroAchievements, IGDB, ScreenScraper, TheGamesDB)",
            IsExpanded = false,
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 8, 0, 0),
                Children = { _raHost, _metadataHost }
            }
        };

        var pageStack = new StackPanel
        {
            MaxWidth = 1200,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 24),
            Children =
            {
                titleStack,
                _platformsHost,
                achievementsCard,
                extraIntegrationsExpander
            }
        };

        var scroll = new ScrollViewer
        {
            Padding = new Thickness(30, 24, 30, 16),
            Content = pageStack
        };
        scroll.PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty)
            {
                var cols = scroll.Bounds.Width >= 900 ? 2 : 1;
                if (cols != _platformColumns)
                {
                    _platformColumns = cols;
                    ArrangePlatformCards();
                }
            }
        };

        _statusText = new TextBlock
        {
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        _feedback.Children.Add(_progress);
        _feedback.Children.Add(_statusText);
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Grid.SetRow(_feedback, 1);
        layout.Children.Add(scroll);
        layout.Children.Add(_feedback);
        Content = layout;
        Opened += async (_, _) => await RefreshAsync();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && EmbeddedHostWindow is null) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    internal Window? EmbeddedHostWindow { get; set; }
    private Window HostWindow => EmbeddedHostWindow ?? this;
    internal void ActivateEmbedded() => _ = RefreshAsync();
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        if (_steamApiKeyBox is not null) _steamApiKeyBox.Text = "";
        if (_itchKeyBox is not null) _itchKeyBox.Text = "";
        if (_raKeyBox is not null) _raKeyBox.Text = "";
        if (_igdbSecretBox is not null) _igdbSecretBox.Text = "";
        if (_ssPassBox is not null) _ssPassBox.Text = "";
        if (_ssDevPassBox is not null) _ssDevPassBox.Text = "";
        if (_tgdbKeyBox is not null) _tgdbKeyBox.Text = "";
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

        var steamCreds = _secrets is not null ? new CoreSteamCredentialStore(_store, _secrets) : null;
        var steamId = steamCreds is not null ? await steamCreds.GetConnectedSteamIdAsync() : await _store.GetPreferenceAsync("steam.id");
        var steamHasApiKey = steamCreds is not null && !string.IsNullOrWhiteSpace(await TryReadSteamApiKeyAsync(steamCreds));
        var steamWebSession = steamCreds is not null ? await TryReadSteamWebSessionAsync(steamCreds) : null;

        var xboxClient = _secrets is not null ? new LinuxXboxAccountClient(_http, _store, _secrets) : null;
        var xboxSession = xboxClient is not null ? await xboxClient.GetSavedSessionAsync() : null;

        var webSessions = new Dictionary<string, LinuxStorefrontSession?>(StringComparer.OrdinalIgnoreCase);
        if (_secrets is not null)
        {
            using var capture = new CefStorefrontWebCapture(_store, _secrets);
            foreach (var p in new[] { "EA", "Ubisoft", "BattleNet", "Rockstar" })
                webSessions[p] = await capture.GetStorefrontSessionMetadataAsync(p);
        }

        var igdbCreds = _secrets is not null ? new CoreIgdbCredentialStore(_store, _secrets) : null;
        var igdbClientId = igdbCreds is not null ? await igdbCreds.GetClientIdAsync() : null;
        var igdbConfigured = igdbCreds is not null && await igdbCreds.HasCredentialsAsync();

        var retroCreds = _secrets is not null ? new RetroScraperCredentialStore(_store, _secrets) : null;
        var ssCreds = retroCreds is not null ? await TryReadScreenScraperAsync(retroCreds) : null;
        var tgdbConfigured = retroCreds is not null && await TryReadTheGamesDbAsync(retroCreds) is not null;

        _platformsHost.Children.Clear();
        _platformCards.Clear();
        _raHost.Children.Clear();
        _metadataHost.Children.Clear();

        var orderedIds = new List<string>(10);
        foreach (var provider in ConnectionProviderRegistry.All.Where(p => !p.Id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)))
        {
            orderedIds.Add(provider.Id);
            var library = await _store.GetAccountLibrarySummaryAsync(provider.Id);
            var counts = copyCounts.TryGetValue(provider.Id, out var c)
                ? c
                : new ProviderCopyCounts(0, library.ImportedGameCount, 0);
            attempts.TryGetValue(provider.Id, out var attempt);

            webSessions.TryGetValue(provider.Id, out var webSession);
            var (accountAvailable, connected, capabilityNote, accountLabelOverride) = EvaluateLinuxCapability(
                provider.Id,
                library,
                epicSession is not null,
                itchHasKey,
                steamId,
                steamHasApiKey,
                steamWebSession,
                xboxSession,
                webSession);

            var effectiveLibrary = !string.IsNullOrWhiteSpace(accountLabelOverride) && string.IsNullOrWhiteSpace(library.DisplayName)
                ? library with { DisplayName = accountLabelOverride }
                : library;

            var health = ConnectionHealthSnapshotBuilder.Build(
                provider.Id,
                accountLibraryAvailable: accountAvailable,
                connected: connected,
                needsReconnect: false,
                isSyncing: false,
                library: effectiveLibrary,
                counts: counts,
                lastAttempt: attempt);

            _platformCards.Add(BuildPlatformCard(
                provider, health, capabilityNote, connected, steamId, steamHasApiKey, steamWebSession, xboxSession, webSession));
        }

        ArrangePlatformCards();
        _renderedPlatformOrder = orderedIds.ToArray();
        _raHost.Children.Add(BuildRetroAchievementsCard(raAccount, raMode));
        _hasRetroAchievementsCard = true;

        _metadataHost.Children.Add(BuildIgdbCard(igdbClientId, igdbConfigured));
        _metadataHost.Children.Add(BuildScreenScraperCard(ssCreds));
        _metadataHost.Children.Add(BuildTheGamesDbCard(tgdbConfigured));
    }

    private void ArrangePlatformCards()
    {
        _platformsHost.Children.Clear();
        _platformsHost.ColumnDefinitions.Clear();
        _platformsHost.RowDefinitions.Clear();

        var cols = Math.Max(1, _platformColumns);
        for (var c = 0; c < cols; c++)
            _platformsHost.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var rows = (int)Math.Ceiling(_platformCards.Count / (double)cols);
        for (var r = 0; r < rows; r++)
            _platformsHost.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var i = 0; i < _platformCards.Count; i++)
        {
            var card = _platformCards[i];
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            _platformsHost.Children.Add(card);
        }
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
        // An explicit home must not pick up the current user's XDG configuration.
        var found = _itchHomeOverride is null
            ? LinuxItchInstalledScanner.Scan()
            : LinuxItchInstalledScanner.Scan(_itchHomeOverride, static _ => null);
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

    private async Task SyncNowAsync()
    {
        if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
        {
            _statusText.Text = "Synchronizing connected accounts, achievements, and friends…";
            await core.SyncCoordinator.SyncNowAsync();
            _statusText.Text = "Sync completed across connected services.";
            await RefreshAsync();
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            return;
        }

        if (_callbacks.RefreshSteamAsync is not null) await _callbacks.RefreshSteamAsync();
        _statusText.Text = "Refreshed local connections.";
        await RefreshAsync();
    }

    private Border BuildPlatformCard(
        ConnectionProviderDefinition provider,
        ConnectionHealthSnapshot health,
        string capabilityNote,
        bool connected,
        string? steamId,
        bool steamHasApiKey,
        CoreSteamWebSession? steamWebSession,
        LinuxXboxStoredSession? xboxSession,
        LinuxStorefrontSession? webSession)
    {
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush");
        var errorBrush = AvaloniaAppearanceService.Brush(_palette, "ErrorBrush");

        // Exact Windows ConnectionCardTemplate (Image 0):
        // 48x48 RaisedBrush icon box | Title + Health Pill + Friends/Games + Installed/Account + Username + Last sync | Sync + Remove imports
        // Bottom: "> Advanced options" Expander
        var logoBox = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(8),
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = StorefrontIconView.Create(provider.Id, 32, textBrush)
        };

        var isHealthy = health.HealthState == ConnectionHealthState.Connected;
        var isError = health.HealthState is ConnectionHealthState.ReconnectRequired or ConnectionHealthState.Offline or ConnectionHealthState.RecoverableError;
        var pillBorderBrush = isHealthy ? accentBrush : (isError ? errorBrush : lineBrush);
        var pillTextBrush = isHealthy ? accentBrush : (isError ? errorBrush : mutedBrush);

        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 2),
            Background = raisedBrush,
            BorderBrush = pillBorderBrush,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = FormatHealthState(health.HealthState),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = pillTextBrush
            }
        };

        var titleWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 4 };
        titleWrap.Children.Add(new TextBlock
        {
            Text = provider.Name,
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleWrap.Children.Add(statusPill);

        var infoStack = new StackPanel
        {
            Spacing = 3,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        infoStack.Children.Add(titleWrap);

        // Friends imported + Games imported summary line (matches Windows Image 0!)
        var supportsFriends = provider.Id is "Steam" or "Epic" or "GOG" or "Xbox" or "EA" or "Ubisoft" or "Rockstar";
        var friendsCount = 0;
        if (supportsFriends && OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices liveCore)
        {
            var pStatus = liveCore.Friends.Providers.FirstOrDefault(p => string.Equals(p.Provider, provider.Id, StringComparison.OrdinalIgnoreCase));
            if (pStatus is not null) friendsCount = pStatus.Count;
        }
        var totalGamesImported = Math.Max(health.AccountLibraryCount, health.InstalledCount);
        var summaryText = supportsFriends
            ? $"{friendsCount} friends imported · {totalGamesImported} games imported"
            : $"{totalGamesImported} games imported";
        infoStack.Children.Add(new TextBlock
        {
            Text = summaryText,
            FontSize = 12.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        });

        // Installed / In account breakdown line
        var breakdownText = health.InstalledCount > 0 && health.AccountLibraryCount > 0
            ? $"{health.InstalledCount} installed · {health.AccountLibraryCount} in account"
            : health.AccountLibraryCount > 0
                ? $"{health.AccountLibraryCount} in account"
                : health.InstalledCount > 0
                    ? $"{health.InstalledCount} installed"
                    : capabilityNote;
        infoStack.Children.Add(new TextBlock
        {
            Text = breakdownText,
            FontSize = 12.5,
            Foreground = health.AccountLibraryCount > 0 || health.InstalledCount > 0 ? textBrush : mutedBrush,
            TextWrapping = TextWrapping.Wrap
        });

        // Account label (SteamID / Username / Gamertag)
        if (!string.IsNullOrWhiteSpace(health.AccountLabel))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = health.AccountLabel,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = textBrush,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        // Last valid sync timestamp
        if (health.LastValidSyncAtUtc is { } synced)
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = $"Last valid sync: {synced.ToLocalTime():dd/MM/yyyy H:mm}",
                FontSize = 12,
                Foreground = mutedBrush
            });
        }

        // Right column: Primary Sync/Connect button + Secondary Remove imports button (exact Windows same-width stack)
        var canSync = connected && (provider.Id switch
        {
            "BattleNet" or "EA" or "Ubisoft" or "Rockstar" => webSession is not null,
            "Steam" => steamWebSession is not null || steamHasApiKey,
            "Xbox" => xboxSession is not null,
            _ => true
        });
        var primaryLabel = canSync ? Loc.T("UiSync", "Sync") : Loc.T("UiConnect", "Connect");
        var primaryBtn = new Button { Content = primaryLabel, Classes = { "accent" } };
        primaryBtn.Click += async (_, _) => await RunSafeAsync(async () =>
        {
            var label = canSync ? Loc.T("UiSyncRunning", "Syncing...") : Loc.T("UiConnecting", "Connecting...");
            primaryBtn.Content = label;
            primaryBtn.IsEnabled = false;
            _statusText.Text = $"{provider.Name} · {label}";
            try
            {
                await ExecutePrimaryProviderActionAsync(provider, canSync, steamWebSession, steamHasApiKey, xboxSession, webSession);
            }
            finally
            {
                primaryBtn.IsEnabled = true;
                primaryBtn.Content = primaryLabel;
                if (_statusText.Text == $"{provider.Name} · {label}") _statusText.Text = "";
            }
        });
        primaryBtn.Name = $"ConnectOrSync{provider.Id}";
        primaryBtn.Height = 34;
        primaryBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        primaryBtn.HorizontalContentAlignment = HorizontalAlignment.Center;

        var confirmRemovalPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            IsVisible = false
        };
        confirmRemovalPanel.Children.Add(new TextBlock
        {
            Text = $"Remove imported {provider.Name} entries?",
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        });
        var confirmYes = TrackButton("Yes, remove", async () =>
        {
            confirmRemovalPanel.IsVisible = false;
            await RetireProviderImportsAsync(provider.Id);
        }, accent: true);
        var confirmNo = new Button { Content = "Cancel" };
        confirmNo.Click += (_, _) => confirmRemovalPanel.IsVisible = false;
        confirmRemovalPanel.Children.Add(confirmYes);
        confirmRemovalPanel.Children.Add(confirmNo);

        var removeBtn = new Button
        {
            Content = Loc.T("UiRemoveImports", "Remove imports"),
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = totalGamesImported > 0 || connected
        };
        removeBtn.Click += (_, _) => confirmRemovalPanel.IsVisible = !confirmRemovalPanel.IsVisible;

        var rightColumn = new StackPanel
        {
            Width = 148,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { primaryBtn, removeBtn }
        };

        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };
        Grid.SetColumn(logoBox, 0);
        Grid.SetColumn(infoStack, 1);
        Grid.SetColumn(rightColumn, 2);
        topGrid.Children.Add(logoBox);
        topGrid.Children.Add(infoStack);
        topGrid.Children.Add(rightColumn);

        // Collapsed "> Advanced options" expander holding provider-specific controls, API keys, and disconnect
        var advancedStack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var advancedActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        switch (provider.Id)
        {
            case "Steam":
                BuildSteamCardControls(advancedStack, advancedActions, steamId, steamHasApiKey, steamWebSession);
                break;

            case "Epic":
                advancedActions.Children.Add(TrackButton(connected ? "Change Epic account / Settings" : "Connect Epic", async () =>
                {
                    if (_callbacks.OpenEpicAsync is not null) await _callbacks.OpenEpicAsync();
                    await RefreshAsync();
                }));
                if (connected)
                    advancedActions.Children.Add(TrackButton("Sync Playtime & Artwork", () => SyncProviderDomainAsync("Epic")));
                break;

            case "GOG":
                advancedActions.Children.Add(TrackButton(connected ? "Sign in with GOG (CEF)" : "Connect GOG (CEF)", async () =>
                {
                    if (_callbacks.OpenStoreAsync is not null) await _callbacks.OpenStoreAsync("GOG");
                    await RefreshAsync();
                }));
                if (connected)
                {
                    advancedActions.Children.Add(TrackButton("Sync Playtime & Artwork", () => SyncProviderDomainAsync("GOG")));
                    if (_callbacks.DisconnectStoreAsync is not null)
                    {
                        advancedActions.Children.Add(TrackButton("Disconnect GOG", async () =>
                        {
                            await _callbacks.DisconnectStoreAsync("GOG");
                            _statusText.Text = "GOG account disconnected.";
                            await RefreshAsync();
                        }));
                    }
                }
                break;

            case "Amazon":
                advancedActions.Children.Add(TrackButton(connected ? $"Manage {provider.Name}" : $"Connect {provider.Name}", async () =>
                {
                    if (_callbacks.OpenStoreAsync is not null) await _callbacks.OpenStoreAsync(provider.Id);
                    await RefreshAsync();
                }));
                if (connected)
                    advancedActions.Children.Add(TrackButton("Sync Playtime & Artwork", () => SyncProviderDomainAsync(provider.Id)));
                break;

            case "Itch":
                var itchKey = new TextBox
                {
                    PlaceholderText = "itch.io API key (from itch.io/user/settings/api-keys)",
                    PasswordChar = '•',
                    MinWidth = 260
                };
                _itchKeyBox = itchKey;
                advancedStack.Children.Add(itchKey);
                advancedActions.Children.Add(TrackButton("Connect & sync", async () =>
                {
                    var key = itchKey.Text ?? "";
                    itchKey.Text = "";
                    await ConnectItchAsync(key);
                }, accent: true));
                if (connected)
                {
                    advancedActions.Children.Add(TrackButton("Sync saved", async () =>
                    {
                        var report = await CreateItchClient().SyncSavedAsync();
                        _statusText.Text = $"itch.io synced: {report.Total} games ({report.Added} new).";
                        await RefreshAsync();
                        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                    }));
                    advancedActions.Children.Add(TrackButton("Disconnect", DisconnectItchAsync));
                }
                advancedActions.Children.Add(TrackButton("Detect local (butler.db)", async () => { await ScanLocalItchAsync(); }));
                break;

            case "BattleNet" or "EA" or "Ubisoft" or "Rockstar":
                BuildCefStorefrontCardControls(provider, advancedActions, webSession);
                break;

            case "Xbox":
                BuildXboxCardControls(advancedActions, xboxSession);
                break;
        }
        if (advancedActions.Children.Count > 0) advancedStack.Children.Add(advancedActions);

        var advancedExpander = new Expander
        {
            Header = Loc.T("UiAdvancedOptions", "Advanced options"),
            IsExpanded = false,
            Margin = new Thickness(0, 12, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = advancedStack
        };

        var card = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(18),
            Margin = new Thickness(7, 0, 7, 14),
            Child = new StackPanel
            {
                Spacing = 2,
                Children = { topGrid, confirmRemovalPanel, advancedExpander }
            }
        };
        return card;
    }

    private async Task ExecutePrimaryProviderActionAsync(
        ConnectionProviderDefinition provider,
        bool connected,
        CoreSteamWebSession? steamWebSession,
        bool steamHasApiKey,
        LinuxXboxStoredSession? xboxSession,
        LinuxStorefrontSession? webSession)
    {
        switch (provider.Id)
        {
            case "Steam":
                if (connected && (steamWebSession is not null || steamHasApiKey))
                {
                    if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
                    {
                        var report = await core.SteamIntegration.SyncConnectedLibraryAsync();
                        await core.NotifyAccountConnectedAsync("Steam");
                        _statusText.Text = $"Steam synced: {report.AddedGames} added, {report.UpdatedGames} updated.";
                    }
                    else if (_callbacks.RefreshSteamAsync is not null)
                    {
                        await _callbacks.RefreshSteamAsync();
                    }
                    await RefreshAsync();
                    if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                }
                else if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
                {
                    var browser = EmbeddedBrowserWindow.CreateStorefrontLogin(core, "Steam");
                    await browser.ShowDialog(HostWindow);
                    if (browser.CapturedSession)
                    {
                        _statusText.Text = "Steam connected. Syncing library, achievements, and friends…";
                        await core.SteamIntegration.SyncConnectedLibraryAsync();
                        await core.NotifyAccountConnectedAsync("Steam");
                        _statusText.Text = "Steam connected and synced.";
                        await RefreshAsync();
                        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                    }
                }
                else if (_callbacks.RefreshSteamAsync is not null)
                {
                    await _callbacks.RefreshSteamAsync();
                    await RefreshAsync();
                }
                break;

            case "Epic":
                if (connected) await SyncProviderDomainAsync("Epic");
                else if (_callbacks.OpenEpicAsync is not null)
                {
                    await _callbacks.OpenEpicAsync();
                    await RefreshAsync();
                }
                break;

            case "GOG" or "Amazon":
                if (connected) await SyncProviderDomainAsync(provider.Id);
                else if (_callbacks.OpenStoreAsync is not null)
                {
                    await _callbacks.OpenStoreAsync(provider.Id);
                    await RefreshAsync();
                }
                break;

            case "Xbox":
                if (!OperatingSystem.IsLinux() || _secrets is null) return;
                var xClient = _coreServicesBox is AvaloniaCoreServices xCore ? xCore.Xbox : new LinuxXboxAccountClient(_http, _store, _secrets);
                if (xboxSession is not null)
                {
                    var r = await xClient.SyncSavedAsync();
                    if (_coreServicesBox is AvaloniaCoreServices xc) await xc.NotifyAccountConnectedAsync("Xbox");
                    _statusText.Text = $"Xbox synced: {r.Total} games.";
                }
                else
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var r = await xClient.ConnectWithLoopbackAsync(new LinuxLoopbackOAuthListener(), ct: cts.Token);
                    if (_coreServicesBox is AvaloniaCoreServices xc) await xc.NotifyAccountConnectedAsync("Xbox");
                    _statusText.Text = $"Xbox connected: {r.Total} games.";
                }
                await RefreshAsync();
                if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                break;

            case "Itch":
                if (connected)
                {
                    var r = await CreateItchClient().SyncSavedAsync();
                    _statusText.Text = $"itch.io synced: {r.Total} games.";
                    await RefreshAsync();
                    if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                }
                else
                {
                    await ScanLocalItchAsync();
                }
                break;

            case "BattleNet" or "EA" or "Ubisoft" or "Rockstar":
                if (connected && webSession is not null && OperatingSystem.IsLinux()
                    && _coreServicesBox is AvaloniaCoreServices { CefRuntime.IsAvailable: true })
                {
                    await SyncProviderDomainAsync(provider.Id);
                    break;
                }
                if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices wCore)
                {
                    var browser = EmbeddedBrowserWindow.CreateStorefrontLogin(wCore, provider.Id);
                    await browser.ShowDialog(HostWindow);
                    if (browser.CapturedSession)
                    {
                        await wCore.NotifyAccountConnectedAsync(provider.Id);
                        _statusText.Text = $"Connected and synced {provider.Name}.";
                        await RefreshAsync();
                        if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                    }
                }
                break;
        }
    }

    private void BuildSteamCardControls(
        StackPanel stack,
        WrapPanel actions,
        string? steamId,
        bool steamHasApiKey,
        CoreSteamWebSession? webSession)
    {
        var inputs = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        _steamIdBox = new TextBox
        {
            PlaceholderText = "SteamID64 (17 digits)",
            Text = steamId ?? "",
            MinWidth = 200
        };
        _steamApiKeyBox = new TextBox
        {
            PlaceholderText = steamHasApiKey ? "Steam Web API Key (saved — enter new to replace)" : "Steam Web API Key (optional)",
            PasswordChar = '•',
            MinWidth = 270
        };
        inputs.Children.Add(_steamIdBox);
        inputs.Children.Add(_steamApiKeyBox);
        stack.Children.Add(inputs);

        actions.Children.Add(TrackButton("Steam Web Sign-In (CEF)", async () =>
        {
            if (!OperatingSystem.IsLinux() || _coreServicesBox is not AvaloniaCoreServices core)
            {
                _statusText.Text = "Embedded CEF Steam Sign-In requires the Linux Core services host.";
                return;
            }
            var browser = EmbeddedBrowserWindow.CreateStorefrontLogin(core, "Steam");
            await browser.ShowDialog(HostWindow);
            if (browser.CapturedSession)
            {
                await core.NotifyAccountConnectedAsync("Steam");
                _statusText.Text = "Steam web session captured. Ready to sync library, friends, and achievements.";
                await RefreshAsync();
                if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            }
        }, accent: true));

        actions.Children.Add(TrackButton("Save API Key & SteamID", async () =>
        {
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
            var id = _steamIdBox?.Text?.Trim() ?? "";
            var key = _steamApiKeyBox?.Text?.Trim() ?? "";
            if (_steamApiKeyBox is not null) _steamApiKeyBox.Text = "";

            var creds = new CoreSteamCredentialStore(_store, _secrets);
            if (!string.IsNullOrWhiteSpace(key))
            {
                await creds.SaveAsync(key, id);
                _statusText.Text = $"Saved Steam Web API key and SteamID64 ({id}).";
            }
            else
            {
                await creds.SaveSteamIdAsync(id);
                _statusText.Text = $"Saved SteamID64 ({id}).";
            }
            if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
                await core.NotifyAccountConnectedAsync("Steam");
            await RefreshAsync();
        }));

        actions.Children.Add(TrackButton("Sync Remote Library & Family Sharing", async () =>
        {
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
            var progress = new Progress<int>(pct => Dispatcher.UIThread.Post(() =>
                _statusText.Text = $"Syncing Steam remote library & Family Sharing… {pct}%"));

            SteamSyncReport report;
            if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
            {
                report = await core.SteamIntegration.SyncConnectedLibraryAsync(progress: progress);
            }
            else
            {
                using var api = new CoreSteamWebApiClient(_http);
                var creds = new CoreSteamCredentialStore(_store, _secrets);
                var integration = new CoreSteamIntegrationService(_store, api, creds);
                report = await integration.SyncConnectedLibraryAsync(progress: progress);
            }

            _statusText.Text = $"Steam synced: {report.AddedGames} added, {report.LinkedCopies} linked, {report.UpdatedGames} updated ({report.MetadataGamesUpdated} store metadata enriched).";
            await RefreshAsync();
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        }));

        actions.Children.Add(TrackButton("Sign in with Steam (OpenID)", async () =>
        {
            if (!OperatingSystem.IsLinux()) return;
            _statusText.Text = "Opening Steam OpenID sign-in in system browser (127.0.0.1 loopback)…";
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var resolvedId = await new LinuxLoopbackOAuthListener().AuthenticateSteamOpenIdAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(resolvedId))
            {
                _statusText.Text = "Steam OpenID sign-in was cancelled or timed out.";
                return;
            }
            if (_secrets is not null)
                await new CoreSteamCredentialStore(_store, _secrets).SaveSteamIdAsync(resolvedId);
            else
                await _store.SetPreferenceAsync("steam.id", resolvedId, CancellationToken.None);
            _statusText.Text = $"Connected Steam OpenID account {resolvedId} (steam.id).";
            await RefreshAsync();
        }));

        actions.Children.Add(TrackButton("Scan local Steam", async () =>
        {
            if (_callbacks.RefreshSteamAsync is not null) await _callbacks.RefreshSteamAsync();
            _statusText.Text = "Refreshed local Linux Steam library.";
            await RefreshAsync();
        }));

        if (!string.IsNullOrWhiteSpace(steamId) || steamHasApiKey || webSession is not null)
        {
            actions.Children.Add(TrackButton("Disconnect Steam", async () =>
            {
                if (_secrets is not null)
                    await new CoreSteamCredentialStore(_store, _secrets).RemoveAllAsync();
                else
                    await _store.DeletePreferencesAsync(["steam.id", "steam.openid.id"]);
                if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
                    core.Friends.SourceDisconnected("Steam");
                _statusText.Text = "Disconnected Steam credentials (local installs and history preserved).";
                await RefreshAsync();
            }));
        }
    }

    private void BuildXboxCardControls(WrapPanel actions, LinuxXboxStoredSession? xboxSession)
    {
        actions.Children.Add(TrackButton(xboxSession is not null ? "Reconnect Xbox (OAuth)" : "Sign in with Xbox (OAuth)", async () =>
        {
            if (!OperatingSystem.IsLinux()) return;
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");

            _statusText.Text = "Opening Microsoft / Xbox loopback OAuth sign-in in your browser…";
            var progress = new Progress<int>(pct => Dispatcher.UIThread.Post(() =>
                _statusText.Text = $"Syncing Xbox & PC Game Pass library… {pct}%"));
            var client = _coreServicesBox is AvaloniaCoreServices core
                ? core.Xbox
                : new LinuxXboxAccountClient(_http, _store, _secrets);

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var report = await client.ConnectWithLoopbackAsync(new LinuxLoopbackOAuthListener(), progress: progress, ct: cts.Token);
            _statusText.Text = $"Xbox synced: {report.Total} PC/Game Pass games ({report.Added} new, {report.Updated} updated).";
            await RefreshAsync();
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        }, accent: true));

        if (xboxSession is not null)
        {
            actions.Children.Add(TrackButton("Sync Xbox & Game Pass", async () =>
            {
                if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
                var progress = new Progress<int>(pct => Dispatcher.UIThread.Post(() =>
                    _statusText.Text = $"Syncing Xbox & PC Game Pass library… {pct}%"));
                var client = OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core
                    ? core.Xbox
                    : new LinuxXboxAccountClient(_http, _store, _secrets);
                var report = await client.SyncSavedAsync(progress);
                _statusText.Text = $"Xbox synced: {report.Total} games ({report.Added} new, {report.Updated} updated).";
                await RefreshAsync();
                if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            }));

            actions.Children.Add(TrackButton("Disconnect", async () =>
            {
                if (_secrets is null) return;
                var client = OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core
                    ? core.Xbox
                    : new LinuxXboxAccountClient(_http, _store, _secrets);
                await client.DisconnectAsync();
                _statusText.Text = "Xbox account disconnected (history kept).";
                await RefreshAsync();
                if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            }));
        }

        actions.Children.Add(TrackButton("Open Xbox Cloud Gaming", async () =>
        {
            if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
            {
                var browser = EmbeddedBrowserWindow.CreateBrowser(core, "https://www.xbox.com/play");
                await browser.ShowDialog(HostWindow);
                return;
            }
            if (!OperatingSystem.IsLinux() || !await XdgPortalClient.TryOpenUriAsync("https://www.xbox.com/play"))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.xbox.com/play") { UseShellExecute = true }); }
                catch { }
            }
            _statusText.Text = "Opened Xbox Cloud Gaming in your browser.";
        }));
    }

    private void BuildCefStorefrontCardControls(
        ConnectionProviderDefinition provider,
        WrapPanel actions,
        LinuxStorefrontSession? webSession)
    {
        actions.Children.Add(TrackButton(
            webSession is not null ? "Re-capture Web Library" : "Sign in & Capture Web Library",
            async () =>
            {
                if (!OperatingSystem.IsLinux() || _coreServicesBox is not AvaloniaCoreServices core)
                {
                    _statusText.Text = $"Embedded CEF sign-in for {provider.Name} requires the Linux Core services host.";
                    return;
                }
                var browser = EmbeddedBrowserWindow.CreateStorefrontLogin(core, provider.Id);
                await browser.ShowDialog(HostWindow);
                if (browser.CapturedSession)
                {
                    _statusText.Text = $"Captured and imported {provider.Name} web library.";
                    await RefreshAsync();
                    if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
                }
            }, accent: true));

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
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        }));

        actions.Children.Add(TrackButton("Detect via Lutris / Heroic", async () =>
        {
            if (_callbacks.OpenExternalImportAsync is not null) await _callbacks.OpenExternalImportAsync();
            await RefreshAsync();
        }));

        if (webSession is not null)
        {
            actions.Children.Add(TrackButton("Disconnect", async () =>
            {
                if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
                {
                    await core.StorefrontWebCapture.DisconnectStorefrontAsync(provider.Id, core.CefRuntime);
                }
                else if (_secrets is not null)
                {
                    using var capture = new CefStorefrontWebCapture(_store, _secrets);
                    await capture.DisconnectStorefrontAsync(provider.Id);
                }
                _statusText.Text = $"{provider.Name} web session disconnected.";
                await RefreshAsync();
                if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            }));
        }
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

            if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices)
            {
                actions.Children.Add(TrackButton("Sync achievement progress", async () =>
                {
                    if (!OperatingSystem.IsLinux() || _coreServicesBox is not AvaloniaCoreServices core) return;
                    var progress = new Progress<AchievementSyncQueueProgress>(p => Dispatcher.UIThread.Post(() =>
                        _statusText.Text = $"Syncing RetroAchievements ({p.Finished}/{p.Total}): {p.Item} — {p.Outcome}"));
                    var batch = await core.AchievementSync.SyncAllTitlesAsync("RetroAchievements", mode, progress, forceRefresh: true);
                    _statusText.Text = $"RetroAchievements progress synced: {batch.Updated} updated, {batch.Cached} cached ({batch.Failed} errors).";
                    await RefreshAsync();
                }));
            }

            actions.Children.Add(TrackButton("Disconnect", DisconnectRetroAchievementsAsync));
        }

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private Border BuildIgdbCard(string? clientId, bool configured)
    {
        var (card, stack) = CreateMetadataCardShell(
            "IGDB (Twitch API)",
            configured ? "Configured" : "Not configured",
            "Used for rich game metadata, artwork, screenshots, trailers, and similar-game discovery.");

        var inputs = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        _igdbClientIdBox = new TextBox
        {
            PlaceholderText = "Twitch / IGDB Client ID",
            Text = clientId ?? "",
            MinWidth = 220
        };
        _igdbSecretBox = new TextBox
        {
            PlaceholderText = configured ? "Client Secret (saved — enter new to replace)" : "Twitch / IGDB Client Secret",
            PasswordChar = '•',
            MinWidth = 240
        };
        inputs.Children.Add(_igdbClientIdBox);
        inputs.Children.Add(_igdbSecretBox);
        stack.Children.Add(inputs);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        actions.Children.Add(TrackButton("Save IGDB Credentials", async () =>
        {
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
            var id = _igdbClientIdBox.Text ?? "";
            var secret = _igdbSecretBox.Text ?? "";
            _igdbSecretBox.Text = "";
            var creds = OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core
                ? core.IgdbCredentials
                : new CoreIgdbCredentialStore(_store, _secrets);
            await creds.SaveAsync(id, secret);
            if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices coreSvc)
                coreSvc.IgdbEnrichment.ResetAccessToken();
            _statusText.Text = "Saved IGDB API credentials.";
            await RefreshAsync();
        }, accent: true));

        if (configured)
        {
            actions.Children.Add(TrackButton("Remove", async () =>
            {
                if (_secrets is null) return;
                var creds = OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core
                    ? core.IgdbCredentials
                    : new CoreIgdbCredentialStore(_store, _secrets);
                await creds.RemoveAsync();
                _statusText.Text = "Removed IGDB API credentials.";
                await RefreshAsync();
            }));
        }

        stack.Children.Add(actions);
        return card;
    }

    private Border BuildScreenScraperCard(ScreenScraperCredentials? existing)
    {
        var (card, stack) = CreateMetadataCardShell(
            "ScreenScraper",
            existing is not null ? $"Configured ({existing.UserName})" : "Not configured",
            "Optional retro ROM hash matching (CRC32/MD5/SHA-1) with boxart, screenshots, and clear logos.");

        var inputs = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        _ssUserBox = new TextBox
        {
            PlaceholderText = "ScreenScraper username",
            Text = existing?.UserName ?? "",
            MinWidth = 170
        };
        _ssPassBox = new TextBox
        {
            PlaceholderText = existing is not null ? "Password (saved)" : "Password",
            PasswordChar = '•',
            MinWidth = 160
        };
        _ssDevIdBox = new TextBox
        {
            PlaceholderText = "Dev ID (optional)",
            Text = existing?.DevId ?? "",
            MinWidth = 140
        };
        _ssDevPassBox = new TextBox
        {
            PlaceholderText = "Dev Password (optional)",
            PasswordChar = '•',
            MinWidth = 160
        };
        inputs.Children.Add(_ssUserBox);
        inputs.Children.Add(_ssPassBox);
        inputs.Children.Add(_ssDevIdBox);
        inputs.Children.Add(_ssDevPassBox);
        stack.Children.Add(inputs);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        actions.Children.Add(TrackButton("Save ScreenScraper", async () =>
        {
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
            var creds = new ScreenScraperCredentials(
                _ssUserBox.Text ?? "",
                _ssPassBox.Text ?? "",
                string.IsNullOrWhiteSpace(_ssDevIdBox.Text) ? null : _ssDevIdBox.Text,
                string.IsNullOrWhiteSpace(_ssDevPassBox.Text) ? null : _ssDevPassBox.Text);
            _ssPassBox.Text = "";
            _ssDevPassBox.Text = "";
            await new RetroScraperCredentialStore(_store, _secrets).SaveScreenScraperAsync(creds);
            _statusText.Text = $"Saved ScreenScraper credentials for {creds.UserName}.";
            await RefreshAsync();
        }, accent: true));

        if (existing is not null)
        {
            actions.Children.Add(TrackButton("Remove", async () =>
            {
                if (_secrets is null) return;
                await new RetroScraperCredentialStore(_store, _secrets).RemoveScreenScraperAsync();
                _statusText.Text = "Removed ScreenScraper credentials.";
                await RefreshAsync();
            }));
        }

        stack.Children.Add(actions);
        return card;
    }

    private Border BuildTheGamesDbCard(bool configured)
    {
        var (card, stack) = CreateMetadataCardShell(
            "TheGamesDB",
            configured ? "Configured" : "Not configured",
            "Optional classic console metadata and boxart lookup via your public TheGamesDB API key.");

        _tgdbKeyBox = new TextBox
        {
            PlaceholderText = configured ? "TheGamesDB API Key (saved — enter new to replace)" : "TheGamesDB public API key",
            PasswordChar = '•',
            MinWidth = 280
        };
        stack.Children.Add(_tgdbKeyBox);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        actions.Children.Add(TrackButton("Save TheGamesDB Key", async () =>
        {
            if (_secrets is null) throw new InvalidOperationException("Linux secret storage is unavailable.");
            var key = _tgdbKeyBox.Text ?? "";
            _tgdbKeyBox.Text = "";
            await new RetroScraperCredentialStore(_store, _secrets).SaveTheGamesDbAsync(key);
            _statusText.Text = "Saved TheGamesDB API key.";
            await RefreshAsync();
        }, accent: true));

        if (configured)
        {
            actions.Children.Add(TrackButton("Remove", async () =>
            {
                if (_secrets is null) return;
                await new RetroScraperCredentialStore(_store, _secrets).RemoveTheGamesDbAsync();
                _statusText.Text = "Removed TheGamesDB API key.";
                await RefreshAsync();
            }));
        }

        stack.Children.Add(actions);
        return card;
    }

    private (Border Card, StackPanel Stack) CreateMetadataCardShell(string title, string badgeText, string description)
    {
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");

        var stack = new StackPanel { Spacing = 8 };
        var top = new DockPanel();
        var badge = new TextBlock { Text = badgeText, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(badge, Dock.Right);
        top.Children.Add(badge);
        top.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });
        stack.Children.Add(top);
        stack.Children.Add(new TextBlock
        {
            Text = description,
            Foreground = mutedBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });

        var card = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12),
            Child = stack
        };
        return (card, stack);
    }

    private async Task SyncAllAchievementsAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || _coreServicesBox is not AvaloniaCoreServices core)
        {
            await SyncNowAsync();
            return;
        }

        _achievementSyncStatusText.IsVisible = true;
        _achievementSyncStatusText.Text = "Preparing achievements sync…";
        _statusText.Text = "Syncing achievements across connected platforms…";
        try
        {
            var achievementSync = core.AchievementSync;
            var candidates = (await _store.GetAchievementSyncCandidatesAsync(ct))
                .Where(c => achievementSync.IsProviderAvailable(c.Store))
                .ToArray();
            var hasRa = await core.RetroAchievements.GetSavedAccountAsync(ct) is not null;

            if (candidates.Length == 0 && !hasRa)
            {
                _achievementSyncStatusText.Text = "Connect a supported account (Steam, Epic, GOG, Xbox, EA, Ubisoft, or RetroAchievements) before syncing achievements.";
                _statusText.Text = _achievementSyncStatusText.Text;
                return;
            }

            var progress = new Progress<AchievementSyncQueueProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                var pct = p.Total == 0 ? 100 : p.Finished * 100 / p.Total;
                var msg = $"{p.Finished}/{p.Total} · {p.Item} · {p.Outcome} ({pct}%)";
                _achievementSyncStatusText.Text = msg;
                _statusText.Text = msg;
            }));

            var batch = candidates.Length == 0
                ? new AchievementBatchSummary(0, 0, 0, 0, 0, 0)
                : await core.AchievementSync.SyncAllAsync(candidates, progress, ct, forceRefresh: true);

            if (hasRa)
            {
                var mode = await core.RetroAchievements.GetPreferredModeAsync(ct);
                var ra = await core.AchievementSync.SyncAllTitlesAsync("RetroAchievements", mode, progress, ct, forceRefresh: true);
                batch = new(batch.Total + ra.Total, batch.Updated + ra.Updated, batch.Cached + ra.Cached,
                    batch.Unsupported + ra.Unsupported, batch.NotExposed + ra.NotExposed, batch.Failed + ra.Failed);
            }

            var summary = $"Achievements synced: {batch.Updated} updated · {batch.Cached} cached · {batch.Unsupported} without achievements · {batch.NotExposed} unavailable · {batch.Failed} errors.";
            _achievementSyncStatusText.Text = summary;
            _statusText.Text = summary;
            await RefreshAsync();
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _achievementSyncStatusText.Text = "Achievement sync cancelled. Already updated games were preserved.";
            _statusText.Text = _achievementSyncStatusText.Text;
        }
    }

    private async Task SyncProviderDomainAsync(string providerId)
    {
        if (OperatingSystem.IsLinux() && _coreServicesBox is AvaloniaCoreServices core)
        {
            var coordinator = core.SyncCoordinator;
            CoreSyncCompletedEventArgs? library = null;
            CoreSyncCompletedEventArgs? achievementFailure = null;
            void Completed(CoreSyncCompletedEventArgs result)
            {
                if (!string.Equals(result.Provider, providerId, StringComparison.OrdinalIgnoreCase)) return;
                if (result.Domain == CoreSyncDomain.Library) library = result;
                if (result.Domain == CoreSyncDomain.Achievements && !result.Succeeded) achievementFailure = result;
            }

            coordinator.SyncCompleted += Completed;
            try
            {
                _statusText.Text = $"{providerId} · {Loc.T("UiSyncRunning", "Syncing...")}";
                await coordinator.SyncDomainAsync(CoreSyncDomain.Library, force: true, providerFilter: providerId);
                if (library?.Succeeded == true && core.AchievementSync.IsProviderAvailable(providerId))
                {
                    _statusText.Text = $"Syncing {providerId} achievements...";
                    await coordinator.SyncDomainAsync(CoreSyncDomain.Achievements, force: true, providerFilter: providerId);
                }
            }
            finally { coordinator.SyncCompleted -= Completed; }
            _statusText.Text = library switch
            {
                null => $"{providerId} · {Loc.T("UiSyncSkipped", "Sync did not run. Check connection and account.")}",
                { FailureCategory: CoreSyncFailureCategory.Authentication } => $"{providerId} · {Loc.T("UiSyncReconnect", "Sign in again.")}",
                { Succeeded: false } => $"{providerId} · {Loc.T("UiSyncError", "Sync failed")} ({library.FailureCategory})",
                _ => $"{providerId} · {Loc.T("UiSyncDone", "Sync complete")} ({library.ItemsProcessed})"
                    + (achievementFailure is null ? "" : $" · Achievements: {achievementFailure.FailureCategory}")
            };
            await RefreshAsync();
            if (_callbacks.OnLibraryChangedAsync is not null) await _callbacks.OnLibraryChangedAsync();
            return;
        }

        if (providerId == "Epic" && _callbacks.OpenEpicAsync is not null)
            await _callbacks.OpenEpicAsync();
        else if (_callbacks.OpenStoreAsync is not null)
            await _callbacks.OpenStoreAsync(providerId);
        await RefreshAsync();
    }

    private Button TrackButton(string label, Func<Task> action, bool accent = false)
    {
        var btn = new Button { Content = label };
        if (accent) btn.Classes.Add("accent");
        btn.Click += async (_, _) => await RunSafeAsync(action);
        return btn;
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _statusText.Text = "";
        _feedback.IsVisible = true;
        _progress.IsVisible = _progress.IsIndeterminate = true;
        _platformsHost.IsEnabled = _metadataHost.IsEnabled = _raHost.IsEnabled = false;
        try { await action(); }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Linux connections", error.Message);
            _statusText.Text = error.Message;
        }
        finally
        {
            _busy = false;
            _platformsHost.IsEnabled = _metadataHost.IsEnabled = _raHost.IsEnabled = true;
            _progress.IsVisible = _progress.IsIndeterminate = false;
            _feedback.IsVisible = !string.IsNullOrWhiteSpace(_statusText.Text);
        }
    }

    private CrossPlatformItchClient CreateItchClient() => new(_http, _store, _secrets!);
    private CrossPlatformRetroAchievementsService CreateRetroAchievementsService() => new(_http, _store, _secrets!);

    private static async Task<string?> TryReadSteamApiKeyAsync(CoreSteamCredentialStore creds)
    {
        try { return await creds.GetApiKeyAsync(); }
        catch { return null; }
    }

    private static async Task<CoreSteamWebSession?> TryReadSteamWebSessionAsync(CoreSteamCredentialStore creds)
    {
        try { return await creds.GetWebSessionAsync(); }
        catch { return null; }
    }

    private static async Task<ScreenScraperCredentials?> TryReadScreenScraperAsync(RetroScraperCredentialStore creds)
    {
        try { return await creds.GetScreenScraperAsync(); }
        catch { return null; }
    }

    private static async Task<TheGamesDbCredentials?> TryReadTheGamesDbAsync(RetroScraperCredentialStore creds)
    {
        try { return await creds.GetTheGamesDbAsync(); }
        catch { return null; }
    }

    private static (bool AccountAvailable, bool Connected, string Note, string? AccountLabel) EvaluateLinuxCapability(
        string providerId,
        AccountLibrarySummary library,
        bool hasEpicSession,
        bool hasItchKey,
        string? steamId,
        bool steamHasApiKey,
        CoreSteamWebSession? steamWebSession,
        LinuxXboxStoredSession? xboxSession,
        LinuxStorefrontSession? webSession) => providerId switch
    {
        "Steam" => (
            true,
            library.IsActive || !string.IsNullOrWhiteSpace(steamId) || steamHasApiKey || steamWebSession is not null,
            steamWebSession is not null
                ? $"Steam Web session active ({steamWebSession.DisplayName}) + local Steam detection & Family Sharing sync."
                : steamHasApiKey
                    ? "Steam Web API key configured + local Steam detection & Family Sharing sync."
                    : "Local Linux Steam detection (native, Flatpak, Snap) + Steam Web (CEF) / API Key / OpenID sign-in.",
            steamWebSession?.DisplayName ?? steamId),
        "Epic" => (true, hasEpicSession, "Account sync, playtime/artwork enrichment, and Legendary download/launch integration on Linux.", null),
        "GOG" => (true, library.IsActive, "Account sync, remote playtime/artwork, and Gogdl download/launch integration on Linux.", null),
        "Amazon" => (true, library.IsActive, "Account sync and Nile download/launch integration on Linux.", null),
        "Itch" => (true, hasItchKey && library.IsActive, "Linux local butler.db detection + official itch.io API v2 account sync.", null),
        "BattleNet" or "EA" or "Ubisoft" or "Rockstar" => (
            true,
            webSession is not null || library.IsActive,
            webSession is not null
                ? $"Web session captured ({webSession.DisplayName ?? webSession.AccountId}) · {library.ImportedGameCount} captured games + Wine/Proton prefix scanning."
                : "Sign in via embedded CEF browser to capture your web library, or scan local Wine/Proton prefixes.",
            webSession?.DisplayName ?? webSession?.AccountId),
        "Xbox" => (
            true,
            xboxSession is not null || library.IsActive,
            xboxSession is not null
                ? $"Connected via Microsoft OAuth ({xboxSession.Gamertag}) · Owned PC & Game Pass library sync + Xbox Cloud Gaming."
                : "Sign in with Microsoft OAuth (loopback) to sync your Xbox PC & Game Pass library, or launch Xbox Cloud Gaming.",
            xboxSession?.Gamertag),
        _ => (false, false, "Local detection only on Linux.", null)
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
