using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private AvaloniaConsoleBackdrop? _consoleBackdrop;
    private VideoSurface? _steamVideoBackdrop;
    private Border? _steamVideoScrim;
    private AppearanceWizardWindow? _appearanceDialog;
    private string _activeBackgroundStyle = ConsoleBackgroundCatalogCore.ThemeDefaultStyle;
    private string? _activeBackgroundImage;
    private string? _activeSteamBackgroundVideo;
    private string _activeBackgroundShading = "normal";
    private bool _steamVideoFailed;

    private void InitializeAppearanceSurface()
    {
        _consoleBackdrop = Control<AvaloniaConsoleBackdrop>("ConsoleBackdrop");
        _steamVideoBackdrop = Control<VideoSurface>("SteamVideoBackdrop");
        _steamVideoScrim = Control<Border>("SteamVideoScrim");
        _steamVideoBackdrop.MuteAndLoop = true;
        _steamVideoBackdrop.PlaybackFailed += _ => Dispatcher.UIThread.Post(() =>
        {
            _steamVideoFailed = true;
            if (_steamVideoBackdrop is not null) _steamVideoBackdrop.IsVisible = false;
            if (_steamVideoScrim is not null) _steamVideoScrim.IsVisible = false;
        });
        AvaloniaAppearanceService.Changed += OnGlobalAppearanceChanged;
        ApplyAppearanceToLibraryWindow(AvaloniaAppearanceService.Current, _activeBackgroundStyle, _activeBackgroundImage, _activeBackgroundShading, _activeSteamBackgroundVideo);
    }

    private void OnGlobalAppearanceChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            ApplyAppearanceToLibraryWindow(
                AvaloniaAppearanceService.Current,
                _activeBackgroundStyle,
                _activeBackgroundImage,
                _activeBackgroundShading,
                _activeSteamBackgroundVideo);
            RebuildSidebarGamesTree();
            RebuildRecentlyPlayedShelf();
            if (_viewMode == LibraryViewMode.Grid && _visibleEntries.Length > 0)
                RebuildCoverGrid();
            if (_showingGameDetail && _gamesView.SelectedItem is LibraryEntry selectedEntry)
                _ = LoadInlineGameAchievementsAsync(selectedEntry, _closing.Token);
        });
    }

    private void DisposeAppearanceSurface()
    {
        AvaloniaAppearanceService.Changed -= OnGlobalAppearanceChanged;
    }

    private async Task LoadProfileAppearanceAsync(CancellationToken ct)
    {
        if (_session is not { } session) return;
        await AvaloniaAppearanceService.LoadAsync(session.Store, ct);
        var style = await session.Store.GetPreferenceAsync(ConsoleBackgroundCatalogCore.PreferenceKey, ct);
        var image = await session.Store.GetPreferenceAsync(ConsoleBackgroundCatalogCore.ImagePreferenceKey, ct);
        var video = await session.Store.GetPreferenceAsync(ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey, ct);
        var shading = await session.Store.GetPreferenceAsync(ConsoleBackgroundCatalogCore.ShadingPreferenceKey, ct);

        _activeBackgroundStyle = ConsoleBackgroundCatalogCore.NormalizeStyle(style);
        _activeBackgroundImage = string.IsNullOrWhiteSpace(image) ? null : image;
        _activeSteamBackgroundVideo = string.IsNullOrWhiteSpace(video) ? null : video;
        _activeBackgroundShading = ConsoleBackgroundCatalogCore.NormalizeShading(shading);
        _steamVideoFailed = false;

        ApplyAppearanceToLibraryWindow(AvaloniaAppearanceService.Current, _activeBackgroundStyle, _activeBackgroundImage, _activeBackgroundShading, _activeSteamBackgroundVideo);
        await RefreshActiveProfileAvatarAsync(ct);
        _ = RunSteamAvatarAutoSyncAsync(session, ct);
    }

    private async Task RefreshActiveProfileAvatarAsync(CancellationToken ct)
    {
        if (_session is not { } session || _closed) return;
        var activeId = await session.Store.GetActiveLocalProfileIdAsync(ct);
        var profiles = await session.Store.GetLocalProfilesAsync(ct);
        var active = profiles.FirstOrDefault(p => p.Id == activeId);
        var avatarBtn = Control<Button>("ActiveProfileButton");
        var avatarHost = Control<ContentControl>("ActiveProfileAvatar");
        var defaultProfileBtn = this.FindControl<Button>("ProfilesButton");
        if (active is null)
        {
            avatarBtn.IsVisible = false;
            avatarHost.Content = null;
            if (defaultProfileBtn is not null) defaultProfileBtn.IsVisible = true;
            return;
        }
        var framePath = await SteamAvatarSyncCore.GetAvatarFramePathAsync(session.Store, active.Id, ct);
        avatarHost.Content = AvaloniaAvatarHelper.BuildAvatarControl(
            session.Store.AppDataRoot, active, framePath, 26, AvaloniaAppearanceService.Current);
        ToolTip.SetTip(avatarBtn, active.Name);
        avatarBtn.IsVisible = true;
        if (defaultProfileBtn is not null) defaultProfileBtn.IsVisible = false;
    }

    private async Task RunSteamAvatarAutoSyncAsync(LinuxLibrarySession session, CancellationToken ct)
    {
        try
        {
            var activeId = await session.Store.GetActiveLocalProfileIdAsync(ct);
            var profiles = await session.Store.GetLocalProfilesAsync(ct);
            var active = profiles.FirstOrDefault(p => p.Id == activeId);
            if (active is null) return;
            var policy = await new MediaPolicyService(session.Store).LoadAsync(ct);
            var updated = await SteamAvatarSyncCore.SyncIfDueAsync(
                session.Store,
                active,
                policy,
                token => SteamAvatarSyncCore.ResolveBasicSteamIdAsync(session.Store, token),
                steamId => session.Steam.FindAccountAvatarCache(steamId),
                gif => SteamAvatarSyncCore.SaveAnimatedAvatarFileAsync(session.Store, active, active.Name, gif, null, ct),
                async bytes =>
                {
                    await SteamAvatarSyncCore.SaveStillAvatarFileAsync(session.Store, active, active.Name, bytes, null, ct);
                    return true;
                },
                ct: ct);
            if (updated && !_closed)
                Dispatcher.UIThread.Post(() => _ = RefreshActiveProfileAvatarAsync(_closing.Token));
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    internal void ApplyAppearanceToLibraryWindow(
        ResolvedAppearancePalette palette,
        string backgroundStyle,
        string? backgroundImage,
        string shading,
        string? steamBackgroundVideo = null)
    {
        AvaloniaAppearanceService.ApplyToWindow(this, palette);
        var isConsole = Classes.Contains("console");
        var surfaceColor = AvaloniaAppearanceService.ParseColor(palette.Brushes["SurfaceBrush"], "#1E2127");
        var sidebarColor = AvaloniaAppearanceService.ParseColor(palette.Brushes["SidebarBrush"], "#151515");
        var canvasColor = AvaloniaAppearanceService.ParseColor(palette.Brushes["CanvasBrush"], "#101010");
        var cardAlpha = isConsole ? (byte)(palette.IsLight ? 214 : 204) : (byte)255;
        var chromeAlpha = isConsole ? (byte)(palette.IsLight ? 222 : 212) : (byte)255;

        var surfaceBrush = new SolidColorBrush(Color.FromArgb(cardAlpha, surfaceColor.R, surfaceColor.G, surfaceColor.B));
        var chromeBrush = new SolidColorBrush(Color.FromArgb(chromeAlpha, sidebarColor.R, sidebarColor.G, sidebarColor.B));
        var borderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#343A46");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F4F7");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B4BED0");
        var playBrush = AvaloniaAppearanceService.Brush(palette, "PlayBrush", "#E6E6E6");
        var playTextBrush = AvaloniaAppearanceService.Brush(palette, "PlayTextBrush", "#101010");

        Control<Border>("LibraryHeader").Background = chromeBrush;
        Control<Border>("StatusFooter").Background = chromeBrush;
        Control<Border>("GameDetailsCard").Background = isConsole ? surfaceBrush : new SolidColorBrush(canvasColor);
        Control<Border>("GameDetailsCard").BorderBrush = borderBrush;
        _gamesView.Background = Brushes.Transparent;
        Control<TextBlock>("GameSource").Foreground = mutedBrush;
        Control<TextBlock>("GameTitle").Foreground = textBrush;
        Control<TextBlock>("GameDetails").Foreground = mutedBrush;
        _status.Foreground = mutedBrush;
        _play.Background = playBrush;
        _play.Foreground = playTextBrush;

        if (_consoleBackdrop is not null)
        {
            _consoleBackdrop.IsVisible = true;
            _ = _consoleBackdrop.ConfigureAsync(palette, backgroundStyle, backgroundImage, shading, _closing.Token);
        }

        if (_steamVideoBackdrop is not null && _steamVideoScrim is not null)
        {
            var canPlayVideo = !_steamVideoFailed
                && !AvaloniaAppearanceService.HighContrast
                && !string.IsNullOrWhiteSpace(steamBackgroundVideo)
                && File.Exists(steamBackgroundVideo);
            if (canPlayVideo)
            {
                _steamVideoBackdrop.SetSource(steamBackgroundVideo);
                _steamVideoBackdrop.IsVisible = true;
                _steamVideoScrim.Background = AvaloniaAdaptiveContrast.CreateScrimBrush(palette.IsLight, canvasColor);
                _steamVideoScrim.Opacity = AdaptiveContrastCore.ApplyShading(AdaptiveContrastCore.DefaultScrimOpacity, shading);
                _steamVideoScrim.IsVisible = _steamVideoScrim.Opacity > 0.005;
                if (!string.IsNullOrWhiteSpace(backgroundImage) && File.Exists(backgroundImage))
                {
                    _ = UpdateSteamVideoScrimAsync(backgroundImage, palette.IsLight, shading, _closing.Token);
                }
            }
            else
            {
                _steamVideoBackdrop.SetSource(null);
                _steamVideoBackdrop.IsVisible = false;
                _steamVideoScrim.IsVisible = false;
            }
        }
    }

    private async Task UpdateSteamVideoScrimAsync(string fallbackImagePath, bool isLight, string shading, CancellationToken ct)
    {
        var measurement = await AvaloniaAdaptiveContrast.MeasureFileAsync(fallbackImagePath, isLight, ct);
        var opacity = AdaptiveContrastCore.ApplyShading(measurement.RecommendedScrimOpacity, shading);
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _steamVideoScrim is null || _steamVideoBackdrop is not { IsVisible: true }) return;
            _steamVideoScrim.Opacity = opacity;
            _steamVideoScrim.IsVisible = opacity > 0.005;
        });
    }

    private async Task OpenQuickChangeThemeAsync()
    {
        if (_session is not { } session || _closed) return;
        var activeId = await session.Store.GetActiveLocalProfileIdAsync(_closing.Token);
        var profiles = await session.Store.GetLocalProfilesAsync(_closing.Token);
        var active = profiles.FirstOrDefault(p => p.Id == activeId);
        await OpenAppearanceWizardAsync(active, quickThemeOnly: true);
    }

    private async void ActiveProfileAvatarClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is null || _closed) return;
        if (UseEmbeddedDesktopSections)
        {
            OpenEmbeddedProfileDashboard();
            return;
        }
        await OpenActiveProfileAppearanceWizardAsync();
    }

    private async Task OpenActiveProfileAppearanceWizardAsync()
    {
        if (_session is not { } session || _closed) return;
        await RunLibraryOperationAsync(async () =>
        {
            var activeId = await session.Store.GetActiveLocalProfileIdAsync(_closing.Token);
            var profiles = await session.Store.GetLocalProfilesAsync(_closing.Token);
            var active = profiles.FirstOrDefault(p => p.Id == activeId);
            await OpenAppearanceWizardAsync(active, quickThemeOnly: false);
        });
    }

    private void OpenEmbeddedProfileDashboard()
    {
        if (_session is not { } session || _closed) return;
        var dashboard = new DesktopProfileDashboardWindow(
            session.Store,
            onEditProfileAsync: OpenActiveProfileAppearanceWizardAsync,
            onManageProfilesAsync: OpenProfileManagerModalAsync,
            onOpenGame: game =>
            {
                var match = _entries.FirstOrDefault(e => e.Game?.Id == game.Id);
                if (match is not null) OpenGameDetailView(match);
            },
            onSurpriseMe: _ => SurpriseClicked(null, new RoutedEventArgs()))
        {
            EmbeddedHostWindow = this
        };
        EmbedSectionWindow("profile", dashboard,
            onActivate: () => dashboard.ActivateEmbedded(),
            onCleanup: () => dashboard.DeactivateEmbedded());
    }

    private async Task OpenAppearanceWizardAsync(LocalProfileInfo? profile, bool quickThemeOnly)
    {
        if (_session is not { } session || _closed || _appearanceDialog is not null) return;
        var ct = _closing.Token;
        var initialPrefs = await ReadAppearancePreferencesAsync(session.Store, profile?.Id, ct);
        var wizard = new AppearanceWizardWindow(
            session.Store,
            profile,
            quickThemeOnly,
            initialPrefs,
            steamId => session.Steam.FindAccountAvatarCache(steamId),
            (previewPalette, bgStyle, bgImage, bgShading, bgVideo) =>
                ApplyAppearanceToLibraryWindow(previewPalette, bgStyle, bgImage, bgShading, bgVideo));
        _appearanceDialog = wizard;
        _gamepadBaseline = true;
        AppearanceWizardResult? result;
        try { result = await ShowOwnedDialogAsync<AppearanceWizardResult?>(wizard); }
        finally
        {
            _appearanceDialog = null;
            if (!_closed) _gamesView.Focus();
        }
        if (_closed) return;

        if (result is { Saved: true })
        {
            var activeId = await session.Store.GetActiveLocalProfileIdAsync(ct);
            if (!string.Equals(activeId, result.ProfileId, StringComparison.Ordinal) && profile is null)
            {
                await SwitchToProfileAsync(session, result.ProfileId, ct);
            }
            else
            {
                await LoadProfileAppearanceAsync(ct);
            }
        }
        else
        {
            await LoadProfileAppearanceAsync(ct);
        }
    }

    private static async Task<Dictionary<string, string>> ReadAppearancePreferencesAsync(
        LibraryStore store,
        string? profileId,
        CancellationToken ct)
    {
        string[] keys =
        [
            AppearancePaletteCore.SurfaceKey,
            AppearancePaletteCore.AccentKey,
            AppearancePaletteCore.UserPalettesKey,
            ConsoleBackgroundCatalogCore.PreferenceKey,
            ConsoleBackgroundCatalogCore.ImagePreferenceKey,
            ConsoleBackgroundCatalogCore.ShadingPreferenceKey,
            ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey,
            ConsoleBackgroundCatalogCore.GameArtPreferenceKey,
            PersonalBackgroundScannerCore.FolderPreferenceKey,
            SteamAvatarSyncCore.FollowSteamAvatarKey,
            SteamAvatarSyncCore.AvatarFrameKey,
            UserAvatarLibraryCore.SourceHashPreferenceKey
        ];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var value = profileId is not null
                ? await store.GetLocalProfilePreferenceAsync(profileId, key, ct)
                : await store.GetPreferenceAsync(key, ct);
            if (value is not null) result[key] = value;
        }
        return result;
    }

    private async Task SwitchToProfileAsync(LinuxLibrarySession session, string nextProfileId, CancellationToken ct)
    {
        _musicSettings = null;
        UpdateConsoleMusic();
        await CloseCoreServicesAsync();
        await CloseDownloadsAsync();
        await ClosePluginsAsync();
        AvaloniaArtworkCache.Clear();
        try { await session.SwitchProfileAsync(nextProfileId, ct); }
        finally
        {
            if (!_closed && !_finishingBeforeClose)
            {
                var prefs = await session.Store.GetAllPreferencesAsync(ct);
                await OpenDownloadsAsync(session.Store);
                await OpenPluginsAsync();
                await OpenCoreServicesAsync(session, waitForInitialFriendsRefresh: true, prefetchedPreferences: prefs);
                await LoadConsoleMusicAsync();
                await LoadProfileAppearanceAsync(ct);
            }
        }
        _entries = [];
        _activeFilter = null;
        Control<Button>("FiltersButton").Content = "Filters";
        Control<TextBox>("SearchBox").Text = "";
        FilterGames();
        await RefreshLibraryAsync();
        await RefreshSidebarFacetsAsync();
    }
}
