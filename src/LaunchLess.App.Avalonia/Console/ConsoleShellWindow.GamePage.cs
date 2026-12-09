using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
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
            return ConsoleThemeHelper.MakeSectionSurface(new TextBlock
            {
                Text = "Select a game from Home, Library, or Emulation.",
                FontSize = 20,
                Foreground = ConsoleThemeHelper.MutedBrush
            });

        _gamePageCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _gamePageCts.Token;

        _metadataSnapshots.TryGetValue(game.Id, out var snapshot);
        _hltbMap.TryGetValue(game.Id, out var cachedHltb);
        _achievementSummaries.TryGetValue(game.Id, out var achSummary);

        var isInstalled = IsGameInstalledLocally(game);
        var activeCopies = game.SourceCopies.Where(c => !c.IsRetired).ToArray();
        var primaryCopy = activeCopies.FirstOrDefault();

        // ============================================================
        // BAND 1: Open Frameless Windows-Style Hero Column + Corner Trailer Preview
        // ============================================================
        var heroTrailer = new VideoSurface { MuteAndLoop = true, IsVisible = false };
        _gamePageTrailer = heroTrailer;
        _gamePageTrailerMuted = true;

        var trailerMuteBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconMute, "Unmute trailer", () => { }, size: 42, iconSize: 18, circular: true);
        trailerMuteBtn.IsVisible = false;
        var trailerReplayBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconRefresh, "Replay trailer", () => heroTrailer.Seek(0), size: 42, iconSize: 18, circular: true);
        trailerReplayBtn.IsVisible = false;
        var trailerFullBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconExternal, "Fullscreen trailer", () =>
        {
            if (!string.IsNullOrWhiteSpace(_activeGamePageTrailerSource))
                ShowVideoLightbox($"{game.Title} — Trailer", _activeGamePageTrailerSource);
        }, size: 42, iconSize: 18, circular: true);
        trailerFullBtn.IsVisible = false;

        trailerMuteBtn.Click += (_, _) =>
        {
            _gamePageTrailerMuted = !_gamePageTrailerMuted;
            heroTrailer.SetMuted(_gamePageTrailerMuted);
            heroTrailer.SetVolume(_gamePageTrailerMuted ? 0 : 80);
            trailerMuteBtn.Content = ConsoleThemeHelper.MakeIcon(_gamePageTrailerMuted ? ConsoleThemeHelper.IconMute : ConsoleThemeHelper.IconSound, 18, ConsoleThemeHelper.TextBrush, 1.8);
            ToolTip.SetTip(trailerMuteBtn, _gamePageTrailerMuted ? "Unmute trailer" : "Mute trailer");
            _musicPausedByMedia = !_gamePageTrailerMuted;
            ApplyConsoleMusic();
        };

        // Compact 16:9 corner trailer box (right column, hidden until trailer loads)
        var trailerFrame = new Border
        {
            Width = 420,
            Height = 236,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.CanvasBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false,
            Child = new Grid
            {
                Children =
                {
                    heroTrailer,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(10),
                        Children = { trailerMuteBtn, trailerReplayBtn, trailerFullBtn }
                    }
                }
            }
        };

        // Identity slot: cropped transparent logo (or cover + 40px title fallback)
        var titleFallback = new TextBlock
        {
            Text = game.Title,
            FontSize = 40,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        };
        var logoImg = new Image
        {
            MaxHeight = 126,
            MaxWidth = 540,
            HorizontalAlignment = HorizontalAlignment.Left,
            Stretch = Stretch.Uniform,
            IsVisible = false
        };
        var logoSlot = new Grid
        {
            MinHeight = 64,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { titleFallback, logoImg }
        };
        var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(game);
        var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(game, cachedLogoPath: cachedLogo);
        if (logoCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, logoCandidates, 680, loaded =>
            {
                if (loaded) { logoImg.IsVisible = true; titleFallback.IsVisible = false; }
            }, ct);
        }
        else if (_coreServices?.MediaGallery is { } logoGallery)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var found = await logoGallery.FindTitleLogoAsync(game, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(found)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested || _closed) return;
                        AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [found], 680, loaded =>
                        {
                            if (loaded) { logoImg.IsVisible = true; titleFallback.IsVisible = false; }
                        }, ct);
                    });
                }
                catch { }
            }, ct);
        }

        // Developers · Publishers · Store icons
        var devs = snapshot?.GetDisplayValue(GameMetadataField.Developers);
        var pubs = snapshot?.GetDisplayValue(GameMetadataField.Publishers);
        var metaLine = string.Join(" · ", new[] { devs, pubs }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));

        var storeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        foreach (var storeName in activeCopies.Select(c => c.Store).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            var sIcon = StorefrontIconView.Create(storeName, 20, ConsoleThemeHelper.TextBrush);
            if (sIcon is not null) storeRow.Children.Add(sIcon);
        }
        storeRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(game.CopiesLabel) ? game.PrimaryStoreLabel : game.CopiesLabel,
            FontSize = 17,
            Foreground = ConsoleThemeHelper.TextBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(metaLine))
        {
            storeRow.Children.Add(new TextBlock
            {
                Text = $" · {metaLine}",
                FontSize = 16,
                Foreground = ConsoleThemeHelper.MutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        // Friends currently playing this game (matches Windows Friends Playing line!)
        var friendsPlaying = _coreServices?.Friends.Friends
            .Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing
                && (f.LinkedGameId == game.Id || (!string.IsNullOrWhiteSpace(f.GameTitle) && f.GameTitle.Equals(game.Title, StringComparison.OrdinalIgnoreCase))))
            .Take(4)
            .ToArray() ?? [];

        // Action Buttons Row (Windows proportions: Accent Play MinWidth=196 Height=54 + Options + Heart + Cloud + Store)
        var primaryLabel = isInstalled ? Loc.T("UiPlay", "Play") : Loc.T("UiInstall", "Install");
        var playBtn = ConsoleThemeHelper.MakeConsoleButton(
            primaryLabel,
            () =>
            {
                if (isInstalled || InstallGameRequested is null) InvokePlayGame(game);
                else InstallGameRequested.Invoke(game);
            },
            primary: true,
            iconData: isInstalled ? ConsoleThemeHelper.IconPlay : ConsoleThemeHelper.IconDownloads,
            minHeight: 54,
            fontSize: 20);
        playBtn.MinWidth = 196;

        var optionsBtn = ConsoleThemeHelper.MakeConsoleButton(
            "Options",
            () => GameOptionsRequested?.Invoke(game),
            iconData: ConsoleThemeHelper.IconSettings,
            minHeight: 54,
            fontSize: 18);

        var heartPath = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(ConsoleThemeHelper.IconHeart),
            Width = 24,
            Height = 24,
            Stretch = Stretch.Uniform,
            Fill = game.IsFavorite ? new SolidColorBrush(Color.Parse("#FF4D5E")) : Brushes.Transparent,
            Stroke = new SolidColorBrush(Color.Parse(game.IsFavorite ? "#FF4D5E" : "#D4D4D8")),
            StrokeThickness = 1.8
        };
        var favBtn = new Button
        {
            Width = 54,
            Height = 54,
            CornerRadius = new CornerRadius(27),
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = heartPath
        };
        ToolTip.SetTip(favBtn, Loc.T("UiFavorite", "Favorite"));
        favBtn.Click += async (_, _) =>
        {
            var next = !game.IsFavorite;
            await _store.SetFavoriteAsync(game.Id, next, ct);
            _selectedGame = game with { IsFavorite = next };
            await ReloadLibraryAsync();
        };

        var cloudBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconCloud, Loc.T("UiCloudSaves", "Cloud saves"), () => CloudSavesRequested?.Invoke(game), size: 54, iconSize: 22);
        var storeBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconExternal, Loc.T("UiOpenStorePage", "Open store page"), () => OpenUrlInEmbeddedBrowser(ResolveStoreUrlForGame(game)), size: 54, iconSize: 20);

        var actionsRow = new WrapPanel
        {
            ItemSpacing = 12,
            LineSpacing = 10,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { playBtn, optionsBtn, favBtn, cloudBtn, storeBtn }
        };

        // Facts WrapPanel (Windows uppercase 12px Muted label over 18px value)
        var factsRow = new WrapPanel { ItemSpacing = 32, LineSpacing = 12, Margin = new Thickness(0, 6, 0, 0) };
        void AddFact(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            factsRow.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label.ToUpperInvariant(), FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                    new TextBlock { Text = value, FontSize = 17, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush }
                }
            });
        }

        AddFact("Playtime", game.PlaytimeSeconds > 0 ? Game.FormatDuration(game.PlaytimeSeconds) : "Not played");
        AddFact("Last played", game.LastPlayedAtUtc?.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) ?? "Never");
        AddFact("Status", GameCompletionStatus.TranslateLabel(game.CompletionStatus));
        AddFact("Release", snapshot?.GetDisplayValue(GameMetadataField.ReleaseDate));
        if (cachedHltb is { HasAnyEstimate: true })
            AddFact("HowLongToBeat", cachedHltb.MainStoryMinutes is > 0 ? GameHowLongToBeat.FormatMinutes(cachedHltb.MainStoryMinutes.Value) : "Available");

        // Genre chips (CornerRadius=4, RaisedBrush)
        var genresRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        var genresStr = snapshot?.GetDisplayValue(GameMetadataField.Genres);
        if (!string.IsNullOrWhiteSpace(genresStr))
        {
            foreach (var genre in genresStr.Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6))
            {
                genresRow.Children.Add(new Border
                {
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 4),
                    Child = new TextBlock { Text = genre, FontSize = 13, Foreground = ConsoleThemeHelper.TextBrush }
                });
            }
        }

        var description = snapshot?.GetDisplayValue(GameMetadataField.Description);
        var descBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(description) ? "No description cached yet." : description,
            FontSize = 16,
            LineHeight = 24,
            Foreground = ConsoleThemeHelper.TextBrush,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var leftHeroCol = new StackPanel
        {
            MaxWidth = 820,
            HorizontalAlignment = HorizontalAlignment.Left,
            Spacing = 12,
            Children = { logoSlot, storeRow }
        };
        if (friendsPlaying.Length > 0)
        {
            var names = string.Join(", ", friendsPlaying.Select(f => f.Name));
            leftHeroCol.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconFriends, 18, ConsoleThemeHelper.SuccessBrush, 1.8),
                    new TextBlock { Text = $"{names} playing now", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.SuccessBrush, VerticalAlignment = VerticalAlignment.Center }
                }
            });
        }
        leftHeroCol.Children.Add(actionsRow);
        leftHeroCol.Children.Add(factsRow);
        if (genresRow.Children.Count > 0) leftHeroCol.Children.Add(genresRow);
        leftHeroCol.Children.Add(descBlock);

        var band1Hero = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 24,
            Margin = new Thickness(0, 10, 0, 12),
            Children =
            {
                leftHeroCol,
                new Border { [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Top, Child = trailerFrame }
            }
        };

        // ============================================================
        // BAND 2: Frameless Screenshots & Trailers Strip (350×197)
        // ============================================================
        var mediaStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        var mediaSection = new StackPanel
        {
            Spacing = 12,
            IsVisible = false,
            Children =
            {
                new TextBlock { Text = Loc.T("UiScreenshotsAndTrailers", "Screenshots & Trailers"), FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = mediaStrip }
            }
        };

        // ============================================================
        // BAND 3: Frameless Achievements Summary Card (opens full Per-Game Achievements page)
        // ============================================================
        var achSummaryText = new TextBlock
        {
            Text = achSummary.Total > 0
                ? $"{achSummary.Unlocked} / {achSummary.Total} unlocked ({achSummary.Percent:0}%)"
                : "No achievements synced yet.",
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var achProgress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = achSummary.Percent,
            Height = 6,
            Foreground = ConsoleThemeHelper.AccentBrush,
            Background = ConsoleThemeHelper.RaisedBrush
        };
        var achHighlights = new WrapPanel { ItemSpacing = 12, LineSpacing = 10 };
        var syncAchBtn = ConsoleThemeHelper.MakeConsoleButton("Sync", () => _ = SyncGameAchievementsAsync(game, primaryCopy, achSummaryText, achProgress, achHighlights, ct), iconData: ConsoleThemeHelper.IconRefresh, minHeight: 40, fontSize: 14);
        var viewAllAchBtn = ConsoleThemeHelper.MakeConsoleButton("View all achievements", () => OpenGameAchievementsPage(game), primary: achSummary.Total > 0, iconData: ConsoleThemeHelper.IconTrophy, minHeight: 40, fontSize: 14);

        var achCard = ConsoleThemeHelper.MakeSectionSurface(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
                    ColumnSpacing = 12,
                    Children =
                    {
                        ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 22, ConsoleThemeHelper.GoldBrush, 1.8),
                        new StackPanel
                        {
                            [Grid.ColumnProperty] = 1,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = Loc.T("UiYourAchievements", "Your achievements"), FontSize = 19, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                                achSummaryText
                            }
                        },
                        new Border { [Grid.ColumnProperty] = 2, Child = syncAchBtn },
                        new Border { [Grid.ColumnProperty] = 3, Child = viewAllAchBtn }
                    }
                },
                achProgress,
                achHighlights
            }
        }, new Thickness(18, 14));
        achCard.MaxWidth = 920;
        achCard.HorizontalAlignment = HorizontalAlignment.Left;

        var band3Achievements = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = Loc.T("UiAchievements", "Achievements"), FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                achCard
            }
        };

        // ============================================================
        // BAND 4: Frameless Patch Notes & News (320×180 cards)
        // ============================================================
        var matchingNews = _cachedNews
            .Where(a => a.Title.Contains(game.Title, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(a.Summary) && a.Summary.Contains(game.Title, StringComparison.OrdinalIgnoreCase)))
            .Take(6)
            .ToArray();
        StackPanel? band4News = null;
        if (matchingNews.Length > 0)
        {
            var newsStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var art in matchingNews)
            {
                var captured = art;
                var nImg = new Image { Stretch = Stretch.UniformToFill };
                var imgSrc = !string.IsNullOrWhiteSpace(captured.ImageUrl) ? captured.ImageUrl : ResolveHeroPath(game);
                if (!string.IsNullOrWhiteSpace(imgSrc))
                    AvaloniaArtworkCache.LoadIntoImage(nImg, [imgSrc], 380, null, ct);
                var nCard = new Border
                {
                    Width = 320,
                    Height = 180,
                    CornerRadius = new CornerRadius(0),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        Children =
                        {
                            nImg,
                            new Border
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Height = 96,
                                Background = new LinearGradientBrush
                                {
                                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                                    GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(225, 0, 0, 0), 1)]
                                }
                            },
                            new StackPanel
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Margin = new Thickness(12, 0, 12, 10),
                                Spacing = 2,
                                Children =
                                {
                                    new TextBlock { Text = captured.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, MaxLines = 2 },
                                    new TextBlock { Text = captured.FeedTitle, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#D0D0D8")) }
                                }
                            }
                        }
                    }
                };
                nCard.PointerPressed += (_, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(captured.ArticleUrl)) OpenUrlInEmbeddedBrowser(captured.ArticleUrl);
                };
                newsStrip.Children.Add(nCard);
            }
            band4News = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Patch notes & news", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = newsStrip }
                }
            };
        }

        // ============================================================
        // BAND 5: Frameless Similar Games in Library (166×236 portrait cards)
        // ============================================================
        var relatedGames = FindRelatedGames(game, snapshot);
        StackPanel? band5Related = null;
        if (relatedGames.Count > 0)
        {
            var relStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var rg in relatedGames)
            {
                var captured = rg;
                var relCard = new Border
                {
                    Width = 166,
                    Height = 236,
                    CornerRadius = new CornerRadius(0),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        Children =
                        {
                            CreateCoverControl(captured, 166, 236),
                            new Border
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Height = 74,
                                Background = new LinearGradientBrush
                                {
                                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                                    GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(225, 0, 0, 0), 1)]
                                }
                            },
                            new TextBlock
                            {
                                Text = captured.Title,
                                FontSize = 15,
                                FontWeight = FontWeight.SemiBold,
                                Foreground = Brushes.White,
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Margin = new Thickness(10, 0, 10, 8),
                                TextWrapping = TextWrapping.Wrap,
                                MaxLines = 2
                            }
                        }
                    }
                };
                relCard.PointerPressed += (_, _) => OpenGamePage(captured);
                relStrip.Children.Add(relCard);
            }
            band5Related = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Similar games in your library", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = relStrip }
                }
            };
        }

        // ============================================================
        // BAND 6: Frameless Similar Offers (320×180 panoramic deal cards)
        // ============================================================
        var similarOffers = _cachedOffers
            .Where(o => o.IsDiscount && !o.Title.Equals(game.Title, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(o => o.DiscountPercent ?? 0)
            .Take(8)
            .ToArray();
        StackPanel? band6Offers = null;
        if (similarOffers.Length > 0)
        {
            var offersStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var offer in similarOffers)
            {
                var captured = offer;
                var oImg = new Image { Stretch = Stretch.UniformToFill };
                var imgUrl = captured.HeroImageUrl ?? captured.ImageUrl ?? captured.CoverImageUrl;
                if (!string.IsNullOrWhiteSpace(imgUrl))
                    AvaloniaArtworkCache.LoadIntoImage(oImg, [imgUrl], 380, null, ct);

                var oCard = new Border
                {
                    Width = 320,
                    Height = 180,
                    CornerRadius = new CornerRadius(0),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        Children =
                        {
                            oImg,
                            new Border
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Height = 96,
                                Background = new LinearGradientBrush
                                {
                                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                                    GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(235, 0, 0, 0), 1)]
                                }
                            },
                            new StackPanel
                            {
                                VerticalAlignment = VerticalAlignment.Bottom,
                                Margin = new Thickness(12, 0, 12, 10),
                                Spacing = 4,
                                Children =
                                {
                                    new TextBlock { Text = captured.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new DockPanel
                                    {
                                        Children =
                                        {
                                            new StackPanel
                                            {
                                                [DockPanel.DockProperty] = Dock.Right,
                                                Orientation = Orientation.Horizontal,
                                                Spacing = 6,
                                                Children =
                                                {
                                                    new Border
                                                    {
                                                        Background = ConsoleThemeHelper.DiscountBgBrush,
                                                        CornerRadius = new CornerRadius(3),
                                                        Padding = new Thickness(6, 2),
                                                        Child = new TextBlock { Text = captured.ShortKindLabel, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush }
                                                    },
                                                    new TextBlock { Text = captured.CardPriceLabel, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center }
                                                }
                                            },
                                            new TextBlock { Text = captured.StoreBadgeLabel, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#D0D0D8")), VerticalAlignment = VerticalAlignment.Center }
                                        }
                                    }
                                }
                            }
                        }
                    }
                };
                oCard.PointerPressed += (_, _) => OpenOfferDetailInConsole(captured);
                offersStrip.Children.Add(oCard);
            }
            band6Offers = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Similar offers", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = offersStrip }
                }
            };
        }

        // Assemble bands cleanly
        var pageStack = new StackPanel
        {
            Spacing = 28,
            Margin = new Thickness(0, 6, 12, 36),
            Children = { band1Hero, mediaSection, band3Achievements }
        };
        if (band4News is not null) pageStack.Children.Add(band4News);
        if (band5Related is not null) pageStack.Children.Add(band5Related);
        if (band6Offers is not null) pageStack.Children.Add(band6Offers);

        // Kick off async media/trailer & achievements highlight loading
        _ = LoadGamePageMediaAndTrailerAsync(game, primaryCopy, heroTrailer, trailerFrame, trailerMuteBtn, trailerReplayBtn, trailerFullBtn, mediaStrip, mediaSection, ct);
        _ = LoadGamePageAchievementsHighlightsAsync(game, achSummaryText, achProgress, achHighlights, ct);

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = pageStack };
    }

    private async Task LoadGamePageMediaAndTrailerAsync(
        Game game,
        GameCopy? primaryCopy,
        VideoSurface heroTrailer,
        Border trailerFrame,
        Button muteBtn,
        Button replayBtn,
        Button fullBtn,
        StackPanel mediaStrip,
        StackPanel mediaSection,
        CancellationToken ct)
    {
        try
        {
            var trailers = new List<(string Label, string Source)>();
            var screenshots = new List<(string Label, string Source, bool IsLocal)>();

            if (_coreServices?.MediaGallery is { } gallery)
            {
                var loadedShots = await gallery.LoadScreenshotsAsync(game, primaryCopy, ct).ConfigureAwait(false);
                AppendMediaEntries(loadedShots, screenshots);
            }

            var savedMedia = await _store.GetGameMediaPageAsync(game.Id, 0, 24, ct).ConfigureAwait(false);
            foreach (var item in savedMedia)
            {
                var asset = item.Asset;
                if (asset.Kind is GameMediaKind.Trailer or GameMediaKind.PersonalClip)
                {
                    var src = !string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath)
                        ? asset.LocalPath
                        : asset.SourceUri?.AbsoluteUri;
                    if (!string.IsNullOrWhiteSpace(src) && !trailers.Any(t => string.Equals(t.Source, src, StringComparison.OrdinalIgnoreCase)))
                        trailers.Add((!string.IsNullOrWhiteSpace(asset.LocalPath) ? Path.GetFileNameWithoutExtension(asset.LocalPath) : "Trailer", src));
                }
                else if (asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
                {
                    if (!string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath))
                    {
                        if (!screenshots.Any(s => string.Equals(s.Source, asset.LocalPath, StringComparison.OrdinalIgnoreCase)))
                            screenshots.Add((Path.GetFileNameWithoutExtension(asset.LocalPath), asset.LocalPath, true));
                    }
                    else if (asset.SourceUri?.AbsoluteUri is { Length: > 0 } u && !screenshots.Any(s => string.Equals(s.Source, u, StringComparison.OrdinalIgnoreCase)))
                    {
                        screenshots.Add((game.Title, u, false));
                    }
                }
            }

            var trailerUrl = await ResolvePlayableTrailerForGameAsync(game, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(trailerUrl) && !trailers.Any(t => string.Equals(t.Source, trailerUrl, StringComparison.OrdinalIgnoreCase)))
                trailers.Insert(0, ("Official Trailer", trailerUrl));

            if (ct.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) return;

                if (trailers.Count > 0 && !_accessibility.ReducedMotion)
                {
                    _activeGamePageTrailerSource = trailers[0].Source;
                    heroTrailer.MuteAndLoop = true;
                    heroTrailer.SetMuted(true);
                    heroTrailer.SetSource(trailers[0].Source);
                    heroTrailer.IsVisible = true;
                    trailerFrame.IsVisible = true;
                    muteBtn.IsVisible = true;
                    replayBtn.IsVisible = true;
                    fullBtn.IsVisible = true;
                }

                mediaStrip.Children.Clear();
                foreach (var (label, src) in trailers.Take(3))
                {
                    var capturedSrc = src;
                    var capturedLabel = label;
                    var tCard = new Border
                    {
                        Width = 350,
                        Height = 197,
                        CornerRadius = new CornerRadius(4),
                        Background = ConsoleThemeHelper.SurfaceBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = new StackPanel
                        {
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Spacing = 10,
                            Children =
                            {
                                new Border
                                {
                                    Width = 56,
                                    Height = 56,
                                    CornerRadius = new CornerRadius(28),
                                    Background = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0)),
                                    BorderBrush = ConsoleThemeHelper.AccentBrush,
                                    BorderThickness = new Thickness(1.5),
                                    Child = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconPlay, 22, Brushes.White, filled: true)
                                },
                                new TextBlock { Text = capturedLabel, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                            }
                        }
                    };
                    tCard.PointerPressed += (_, _) => ShowVideoLightbox($"{game.Title} — {capturedLabel}", capturedSrc);
                    mediaStrip.Children.Add(tCard);
                }

                var shotList = screenshots.Take(10).ToArray();
                for (var i = 0; i < shotList.Length; i++)
                {
                    var idx = i;
                    var s = shotList[i];
                    var img = new Image { Stretch = Stretch.UniformToFill };
                    AvaloniaArtworkCache.LoadIntoImage(img, [s.Source], 540, null, ct);
                    var sCard = new Border
                    {
                        Width = 350,
                        Height = 197,
                        CornerRadius = new CornerRadius(4),
                        ClipToBounds = true,
                        Background = ConsoleThemeHelper.RaisedBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = img
                    };
                    sCard.PointerPressed += (_, _) => OpenScreenshotGalleryLightbox(shotList, idx);
                    mediaStrip.Children.Add(sCard);
                }

                mediaSection.IsVisible = mediaStrip.Children.Count > 0;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<IReadOnlyList<GameAchievement>> LoadAllAchievementsForGameAsync(Game game, CancellationToken ct)
    {
        var results = new List<GameAchievement>();
        foreach (var copy in game.SourceCopies.Where(c => !c.IsRetired && c.Id > 0))
        {
            var chunk = await _store.GetAchievementsAsync(copy.Id, ct).ConfigureAwait(false);
            results.AddRange(chunk);
        }
        return results;
    }

    private async Task LoadGamePageAchievementsHighlightsAsync(
        Game game,
        TextBlock summaryText,
        ProgressBar progressBar,
        WrapPanel highlightsHost,
        CancellationToken ct)
    {
        try
        {
            var list = await LoadAllAchievementsForGameAsync(game, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || list.Count == 0) return;

            var unlocked = list.Where(a => a.IsUnlocked).ToArray();
            var pct = list.Count > 0 ? unlocked.Length * 100.0 / list.Count : 0;
            var recent = unlocked.OrderByDescending(a => a.UnlockedAtUtc ?? DateTimeOffset.MinValue).FirstOrDefault();
            var rarest = unlocked.Where(a => a.RarityPercent is > 0).OrderBy(a => a.RarityPercent).FirstOrDefault();

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) return;
                summaryText.Text = $"{unlocked.Length} / {list.Count} unlocked ({pct:0}%)";
                progressBar.Value = pct;
                highlightsHost.Children.Clear();

                void AddHighlight(string tag, GameAchievement? a)
                {
                    if (a is null) return;
                    var img = new Image { Stretch = Stretch.UniformToFill };
                    var iconSrc = a.IconUrl;
                    if (!string.IsNullOrWhiteSpace(iconSrc))
                        AvaloniaArtworkCache.LoadIntoImage(img, [iconSrc], 96, null, ct);

                    highlightsHost.Children.Add(new Border
                    {
                        Width = 410,
                        Background = ConsoleThemeHelper.RaisedBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(2),
                        Padding = new Thickness(12, 10),
                        Child = new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("52,*"),
                            ColumnSpacing = 12,
                            Children =
                            {
                                new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(3), ClipToBounds = true, Background = ConsoleThemeHelper.SurfaceBrush, Child = img },
                                new StackPanel
                                {
                                    [Grid.ColumnProperty] = 1,
                                    VerticalAlignment = VerticalAlignment.Center,
                                    Spacing = 2,
                                    Children =
                                    {
                                        new TextBlock { Text = tag.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.AccentBrush },
                                        new TextBlock { Text = a.Name, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                        new TextBlock { Text = a.RarityPercent is > 0 ? $"{a.RarityPercent.Value:0.0}% rarity" : (a.Description ?? ""), FontSize = 12, Foreground = ConsoleThemeHelper.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }
                                    }
                                }
                            }
                        }
                    });
                }

                AddHighlight("Most recent unlocked", recent);
                if (rarest is not null && rarest.ExternalId != recent?.ExternalId)
                    AddHighlight("Rarest unlocked", rarest);
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task SyncGameAchievementsAsync(
        Game game,
        GameCopy? primaryCopy,
        TextBlock summaryText,
        ProgressBar progressBar,
        WrapPanel highlightsHost,
        CancellationToken ct)
    {
        if (_coreServices?.AchievementSync is not { } sync || primaryCopy is null) return;
        summaryText.Text = "Syncing achievements…";
        try
        {
            await sync.SyncAsync(primaryCopy, ct, forceRefresh: true);
            await LoadGamePageAchievementsHighlightsAsync(game, summaryText, progressBar, highlightsHost, ct);
        }
        catch (Exception ex)
        {
            summaryText.Text = $"Sync warning: {ex.Message}";
        }
    }

    private IReadOnlyList<Game> FindRelatedGames(Game game, GameMetadataSnapshot? snapshot)
    {
        var genreTokens = (snapshot?.GetDisplayValue(GameMetadataField.Genres) ?? "")
            .Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _games
            .Where(g => g.Id != game.Id)
            .OrderByDescending(g =>
            {
                var score = 0;
                if (_metadataSnapshots.TryGetValue(g.Id, out var s))
                {
                    var gGenres = (s.GetDisplayValue(GameMetadataField.Genres) ?? "")
                        .Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    score += gGenres.Count(x => genreTokens.Contains(x)) * 3;
                }
                if (string.Equals(g.PrimaryStoreLabel, game.PrimaryStoreLabel, StringComparison.OrdinalIgnoreCase)) score += 1;
                if (g.IsFavorite) score += 1;
                return score;
            })
            .ThenByDescending(g => g.PlaytimeSeconds)
            .Take(10)
            .ToArray();
    }
}
