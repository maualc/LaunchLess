using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private CancellationTokenSource? _gamePageCts;
    private VideoSurface? _gamePageTrailer;
    private string? _activeGamePageTrailerSource;
    private bool _gamePageTrailerMuted = true;

    private void StopGamePageTrailer()
    {
        _gamePageCts?.Cancel();
        _gamePageCts?.Dispose();
        _gamePageCts = null;
        if (_gamePageTrailer is not null)
        {
            _gamePageTrailer.SetSource(null);
            _gamePageTrailer = null;
        }
        _activeGamePageTrailerSource = null;
        if (_musicPausedByMedia)
        {
            _musicPausedByMedia = false;
            ApplyConsoleMusic();
        }
    }

    private Control BuildGamePageView()
    {
        StopGamePageTrailer();
        if (_selectedGame is not { } game)
            return new TextBlock { Text = "Select a game from Home, Library, or Emulation.", Classes = { "h2" } };

        _gamePageCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _gamePageCts.Token;

        _metadataSnapshots.TryGetValue(game.Id, out var snapshot);
        _hltbMap.TryGetValue(game.Id, out var cachedHltb);
        _achievementSummaries.TryGetValue(game.Id, out var achSummary);

        var isInstalled = IsGameInstalledLocally(game);
        var primaryCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired);

        // ============================================================
        // BAND 1: Full-width Hero Banner + Auto-Playing Trailer + CTAs
        // ============================================================
        var heroTrailer = new VideoSurface { MuteAndLoop = true, IsVisible = false };
        _gamePageTrailer = heroTrailer;
        _gamePageTrailerMuted = true;

        var heroImage = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.55 };
        if ((ResolveHeroPath(game) ?? ResolveCoverPath(game)) is { } heroArt && TryGetCachedBitmap(heroArt, 1280) is { } heroBmp)
            heroImage.Source = heroBmp;

        var heroGradient = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(80, 10, 13, 20), 0.0),
                    new GradientStop(Color.FromArgb(190, 10, 13, 20), 0.6),
                    new GradientStop(Color.FromArgb(245, 10, 13, 20), 1.0)
                ]
            }
        };

        var trailerMuteBtn = new Button { Content = "🔇 Unmute", Padding = new Thickness(10, 6), FontSize = 12, IsVisible = false };
        var trailerReplayBtn = new Button { Content = "↻ Replay", Padding = new Thickness(10, 6), FontSize = 12, IsVisible = false };
        var trailerFullBtn = new Button { Content = "⛶ Fullscreen", Padding = new Thickness(10, 6), FontSize = 12, IsVisible = false };
        var trailerControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16),
            Children = { trailerMuteBtn, trailerReplayBtn, trailerFullBtn }
        };

        trailerMuteBtn.Click += (_, _) =>
        {
            _gamePageTrailerMuted = !_gamePageTrailerMuted;
            heroTrailer.SetVolume(_gamePageTrailerMuted ? 0 : 80);
            trailerMuteBtn.Content = _gamePageTrailerMuted ? "🔇 Unmute" : "🔊 Mute";
            _musicPausedByMedia = !_gamePageTrailerMuted;
            ApplyConsoleMusic();
        };
        trailerReplayBtn.Click += (_, _) => heroTrailer.Seek(0);
        trailerFullBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_activeGamePageTrailerSource))
                ShowVideoLightbox($"{game.Title} — Trailer", _activeGamePageTrailerSource);
        };

        var primaryCtaBtn = new Button
        {
            Content = isInstalled ? $"▶ {Loc.T("UiPlay", "Play")}" : $"⬇ {Loc.T("UiInstall", "Install")}",
            Classes = { "accent" },
            Padding = new Thickness(24, 12),
            FontSize = 16,
            FontWeight = FontWeight.Bold
        };
        primaryCtaBtn.Click += (_, _) =>
        {
            if (isInstalled || InstallGameRequested is null) InvokePlayGame(game);
            else { _uiSounds.Play(UiSound.Confirm); InstallGameRequested.Invoke(game); }
        };

        var favBtn = new Button
        {
            Content = game.IsFavorite ? "★ Favorite" : "☆ Favorite",
            Padding = new Thickness(16, 11)
        };
        favBtn.Click += async (_, _) =>
        {
            _uiSounds.Play(UiSound.Confirm);
            await _store.SetFavoriteAsync(game.Id, !game.IsFavorite);
            await ReloadLibraryAsync();
        };

        var cloudBtn = new Button { Content = $"☁ {Loc.T("UiCloudSaves", "Cloud Saves")}", Padding = new Thickness(16, 11) };
        cloudBtn.Click += (_, _) =>
        {
            _uiSounds.Play(UiSound.OpenPanel);
            CloudSavesRequested?.Invoke(game);
        };

        var manageBtn = new Button { Content = "⚙ Manage / Proton", Padding = new Thickness(16, 11) };
        manageBtn.Click += (_, _) =>
        {
            _uiSounds.Play(UiSound.OpenPanel);
            GameOptionsRequested?.Invoke(game);
        };

        var storePageBtn = new Button { Content = $"🌐 {Loc.T("UiOpenStorePage", "Open Store Page")}", Padding = new Thickness(16, 11) };
        storePageBtn.Click += (_, _) => OpenUrlInEmbeddedBrowser(ResolveStoreUrlForGame(game));

        var badgeStrip = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        badgeStrip.Children.Add(MakeBadgePill(game.PrimaryStoreLabel, "#2A4373"));
        badgeStrip.Children.Add(MakeBadgePill(game.Platform, "#2F3A52"));
        badgeStrip.Children.Add(MakeBadgePill(isInstalled ? "Ready on Linux" : "Not installed", isInstalled ? "#1E5641" : "#4A3A28"));
        if (IsEmulatedGame(game)) badgeStrip.Children.Add(MakeBadgePill("Emulated", "#4D3375"));
        if (game.HasCompletionStatus) badgeStrip.Children.Add(MakeBadgePill(game.CompletionStatusLabel, "#3A3E52"));

        var heroInfo = new StackPanel
        {
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Bottom,
            Children =
            {
                badgeStrip,
                new TextBlock { Text = game.Title, FontSize = 36, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new WrapPanel
                {
                    ItemSpacing = 10,
                    LineSpacing = 8,
                    Children = { primaryCtaBtn, favBtn, cloudBtn, manageBtn, storePageBtn }
                }
            }
        };

        var heroRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 22,
            Margin = new Thickness(24),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        heroRow.Children.Add(CreateCoverControl(game, 168, 238));
        Grid.SetColumn(heroInfo, 1);
        heroRow.Children.Add(heroInfo);

        var band1Hero = new Border
        {
            MinHeight = 320,
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true,
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 122, 162, 247)),
            BorderThickness = new Thickness(1.2),
            Child = new Grid
            {
                Children = { heroImage, heroTrailer, heroGradient, trailerControls, heroRow }
            }
        };

        // ============================================================
        // BAND 2: Description, HowLongToBeat, PCGamingWiki & Telemetry
        // ============================================================
        var descriptionText = new TextBlock
        {
            Text = snapshot?.GetDisplayValue(GameMetadataField.Description) is { Length: > 0 } savedDesc
                ? savedDesc
                : "Loading game overview from store & IGDB metadata…",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            LineHeight = 22,
            Opacity = 0.92
        };

        var hltbText = new TextBlock
        {
            Text = cachedHltb is { HasAnyEstimate: true }
                ? $"Main Story: {cachedHltb.MainStoryLabel}\nMain + Extras: {cachedHltb.MainExtraLabel}\nCompletionist: {cachedHltb.CompletionistLabel}"
                : "No HowLongToBeat estimate cached yet.",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        var hltbLookupBtn = new Button { Content = "↻ Lookup HLTB", Padding = new Thickness(10, 6), FontSize = 12 };
        hltbLookupBtn.Click += async (_, _) =>
        {
            hltbLookupBtn.IsEnabled = false;
            hltbText.Text = $"Querying HowLongToBeat for {game.Title}…";
            try
            {
                using var hltbSvc = new HowLongToBeatService(_store);
                var fetched = await hltbSvc.GetOrFetchAsync(game.Id, game.Title, forceRefresh: true, ct: ct);
                if (fetched is { HasAnyEstimate: true })
                {
                    _hltbMap = new Dictionary<long, GameHowLongToBeat>(_hltbMap) { [game.Id] = fetched };
                    hltbText.Text = $"Main Story: {fetched.MainStoryLabel}\nMain + Extras: {fetched.MainExtraLabel}\nCompletionist: {fetched.CompletionistLabel}";
                }
                else hltbText.Text = "No HowLongToBeat match found.";
            }
            catch (Exception ex) { hltbText.Text = $"HLTB error: {ex.Message}"; }
            finally { hltbLookupBtn.IsEnabled = true; }
        };

        var pcgwText = new TextBlock { Text = "Checking PCGamingWiki…", FontSize = 13, TextWrapping = TextWrapping.Wrap };
        string? resolvedPcgwUrl = $"https://www.pcgamingwiki.com/w/index.php?search={Uri.EscapeDataString(game.Title)}";
        var pcgwBtn = new Button { Content = "Open PCGamingWiki", Padding = new Thickness(10, 6), FontSize = 12 };
        pcgwBtn.Click += (_, _) => OpenUrlInEmbeddedBrowser(resolvedPcgwUrl!);

        var hours = game.PlaytimeSeconds / 3600d;
        var lastPlayed = game.LastPlayedAtUtc is { } lp ? lp.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "Never";
        var genres = snapshot?.GetDisplayValue(GameMetadataField.Genres);
        var devs = snapshot?.GetDisplayValue(GameMetadataField.Developers);
        var release = snapshot?.GetDisplayValue(GameMetadataField.ReleaseDate);
        var telemetryLines = new List<string>
        {
            $"Playtime: {hours:0.1} h",
            $"Last played: {lastPlayed}",
            $"Status: {game.CompletionStatusLabel}"
        };
        if (!string.IsNullOrWhiteSpace(genres)) telemetryLines.Add($"Genres: {genres}");
        if (!string.IsNullOrWhiteSpace(devs)) telemetryLines.Add($"Developer: {devs}");
        if (!string.IsNullOrWhiteSpace(release)) telemetryLines.Add($"Released: {release}");

        var band2Grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,*,*"),
            ColumnSpacing = 14
        };
        band2Grid.Children.Add(MakeBandCard("Overview & Telemetry", new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = string.Join("   ·   ", telemetryLines.Take(3)), FontSize = 13, FontWeight = FontWeight.SemiBold, Opacity = 0.85, TextWrapping = TextWrapping.Wrap },
                descriptionText,
                telemetryLines.Count > 3
                    ? new TextBlock { Text = string.Join(" · ", telemetryLines.Skip(3)), FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap }
                    : new Border()
            }
        }));
        var hltbCard = MakeBandCard("HowLongToBeat", new StackPanel { Spacing = 8, Children = { hltbText, hltbLookupBtn } });
        Grid.SetColumn(hltbCard, 1);
        band2Grid.Children.Add(hltbCard);
        var pcgwCard = MakeBandCard("PCGamingWiki", new StackPanel { Spacing = 8, Children = { pcgwText, pcgwBtn } });
        Grid.SetColumn(pcgwCard, 2);
        band2Grid.Children.Add(pcgwCard);

        // ============================================================
        // BAND 3: Interactive Screenshots & Trailers Strip
        // ============================================================
        var mediaStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        mediaStrip.Children.Add(new TextBlock { Text = "Loading screenshots & trailers…", Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
        var band3Media = MakeBandCard("Screenshots & Trailers", new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = mediaStrip
        });

        // ============================================================
        // BAND 4: Achievements / Trophies Band
        // ============================================================
        var achSummaryText = new TextBlock
        {
            Text = achSummary.Total > 0
                ? $"🏆 {achSummary.Unlocked} / {achSummary.Total} unlocked ({achSummary.Percent:0}%)"
                : "No synced achievements for this game yet.",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold
        };
        var achProgressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = achSummary.Percent,
            Height = 8
        };
        var achGradeStrip = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        var achItemsHost = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        var syncAchBtn = new Button { Content = "↻ Sync Achievements", Padding = new Thickness(12, 7), FontSize = 12 };
        syncAchBtn.Click += async (_, _) =>
        {
            if (_coreServices is null || primaryCopy is null) return;
            syncAchBtn.IsEnabled = false;
            achSummaryText.Text = "Syncing achievements…";
            try
            {
                await _coreServices.AchievementSync.SyncAsync(primaryCopy, ct, forceRefresh: true);
                await ReloadLibraryAsync();
            }
            catch (Exception ex) { achSummaryText.Text = $"Sync warning: {ex.Message}"; }
            finally { syncAchBtn.IsEnabled = true; }
        };

        var band4Achievements = MakeBandCard("Achievements & Trophies", new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        achSummaryText,
                        new Border { [Grid.ColumnProperty] = 1, Child = syncAchBtn }
                    }
                },
                achProgressBar,
                achGradeStrip,
                achItemsHost
            }
        });

        // ============================================================
        // BAND 5: Personal Notes, Launch Config & Related Games
        // ============================================================
        var notesBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 84,
            MaxHeight = 140,
            PlaceholderText = Loc.T("UiNotesPlaceholder", "Write personal notes, tips, or checklists…")
        };
        var notesStatus = new TextBlock { FontSize = 11, Opacity = 0.72 };
        var saveNoteBtn = new Button { Content = Loc.T("UiSave", "Save note"), Padding = new Thickness(12, 6), FontSize = 12 };
        saveNoteBtn.Click += async (_, _) =>
        {
            await _store.SaveGameNoteAsync(game.Id, notesBox.Text ?? "", _lifetime.Token);
            notesStatus.Text = $"✓ Saved at {DateTime.Now:HH:mm}";
            _uiSounds.Play(UiSound.Success);
        };
        var oskNoteBtn = new Button { Content = "⌨ On-Screen Keyboard", Padding = new Thickness(12, 6), FontSize = 12 };
        oskNoteBtn.Click += (_, _) =>
        {
            _virtualKeyboardCustomSubmit = async text =>
            {
                notesBox.Text = text;
                await _store.SaveGameNoteAsync(game.Id, text, _lifetime.Token);
                notesStatus.Text = $"✓ Saved at {DateTime.Now:HH:mm}";
            };
            _virtualKeyboard.Open(notesBox.Text ?? "", $"Personal notes · {game.Title}", extended: true);
        };

        var launchConfigText = new TextBlock { Text = "Reading Linux / Proton configuration…", FontSize = 13, TextWrapping = TextWrapping.Wrap };
        var editRuntimeBtn = new Button { Content = "Configure Proton & Wrappers", Padding = new Thickness(12, 7), FontSize = 12 };
        editRuntimeBtn.Click += (_, _) => GameOptionsRequested?.Invoke(game);

        var relatedStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var rel in FindRelatedGames(game).Take(8))
        {
            var capturedRel = rel;
            var relCard = new Border
            {
                Width = 142,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromArgb(190, 22, 27, 38)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 120, 140, 180)),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        CreateCoverControl(capturedRel, 124, 158),
                        new TextBlock { Text = capturedRel.Title, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                }
            };
            relCard.PointerPressed += (_, _) => OpenGamePage(capturedRel);
            relatedStrip.Children.Add(relCard);
        }
        if (relatedStrip.Children.Count == 0)
            relatedStrip.Children.Add(new TextBlock { Text = "No related games matched yet.", Opacity = 0.7 });

        var notesAndConfigGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 14
        };
        notesAndConfigGrid.Children.Add(MakeBandCard("Personal Notes", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                notesBox,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { saveNoteBtn, oskNoteBtn, notesStatus } }
            }
        }));
        var configCard = MakeBandCard("Launch Configuration", new StackPanel
        {
            Spacing = 10,
            Children = { launchConfigText, editRuntimeBtn }
        });
        Grid.SetColumn(configCard, 1);
        notesAndConfigGrid.Children.Add(configCard);

        var band5Related = MakeBandCard("Related Games", new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = relatedStrip
        });

        // Kick off asynchronous enrichment for all 5 bands
        _ = PopulateGamePageAsync(
            game, primaryCopy, snapshot, ct,
            heroTrailer, trailerMuteBtn, trailerReplayBtn, trailerFullBtn,
            descriptionText, pcgwText, url => resolvedPcgwUrl = url,
            mediaStrip, achSummaryText, achProgressBar, achGradeStrip, achItemsHost,
            notesBox, launchConfigText);

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 18,
                Children =
                {
                    band1Hero,
                    band2Grid,
                    band3Media,
                    band4Achievements,
                    notesAndConfigGrid,
                    band5Related
                }
            }
        };
    }

    private async Task PopulateGamePageAsync(
        Game game,
        GameCopy? primaryCopy,
        GameMetadataSnapshot? snapshot,
        CancellationToken ct,
        VideoSurface heroTrailer,
        Button trailerMuteBtn,
        Button trailerReplayBtn,
        Button trailerFullBtn,
        TextBlock descriptionText,
        TextBlock pcgwText,
        Action<string> setPcgwUrl,
        StackPanel mediaStrip,
        TextBlock achSummaryText,
        ProgressBar achProgressBar,
        WrapPanel achGradeStrip,
        WrapPanel achItemsHost,
        TextBox notesBox,
        TextBlock launchConfigText)
    {
        try
        {
            // 1. Personal Note
            try
            {
                var note = await _store.GetGameNoteAsync(game.Id, ct);
                if (!ct.IsCancellationRequested)
                    Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) notesBox.Text = note.Content ?? ""; });
            }
            catch { }

            // 2. Launch Configuration summary
            try
            {
                var lines = new List<string>();
                if (primaryCopy is not null)
                {
                    lines.Add($"Primary copy: {GameCopy.StoreLabel(primaryCopy.Store)} ({primaryCopy.InstallState})");
                    if (!string.IsNullOrWhiteSpace(primaryCopy.StableId))
                    {
                        var rt = await _store.GetLinuxRuntimeAsync(primaryCopy.StableId, ct);
                        if (rt is not null)
                        {
                            lines.Add($"Runtime: {rt.Kind} {(string.IsNullOrWhiteSpace(rt.ProtonRuntimeId) ? "" : $"({rt.ProtonRuntimeId})")}");
                            var wrappers = new List<string>();
                            if (rt.UseGameMode == true) wrappers.Add("GameMode");
                            if (rt.UseMangoHud == true) wrappers.Add("MangoHud");
                            if (rt.UseGamescope == true) wrappers.Add("Gamescope");
                            if (rt.PreferDedicatedGpu == true) wrappers.Add("dGPU");
                            if (wrappers.Count > 0) lines.Add("Wrappers: " + string.Join(", ", wrappers));
                        }
                        else lines.Add("Runtime: Auto (global Linux defaults)");
                    }
                }
                else lines.Add("No local executable configured yet.");
                if (!ct.IsCancellationRequested)
                    Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) launchConfigText.Text = string.Join("\n", lines); });
            }
            catch { }

            // 3. Description via CoreStoreGameDetailsService / CoreIgdbEnrichmentService if not cached
            if (string.IsNullOrWhiteSpace(snapshot?.GetDisplayValue(GameMetadataField.Description)))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? desc = null;
                        var steamIdText = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
                        if (_coreServices is { } core)
                        {
                            if (uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                            {
                                var details = await core.StoreDetails.GetSteamDetailsAsync(appId, ct);
                                if (details?.Fields.TryGetValue(GameMetadataField.Description, out var d) == true)
                                    desc = d;
                            }
                            if (string.IsNullOrWhiteSpace(desc) && await core.IgdbEnrichment.IsConfiguredAsync(ct))
                            {
                                var outcome = await core.IgdbEnrichment.EnsureIgdbMetadataForGameAsync(game, primaryCopy, trigger: MediaRequestTrigger.Selection, ct: ct);
                                if (outcome.Updated)
                                {
                                    var refreshed = await _store.GetMetadataSnapshotAsync(game.Id, ct);
                                    desc = refreshed.GetDisplayValue(GameMetadataField.Description);
                                }
                            }
                        }
                        if (!ct.IsCancellationRequested)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (!ct.IsCancellationRequested)
                                    descriptionText.Text = !string.IsNullOrWhiteSpace(desc) ? desc : "No store description available offline.";
                            });
                        }
                    }
                    catch { }
                }, ct);
            }

            // 4. PCGamingWiki lookup
            _ = Task.Run(async () =>
            {
                try
                {
                    var lookupTitle = PcGamingWikiService.GetLookupTitle(game, primaryCopy) ?? game.Title;
                    var details = await PcGamingWikiService.GetDetailsAsync(lookupTitle, ct);
                    if (ct.IsCancellationRequested) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        if (details is null)
                        {
                            pcgwText.Text = "No direct PCGamingWiki match found. Use Open PCGamingWiki to search.";
                            return;
                        }
                        setPcgwUrl(details.Article.AbsoluteUri);
                        var lines = details.Technical.Take(4).Select(t => { var p = t.ToDisplay(); return $"{p.Key}: {p.Value}"; }).ToList();
                        if (details.GetSavePaths(primaryCopy?.Store) is { Length: > 0 } savePath)
                            lines.Add($"Saves: {savePath}");
                        pcgwText.Text = lines.Count > 0 ? string.Join("\n", lines) : details.Article.AbsoluteUri;
                    });
                }
                catch
                {
                    Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) pcgwText.Text = "PCGamingWiki unavailable offline."; });
                }
            }, ct);

            // 5. Media Gallery (Screenshots & Trailers) + Auto-playing Band 1 Hero Trailer
            _ = PopulateGameMediaAndTrailerAsync(game, primaryCopy, ct, heroTrailer, trailerMuteBtn, trailerReplayBtn, trailerFullBtn, mediaStrip);

            // 6. Achievements Band (grades + rarest + AchievementIconCache)
            await PopulateGameAchievementsBandAsync(game, primaryCopy, ct, achSummaryText, achProgressBar, achGradeStrip, achItemsHost);
        }
        catch (OperationCanceledException) { }
    }

    private async Task PopulateGameMediaAndTrailerAsync(
        Game game,
        GameCopy? primaryCopy,
        CancellationToken ct,
        VideoSurface heroTrailer,
        Button trailerMuteBtn,
        Button trailerReplayBtn,
        Button trailerFullBtn,
        StackPanel mediaStrip)
    {
        try
        {
            var trailers = new List<(string Label, string Source)>();
            var screenshots = new List<(string Label, string Source, bool IsLocal)>();

            var savedMedia = await _store.GetGameMediaPageAsync(game.Id, 0, 24, ct);
            foreach (var item in savedMedia)
            {
                var asset = item.Asset;
                if (asset.Kind is GameMediaKind.Trailer or GameMediaKind.PersonalClip)
                {
                    var src = !string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath)
                        ? asset.LocalPath
                        : asset.SourceUri?.AbsoluteUri;
                    if (!string.IsNullOrWhiteSpace(src))
                        trailers.Add((Path.GetFileNameWithoutExtension(asset.LocalPath) ?? "Trailer", src));
                }
                else if (asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
                {
                    if (!string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath))
                        screenshots.Add((Path.GetFileName(asset.LocalPath), asset.LocalPath, true));
                    else if (asset.SourceUri?.AbsoluteUri is { Length: > 0 } u)
                        screenshots.Add(("Screenshot", u, false));
                }
            }

            if (primaryCopy is { Store: "Emulador" })
            {
                var extras = await _store.GetRomGameExtrasAsync(primaryCopy.Id, ct);
                if (!string.IsNullOrWhiteSpace(extras?.VideoSnapPath) && File.Exists(extras.VideoSnapPath))
                    trailers.Insert(0, ("Video Snap", extras.VideoSnapPath));
            }

            var steamIdText = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
            if (uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
            {
                if (trailers.Count == 0)
                {
                    try
                    {
                        using var tp = new SteamStoreTrailerProvider();
                        var found = await tp.FindCandidatesForAppAsync(appId, ct);
                        foreach (var t in found.Take(3))
                            if (t.SourceUri is not null)
                                trailers.Add((t.DisplayName ?? "Trailer", t.SourceUri.AbsoluteUri));
                    }
                    catch { }
                }
                if (screenshots.Count == 0)
                {
                    try
                    {
                        using var search = new SteamStoreAppSearchService();
                        var mediaMatch = await search.GetFeaturedOfferMediaAsync(appId, "US", ct);
                        if (mediaMatch?.StoreScreenshotUrls is { Count: > 0 } urls)
                            foreach (var u in urls.Take(6)) screenshots.Add(("Screenshot", u, false));
                    }
                    catch { }
                }
            }

            if (ct.IsCancellationRequested) return;

            // Auto-play first trailer in Band 1 Hero (muted by default unless ReducedMotion)
            if (trailers.Count > 0 && !_accessibility.ReducedMotion)
            {
                var firstTrailer = trailers[0].Source;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || _closed) return;
                    _activeGamePageTrailerSource = firstTrailer;
                    heroTrailer.IsVisible = true;
                    heroTrailer.SetSource(firstTrailer);
                    heroTrailer.SetVolume(0);
                    trailerMuteBtn.IsVisible = true;
                    trailerReplayBtn.IsVisible = true;
                    trailerFullBtn.IsVisible = true;
                });
            }

            // Decode thumbnails off UI thread
            var thumbItems = new List<(string Label, string Source, Bitmap? Thumb, bool IsTrailer)>();
            foreach (var (label, src) in trailers.Take(4))
                thumbItems.Add((label, src, null, true));
            foreach (var (label, src, isLocal) in screenshots.Take(8))
            {
                ct.ThrowIfCancellationRequested();
                Bitmap? bmp = null;
                try
                {
                    if (isLocal && File.Exists(src))
                    {
                        using var fs = File.OpenRead(src);
                        bmp = Bitmap.DecodeToWidth(fs, 260);
                    }
                    else if (!isLocal && Uri.TryCreate(src, UriKind.Absolute, out var uri))
                    {
                        var bytes = await _remoteMediaHttp.GetByteArrayAsync(uri, ct);
                        if (bytes.Length is > 0 and < 4 * 1024 * 1024)
                        {
                            using var ms = new MemoryStream(bytes);
                            bmp = Bitmap.DecodeToWidth(ms, 260);
                        }
                    }
                }
                catch { }
                if (bmp is not null) thumbItems.Add((label, src, bmp, false));
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed)
                {
                    foreach (var t in thumbItems) t.Thumb?.Dispose();
                    return;
                }
                mediaStrip.Children.Clear();
                if (thumbItems.Count == 0)
                {
                    mediaStrip.Children.Add(new TextBlock { Text = "No screenshots or trailers cached for this game.", Opacity = 0.7 });
                    return;
                }
                foreach (var (label, src, thumb, isTrailer) in thumbItems)
                {
                    var capturedSrc = src;
                    var capturedLabel = label;
                    if (isTrailer)
                    {
                        var btn = new Button
                        {
                            Width = 210,
                            Height = 120,
                            CornerRadius = new CornerRadius(10),
                            Content = new StackPanel
                            {
                                Spacing = 6,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children =
                                {
                                    new TextBlock { Text = "▶", FontSize = 26, HorizontalAlignment = HorizontalAlignment.Center },
                                    new TextBlock { Text = capturedLabel, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center }
                                }
                            }
                        };
                        btn.Click += (_, _) => ShowVideoLightbox($"{game.Title} — {capturedLabel}", capturedSrc);
                        mediaStrip.Children.Add(btn);
                    }
                    else if (thumb is not null)
                    {
                        var frame = new Border
                        {
                            Width = 210,
                            Height = 120,
                            CornerRadius = new CornerRadius(10),
                            ClipToBounds = true,
                            BorderBrush = new SolidColorBrush(Color.FromArgb(95, 130, 160, 210)),
                            BorderThickness = new Thickness(1),
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
                        };
                        frame.PointerPressed += (_, _) => ShowImageLightbox($"{game.Title} — {capturedLabel}", capturedSrc);
                        mediaStrip.Children.Add(frame);
                    }
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task PopulateGameAchievementsBandAsync(
        Game game,
        GameCopy? primaryCopy,
        CancellationToken ct,
        TextBlock achSummaryText,
        ProgressBar achProgressBar,
        WrapPanel achGradeStrip,
        WrapPanel achItemsHost)
    {
        try
        {
            IReadOnlyList<GameAchievement> list = [];
            if (primaryCopy is not null)
            {
                var view = await _store.GetAchievementViewAsync(primaryCopy.Id, ct);
                if (view.Achievements.Count > 0) list = view.Achievements;
            }
            if (list.Count == 0)
            {
                list = _consoleTrophies.Where(t => t.GameId == game.Id).Select(t => t.Achievement).ToArray();
            }

            if (ct.IsCancellationRequested) return;

            var unlocked = list.Count(a => a.IsUnlocked);
            var total = list.Count;
            var pct = total > 0 ? (unlocked * 100.0 / total) : 0.0;
            var isPlatinum = total > 0 && unlocked == total;
            var (gold, silver, bronze) = ClassifyTrophyGrades(list);

            var rarest = list.Where(a => a.IsUnlocked)
                .OrderBy(a => a.RarityPercent ?? 100.0)
                .Take(6)
                .ToArray();
            var showcase = rarest.Length > 0 ? rarest : list.Take(6).ToArray();

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) return;
                achSummaryText.Text = total > 0
                    ? $"🏆 {unlocked} / {total} unlocked ({pct:0}%)"
                    : "No synced achievements for this game yet.";
                achProgressBar.Value = pct;
                achGradeStrip.Children.Clear();
                if (total > 0)
                {
                    if (isPlatinum) achGradeStrip.Children.Add(MakeBadgePill("💎 Platinum (100%)", "#2D5A88"));
                    achGradeStrip.Children.Add(MakeBadgePill($"🥇 Gold: {gold}", "#6E5518"));
                    achGradeStrip.Children.Add(MakeBadgePill($"🥈 Silver: {silver}", "#495365"));
                    achGradeStrip.Children.Add(MakeBadgePill($"🥉 Bronze: {bronze}", "#5E3B24"));
                }

                achItemsHost.Children.Clear();
                var palette = AvaloniaAppearanceService.Current;
                var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
                var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
                var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
                var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
                var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
                var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");

                foreach (var a in list.OrderByDescending(x => x.IsUnlocked).ThenBy(x => x.RarityPercent ?? 100.0).Take(12))
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
                    var iconGrid = new Grid();
                    var fallbackIcon = new TextBlock
                    {
                        Text = a.IsUnlocked ? "🏆" : "🔒",
                        FontSize = 18,
                        Foreground = a.IsUnlocked ? accentBrush : mutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var iconImg = new Image { Stretch = Stretch.UniformToFill, Opacity = a.IsUnlocked ? 1.0 : 0.45 };
                    iconGrid.Children.Add(fallbackIcon);
                    iconGrid.Children.Add(iconImg);
                    var candidates = BuildAchievementIconCandidates(a);
                    if (candidates.Count > 0)
                    {
                        AvaloniaArtworkCache.LoadIntoImage(iconImg, candidates, 64, loaded =>
                        {
                            if (loaded) fallbackIcon.IsVisible = false;
                        }, ct);
                    }

                    var iconBorder = new Border
                    {
                        Width = 44,
                        Height = 44,
                        CornerRadius = new CornerRadius(4),
                        ClipToBounds = true,
                        Background = raisedBrush,
                        BorderBrush = lineBrush,
                        BorderThickness = new Thickness(1),
                        Child = iconGrid
                    };
                    row.Children.Add(iconBorder);
                    var rarity = a.RarityPercent is { } r ? $" · {r:0.#}% players" : "";
                    var info = new StackPanel
                    {
                        Spacing = 2,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { Text = a.Name, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = $"{(a.IsUnlocked ? "Unlocked" : "Locked")}{rarity}", FontSize = 11, Foreground = a.IsUnlocked ? accentBrush : mutedBrush },
                            new TextBlock { Text = a.Description ?? "", FontSize = 11, Foreground = mutedBrush, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis }
                        }
                    };
                    Grid.SetColumn(info, 1);
                    row.Children.Add(info);
                    achItemsHost.Children.Add(new Border
                    {
                        Width = 310,
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(10, 8),
                        Background = surfaceBrush,
                        BorderBrush = lineBrush,
                        BorderThickness = new Thickness(1),
                        Child = row
                    });
                }
            });
        }
        catch { }
    }

    private IEnumerable<Game> FindRelatedGames(Game target)
    {
        var targetTags = (target.Tags ?? "")
            .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _games
            .Where(g => g.Id != target.Id)
            .Select(g =>
            {
                var score = 0;
                if (string.Equals(g.Platform, target.Platform, StringComparison.OrdinalIgnoreCase)) score += 2;
                if (string.Equals(g.PrimaryStoreLabel, target.PrimaryStoreLabel, StringComparison.OrdinalIgnoreCase)) score += 1;
                if (targetTags.Count > 0 && !string.IsNullOrWhiteSpace(g.Tags))
                {
                    foreach (var tag in g.Tags.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        if (targetTags.Contains(tag)) score += 3;
                }
                return (Game: g, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Game.PlaytimeSeconds)
            .Select(x => x.Game);
    }

    private static Border MakeBandCard(string heading, Control body) => new()
    {
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(18, 16),
        Background = new SolidColorBrush(Color.FromArgb(200, 18, 22, 32)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(80, 110, 130, 170)),
        BorderThickness = new Thickness(1),
        Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = heading, FontSize = 16, FontWeight = FontWeight.Bold },
                body
            }
        }
    };

    private static Border MakeBadgePill(string text, string hexBg) => new()
    {
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(10, 4),
        Background = new SolidColorBrush(Color.Parse(hexBg)),
        Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brushes.White }
    };
}
