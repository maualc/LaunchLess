using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// 1:1 Windows DesktopProfileView.xaml embedded Profile &amp; Activity dashboard for Linux Avalonia:
/// Hero identity card with faded artwork backdrop + 86x86 avatar ring + Edit/Manage buttons + Surprise Me bar,
/// 4-column KPI metrics, Most Played showcase, Library by Store + Overview + Top Genres,
/// Streaks &amp; 52-week daily heatmap, Recently Played, and Year in Review.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class DesktopProfileDashboardWindow : Window
{
    private readonly LibraryStore _store;
    private readonly Func<Task> _onEditProfileAsync;
    private readonly Func<Task> _onManageProfilesAsync;
    private readonly Action<Game> _onOpenGame;
    private readonly Action<SurpriseGameScope> _onSurpriseMe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StackPanel _pageStack;
    private bool _closed;

    internal DesktopProfileDashboardWindow(
        LibraryStore store,
        Func<Task> onEditProfileAsync,
        Func<Task> onManageProfilesAsync,
        Action<Game> onOpenGame,
        Action<SurpriseGameScope> onSurpriseMe)
    {
        _store = store;
        _onEditProfileAsync = onEditProfileAsync;
        _onManageProfilesAsync = onManageProfilesAsync;
        _onOpenGame = onOpenGame;
        _onSurpriseMe = onSurpriseMe;

        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _pageStack = new StackPanel
        {
            MaxWidth = 1160,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 6, 0, 28),
            Spacing = 16
        };

        Content = new ScrollViewer
        {
            Margin = new Thickness(28, 22, 28, 20),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _pageStack
        };
    }

    internal void ActivateEmbedded() => _ = LoadDashboardAsync();
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        try { _lifetime.Cancel(); _lifetime.Dispose(); } catch { }
        base.OnClosed(e);
    }

    private async Task LoadDashboardAsync()
    {
        try
        {
            var ct = _lifetime.Token;
            var profileTask = _store.GetProfileAsync(ct);
            var gamesTask = _store.GetGamesAsync("", "all", "title", ct);
            var sessionsTask = _store.GetAllProfileSessionsAsync(ct);
            var activeIdTask = _store.GetActiveLocalProfileIdAsync(ct);
            var localProfilesTask = _store.GetLocalProfilesAsync(ct);
            var collectionsTask = _store.GetCollectionsAsync(ct);
            await Task.WhenAll(profileTask, gamesTask, sessionsTask, activeIdTask, localProfilesTask, collectionsTask);
            if (_closed) return;

            var profile = profileTask.Result;
            var games = gamesTask.Result;
            var sessions = sessionsTask.Result;
            var activeId = activeIdTask.Result;
            var localProfile = localProfilesTask.Result.FirstOrDefault(p => p.Id == activeId) ?? localProfilesTask.Result.FirstOrDefault();
            var collections = collectionsTask.Result;

            var streaks = ProfileAnalyticsService.ComputeStreaks(sessions, DateOnly.FromDateTime(DateTime.Now));

            // Count achievements summary across copies off-UI thread
            var (unlockedAch, totalAch) = await Task.Run(async () =>
            {
                var u = 0;
                var t = 0;
                foreach (var g in games)
                {
                    foreach (var c in g.SourceCopies.Where(c => !c.IsRetired && c.Id > 0))
                    {
                        var view = await _store.GetAchievementViewAsync(c.Id, ct).ConfigureAwait(false);
                        if (view.Achievements.Count > 0)
                        {
                            t += view.Achievements.Count;
                            u += view.Achievements.Count(a => a.IsUnlocked);
                            break;
                        }
                    }
                }
                return (u, t);
            }, ct);
            if (_closed) return;

            _pageStack.Children.Clear();
            _pageStack.Children.Add(BuildHeroCard(profile, localProfile, games));
            _pageStack.Children.Add(BuildKpiRow(profile, games, sessions, unlockedAch, totalAch, streaks));
            _pageStack.Children.Add(BuildShowcaseRow(games, collections));
            _pageStack.Children.Add(BuildStreaksAndHeatmapCard(sessions, streaks));
            _pageStack.Children.Add(BuildRecentlyPlayedAndYearRow(games, sessions));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _pageStack.Children.Clear();
                _pageStack.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap });
            }
        }
    }

    private Border BuildHeroCard(ProfileData profile, LocalProfileInfo? localProfile, IReadOnlyList<Game> games)
    {
        var displayName = localProfile?.Name ?? "Player";
        var topGame = games.OrderByDescending(g => g.PlaytimeSeconds).FirstOrDefault();

        // Right-aligned hero artwork backdrop with left-to-right fade
        var backdropImg = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.24, IsHitTestVisible = false };
        if (topGame is not null)
        {
            var heroCands = AvaloniaArtworkCache.GetHeroCandidates(topGame);
            if (heroCands.Count > 0)
                AvaloniaArtworkCache.LoadIntoImage(backdropImg, heroCands, 1080, null, _lifetime.Token);
        }

        // 86x86 Avatar with 2px AccentBrush ring (supports animated Steam GIFs + crop metadata)
        var avatarContent = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(displayName) ? "P" : displayName[..1].ToUpperInvariant(),
            FontSize = 30,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarImg = new Image { Stretch = Stretch.UniformToFill };
        var avatarGifEllipse = new global::Avalonia.Controls.Shapes.Ellipse
        {
            Width = 86,
            Height = 86,
            IsVisible = false
        };
        var avatarPath = localProfile is not null && !string.IsNullOrWhiteSpace(localProfile.AvatarPath)
            ? Path.IsPathRooted(localProfile.AvatarPath)
                ? localProfile.AvatarPath
                : Path.Combine(_store.AppDataRoot, localProfile.AvatarPath)
            : null;
        if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath))
        {
            var crop = LaunchLess.Desktop.Presentation.AvatarCropMetadata.LoadSidecar(avatarPath);
            if (AvaloniaAnimatedGif.Attach(avatarGifEllipse, avatarPath, 172, crop))
            {
                avatarGifEllipse.IsVisible = true;
                avatarContent.IsVisible = false;
            }
            else
            {
                AvaloniaArtworkCache.LoadIntoImage(avatarImg, [avatarPath], 172, ok => avatarContent.IsVisible = !ok, _lifetime.Token);
            }
        }

        var avatarInner = new Border
        {
            Width = 86,
            Height = 86,
            CornerRadius = new CornerRadius(43),
            ClipToBounds = true,
            Child = new Grid { Children = { avatarContent, avatarImg, avatarGifEllipse } }
        };
        avatarInner[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var avatarRing = new Border
        {
            CornerRadius = new CornerRadius(48),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = avatarInner
        };
        avatarRing[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var kicker = new TextBlock { Text = "PROFILE", FontSize = 11, FontWeight = FontWeight.SemiBold };
        kicker[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var statsLine = new TextBlock
        {
            Text = $"{games.Count:N0} games · {profile.PlaytimeLabel} played · Member since {(localProfile?.CreatedAtUtc ?? DateTimeOffset.UtcNow).ToLocalTime():MMM yyyy}",
            FontSize = 13
        };
        statsLine[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var storeChips = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var grp in games.GroupBy(g => string.IsNullOrWhiteSpace(g.PrimaryStoreLabel) ? g.Platform : g.PrimaryStoreLabel)
            .OrderByDescending(g => g.Count())
            .Take(6))
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 4),
                Child = new TextBlock { Text = $"{grp.Key} · {grp.Count():N0}", FontSize = 11.5 }
            };
            chip[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            chip[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            storeChips.Children.Add(chip);
        }

        var middle = new StackPanel
        {
            Margin = new Thickness(22, 0, 18, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 3,
            Children =
            {
                kicker,
                new TextBlock { Text = displayName, FontSize = 30, FontWeight = FontWeight.Bold },
                statsLine,
                storeChips
            }
        };

        var editBtn = new Button
        {
            Classes = { "accent" },
            MinHeight = 38,
            Padding = new Thickness(15, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    WindowsParityIcons.CreateFillBound(this, WindowsParityIcons.EditPencil, 13, "AccentTextBrush"),
                    new TextBlock { Text = "Edit profile", VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        editBtn.Click += async (_, _) => { await _onEditProfileAsync(); if (!_closed) await LoadDashboardAsync(); };

        var manageBtn = new Button
        {
            Content = "Manage profiles",
            MinHeight = 38,
            Padding = new Thickness(15, 8),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        manageBtn.Click += async (_, _) => { await _onManageProfilesAsync(); if (!_closed) await LoadDashboardAsync(); };

        var rightBtns = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 158, Children = { editBtn, manageBtn } };

        var mainGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(24, 22, 24, 18),
            Children = { avatarRing, middle, rightBtns }
        };
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(rightBtns, 2);

        var topArea = new Grid { Children = { backdropImg, mainGrid } };

        // Attached Surprise Me Footer Bar (exact Windows DesktopProfileView footer)
        var surpriseHeading = new TextBlock { Text = "Not sure what to play?", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        surpriseHeading[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var surpriseBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (id, label) in new[] { (SurpriseGameScope.Installed, "Surprise installed"), (SurpriseGameScope.NoLocalSession, "No local sessions"), (SurpriseGameScope.Library, "Full library") })
        {
            var mode = id;
            var b = new Button { Content = label, MinHeight = 32, Padding = new Thickness(12, 6), FontSize = 12 };
            b.Click += (_, _) => _onSurpriseMe(mode);
            surpriseBtns.Children.Add(b);
        }

        var footerBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            CornerRadius = new CornerRadius(0, 0, 13, 13),
            Padding = new Thickness(24, 10),
            Child = new WrapPanel
            {
                ItemSpacing = 12,
                LineSpacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { WindowsParityIcons.CreateFillBound(this, WindowsParityIcons.Star, 13, "AccentBrush"), surpriseHeading }
                    },
                    surpriseBtns
                }
            }
        };
        footerBar[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        footerBar[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var heroCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = new StackPanel { Children = { topArea, footerBar } }
        };
        heroCard[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        heroCard[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return heroCard;
    }

    private Grid BuildKpiRow(
        ProfileData profile,
        IReadOnlyList<Game> games,
        IReadOnlyList<ProfileSessionRecord> sessions,
        int unlockedAch,
        int totalAch,
        ProfileStreakSummary streaks)
    {
        var installedCount = games.Count(g => g.IsInstalled);
        var installedPct = games.Count > 0 ? installedCount * 100.0 / games.Count : 0;
        var achPct = totalAch > 0 ? unlockedAch * 100.0 / totalAch : 0;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 12 };
        grid.Children.Add(BuildKpiCard("TOTAL PLAYTIME", profile.PlaytimeLabel, $"{games.Count(g => g.PlaytimeSeconds > 0):N0} games played", null, accentValue: true));

        var libCard = BuildKpiCard("LIBRARY", games.Count.ToString("N0", CultureInfo.CurrentCulture), $"{installedCount:N0} installed ({Math.Round(installedPct)}%)", installedPct, accentValue: false);
        Grid.SetColumn(libCard, 1);
        grid.Children.Add(libCard);

        var achCard = BuildKpiCard("ACHIEVEMENTS", totalAch > 0 ? $"{unlockedAch:N0}" : "0", totalAch > 0 ? $"of {totalAch:N0} ({Math.Round(achPct)}%)" : "Sync accounts to track", totalAch > 0 ? achPct : null, accentValue: false);
        Grid.SetColumn(achCard, 2);
        grid.Children.Add(achCard);

        var sessCard = BuildKpiCard("LOGGED SESSIONS", profile.SessionsTotal.ToString("N0", CultureInfo.CurrentCulture), $"{streaks.TotalActiveDays:N0} active days", null, accentValue: false);
        Grid.SetColumn(sessCard, 3);
        grid.Children.Add(sessCard);

        return grid;
    }

    private Border BuildKpiCard(string label, string value, string sub, double? meterPercent, bool accentValue)
    {
        var labelText = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeight.SemiBold };
        labelText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var valText = new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 2) };
        if (accentValue) valText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var subText = new TextBlock { Text = sub, FontSize = 12 };
        subText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var stack = new StackPanel { Children = { labelText, valText, subText } };
        if (meterPercent is { } pct)
        {
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Clamp(pct, 0, 100), Height = 5, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 10, 0, 0) };
            bar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            bar[!ProgressBar.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            stack.Children.Add(bar);
        }

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 16),
            Child = stack
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private Grid BuildShowcaseRow(IReadOnlyList<Game> games, IReadOnlyList<string> collections)
    {
        // Left: Most Played (ranked 38x50 cover rows)
        var topPlayed = games.Where(g => g.PlaytimeSeconds > 0).OrderByDescending(g => g.PlaytimeSeconds).Take(8).ToArray();
        var maxSeconds = topPlayed.Length > 0 ? Math.Max(1, topPlayed[0].PlaytimeSeconds) : 1;

        var mostPlayedStack = new StackPanel { Spacing = 8 };
        mostPlayedStack.Children.Add(new TextBlock { Text = "Most played", FontSize = 17, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        if (topPlayed.Length == 0)
        {
            var empty = new TextBlock { Text = "Play games through LaunchLess or sync connected stores to build your top played list.", FontSize = 12, TextWrapping = TextWrapping.Wrap };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            mostPlayedStack.Children.Add(empty);
        }
        else
        {
            for (var i = 0; i < topPlayed.Length; i++)
            {
                var g = topPlayed[i];
                var coverImg = new Image { Stretch = Stretch.UniformToFill };
                var cands = AvaloniaArtworkCache.GetCoverCandidates(g);
                if (cands.Count > 0) AvaloniaArtworkCache.LoadIntoImage(coverImg, cands, 96, null, _lifetime.Token);

                var coverBox = new Border { Width = 38, Height = 50, CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = coverImg };
                coverBox[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

                var rankText = new TextBlock { Text = (i + 1).ToString(CultureInfo.InvariantCulture), Width = 22, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                rankText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

                var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = g.PlaytimeSeconds * 100.0 / maxSeconds, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 4, 0, 0) };
                bar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                bar[!ProgressBar.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

                var storeSub = new TextBlock { Text = string.IsNullOrWhiteSpace(g.PrimaryStoreLabel) ? g.Platform : g.PrimaryStoreLabel, FontSize = 11 };
                storeSub[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

                var mid = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = g.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        storeSub,
                        bar
                    }
                };

                var timeText = new TextBlock { Text = Game.FormatDuration(g.PlaytimeSeconds), FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                timeText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 10, Children = { rankText, coverBox, mid, timeText } };
                Grid.SetColumn(coverBox, 1);
                Grid.SetColumn(mid, 2);
                Grid.SetColumn(timeText, 3);

                var btn = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = row };
                btn.PointerEntered += (_, _) => btn[!Border.BackgroundProperty] = this.GetResourceObservable("HoverBrush").ToBinding();
                btn.PointerExited += (_, _) => btn.Background = Brushes.Transparent;
                btn.PointerPressed += (_, _) => _onOpenGame(g);
                mostPlayedStack.Children.Add(btn);
            }
        }

        // Right: Library by Store + Library Overview
        var rightStack = new StackPanel { Spacing = 14 };
        rightStack.Children.Add(new TextBlock { Text = "Library by store", FontSize = 17, FontWeight = FontWeight.SemiBold });

        var storeGroups = games
            .GroupBy(g => string.IsNullOrWhiteSpace(g.PrimaryStoreLabel) ? g.Platform : g.PrimaryStoreLabel)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .ToArray();
        foreach (var grp in storeGroups)
        {
            var pct = games.Count > 0 ? grp.Count() * 100.0 / games.Count : 0;
            var pctText = new TextBlock { Text = $"{Math.Round(pct)}%", FontSize = 12, FontWeight = FontWeight.SemiBold };
            pctText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { new TextBlock { Text = $"{grp.Key} ({grp.Count():N0})", FontSize = 13.5 }, pctText } };
            Grid.SetColumn(pctText, 1);

            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, Height = 5, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 4, 0, 0) };
            bar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            bar[!ProgressBar.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            rightStack.Children.Add(new StackPanel { Children = { head, bar } });
        }

        // 4 Mini Overview Counters
        var miniGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        (string Label, int Count)[] minis =
        [
            ("Installed", games.Count(g => g.IsInstalled)),
            ("Favorites", games.Count(g => g.IsFavorite)),
            ("Collections", collections.Count),
            ("Emulated", games.Count(g => g.SourceCopies.Any(c => !c.IsRetired && string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase))))
        ];
        for (var i = 0; i < minis.Length; i++)
        {
            var lbl = new TextBlock { Text = minis[i].Label, FontSize = 11 };
            lbl[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            var box = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 10),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = minis[i].Count.ToString("N0", CultureInfo.CurrentCulture), FontSize = 18, FontWeight = FontWeight.SemiBold },
                        lbl
                    }
                }
            };
            box[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            Grid.SetColumn(box, i);
            miniGrid.Children.Add(box);
        }
        rightStack.Children.Add(miniGrid);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16 };
        grid.Children.Add(WrapProfileCard(mostPlayedStack));
        var rightCard = WrapProfileCard(rightStack);
        Grid.SetColumn(rightCard, 1);
        grid.Children.Add(rightCard);
        return grid;
    }

    private Border BuildStreaksAndHeatmapCard(IReadOnlyList<ProfileSessionRecord> sessions, ProfileStreakSummary streaks)
    {
        var longest = sessions.Count > 0 ? sessions.Max(s => s.DurationSeconds) : 0;
        var statsGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 10, Margin = new Thickness(0, 10, 0, 14) };
        (string Label, string Val, bool Accent)[] boxes =
        [
            ("Current streak", $"{streaks.CurrentStreakDays} d", true),
            ("Best streak", $"{streaks.LongestStreakDays} d", false),
            ("Active days", streaks.TotalActiveDays.ToString("N0", CultureInfo.CurrentCulture), false),
            ("Longest session", longest > 0 ? Game.FormatDuration(longest) : "—", false)
        ];
        for (var i = 0; i < boxes.Length; i++)
        {
            var lbl = new TextBlock { Text = boxes[i].Label, FontSize = 11.5 };
            lbl[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            var val = new TextBlock { Text = boxes[i].Val, FontSize = 20, FontWeight = FontWeight.Bold };
            if (boxes[i].Accent) val[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            var box = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11),
                Child = new StackPanel { Spacing = 2, Children = { val, lbl } }
            };
            box[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            Grid.SetColumn(box, i);
            statsGrid.Children.Add(box);
        }

        // 52-week daily heatmap (13x13 cells, CornerRadius=2, 3px gap)
        var today = DateOnly.FromDateTime(DateTime.Now);
        var byDay = sessions
            .GroupBy(s => DateOnly.FromDateTime(s.StartedAtUtc.ToLocalTime().DateTime))
            .ToDictionary(g => g.Key, g => g.Sum(s => s.DurationSeconds));
        var maxDaySeconds = byDay.Count > 0 ? Math.Max(600, byDay.Values.Max()) : 3600;

        var weeksRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        var startDay = today.AddDays(-52 * 7 + 1);
        for (var w = 0; w < 52; w++)
        {
            var col = new StackPanel { Spacing = 3 };
            for (var d = 0; d < 7; d++)
            {
                var day = startDay.AddDays(w * 7 + d);
                byDay.TryGetValue(day, out var sec);
                var opacity = sec <= 0 ? 0.0 : Math.Clamp(0.25 + (sec / (double)maxDaySeconds) * 0.75, 0.25, 1.0);
                var innerFill = new Border { CornerRadius = new CornerRadius(2), Opacity = opacity };
                innerFill[!Border.BackgroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                var cell = new Border
                {
                    Width = 13,
                    Height = 13,
                    CornerRadius = new CornerRadius(2),
                    Child = innerFill
                };
                cell[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
                ToolTip.SetTip(cell, sec > 0 ? $"{day:MMM d, yyyy} · {Game.FormatDuration(sec)}" : $"{day:MMM d, yyyy} · No activity");
                col.Children.Add(cell);
            }
            weeksRow.Children.Add(col);
        }

        var stack = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Activity & Streaks", FontSize = 17, FontWeight = FontWeight.SemiBold },
                statsGrid,
                new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = weeksRow }
            }
        };
        return WrapProfileCard(stack);
    }

    private Grid BuildRecentlyPlayedAndYearRow(IReadOnlyList<Game> games, IReadOnlyList<ProfileSessionRecord> sessions)
    {
        // Left: Recently Played
        var recent = games.Where(g => g.LastPlayedAtUtc is not null).OrderByDescending(g => g.LastPlayedAtUtc).Take(6).ToArray();
        var recentStack = new StackPanel { Spacing = 8 };
        recentStack.Children.Add(new TextBlock { Text = "Recently played", FontSize = 17, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        if (recent.Length == 0)
        {
            var empty = new TextBlock { Text = "No recently played games yet.", FontSize = 12 };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            recentStack.Children.Add(empty);
        }
        else
        {
            foreach (var g in recent)
            {
                var captured = g;
                var coverImg = new Image { Stretch = Stretch.UniformToFill };
                var cands = AvaloniaArtworkCache.GetCoverCandidates(g);
                if (cands.Count > 0) AvaloniaArtworkCache.LoadIntoImage(coverImg, cands, 96, null, _lifetime.Token);
                var coverBox = new Border { Width = 34, Height = 46, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = coverImg };
                coverBox[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

                var dateSub = new TextBlock { Text = g.LastPlayedAtUtc!.Value.ToLocalTime().ToString("d", CultureInfo.CurrentCulture), FontSize = 11.5 };
                dateSub[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

                var mid = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = g.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        dateSub
                    }
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Children = { coverBox, mid } };
                Grid.SetColumn(mid, 1);

                var btn = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 5), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = row };
                btn.PointerEntered += (_, _) => btn[!Border.BackgroundProperty] = this.GetResourceObservable("HoverBrush").ToBinding();
                btn.PointerExited += (_, _) => btn.Background = Brushes.Transparent;
                btn.PointerPressed += (_, _) => _onOpenGame(captured);
                recentStack.Children.Add(btn);
            }
        }

        // Right: Year in Review
        var year = DateTime.Now.Year;
        var yearSessions = sessions.Where(s => s.StartedAtUtc.ToLocalTime().Year == year).ToArray();
        var yearTotalSec = yearSessions.Sum(s => s.DurationSeconds);
        var yearGamesCount = yearSessions.Select(s => s.GameId).Distinct().Count();
        var yearStack = new StackPanel { Spacing = 8 };
        yearStack.Children.Add(new TextBlock { Text = $"Year in review · {year}", FontSize = 17, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        var yearSummary = new TextBlock
        {
            Text = yearSessions.Length > 0
                ? $"{Game.FormatDuration(yearTotalSec)} across {yearGamesCount:N0} distinct game(s) in {yearSessions.Length:N0} logged session(s)."
                : $"No local sessions recorded in {year} yet.",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        yearSummary[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
        yearStack.Children.Add(yearSummary);

        var gamesById = games.ToDictionary(g => g.Id);
        foreach (var grp in yearSessions.GroupBy(s => s.GameId).OrderByDescending(g => g.Sum(s => s.DurationSeconds)).Take(5))
        {
            var title = gamesById.TryGetValue(grp.Key, out var g) ? g.Title : $"Game #{grp.Key}";
            var sec = grp.Sum(s => s.DurationSeconds);
            var durText = new TextBlock { Text = Game.FormatDuration(sec), FontSize = 12.5, FontWeight = FontWeight.SemiBold };
            durText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis }, durText } };
            Grid.SetColumn(durText, 1);
            yearStack.Children.Add(line);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16 };
        grid.Children.Add(WrapProfileCard(recentStack));
        var rightCard = WrapProfileCard(yearStack);
        Grid.SetColumn(rightCard, 1);
        grid.Children.Add(rightCard);
        return grid;
    }

    private Border WrapProfileCard(Control content)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 18),
            Child = content
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }
}
