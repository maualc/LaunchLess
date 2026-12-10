using System.Globalization;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using Microsoft.Data.Sqlite;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private sealed record DesktopMediaItem(bool IsVideo, string Title, string SourceUrl, string? ThumbnailUrl);
    private sealed record FriendPlayHistoryItem(string Name, string? AvatarPath, double Hours);

    private GameCopy[] _detailCopies = [];
    private GameCopy? _selectedDetailCopy;
    private bool _syncingCopyCombo;
    private List<DesktopMediaItem> _desktopMediaItems = [];
    private int _desktopMediaIndex;
    private bool _desktopMediaMuted = true;
    private VideoSurface? _desktopMediaVideo;
    private bool _desktopTwoColNarrow;
    private readonly HashSet<(long Id, string? StableId, string Title)> _searchedSteamArtwork = [];
    private DispatcherTimer? _steamArtworkTimer;
    private bool _loadingSteamArtwork;
    private List<FriendEntry> _steamHistoryCandidates = [];
    private int _steamHistoryOffset;
    private readonly List<FriendPlayHistoryItem> _steamHistoryLoaded = [];
    private string? _steamHistoryAppId;
    private DispatcherTimer? _playabilityRefreshTimer;

    private void ScheduleLinuxPlayabilityBatch()
    {
        if (_closed || _coreServices?.LinuxPlayability is not { } service || _entries.Length == 0) return;
        service.ScheduleBackgroundBatch(_entries.Select(e => e.SteamAppId ?? e.SteamMediaId));
    }

    private void OnLinuxPlayabilityUpdated()
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _playabilityRefreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _playabilityRefreshTimer.Stop();
            _playabilityRefreshTimer.Tick -= OnPlayabilityRefreshTimerTick;
            _playabilityRefreshTimer.Tick += OnPlayabilityRefreshTimerTick;
            _playabilityRefreshTimer.Start();
        });
    }

    private void OnPlayabilityRefreshTimerTick(object? sender, EventArgs e)
    {
        _playabilityRefreshTimer?.Stop();
        if (_closed) return;

        if (_quickFilter == "linux-playable"
            || (_activeFilter is { LinuxPlayability: not LinuxPlayabilityFilterMode.Any }))
        {
            FilterGames();
        }

        if (_showingGameDetail && _gamesView.SelectedItem is LibraryEntry selected)
        {
            UpdateGameLinuxPlayabilityBadge(selected);
        }
    }

    private void UpdateGameLinuxPlayabilityBadge(LibraryEntry? entry)
    {
        var badge = this.FindControl<Button>("LinuxPlayabilityBadge");
        if (badge is null) return;
        if (entry is null)
        {
            badge.IsVisible = false;
            return;
        }

        var report = EvaluateLinuxPlayability(entry);
        badge.IsVisible = true;
        if (this.FindControl<TextBlock>("LinuxPlayabilityBadgeText") is { } label)
            label.Text = report.BadgeLabel;

        if (this.FindControl<global::Avalonia.Controls.Shapes.Ellipse>("LinuxPlayabilityDot") is { } dot)
        {
            var hex = report.Status switch
            {
                LinuxPlayabilityStatus.Native or LinuxPlayabilityStatus.Playable => "#67E48A",
                LinuxPlayabilityStatus.Tinker => "#F5B942",
                LinuxPlayabilityStatus.Unsupported => "#F26D6D",
                _ => "#94A3B8"
            };
            dot.Fill = SolidColorBrush.Parse(hex);
        }

        ToolTip.SetTip(badge, $"{report.BadgeLabel}\n{report.DetailReason}\nClick to override or refresh.");

        var canOverride = entry.Game is { Id: > 0 } && _coreServices?.LinuxPlayability is not null;
        if (this.FindControl<MenuItem>("MarkLinuxPlayableMenuItem") is { } markPlayable)
            markPlayable.IsEnabled = canOverride;
        if (this.FindControl<MenuItem>("MarkLinuxUnsupportedMenuItem") is { } markUnsupported)
            markUnsupported.IsEnabled = canOverride;
        if (this.FindControl<MenuItem>("ClearLinuxOverrideMenuItem") is { } clearOverride)
            clearOverride.IsEnabled = canOverride && report.IsUserOverride;
    }

    private async Task ResolveSelectedGameLinuxPlayabilityAsync(LibraryEntry entry, CancellationToken ct)
    {
        if (_closed || _coreServices?.LinuxPlayability is not { } service) return;
        var game = entry.Game ?? (entry.SteamAppId is not null ? CreateDiscoveredSteamGame(entry) : null);
        if (game is null) return;
        try
        {
            await service.ResolveSingleAsync(game, entry.SteamAppId ?? entry.SteamMediaId, forceRefresh: false, ct);
            if (_closed || ct.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_closed && ReferenceEquals(_gamesView.SelectedItem, entry))
                    UpdateGameLinuxPlayabilityBadge(entry);
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async void MarkGameLinuxPlayableClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices?.LinuxPlayability is not { } service
            || _gamesView.SelectedItem is not LibraryEntry { Game: { Id: > 0 } game } entry)
            return;
        try
        {
            await service.SetOverrideAsync(game.Id, LinuxPlayabilityStatus.Playable, _closing.Token);
            if (_closed) return;
            UpdateGameLinuxPlayabilityBadge(entry);
            ShowToast($"Marked '{entry.Title}' as playable on Linux.");
        }
        catch (Exception ex) { ShowToast($"Could not save compatibility override: {ex.Message}"); }
    }

    private async void MarkGameLinuxUnsupportedClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices?.LinuxPlayability is not { } service
            || _gamesView.SelectedItem is not LibraryEntry { Game: { Id: > 0 } game } entry)
            return;
        try
        {
            await service.SetOverrideAsync(game.Id, LinuxPlayabilityStatus.Unsupported, _closing.Token);
            if (_closed) return;
            UpdateGameLinuxPlayabilityBadge(entry);
            ShowToast($"Marked '{entry.Title}' as unsupported on Linux.");
        }
        catch (Exception ex) { ShowToast($"Could not save compatibility override: {ex.Message}"); }
    }

    private async void ClearGameLinuxOverrideClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices?.LinuxPlayability is not { } service
            || _gamesView.SelectedItem is not LibraryEntry { Game: { Id: > 0 } game } entry)
            return;
        try
        {
            await service.SetOverrideAsync(game.Id, null, _closing.Token);
            if (_closed) return;
            UpdateGameLinuxPlayabilityBadge(entry);
            ShowToast($"Restored automatic Linux detection for '{entry.Title}'.");
        }
        catch (Exception ex) { ShowToast($"Could not clear compatibility override: {ex.Message}"); }
    }

    private async void RefreshGameLinuxPlayabilityClicked(object? sender, RoutedEventArgs e)
    {
        if (_coreServices?.LinuxPlayability is not { } service
            || _gamesView.SelectedItem is not LibraryEntry entry)
            return;
        var game = entry.Game ?? (entry.SteamAppId is not null ? CreateDiscoveredSteamGame(entry) : null);
        if (game is null) return;
        try
        {
            ShowToast($"Refreshing Linux compatibility for '{entry.Title}'…");
            var report = await service.ResolveSingleAsync(game, entry.SteamAppId ?? entry.SteamMediaId, forceRefresh: true, _closing.Token);
            if (_closed) return;
            UpdateGameLinuxPlayabilityBadge(entry);
            ShowToast($"{entry.Title}: {report.BadgeLabel}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast($"Could not refresh compatibility data: {ex.Message}"); }
    }

    private void InitializeDesktopGameDetailsHooks()
    {
        SizeChanged += (_, _) => UpdateDesktopGameDetailsColumns();
    }

    private void UpdateDesktopGameDetailsColumns()
    {
        var grid = this.FindControl<Grid>("GameDetailsTwoColGrid");
        var left = this.FindControl<StackPanel>("GameDetailsLeftCol");
        var right = this.FindControl<StackPanel>("GameDetailsRightCol");
        if (grid is null || left is null || right is null) return;

        var narrow = Bounds.Width > 0 && Bounds.Width < 920;
        if (narrow == _desktopTwoColNarrow) return;
        _desktopTwoColNarrow = narrow;

        if (narrow)
        {
            grid.ColumnDefinitions = new ColumnDefinitions("*");
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            grid.RowSpacing = 20;
            Grid.SetColumn(left, 0);
            Grid.SetRow(left, 0);
            Grid.SetColumn(right, 0);
            Grid.SetRow(right, 1);
        }
        else
        {
            grid.ColumnDefinitions = new ColumnDefinitions("2*,*");
            grid.RowDefinitions = new RowDefinitions("Auto");
            grid.RowSpacing = 0;
            Grid.SetColumn(left, 0);
            Grid.SetRow(left, 0);
            Grid.SetColumn(right, 1);
            Grid.SetRow(right, 0);
        }
    }

    private void SelectedGameScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var scroll = this.FindControl<ScrollViewer>("SelectedGameScroll");
        var heroSection = this.FindControl<StackPanel>("DesktopGameHeroSection");
        var sticky = this.FindControl<Border>("DesktopGameStickyBar");
        if (scroll is null || sticky is null) return;

        var threshold = heroSection is { Bounds.Height: > 80 } ? heroSection.Bounds.Height - 12 : 300;
        sticky.IsVisible = scroll.Offset.Y >= threshold;
    }

    private void DesktopScrollToTopClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<ScrollViewer>("SelectedGameScroll") is { } scroll)
            scroll.Offset = new Vector(0, 0);
    }

    private async void DesktopPrimaryActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _gameSession is not null || _gamesView.SelectedItem is not LibraryEntry entry) return;

        var copy = _selectedDetailCopy ?? entry.LocalCopy ?? entry.DownloadCopy ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired);
        if (entry.CanPlay)
        {
            PlayGame();
            return;
        }

        if (entry.DownloadCopy is not null && _downloads is not null)
        {
            InstallClicked(sender, e);
            return;
        }

        // Uninstalled Steam library copy -> trigger steam://install/<appId> directly like Windows "Install on Steam"
        var steamId = copy is { Store: "Steam", ExternalId.Length: > 0 } ? copy.ExternalId : entry.SteamAppId ?? entry.SteamMediaId;
        if (!string.IsNullOrWhiteSpace(steamId) && steamId.All(char.IsDigit) && _platform is not null)
        {
            await _platform.OpenPathOrUriAsync($"steam://install/{steamId}", _closing.Token);
            _status.Text = $"Requested Steam installation for {entry.Title}.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(copy?.LaunchTarget) && _platform is not null)
        {
            await _platform.OpenPathOrUriAsync(copy.LaunchTarget, _closing.Token);
        }
    }

    private void GameCopySourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingCopyCombo || sender is not ComboBox combo) return;
        if (combo.SelectedIndex < 0 || combo.SelectedIndex >= _detailCopies.Length) return;
        _selectedDetailCopy = _detailCopies[combo.SelectedIndex];
        if (_gamesView.SelectedItem is LibraryEntry entry)
        {
            ApplySelectedCopyToHeader(entry, _selectedDetailCopy);
            if (_detailLoadCts is { IsCancellationRequested: false } cts)
                _ = LoadWindowsParityAchievementsCardAsync(entry, _selectedDetailCopy, cts.Token);
        }
    }

    private void AddNoteCheckboxClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<TextBox>("InlineNotesBox") is not { } notesBox) return;
        var current = notesBox.Text ?? "";
        var prefix = current.Length > 0 && !current.EndsWith('\n') ? "\n- [ ] " : "- [ ] ";
        notesBox.Text = current + prefix;
        notesBox.CaretIndex = notesBox.Text.Length;
        notesBox.Focus();
    }

    private void PopulateDesktopGameDetailView(LibraryEntry? entry, GameMetadataSnapshot? snapshot, CancellationToken ct)
    {
        DisposeDesktopMediaVideo();
        _desktopMediaItems = [];
        _desktopMediaIndex = 0;
        _steamHistoryCandidates = [];
        _steamHistoryLoaded.Clear();
        _steamHistoryOffset = 0;
        _steamHistoryAppId = null;

        if (this.FindControl<ScrollViewer>("SelectedGameScroll") is { } scroll)
            scroll.Offset = new Vector(0, 0);
        if (this.FindControl<Border>("DesktopGameStickyBar") is { } sticky)
            sticky.IsVisible = false;

        UpdateDesktopGameDetailsColumns();

        if (entry is null)
        {
            _detailCopies = [];
            _selectedDetailCopy = null;
            UpdateGameLinuxPlayabilityBadge(null);
            return;
        }

        var game = entry.Game;
        _detailCopies = game?.SourceCopies.Where(c => !c.IsRetired).ToArray() ?? [];
        _selectedDetailCopy = entry.LocalCopy
            ?? _detailCopies.FirstOrDefault(c => c.IsInstalled)
            ?? _detailCopies.FirstOrDefault();

        // Populate START FROM copy selector
        if (this.FindControl<ComboBox>("GameCopySourceCombo") is { } copyCombo)
        {
            _syncingCopyCombo = true;
            try
            {
                if (_detailCopies.Length > 0)
                {
                    copyCombo.ItemsSource = _detailCopies.Select(c => c.DisplayLabel).ToArray();
                    var idx = _selectedDetailCopy is not null ? Array.IndexOf(_detailCopies, _selectedDetailCopy) : 0;
                    copyCombo.SelectedIndex = Math.Max(0, idx);
                    copyCombo.IsEnabled = _detailCopies.Length > 1;
                }
                else
                {
                    copyCombo.ItemsSource = new[] { entry.Source };
                    copyCombo.SelectedIndex = 0;
                    copyCombo.IsEnabled = false;
                }
            }
            finally { _syncingCopyCombo = false; }
        }

        // Populate platform icon strip (distinct store logos)
        if (this.FindControl<StackPanel>("GamePlatformIconsHost") is { } iconHost)
        {
            iconHost.Children.Clear();
            var stores = _detailCopies.Select(c => c.Store).Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            if (stores.Length == 0 && !string.IsNullOrWhiteSpace(game?.PrimaryStoreLabel))
                stores = [game!.PrimaryStoreLabel];
            var textBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush", "#F1F5F9");
            foreach (var store in stores)
            {
                var icon = StorefrontIconView.Create(store, 24, textBrush);
                ToolTip.SetTip(icon, GameCopy.StoreLabel(store));
                iconHost.Children.Add(icon);
            }
        }

        ApplySelectedCopyToHeader(entry, _selectedDetailCopy);

        // Sticky mini cover & title
        if (this.FindControl<TextBlock>("StickyGameTitle") is { } stickyTitle)
            stickyTitle.Text = entry.Title;
        if (this.FindControl<Image>("StickyMiniCover") is { } stickyCover)
        {
            stickyCover.Source = null;
            var covers = AvaloniaArtworkCache.GetCoverCandidates(game, entry.SteamAppId);
            if (covers.Count > 0)
                AvaloniaArtworkCache.LoadIntoImage(stickyCover, covers, 64, null, ct);
        }

        // Update favorite heart buttons (red filled heart when favorite, matching Windows)
        UpdateDetailFavoriteButtons(game?.IsFavorite == true);

        // Update Linux playability compatibility pill & resolve fresh report if uncached
        UpdateGameLinuxPlayabilityBadge(entry);
        _ = ResolveSelectedGameLinuxPlayabilityAsync(entry, ct);

        // Populate collapsible Details metadata table
        PopulateDetailsMetadataTable(entry, _selectedDetailCopy, snapshot);

        // Populate initial description (cached Steam HTML on disk first, else saved plain text)
        PopulateInitialDesktopDescription(entry, snapshot, ct);

        // Populate HLTB 3-column card immediately from HowLongToBeatIndex or map, auto-fetching if missing
        PopulateDesktopHltbCard(entry, ct);

        // Populate live Friends playing now + async Steam friends playtime history
        PopulateLiveFriendsStrip(entry);
        _ = LoadFriendsWhoPlayAsync(entry, ct);

        // Populate My Captures expander
        _ = LoadDesktopMyCapturesAsync(entry, ct);

        // Populate Patch notes & news banner cards
        _ = LoadDesktopGameNewsCardsAsync(entry, ct);

        // Populate compact Achievements icon strip card
        _ = LoadWindowsParityAchievementsCardAsync(entry, _selectedDetailCopy, ct);

        // Populate interactive 16:9 Media Stage (trailer + screenshots)
        _ = LoadDesktopMediaStageAsync(entry, ct);

        // Resolve Steam artwork for a selected non-Steam game (e.g. hero/logo/cover when missing)
        if (game is not null && game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
            _ = RefreshSelectedSteamArtworkAsync(entry, game, _selectedDetailCopy, ct);
    }

    private void ApplySelectedCopyToHeader(LibraryEntry entry, GameCopy? copy)
    {
        var game = entry.Game;
        var playtimeLabel = copy is { PlaytimeSeconds: > 0 } ? copy.PlaytimeLabel : (game?.PlaytimeLabel ?? "0 h");
        var lastPlayed = copy?.LastPlayedAtUtc ?? game?.LastPlayedAtUtc;

        if (this.FindControl<TextBlock>("GamePlaytimeValue") is { } pt)
            pt.Text = playtimeLabel;
        if (this.FindControl<TextBlock>("StickyPlaytimeValue") is { } spt)
            spt.Text = playtimeLabel;

        if (this.FindControl<TextBlock>("GameLastPlayedValue") is { } lp)
        {
            if (lastPlayed is { } dt)
            {
                lp.Text = $"Last played {dt.ToLocalTime():d MMM yyyy}";
                lp.IsVisible = true;
            }
            else
            {
                lp.IsVisible = false;
            }
        }

        // Primary blue Play / Install button text & enablement (matching Windows "Play" / "Install on Steam")
        string primaryLabel;
        bool primaryEnabled;
        if (entry.CanPlay)
        {
            primaryLabel = "▶  " + Loc.T("UiPlay", "Play");
            primaryEnabled = !_busy && _gameSession is null;
        }
        else if (entry.DownloadCopy is { } dlCopy)
        {
            primaryLabel = $"Install on {GameCopy.StoreLabel(dlCopy.Store)}";
            primaryEnabled = !_busy && _downloads is not null;
        }
        else if ((copy is { Store: "Steam", ExternalId.Length: > 0 } || !string.IsNullOrWhiteSpace(entry.SteamAppId)))
        {
            primaryLabel = "Install on Steam";
            primaryEnabled = !_busy;
        }
        else if (copy is not null)
        {
            primaryLabel = $"Install on {GameCopy.StoreLabel(copy.Store)}";
            primaryEnabled = false;
        }
        else
        {
            primaryLabel = Loc.T("UiPlay", "Play");
            primaryEnabled = false;
        }

        _play.Content = primaryLabel;
        _play.IsEnabled = primaryEnabled;
        if (this.FindControl<Button>("StickyPlayButton") is { } stickyPlay)
        {
            stickyPlay.Content = primaryLabel;
            stickyPlay.IsEnabled = primaryEnabled;
        }

        // 3 compact status lines under START FROM dropdown
        if (this.FindControl<TextBlock>("GameDetails") is { } avail)
        {
            avail.Text = copy is not null
                ? (copy.IsInstalled
                    ? "Installed on this computer"
                    : $"Available in {GameCopy.StoreLabel(copy.Store)} library · not installed")
                : entry.Source;
        }
        if (this.FindControl<TextBlock>("GameCopyProvenanceText") is { } prov)
        {
            var text = copy?.ProvenanceBadgeText ?? "";
            prov.Text = text;
            prov.IsVisible = !string.IsNullOrWhiteSpace(text);
        }
        if (this.FindControl<TextBlock>("GameCopyLauncherText") is { } launcher)
        {
            var text = copy?.WillLaunchWithClientText ?? "";
            launcher.Text = text;
            launcher.IsVisible = !string.IsNullOrWhiteSpace(text);
        }
    }

    private void UpdateDetailFavoriteButtons(bool isFavorite)
    {
        IBrush strokeBrush = new SolidColorBrush(Color.Parse(isFavorite ? "#F43F5E" : "#9AA4B2"));
        IBrush fillBrush = isFavorite ? strokeBrush : Brushes.Transparent;
        if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("FavoriteButtonIcon") is { } favIcon)
        {
            favIcon.Stroke = strokeBrush;
            favIcon.Fill = fillBrush;
        }
        if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("StickyFavoriteButtonIcon") is { } sfavIcon)
        {
            sfavIcon.Stroke = strokeBrush;
            sfavIcon.Fill = fillBrush;
        }
    }

    private void PopulateDetailsMetadataTable(LibraryEntry entry, GameCopy? copy, GameMetadataSnapshot? snapshot)
    {
        if (this.FindControl<Grid>("GameDetailsMetadataTable") is not { } table) return;
        table.Children.Clear();
        table.RowDefinitions.Clear();

        var palette = AvaloniaAppearanceService.Current;
        var muted = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");
        var text = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F1F5F9");

        var rows = new List<(string Label, string Value)>
        {
            ("Playtime", copy is { PlaytimeSeconds: > 0 } ? copy.PlaytimeLabel : (entry.Game?.PlaytimeLabel ?? "0 h")),
            ("Launch target", copy?.LaunchDescription ?? copy?.LaunchTarget ?? "—")
        };

        if (snapshot?.GetDisplayValue(GameMetadataField.ReleaseDate) is { Length: > 0 } rel)
            rows.Add(("Release date", rel));
        if (snapshot?.GetDisplayValue(GameMetadataField.Genres) is { Length: > 0 } genres)
            rows.Add(("Genres", genres));
        if (snapshot?.GetDisplayValue(GameMetadataField.Developers) is { Length: > 0 } devs)
            rows.Add(("Developers", devs));
        if (snapshot?.GetDisplayValue(GameMetadataField.Publishers) is { Length: > 0 } pubs)
            rows.Add(("Publishers", pubs));
        if (entry.Game?.Tags is { Length: > 0 } tags)
            rows.Add(("Tags", tags));
        if (snapshot?.GetValue(GameMetadataField.UserRating) is { Length: > 0 } ur)
            rows.Add(("Your rating", $"★ {ur}/10"));
        if (snapshot?.GetValue(GameMetadataField.ProviderRating) is { Length: > 0 } pr)
            rows.Add(("Critic rating", $"{pr}%"));
        if (!string.IsNullOrWhiteSpace(entry.Game?.Collections))
            rows.Add(("Collections", entry.Game!.Collections));

        for (var i = 0; i < rows.Count; i++)
        {
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = rows[i].Label, FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Top };
            var v = new TextBlock { Text = rows[i].Value, FontSize = 12.5, Foreground = text, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(k, i); Grid.SetColumn(k, 0);
            Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            table.Children.Add(k);
            table.Children.Add(v);
        }
    }

    private void PopulateInitialDesktopDescription(LibraryEntry entry, GameMetadataSnapshot? snapshot, CancellationToken ct)
    {
        var host = this.FindControl<StackPanel>("GameDescriptionRichHost");
        var emptyText = this.FindControl<TextBlock>("GameDescriptionFallbackEmpty");
        if (host is null) return;

        var steamId = ResolveDetailSteamAppId(entry);
        var lang = LocalizationService.SteamLanguage;
        var savedPlain = snapshot?.GetDisplayValue(GameMetadataField.Description);

        // 1. Instant hit from local disk cache (matches Windows local caching)
        if (!string.IsNullOrWhiteSpace(steamId)
            && _coreServices?.DetailsCache.TryGetDescriptionHtml(steamId, lang, out var cachedHtml, out var isFresh) == true)
        {
            SteamHtmlDescriptionRenderer.Render(host, cachedHtml, savedPlain, ct);
            if (emptyText is not null) emptyText.IsVisible = host.Children.Count == 0;
            if (isFresh) return;
        }
        else if (!string.IsNullOrWhiteSpace(savedPlain))
        {
            SteamHtmlDescriptionRenderer.Render(host, rawHtml: null, savedPlain, ct);
            if (emptyText is not null) emptyText.IsVisible = false;
        }
        else
        {
            host.Children.Clear();
            if (emptyText is not null) emptyText.IsVisible = false;
        }

        // 2. Fetch rich Steam HTML asynchronously & persist to LocalDetailsDiskCache
        if (_coreServices is { } core)
        {
            _ = FetchAndRenderRichSteamDescriptionAsync(entry, steamId, lang, savedPlain, core, ct);
        }
    }

    private async Task FetchAndRenderRichSteamDescriptionAsync(
        LibraryEntry entry,
        string? steamId,
        string lang,
        string? fallbackPlain,
        AvaloniaCoreServices core,
        CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(steamId) && entry.Game is { } game)
                steamId = await core.MediaGallery.ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false);
            if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0) return;

            if (core.DetailsCache.TryGetDescriptionHtml(steamId, lang, out var cachedHtml, out var isFresh) && isFresh)
            {
                RenderDescription(cachedHtml, fallbackPlain);
                return;
            }

            string? html = null;
            var details = await core.StoreDetails.GetSteamDetailsAsync(appId, ct).ConfigureAwait(false);
            if (details is not null && !string.IsNullOrWhiteSpace(details.DescriptionHtml))
            {
                html = details.DescriptionHtml;
            }
            else
            {
                var storeMeta = await core.SteamWebApi.GetStoreMetadataAsync(appId, ct).ConfigureAwait(false);
                if (storeMeta is not null && !string.IsNullOrWhiteSpace(storeMeta.DescriptionHtml))
                    html = storeMeta.DescriptionHtml;
            }

            if (ct.IsCancellationRequested || _closed) return;
            if (!string.IsNullOrWhiteSpace(html))
                core.DetailsCache.SaveDescriptionHtml(steamId, lang, html);

            var plain = !string.IsNullOrWhiteSpace(fallbackPlain)
                ? fallbackPlain
                : details?.Fields.GetValueOrDefault(GameMetadataField.Description);

            RenderDescription(html, plain);
        }
        catch (OperationCanceledException) { }
        catch { }

        void RenderDescription(string? html, string? plain) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;
                if (this.FindControl<StackPanel>("GameDescriptionRichHost") is { } host)
                {
                    SteamHtmlDescriptionRenderer.Render(host, html, plain, ct);
                    if (this.FindControl<TextBlock>("GameDescriptionFallbackEmpty") is { } empty)
                        empty.IsVisible = host.Children.Count == 0;
                }
            });
    }

    private void PopulateDesktopHltbCard(LibraryEntry entry, CancellationToken ct)
    {
        GameHowLongToBeat? cached = null;
        if (entry.GameId is { } gid)
        {
            if (_coreServices?.HowLongToBeatIndex.TryGet(gid, out var idxEntry) == true)
                cached = idxEntry;
            else if (_hltbByGameId.TryGetValue(gid, out var mapEntry) && mapEntry.HasAnyEstimate)
                cached = mapEntry;
        }

        ApplyHltbValuesToCard(cached, statusText: null);

        // Auto-fetch HLTB if not cached and not in 14-day negative cache (matching Windows MainViewModel.QuickWins)
        if (cached is null && entry.GameId is { } fetchGid && _session is not null
            && _coreServices?.HowLongToBeatIndex.IsNegativeCacheFresh(fetchGid) != true)
        {
            _ = AutoFetchHltbAsync(entry, fetchGid, forceRefresh: false, ct);
        }
    }

    private void ApplyHltbValuesToCard(GameHowLongToBeat? hltb, string? statusText)
    {
        if (this.FindControl<TextBlock>("HltbMainValue") is { } main)
            main.Text = hltb?.MainStoryLabel is { Length: > 0 } m ? m : "—";
        if (this.FindControl<TextBlock>("HltbExtraValue") is { } extra)
            extra.Text = hltb?.MainExtraLabel is { Length: > 0 } ex ? ex : "—";
        if (this.FindControl<TextBlock>("HltbCompletionistValue") is { } comp)
            comp.Text = hltb?.CompletionistLabel is { Length: > 0 } c ? c : "—";
        if (this.FindControl<TextBlock>("HltbStatusText") is { } status)
        {
            status.Text = statusText ?? "";
            status.IsVisible = !string.IsNullOrWhiteSpace(statusText);
        }
    }

    private async Task AutoFetchHltbAsync(LibraryEntry entry, long gameId, bool forceRefresh, CancellationToken ct)
    {
        if (_session is not { } session) return;
        try
        {
            if (forceRefresh)
                Dispatcher.UIThread.Post(() => ApplyHltbValuesToCard(null, "Searching HowLongToBeat…"));

            using var hltb = new HowLongToBeatService(session.Store);
            var result = await hltb.GetOrFetchAsync(gameId, entry.Title, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _closed) return;

            if (result is not null && result.HasAnyEstimate)
            {
                _coreServices?.HowLongToBeatIndex.Set(result);
                if (_hltbByGameId is Dictionary<long, GameHowLongToBeat> map) map[gameId] = result;
                else _hltbByGameId = new Dictionary<long, GameHowLongToBeat>(_hltbByGameId) { [gameId] = result };

                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_gamesView.SelectedItem, entry))
                        ApplyHltbValuesToCard(result, null);
                    if (_viewMode == LibraryViewMode.Table) RebuildTableView();
                });
            }
            else
            {
                try
                {
                    await session.Store.RecordHowLongToBeatNotFoundAsync(gameId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                    if (_coreServices?.HowLongToBeatIndex is { } index)
                        await index.LoadAsync(ct).ConfigureAwait(false);
                }
                catch { }
                if (forceRefresh)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(_gamesView.SelectedItem, entry))
                            ApplyHltbValuesToCard(null, "No HowLongToBeat match found.");
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (forceRefresh)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_gamesView.SelectedItem, entry))
                        ApplyHltbValuesToCard(null, $"Lookup failed: {ex.Message}");
                });
            }
        }
    }

    private async Task LoadWindowsParityAchievementsCardAsync(LibraryEntry entry, GameCopy? preferredCopy, CancellationToken ct)
    {
        var section = this.FindControl<Border>("AchievementsSection");
        var summaryText = this.FindControl<TextBlock>("GameAchievementsSummaryText");
        var progressBar = this.FindControl<ProgressBar>("GameAchievementsProgressBar");
        var percentText = this.FindControl<TextBlock>("GameAchievementsPercentText");
        var seeAllBtn = this.FindControl<Button>("SeeAllAchievementsTileButton");
        var seeAllText = this.FindControl<TextBlock>("SeeAllAchievementsTileText");
        var host = this.FindControl<UniformGrid>("GameAchievementsHost");
        if (section is null || summaryText is null || progressBar is null || host is null) return;

        if (_session is not { } session || entry.Game is not { } game)
        {
            section.IsVisible = false;
            return;
        }

        var copies = game.SourceCopies.Where(c => !c.IsRetired && c.Id > 0).ToArray();
        if (copies.Length == 0)
        {
            section.IsVisible = false;
            return;
        }

        section.IsVisible = true;
        summaryText.Text = "Loading…";
        progressBar.Value = 0;
        if (percentText is not null) percentText.Text = "";
        host.Children.Clear();

        try
        {
            var orderedCopies = preferredCopy is { Id: > 0 }
                ? new[] { preferredCopy }.Concat(copies.Where(c => c.Id != preferredCopy.Id)).ToArray()
                : copies;

            List<GameAchievement> chosen = [];
            foreach (var copy in orderedCopies)
            {
                var view = await session.Store.GetAchievementViewAsync(copy.Id, ct).ConfigureAwait(false);
                if (view.Achievements.Count > 0)
                {
                    chosen = view.Achievements.ToList();
                    break;
                }
            }

            if (ct.IsCancellationRequested || _closed) return;

            var total = chosen.Count;
            var unlocked = chosen.Count(a => a.IsUnlocked);
            var pct = total > 0 ? Math.Clamp(unlocked * 100.0 / total, 0, 100) : 0;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;

                var palette = AvaloniaAppearanceService.Current;
                var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#242830");
                var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#3A4150");
                var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");

                summaryText.Text = total > 0 ? $"{unlocked} of {total} unlocked" : "No achievements synced";
                progressBar.Value = pct;
                if (percentText is not null)
                    percentText.Text = total > 0 ? $"{Math.Round(pct)} % complete" : "Open Achievements to sync";
                if (seeAllBtn is not null) seeAllBtn.IsVisible = true;
                if (seeAllText is not null) seeAllText.Text = total > 0 ? $"See all\n({total})" : "See all";

                host.Children.Clear();
                var previewItems = chosen.OrderByDescending(a => a.IsUnlocked).ThenBy(a => a.RarityPercent ?? 100.0).Take(6).ToArray();
                host.Columns = Math.Max(1, previewItems.Length);
                foreach (var ach in previewItems)
                {
                    var img = new Image
                    {
                        Stretch = Stretch.UniformToFill,
                        Opacity = ach.IsUnlocked ? 1.0 : 0.4
                    };
                    var fallback = new TextBlock
                    {
                        Text = ach.IsUnlocked ? "★" : "🔒",
                        FontSize = 18,
                        Foreground = mutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };

                    var candidates = new List<string>();
                    var iconUrl = ach.IconUrl;
                    if (!string.IsNullOrWhiteSpace(iconUrl))
                    {
                        var cachedPath = _coreServices?.AchievementIcons.GetCachedPath(iconUrl);
                        if (!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath))
                            candidates.Add(cachedPath);
                        candidates.Add(iconUrl);
                    }
                    if (candidates.Count > 0)
                    {
                        AvaloniaArtworkCache.LoadIntoImage(img, candidates, 64, loaded => fallback.IsVisible = !loaded, ct);
                    }

                    var tile = new Border
                    {
                        Height = 62,
                        Margin = new Thickness(0, 0, 6, 0),
                        CornerRadius = new CornerRadius(4),
                        Background = raisedBrush,
                        BorderBrush = lineBrush,
                        BorderThickness = new Thickness(1),
                        ClipToBounds = true,
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = new Grid { Children = { fallback, img } }
                    };
                    var tip = string.IsNullOrWhiteSpace(ach.Description)
                        ? ach.Name
                        : $"{ach.Name}\n{ach.Description}";
                    ToolTip.SetTip(tile, tip);
                    tile.PointerPressed += (_, _) => AchievementsClicked(null, new RoutedEventArgs());
                    host.Children.Add(tile);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadDesktopMediaStageAsync(LibraryEntry entry, CancellationToken ct)
    {
        var section = this.FindControl<StackPanel>("MediaGallerySection");
        var backdrop = this.FindControl<Image>("DesktopMediaBackdropImage");
        var status = this.FindControl<TextBlock>("DesktopMediaStatusText");
        if (section is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            section.IsVisible = true;
            if (status is not null) { status.Text = "Loading media…"; status.IsVisible = true; }
            if (backdrop is not null)
            {
                var heroes = AvaloniaArtworkCache.GetHeroCandidates(entry.Game, entry.SteamAppId);
                if (heroes.Count > 0) AvaloniaArtworkCache.LoadIntoImage(backdrop, heroes, 640, null, ct);
            }
        });

        try
        {
            var items = new List<DesktopMediaItem>();
            var steamId = ResolveDetailSteamAppId(entry);
            uint resolvedAppId = 0;
            if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out resolvedAppId) || resolvedAppId == 0)
            {
                if (entry.Game is { } gResolve && _coreServices?.MediaGallery is { } mgResolve)
                {
                    var foundId = await mgResolve.ResolveSteamAppIdAsync(gResolve, ct).ConfigureAwait(false);
                    if (uint.TryParse(foundId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0)
                    {
                        resolvedAppId = parsedId;
                        steamId = foundId;
                    }
                }
            }

            if (resolvedAppId > 0)
            {
                try
                {
                    using var trailerProvider = new SteamStoreTrailerProvider();
                    var foundTrailers = await trailerProvider.FindPlayableTrailersForAppAsync(resolvedAppId, ct).ConfigureAwait(false);
                    foreach (var t in foundTrailers.Take(3))
                    {
                        items.Add(new DesktopMediaItem(true, t.DisplayName, t.PlayableUri.AbsoluteUri, t.ThumbnailUri?.AbsoluteUri));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (entry.Game is { } g && _coreServices?.MediaGallery is { } gallery)
            {
                try
                {
                    var shots = await gallery.LoadScreenshotsAsync(g, _selectedDetailCopy, ct).ConfigureAwait(false);
                    foreach (var shot in shots.Take(10))
                    {
                        var src = !string.IsNullOrWhiteSpace(shot.Asset.LocalPath) && File.Exists(shot.Asset.LocalPath)
                            ? shot.Asset.LocalPath
                            : shot.Asset.SourceUri?.AbsoluteUri;
                        if (!string.IsNullOrWhiteSpace(src) && !items.Any(x => string.Equals(x.SourceUrl, src, StringComparison.OrdinalIgnoreCase)))
                            items.Add(new DesktopMediaItem(false, entry.Title, src, src));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (items.All(i => i.IsVideo) && uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var shotAppId) && shotAppId > 0)
            {
                try
                {
                    using var search = new SteamStoreAppSearchService();
                    var mediaMatch = await search.GetFeaturedOfferMediaAsync(shotAppId, "US", ct).ConfigureAwait(false);
                    if (mediaMatch?.StoreScreenshotUrls is { Count: > 0 } urls)
                    {
                        foreach (var url in urls.Take(8))
                        {
                            if (!string.IsNullOrWhiteSpace(url))
                                items.Add(new DesktopMediaItem(false, entry.Title, url, url));
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (ct.IsCancellationRequested || _closed) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;
                _desktopMediaItems = items;
                _desktopMediaIndex = 0;
                if (items.Count == 0)
                {
                    if (status is not null) { status.Text = "No screenshots or trailers available"; status.IsVisible = true; }
                    if (this.FindControl<ContentControl>("DesktopMediaStageHost") is { } host) host.Content = null;
                    UpdateDesktopMediaChrome();
                }
                else
                {
                    if (status is not null) status.IsVisible = false;
                    RenderDesktopMediaItem(ct);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void RenderDesktopMediaItem(CancellationToken ct)
    {
        DisposeDesktopMediaVideo();
        var host = this.FindControl<ContentControl>("DesktopMediaStageHost");
        if (host is null || _desktopMediaItems.Count == 0) return;

        _desktopMediaIndex = ((_desktopMediaIndex % _desktopMediaItems.Count) + _desktopMediaItems.Count) % _desktopMediaItems.Count;
        var item = _desktopMediaItems[_desktopMediaIndex];
        var status = this.FindControl<TextBlock>("DesktopMediaStatusText");
        if (status is not null) status.IsVisible = false;

        if (item.IsVideo)
        {
            var grid = new Grid();
            if (!string.IsNullOrWhiteSpace(item.ThumbnailUrl))
            {
                var poster = new Image { Stretch = Stretch.UniformToFill };
                AvaloniaArtworkCache.LoadIntoImage(poster, [item.ThumbnailUrl], 640, null, ct);
                grid.Children.Add(poster);
            }
            var surface = new VideoSurface { MuteAndLoop = true };
            surface.SetVolume(_desktopMediaMuted ? 0 : 45);
            surface.PlaybackFailed += error =>
            {
                if (status is null || ct.IsCancellationRequested || _desktopMediaVideo != surface) return;
                status.Text = error;
                status.IsVisible = true;
            };
            surface.SetSource(item.SourceUrl);
            _desktopMediaVideo = surface;
            grid.Children.Add(surface);
            host.Content = grid;
        }
        else
        {
            var img = new Image
            {
                Stretch = Stretch.UniformToFill,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AvaloniaArtworkCache.LoadIntoImage(img, [item.SourceUrl, item.ThumbnailUrl ?? ""], 780, null, ct);
            img.PointerPressed += (_, _) => OpenDesktopScreenshotLightbox(item.SourceUrl);
            host.Content = img;
        }

        UpdateDesktopMediaChrome();
    }

    private void UpdateDesktopMediaChrome()
    {
        var count = _desktopMediaItems.Count;
        var isVideo = count > 0 && _desktopMediaIndex >= 0 && _desktopMediaIndex < count && _desktopMediaItems[_desktopMediaIndex].IsVideo;

        if (this.FindControl<Button>("DesktopMediaPrevButton") is { } prev) prev.IsVisible = count > 1;
        if (this.FindControl<Button>("DesktopMediaNextButton") is { } next) next.IsVisible = count > 1;
        if (this.FindControl<Button>("DesktopMediaMuteButton") is { } mute)
        {
            mute.IsVisible = isVideo;
            if (this.FindControl<global::Avalonia.Controls.Shapes.Path>("DesktopMediaMuteIcon") is { } icon)
            {
                icon.Data = Geometry.Parse(_desktopMediaMuted
                    ? "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 L21,15 M21,9 L16,15"
                    : "M3,9 H7 L12,5 V19 L7,15 H3 Z M15.5,8.5 A4.5,4.5 0 0 1 15.5,15.5 M18.5,6 A8,8 0 0 1 18.5,18");
            }
        }
        if (this.FindControl<StackPanel>("DesktopMediaDotsHost") is { } dots)
        {
            dots.Children.Clear();
            var palette = AvaloniaAppearanceService.Current;
            var accent = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#3B82F6");
            var line = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#4B5563");
            for (var i = 0; i < Math.Min(count, 10); i++)
            {
                var idx = i;
                var active = i == _desktopMediaIndex;
                var pill = new Border
                {
                    Width = active ? 18 : 8,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = active ? accent : line,
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                pill.PointerPressed += (_, _) =>
                {
                    _desktopMediaIndex = idx;
                    RenderDesktopMediaItem(_detailLoadCts?.Token ?? _closing.Token);
                };
                dots.Children.Add(pill);
            }
        }
    }

    private void DesktopMediaPrevClicked(object? sender, RoutedEventArgs e)
    {
        if (_desktopMediaItems.Count <= 1) return;
        _desktopMediaIndex--;
        RenderDesktopMediaItem(_detailLoadCts?.Token ?? _closing.Token);
    }

    private void DesktopMediaNextClicked(object? sender, RoutedEventArgs e)
    {
        if (_desktopMediaItems.Count <= 1) return;
        _desktopMediaIndex++;
        RenderDesktopMediaItem(_detailLoadCts?.Token ?? _closing.Token);
    }

    private void DesktopMediaMuteClicked(object? sender, RoutedEventArgs e)
    {
        _desktopMediaMuted = !_desktopMediaMuted;
        _desktopMediaVideo?.SetMuted(_desktopMediaMuted);
        _desktopMediaVideo?.SetVolume(_desktopMediaMuted ? 0 : 45);
        UpdateDesktopMediaChrome();
    }

    private void DisposeDesktopMediaVideo()
    {
        if (_desktopMediaVideo is not null)
        {
            try { _desktopMediaVideo.SetSource(null); } catch { }
            _desktopMediaVideo = null;
        }
    }

    private void OpenDesktopScreenshotLightbox(string imageUrl)
    {
        var win = new Window
        {
            Title = (_gamesView.SelectedItem as LibraryEntry)?.Title ?? "Media",
            Width = 1120,
            Height = 680,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#0B0D11"))
        };
        var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(16) };
        AvaloniaArtworkCache.LoadIntoImage(img, [imageUrl], 1920, null, _closing.Token);
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.Content = img;
        _ = ShowOwnedDialogAsync(win);
    }

    private async Task LoadDesktopMyCapturesAsync(LibraryEntry entry, CancellationToken ct)
    {
        var host = this.FindControl<StackPanel>("DesktopMyCapturesHost");
        if (host is null) return;
        host.Children.Clear();

        if (_session is not { } session || entry.GameId is not { } gid)
        {
            host.Children.Add(new TextBlock { Text = "No personal captures found.", FontSize = 12, Foreground = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "MutedBrush", "#9AA4B2") });
            return;
        }

        try
        {
            var media = await session.Store.GetGameMediaPageAsync(gid, 0, 24, ct).ConfigureAwait(false);
            var captures = media
                .Where(m => m.Asset.Kind is GameMediaKind.PersonalScreenshot or GameMediaKind.PersonalClip
                    && !string.IsNullOrWhiteSpace(m.Asset.LocalPath)
                    && File.Exists(m.Asset.LocalPath))
                .Take(8)
                .ToArray();
            if (ct.IsCancellationRequested || _closed) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;
                host.Children.Clear();
                var palette = AvaloniaAppearanceService.Current;
                var muted = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");
                if (captures.Length == 0)
                {
                    host.Children.Add(new TextBlock { Text = "No captures recorded for this game yet.", FontSize = 12, Foreground = muted });
                    return;
                }
                foreach (var cap in captures)
                {
                    var path = cap.Asset.LocalPath!;
                    var thumb = new Image { Width = 52, Height = 32, Stretch = Stretch.UniformToFill };
                    AvaloniaArtworkCache.LoadIntoImage(thumb, [path], 104, null, ct);
                    var row = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(6, 4),
                        Content = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                new Border { Width = 52, Height = 32, CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = thumb },
                                new TextBlock { Text = Path.GetFileName(path), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
                            }
                        }
                    };
                    row.Click += (_, _) => OpenDesktopScreenshotLightbox(path);
                    host.Children.Add(row);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadDesktopGameNewsCardsAsync(LibraryEntry entry, CancellationToken ct)
    {
        var section = this.FindControl<StackPanel>("DesktopGameNewsSection");
        var host = this.FindControl<StackPanel>("DesktopGameNewsHost");
        if (section is null || host is null) return;

        var steamId = ResolveDetailSteamAppId(entry);
        if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0 || _coreServices is not { } core)
        {
            Dispatcher.UIThread.Post(() => section.IsVisible = false);
            return;
        }

        var lang = LocalizationService.SteamLanguage;
        if (core.DetailsCache.TryGetGameNews(steamId!, lang, out var cachedArticles, out var isFresh))
        {
            Dispatcher.UIThread.Post(() => RenderDesktopGameNewsCards(entry, cachedArticles, ct));
            if (isFresh) return;
        }

        try
        {
            var fresh = await core.SteamGameNews.GetAsync(appId, lang, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _closed) return;
            if (fresh.Count > 0)
                core.DetailsCache.SaveGameNews(steamId!, lang, fresh);

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;
                RenderDesktopGameNewsCards(entry, fresh, ct);
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void RenderDesktopGameNewsCards(LibraryEntry entry, IReadOnlyList<NewsArticle> articles, CancellationToken ct)
    {
        var section = this.FindControl<StackPanel>("DesktopGameNewsSection");
        var host = this.FindControl<StackPanel>("DesktopGameNewsHost");
        if (section is null || host is null) return;

        host.Children.Clear();
        if (articles.Count == 0)
        {
            section.IsVisible = false;
            return;
        }

        section.IsVisible = true;
        var heroFallback = AvaloniaArtworkCache.GetHeroCandidates(entry.Game, entry.SteamAppId);
        var lineBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "LineBrush", "#2B313D");

        foreach (var article in articles.Take(6))
        {
            var bg = new Image { Stretch = Stretch.UniformToFill };
            var imgCandidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(article.ImageUrl)) imgCandidates.Add(article.ImageUrl);
            imgCandidates.AddRange(heroFallback);
            if (imgCandidates.Count > 0)
                AvaloniaArtworkCache.LoadIntoImage(bg, imgCandidates, 480, null, ct);

            var scrim = new Border
            {
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(65, 0, 0, 0), 0),
                        new GradientStop(Color.FromArgb(180, 0, 0, 0), 0.55),
                        new GradientStop(Color.FromArgb(238, 8, 10, 14), 1)
                    }
                }
            };

            var textStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 8),
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = article.Title,
                        Foreground = Brushes.White,
                        FontSize = 13.5,
                        FontWeight = FontWeight.SemiBold,
                        MaxLines = 2,
                        TextWrapping = TextWrapping.Wrap,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = article.PublishedLabel,
                        Foreground = new SolidColorBrush(Color.Parse("#D1D5DB")),
                        FontSize = 11
                    }
                }
            };

            var card = new Border
            {
                Height = 88,
                CornerRadius = new CornerRadius(6),
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new Grid { Children = { bg, scrim, textStack } }
            };
            var url = article.ArticleUrl;
            card.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                if (!string.IsNullOrWhiteSpace(url))
                    _ = OpenBrowserAsync(url);
            };
            host.Children.Add(card);
        }
    }

    private void PopulateLiveFriendsStrip(LibraryEntry entry)
    {
        var card = this.FindControl<Border>("DesktopLiveFriendsCard");
        var label = this.FindControl<TextBlock>("DesktopLiveFriendsLabel");
        var avatars = this.FindControl<WrapPanel>("DesktopLiveFriendsAvatars");
        if (card is null || label is null || avatars is null) return;

        var playing = GetFriendsPlayingGame(entry);
        if (playing.Count == 0)
        {
            card.IsVisible = false;
            return;
        }

        card.IsVisible = true;
        label.Text = playing.Count == 1
            ? $"{playing[0].Name} is playing now"
            : $"{playing.Count} friends playing now";
        avatars.Children.Clear();
        foreach (var friend in playing.Take(8))
        {
            avatars.Children.Add(CreateSmallFriendAvatar(friend.Name, friend.AvatarPath, 28));
        }
    }

    private async Task LoadFriendsWhoPlayAsync(LibraryEntry entry, CancellationToken ct)
    {
        var section = this.FindControl<StackPanel>("DesktopFriendsWhoPlaySection");
        var host = this.FindControl<StackPanel>("DesktopFriendsWhoPlayHost");
        var moreBtn = this.FindControl<Button>("DesktopCheckMoreFriendsButton");
        if (section is null || host is null || moreBtn is null) return;

        var playingNow = GetFriendsPlayingGame(entry);
        var steamId = ResolveDetailSteamAppId(entry);
        _steamHistoryAppId = steamId;

        if (_coreServices is { } core && !string.IsNullOrWhiteSpace(steamId) && steamId.All(char.IsDigit))
        {
            _steamHistoryCandidates = core.Friends.Friends
                .Where(f => f.Accounts.Any(a => a.Provider.Equals("Steam", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(a.ExternalId)))
                .ToList();
        }
        else
        {
            _steamHistoryCandidates = [];
        }

        Dispatcher.UIThread.Post(() =>
        {
            host.Children.Clear();
            foreach (var f in playingNow)
                host.Children.Add(BuildFriendWhoPlaysRow(f.Name, f.AvatarPath, "Playing now"));
            section.IsVisible = playingNow.Count > 0 || _steamHistoryCandidates.Count > 0;
            moreBtn.IsVisible = _steamHistoryCandidates.Count > 0;
            moreBtn.IsEnabled = true;
            moreBtn.Content = "Check more friends";
        });

        if (_steamHistoryCandidates.Count > 0)
            await ScanNextFriendPlaytimeBatchAsync(entry, ct);
    }

    private async void DesktopCheckMoreFriendsClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry) return;
        await ScanNextFriendPlaytimeBatchAsync(entry, _detailLoadCts?.Token ?? _closing.Token);
    }

    private async Task ScanNextFriendPlaytimeBatchAsync(LibraryEntry entry, CancellationToken ct)
    {
        if (_coreServices is not { } core || string.IsNullOrWhiteSpace(_steamHistoryAppId)) return;
        var moreBtn = this.FindControl<Button>("DesktopCheckMoreFriendsButton");
        if (moreBtn is not null)
        {
            moreBtn.IsEnabled = false;
            moreBtn.Content = "Checking friends…";
        }

        try
        {
            if (!uint.TryParse(_steamHistoryAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
                return;

            var webSession = await core.SteamCredentials.GetWebSessionAsync(ct).ConfigureAwait(false);
            var apiKey = await core.SteamCredentials.GetApiKeyAsync(ct).ConfigureAwait(false);
            var webToken = webSession?.AuthorizationToken;
            if (string.IsNullOrWhiteSpace(webToken) && string.IsNullOrWhiteSpace(apiKey))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (moreBtn is not null) moreBtn.IsVisible = false;
                });
                return;
            }

            var batch = _steamHistoryCandidates.Skip(_steamHistoryOffset).Take(16).ToArray();
            _steamHistoryOffset += batch.Length;

            foreach (var friend in batch)
            {
                if (ct.IsCancellationRequested) return;
                var steamAcc = friend.Accounts.FirstOrDefault(a => a.Provider.Equals("Steam", StringComparison.OrdinalIgnoreCase));
                if (steamAcc is null || string.IsNullOrWhiteSpace(steamAcc.ExternalId)) continue;
                try
                {
                    var minutes = await core.SteamWebApi.GetFriendPlaytimeAsync(
                        webToken, apiKey, steamAcc.ExternalId, appId, ct).ConfigureAwait(false);
                    if (minutes is > 0)
                    {
                        _steamHistoryLoaded.Add(new FriendPlayHistoryItem(
                            friend.Name,
                            friend.AvatarPath,
                            minutes.Value / 60.0));
                    }
                }
                catch { }
            }

            if (ct.IsCancellationRequested || _closed) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || !ReferenceEquals(_gamesView.SelectedItem, entry)) return;
                var host = this.FindControl<StackPanel>("DesktopFriendsWhoPlayHost");
                var section = this.FindControl<StackPanel>("DesktopFriendsWhoPlaySection");
                if (host is null || section is null) return;

                host.Children.Clear();
                foreach (var f in GetFriendsPlayingGame(entry))
                    host.Children.Add(BuildFriendWhoPlaysRow(f.Name, f.AvatarPath, "Playing now"));
                foreach (var item in _steamHistoryLoaded.OrderByDescending(x => x.Hours))
                    host.Children.Add(BuildFriendWhoPlaysRow(item.Name, item.AvatarPath, $"Playtime: {item.Hours:0.0} h"));

                var hasMore = _steamHistoryOffset < _steamHistoryCandidates.Count;
                if (moreBtn is not null)
                {
                    moreBtn.IsVisible = hasMore;
                    moreBtn.IsEnabled = hasMore;
                    moreBtn.Content = "Check more friends";
                }
                section.IsVisible = host.Children.Count > 0 || hasMore;
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (moreBtn is not null) { moreBtn.IsEnabled = true; moreBtn.Content = "Check more friends"; }
            });
        }
    }

    private IReadOnlyList<FriendEntry> GetFriendsPlayingGame(LibraryEntry entry)
    {
        if (_coreServices?.Friends is not { } friends) return [];
        return friends.Friends.Where(f =>
            f.IsPlaying
            && (f.LinkedGameId == entry.GameId
                || (!string.IsNullOrWhiteSpace(f.GameTitle) && string.Equals(f.GameTitle, entry.Title, StringComparison.OrdinalIgnoreCase))))
            .ToArray();
    }

    private Control BuildFriendWhoPlaysRow(string name, string? avatarPath, string subtitle)
    {
        var palette = AvaloniaAppearanceService.Current;
        var surface = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1B1F27");
        var line = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#2B313D");
        var text = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F1F5F9");
        var muted = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");

        return new Border
        {
            Background = surface,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    CreateSmallFriendAvatar(name, avatarPath, 32),
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = text },
                            new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = muted }
                        }
                    }
                }
            }
        };
    }

    private Control CreateSmallFriendAvatar(string name, string? avatarPath, double size)
    {
        var initial = string.IsNullOrWhiteSpace(name) ? "?" : char.ToUpperInvariant(name.Trim()[0]).ToString();
        var fallback = new TextBlock
        {
            Text = initial,
            FontSize = size * 0.42,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var img = new Image { Stretch = Stretch.UniformToFill };
        if (!string.IsNullOrWhiteSpace(avatarPath))
            AvaloniaArtworkCache.LoadIntoImage(img, [avatarPath], (int)(size * 2), ok => fallback.IsVisible = !ok, _closing.Token);

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "RaisedBrush", "#2D3340"),
            ClipToBounds = true,
            Child = new Grid { Children = { fallback, img } }
        };
    }

    private static string? ResolveDetailSteamAppId(LibraryEntry entry) =>
        entry.SteamAppId
        ?? entry.SteamMediaId
        ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam" && !string.IsNullOrWhiteSpace(c.ExternalId))?.ExternalId
        ?? entry.Game?.MediaSteamAppId;

    private void StartBackgroundSteamArtworkLookup()
    {
        if (_closed || _coreServices?.MediaGallery is null) return;
        if (_steamArtworkTimer is null)
        {
            _steamArtworkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _steamArtworkTimer.Tick += SteamArtworkTimer_Tick;
        }
        _steamArtworkTimer.Stop();
        _steamArtworkTimer.Start();
    }

    private async void SteamArtworkTimer_Tick(object? sender, EventArgs e)
    {
        _steamArtworkTimer?.Stop();
        if (_closed || _loadingSteamArtwork || _closing.IsCancellationRequested || _coreServices?.MediaGallery is not { } gallery)
            return;

        const int batchSize = 8;
        var viewportIds = GetVisibleViewportGameIds();
        var games = _visibleEntries
            .Concat(_entries)
            .Select(entry => entry.Game)
            .Where(game => game is not null)
            .Cast<Game>()
            .DistinctBy(game => game.Id)
            .Where(game => CoreMediaGalleryService.NeedsBackgroundArtworkLookup(game)
                && !_searchedSteamArtwork.Contains((game.Id, game.StableId, game.Title)))
            .OrderByDescending(game => viewportIds.Contains(game.Id))
            .Take(batchSize)
            .ToArray();
        if (games.Length == 0) return;

        var token = _closing.Token;
        var resolvedSteamById = new Dictionary<long, string>();
        var storeArtworkMatchedIds = new HashSet<long>();
        _loadingSteamArtwork = true;
        try
        {
            var continueSearch = true;
            foreach (var game in games)
            {
                try
                {
                    var epicMatched = false;
                    if (game.Copies.FirstOrDefault(c => c is { Store: "Epic", IsRetired: false }
                        && (GameArtworkResolver.StoreCover(c) is null || GameArtworkResolver.StoreBackground(c) is null)) is { } epicCopy)
                    {
                        if (await gallery.ResolveEpicArtworkAsync(epicCopy, token).ConfigureAwait(false))
                        {
                            storeArtworkMatchedIds.Add(game.Id);
                            epicMatched = true;
                        }
                    }

                    string? steamAppId = null;
                    if (!epicMatched && game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
                    {
                        var copy = game.Copies.FirstOrDefault(c => !c.IsRetired && !string.IsNullOrWhiteSpace(c.SourceTitle));
                        steamAppId = await gallery.ResolveSteamArtworkAsync(game, copy, token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(steamAppId))
                            resolvedSteamById[game.Id] = steamAppId;
                    }
                    if (!epicMatched && string.IsNullOrWhiteSpace(steamAppId) && game.Copies.FirstOrDefault(c => c is { Store: "GOG", IsRetired: false }
                        && (GameArtworkResolver.StoreCover(c) is null || GameArtworkResolver.StoreBackground(c) is null)) is { } gogCopy)
                    {
                        if (await gallery.ResolveGogArtworkAsync(gogCopy, token).ConfigureAwait(false) is not null)
                            storeArtworkMatchedIds.Add(game.Id);
                    }
                }
                catch (Exception error) when (error is MediaPolicyDeniedException
                    || error is OperationCanceledException and not { InnerException: TimeoutException })
                {
                    continueSearch = false;
                    break;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                    or InvalidOperationException or SqliteException or OperationCanceledException) { }
                _searchedSteamArtwork.Add((game.Id, game.StableId, game.Title));
            }

            if ((resolvedSteamById.Count > 0 || storeArtworkMatchedIds.Count > 0) && !token.IsCancellationRequested && !_closed)
            {
                var updatedGames = new Dictionary<long, Game>();
                if (storeArtworkMatchedIds.Count > 0 && _session is { } session)
                {
                    try
                    {
                        var allGames = await session.Store.GetGamesAsync("", "includingHidden", LaunchLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId, token).ConfigureAwait(false);
                        foreach (var refreshed in allGames)
                        {
                            if (storeArtworkMatchedIds.Contains(refreshed.Id) || resolvedSteamById.ContainsKey(refreshed.Id))
                                updatedGames[refreshed.Id] = refreshed;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch { }
                }

                foreach (var game in games)
                {
                    if (!updatedGames.ContainsKey(game.Id) && resolvedSteamById.TryGetValue(game.Id, out var appId))
                        updatedGames[game.Id] = game with { MediaSteamAppId = appId };
                }

                if (updatedGames.Count > 0 && !token.IsCancellationRequested && !_closed)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!_closed && !token.IsCancellationRequested)
                            ApplyResolvedArtworkInPlace(updatedGames);
                    });
                }
            }
            if (continueSearch && !token.IsCancellationRequested && !_closed)
                Dispatcher.UIThread.Post(StartBackgroundSteamArtworkLookup);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _loadingSteamArtwork = false;
        }
    }

    private async Task RefreshSelectedSteamArtworkAsync(LibraryEntry entry, Game game, GameCopy? copy, CancellationToken ct)
    {
        if (_coreServices?.MediaGallery is not { } gallery) return;
        try
        {
            var resolved = await gallery.ResolveSteamArtworkAsync(game, copy, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved) || ct.IsCancellationRequested || _closed) return;
            var updated = new Dictionary<long, Game> { [game.Id] = game with { MediaSteamAppId = resolved } };
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closed || ct.IsCancellationRequested) return;
                ApplyResolvedArtworkInPlace(updated);
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }
}
