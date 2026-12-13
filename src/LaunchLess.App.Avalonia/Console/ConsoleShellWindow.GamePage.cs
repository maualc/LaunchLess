using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private sealed class ConsoleGameBandItem(Control visual, Action activate, bool isCarouselCard = false)
    {
        public Control Visual { get; } = visual;
        public Action Activate { get; } = activate;
        public bool IsCarouselCard { get; } = isCarouselCard;
    }

    private sealed class ConsoleGameBand(string key, Control anchor, ScrollViewer? scroller = null)
    {
        public string Key { get; } = key;
        public Control Anchor { get; } = anchor;
        public ScrollViewer? Scroller { get; } = scroller;
        public List<ConsoleGameBandItem> Items { get; } = [];
        public int SelectedIndex { get; set; }
    }

    private CancellationTokenSource? _gamePageCts;
    private VideoSurface? _gamePageTrailer;
    private string? _activeGamePageTrailerSource;
    private bool _gamePageTrailerMuted = true;
    private DispatcherTimer? _gamePageTrailerSwapTimer;

    private ConsoleSection _gamePageReturnSection = ConsoleSection.Home;
    private bool _achievementsReturnToGamePage;
    private long _gamePageActiveGameId;
    private int _gamePageSelectedCopyIndex;

    private ScrollViewer? _gamePageScroll;
    private ScrollViewer? _gamePageDescriptionScroll;
    private readonly List<ConsoleGameBand> _gamePageBands = [];
    private int _gamePageBandIndex;

    // In-Console Game Options Modal Overlay (matches Windows ControllerWindow.GameOptions.cs)
    private Border? _gameOptionsOverlay;
    private StackPanel? _gameOptionsListHost;
    private TextBlock? _gameOptionsHeaderTitle;
    private readonly List<(Button Button, Action Invoke)> _gameOptionsItems = [];
    private int _gameOptionsSelectedIndex;

    private void StopGamePageTrailer()
    {
        _gamePageTrailerSwapTimer?.Stop();
        _gamePageTrailerSwapTimer = null;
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

    private Control BuildConsoleGameOptionsOverlay()
    {
        _gameOptionsHeaderTitle = new TextBlock
        {
            Text = "Game options",
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush
        };
        _gameOptionsListHost = new StackPanel { Spacing = 8 };

        var card = new Border
        {
            Width = 500,
            MaxHeight = 620,
            Background = ConsoleThemeHelper.SurfaceBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(24, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    _gameOptionsHeaderTitle,
                    new ScrollViewer
                    {
                        MaxHeight = 470,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = _gameOptionsListHost
                    },
                    new TextBlock
                    {
                        Text = "↑/↓ Navigate · Enter/A Select · Esc/B Close",
                        FontSize = 12,
                        Foreground = ConsoleThemeHelper.MutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            }
        };

        _gameOptionsOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)),
            Child = card
        };
        _gameOptionsOverlay.PointerPressed += (s, e) =>
        {
            if (ReferenceEquals(e.Source, _gameOptionsOverlay))
                CloseConsoleGameOptionsModal();
        };
        return _gameOptionsOverlay;
    }

    private void OpenConsoleGameOptionsModal(Game game, GameCopy? activeCopy)
    {
        if (_gameOptionsOverlay is null || _gameOptionsListHost is null || _gameOptionsHeaderTitle is null) return;
        _gameOptionsHeaderTitle.Text = $"{game.Title} · Options";
        _gameOptionsListHost.Children.Clear();
        _gameOptionsItems.Clear();

        void AddOption(string label, string? subtitle, Action action)
        {
            var content = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                }
            };
            if (!string.IsNullOrWhiteSpace(subtitle))
                content.Children.Add(new TextBlock { Text = subtitle, FontSize = 12.5, Foreground = ConsoleThemeHelper.MutedBrush });

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 10),
                Background = ConsoleThemeHelper.RaisedBrush,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Content = content
            };
            btn.Click += (_, _) => action();
            _gameOptionsItems.Add((btn, action));
            _gameOptionsListHost.Children.Add(btn);
        }

        AddOption("View all achievements", "Open the full achievements screen for this game", () =>
        {
            CloseConsoleGameOptionsModal();
            OpenGameAchievementsPage(game);
        });

        var currentStatus = GameCompletionStatus.TranslateLabel(game.CompletionStatus);
        AddOption($"Progress status: {currentStatus}", "Cycle completion status (Playing, Completed, Backlog…)", async () =>
        {
            var all = GameCompletionStatus.AllIds;
            var idx = -1;
            for (var i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i], game.CompletionStatus, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            var next = all[(idx + 1) % all.Count];
            await _store.SetGameCompletionStatusAsync(game.Id, next, _lifetime.Token);
            _selectedGame = game with { CompletionStatus = next };
            await ReloadLibraryAsync();
            CloseConsoleGameOptionsModal();
            RenderActiveSection();
        });

        AddOption(game.IsFavorite ? "Remove from favorites" : "Add to favorites", "Pin this game to your favorites shelf", async () =>
        {
            var next = !game.IsFavorite;
            await _store.SetFavoriteAsync(game.Id, next, _lifetime.Token);
            _selectedGame = game with { IsFavorite = next };
            await ReloadLibraryAsync();
            CloseConsoleGameOptionsModal();
            RenderActiveSection();
        });

        AddOption("Cloud saves", "Sync or manage cloud save backups", () =>
        {
            CloseConsoleGameOptionsModal();
            CloudSavesRequested?.Invoke(game);
        });

        AddOption("Compatibility & launch settings", "Configure Proton, Wine, or launch options", () =>
        {
            CloseConsoleGameOptionsModal();
            GameOptionsRequested?.Invoke(game);
        });

        AddOption("Open store page", "Browse this game's store page in the integrated browser", () =>
        {
            CloseConsoleGameOptionsModal();
            OpenUrlInEmbeddedBrowser(ResolveStoreUrlForGame(game));
        });

        if (activeCopy is not null && !IsGameInstalledLocally(game))
        {
            AddOption($"Install ({GameCopy.StoreLabel(activeCopy.Store)})", "Install or manage game files", () =>
            {
                CloseConsoleGameOptionsModal();
                InstallGameRequested?.Invoke(game);
            });
        }

        AddOption("Close", null, CloseConsoleGameOptionsModal);

        _gameOptionsSelectedIndex = 0;
        _gameOptionsOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);
        UpdateConsoleGameOptionsFocus();
    }

    private void CloseConsoleGameOptionsModal()
    {
        if (_gameOptionsOverlay is null || !_gameOptionsOverlay.IsVisible) return;
        _gameOptionsOverlay.IsVisible = false;
        _uiSounds.Play(UiSound.Back);
    }

    private bool HandleConsoleGameOptionsGamepad(GamepadNavigationAction action)
    {
        if (_gameOptionsOverlay is not { IsVisible: true }) return false;
        if (_gameOptionsItems.Count == 0)
        {
            CloseConsoleGameOptionsModal();
            return true;
        }

        switch (action)
        {
            case GamepadNavigationAction.Up:
                _gameOptionsSelectedIndex = (_gameOptionsSelectedIndex - 1 + _gameOptionsItems.Count) % _gameOptionsItems.Count;
                _uiSounds.Play(UiSound.Navigate);
                UpdateConsoleGameOptionsFocus();
                return true;
            case GamepadNavigationAction.Down:
                _gameOptionsSelectedIndex = (_gameOptionsSelectedIndex + 1) % _gameOptionsItems.Count;
                _uiSounds.Play(UiSound.Navigate);
                UpdateConsoleGameOptionsFocus();
                return true;
            case GamepadNavigationAction.Play:
                _gameOptionsItems[_gameOptionsSelectedIndex].Invoke();
                return true;
            case GamepadNavigationAction.Back:
                CloseConsoleGameOptionsModal();
                return true;
            default:
                return true;
        }
    }

    private void UpdateConsoleGameOptionsFocus()
    {
        for (var i = 0; i < _gameOptionsItems.Count; i++)
        {
            var sel = i == _gameOptionsSelectedIndex;
            var btn = _gameOptionsItems[i].Button;
            btn.BorderBrush = sel ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.LineBrush;
            btn.BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (sel) btn.BringIntoView();
        }
    }

    internal bool HandleGamePageDirectionalInput(GamepadNavigationAction action)
    {
        if (ActiveSection != ConsoleSection.GamePage) return false;
        if (_gameOptionsOverlay is { IsVisible: true })
            return HandleConsoleGameOptionsGamepad(action);

        var activeBands = _gamePageBands.Where(b => b.Items.Count > 0).ToList();
        if (activeBands.Count == 0)
        {
            if (action == GamepadNavigationAction.Back)
            {
                ReturnFromGamePage();
                return true;
            }
            return false;
        }

        _gamePageBandIndex = Math.Clamp(_gamePageBandIndex, 0, activeBands.Count - 1);
        var band = activeBands[_gamePageBandIndex];
        band.SelectedIndex = Math.Clamp(band.SelectedIndex, 0, band.Items.Count - 1);

        switch (action)
        {
            case GamepadNavigationAction.Left:
            {
                var next = Math.Clamp(band.SelectedIndex - 1, 0, band.Items.Count - 1);
                if (next == band.SelectedIndex) return true;
                band.SelectedIndex = next;
                _uiSounds.Play(UiSound.Navigate);
                ApplyGamePageBandFocusVisuals(activeBands, scrollVertical: false);
                return true;
            }
            case GamepadNavigationAction.Right:
            {
                var next = Math.Clamp(band.SelectedIndex + 1, 0, band.Items.Count - 1);
                if (next == band.SelectedIndex) return true;
                band.SelectedIndex = next;
                _uiSounds.Play(UiSound.Navigate);
                ApplyGamePageBandFocusVisuals(activeBands, scrollVertical: false);
                return true;
            }
            case GamepadNavigationAction.Up:
            {
                if (_gamePageBandIndex <= 0)
                {
                    EnterTopHeaderFocus(_gamePageReturnSection == ConsoleSection.GamePage ? ConsoleSection.Home : _gamePageReturnSection);
                    return true;
                }
                _gamePageBandIndex--;
                _uiSounds.Play(UiSound.Navigate);
                ApplyGamePageBandFocusVisuals(activeBands, scrollVertical: true);
                return true;
            }
            case GamepadNavigationAction.Down:
            {
                if (_gamePageBandIndex >= activeBands.Count - 1) return true;
                _gamePageBandIndex++;
                _uiSounds.Play(UiSound.Navigate);
                ApplyGamePageBandFocusVisuals(activeBands, scrollVertical: true);
                return true;
            }
            case GamepadNavigationAction.PageUp:
            {
                if (_gamePageDescriptionScroll is not null)
                    _gamePageDescriptionScroll.Offset = new Vector(0, Math.Max(0, _gamePageDescriptionScroll.Offset.Y - 48));
                return true;
            }
            case GamepadNavigationAction.PageDown:
            {
                if (_gamePageDescriptionScroll is not null)
                    _gamePageDescriptionScroll.Offset = new Vector(0, _gamePageDescriptionScroll.Offset.Y + 48);
                return true;
            }
            case GamepadNavigationAction.Play:
            {
                band.Items[band.SelectedIndex].Activate();
                return true;
            }
            case GamepadNavigationAction.Back:
            {
                ReturnFromGamePage();
                return true;
            }
            default:
                return false;
        }
    }

    private void ReturnFromGamePage()
    {
        StopGamePageTrailer();
        var target = _gamePageReturnSection == ConsoleSection.GamePage ? ConsoleSection.Home : _gamePageReturnSection;
        _uiSounds.Play(UiSound.Back);
        NavigateToSection((int)target);
    }

    private void ApplyGamePageBandFocusVisuals(IReadOnlyList<ConsoleGameBand> activeBands, bool scrollVertical)
    {
        var accent = ConsoleThemeHelper.AccentBrush;
        var line = ConsoleThemeHelper.LineBrush;

        for (var bIdx = 0; bIdx < activeBands.Count; bIdx++)
        {
            var band = activeBands[bIdx];
            var isBandActive = bIdx == _gamePageBandIndex;
            for (var i = 0; i < band.Items.Count; i++)
            {
                var item = band.Items[i];
                var focused = !_topHeaderFocused && isBandActive && i == band.SelectedIndex;

                if (item.Visual is Border border)
                {
                    border.BorderBrush = focused ? accent : line;
                    border.BorderThickness = new Thickness(focused ? 2.5 : 1);
                    if (item.IsCarouselCard && !_accessibility.ReducedMotion)
                    {
                        border.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                        border.RenderTransform = new ScaleTransform(focused ? 1.045 : 1.0, focused ? 1.045 : 1.0);
                    }
                }
                else if (item.Visual is Button button)
                {
                    button.BorderBrush = focused ? accent : line;
                    button.BorderThickness = new Thickness(focused ? 2.5 : 1);
                }

                if (focused)
                {
                    if (band.Scroller is not null)
                        item.Visual.BringIntoView();
                }
            }
        }

        if (scrollVertical && _gamePageScroll is not null && _gamePageBandIndex >= 0 && _gamePageBandIndex < activeBands.Count)
        {
            if (_gamePageBandIndex == 0)
            {
                _gamePageScroll.Offset = new Vector(0, 0);
            }
            else
            {
                activeBands[_gamePageBandIndex].Anchor.BringIntoView();
            }
        }
    }

    private Control BuildGamePageView()
    {
        StopGamePageTrailer();
        _gamePageBands.Clear();
        _gamePageBandIndex = 0;

        if (_selectedGame is not { } game)
            return ConsoleThemeHelper.MakeSectionSurface(new TextBlock
            {
                Text = "Select a game from Home, Library, or Emulation.",
                FontSize = 20,
                Foreground = ConsoleThemeHelper.MutedBrush
            });

        if (_gamePageActiveGameId != game.Id)
        {
            _gamePageActiveGameId = game.Id;
            _gamePageSelectedCopyIndex = 0;
        }

        _gamePageCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _gamePageCts.Token;

        _metadataSnapshots.TryGetValue(game.Id, out var snapshot);
        GameHowLongToBeat? cachedHltb = null;
        if (_coreServices?.HowLongToBeatIndex.TryGet(game.Id, out var idxHltb) == true)
            cachedHltb = idxHltb;
        else if (_hltbMap.TryGetValue(game.Id, out var mapHltb) && mapHltb.HasAnyEstimate)
            cachedHltb = mapHltb;

        _achievementSummaries.TryGetValue(game.Id, out var achSummary);

        var activeCopies = game.SourceCopies.Where(c => !c.IsRetired).ToArray();
        if (activeCopies.Length > 0)
            _gamePageSelectedCopyIndex = Math.Clamp(_gamePageSelectedCopyIndex, 0, activeCopies.Length - 1);
        else
            _gamePageSelectedCopyIndex = 0;

        var selectedCopy = activeCopies.Length > 0 ? activeCopies[_gamePageSelectedCopyIndex] : null;
        var isCopyInstalled = selectedCopy is not null
            ? (selectedCopy.IsInstalled || (!string.IsNullOrWhiteSpace(selectedCopy.LaunchTarget) && Path.IsPathFullyQualified(selectedCopy.LaunchTarget) && File.Exists(selectedCopy.LaunchTarget)))
            : IsGameInstalledLocally(game);

        // ============================================================
        // BAND 1: Open Frameless Windows-Style Hero Column + Top-Left Identity-to-Trailer Slot
        // ============================================================
        var heroTrailer = new VideoSurface { MuteAndLoop = true, IsVisible = false };
        _gamePageTrailer = heroTrailer;
        _gamePageTrailerMuted = true;

        var trailerMuteBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconMute, "Unmute trailer", () => { }, size: 38, iconSize: 16, circular: true);
        trailerMuteBtn.IsVisible = false;
        var trailerFullBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconExternal, "Fullscreen trailer", () =>
        {
            if (!string.IsNullOrWhiteSpace(_activeGamePageTrailerSource))
                ShowVideoLightbox($"{game.Title} — Trailer", _activeGamePageTrailerSource);
        }, size: 38, iconSize: 16, circular: true);
        trailerFullBtn.IsVisible = false;

        trailerMuteBtn.Click += (_, _) =>
        {
            _gamePageTrailerMuted = !_gamePageTrailerMuted;
            heroTrailer.SetMuted(_gamePageTrailerMuted);
            heroTrailer.SetVolume(_gamePageTrailerMuted ? 0 : 80);
            trailerMuteBtn.Content = ConsoleThemeHelper.MakeIcon(_gamePageTrailerMuted ? ConsoleThemeHelper.IconMute : ConsoleThemeHelper.IconSound, 16, ConsoleThemeHelper.TextBrush, 1.8);
            ToolTip.SetTip(trailerMuteBtn, _gamePageTrailerMuted ? "Unmute trailer" : "Mute trailer");
            _musicPausedByMedia = !_gamePageTrailerMuted;
            ApplyConsoleMusic();
        };

        // Top-left identity slot: displays logo/title first, then swaps cleanly to 16:9 corner trailer after 3s (matching Windows ControllerWindow.GamePage)
        var slotWidth = Math.Clamp(Bounds.Width * 0.22, 320, 440);
        var videoHeight = Math.Round(slotWidth * 9.0 / 16.0);
        var titleFallback = new TextBlock
        {
            Text = game.Title,
            FontSize = 36,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var logoImg = new Image
        {
            MaxHeight = 116,
            MaxWidth = slotWidth * 1.15,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Stretch = Stretch.Uniform,
            IsVisible = false
        };
        var identitySlot = new Grid
        {
            MinHeight = 76,
            MaxHeight = 124,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { titleFallback, logoImg }
        };

        var cornerTrailerBox = new Border
        {
            Width = slotWidth,
            Height = videoHeight,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Background = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Left,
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
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(10),
                        Children = { trailerMuteBtn, trailerFullBtn }
                    }
                }
            }
        };

        // Title revealed under corner trailer once it swaps in (matches Windows _gameMetaTitle)
        var trailerRevealedTitle = new TextBlock
        {
            Text = game.Title,
            FontSize = 23,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false
        };

        var topIdentityOrTrailerSlot = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { identitySlot, cornerTrailerBox, trailerRevealedTitle }
        };

        var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(game);
        var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(game, cachedLogoPath: cachedLogo);
        if (logoCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, logoCandidates, AvaloniaArtworkCache.ConsoleLogoDecodeWidth, loaded =>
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
                        AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [found], AvaloniaArtworkCache.ConsoleLogoDecodeWidth, loaded =>
                        {
                            if (loaded) { logoImg.IsVisible = true; titleFallback.IsVisible = false; }
                        }, ct);
                    });
                }
                catch { }
            }, ct);
        }

        // Developer/Publisher stacked above Store icon + name (matches Windows ControllerWindow.GamePage.cs)
        var devs = snapshot?.GetDisplayValue(GameMetadataField.Developers);
        var pubs = snapshot?.GetDisplayValue(GameMetadataField.Publishers);
        var metaLine = string.Join(" · ", new[] { devs, pubs }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));

        var storeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var storeName in activeCopies.Select(c => c.Store).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            var sIcon = StorefrontIconView.Create(storeName, 18, ConsoleThemeHelper.TextBrush);
            if (sIcon is not null) storeRow.Children.Add(sIcon);
        }
        storeRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(game.CopiesLabel) ? game.PrimaryStoreLabel : game.CopiesLabel,
            FontSize = 15.5,
            Foreground = ConsoleThemeHelper.TextBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        var metaStack = new StackPanel { Spacing = 3 };
        if (!string.IsNullOrWhiteSpace(metaLine))
        {
            metaStack.Children.Add(new TextBlock
            {
                Text = metaLine,
                FontSize = 15.5,
                Foreground = ConsoleThemeHelper.MutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        metaStack.Children.Add(storeRow);

        // Friends currently playing this game
        var friendsPlaying = _coreServices?.Friends.Friends
            .Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing
                && (f.LinkedGameId == game.Id || (!string.IsNullOrWhiteSpace(f.GameTitle) && f.GameTitle.Equals(game.Title, StringComparison.OrdinalIgnoreCase))))
            .Take(4)
            .ToArray() ?? [];

        // Action Buttons Row (matches Windows: Play / Install on <Store> + Game options + Heart [+ Copy Switcher when multi-copy])
        var primaryLabel = isCopyInstalled
            ? Loc.T("UiPlay", "Play")
            : (selectedCopy is not null ? $"Install on {GameCopy.StoreLabel(selectedCopy.Store)}" : Loc.T("UiInstall", "Install"));

        Action invokePrimary = () =>
        {
            if (isCopyInstalled || InstallGameRequested is null) InvokePlayGame(game);
            else InstallGameRequested.Invoke(game);
        };
        var playBtn = ConsoleThemeHelper.MakeConsoleButton(
            primaryLabel,
            invokePrimary,
            primary: true,
            minHeight: 52,
            fontSize: 19);
        playBtn.MinWidth = 185;
        playBtn.CornerRadius = new CornerRadius(2);

        Action invokeOptions = () => OpenConsoleGameOptionsModal(game, selectedCopy);
        var optionsBtn = ConsoleThemeHelper.MakeConsoleButton(
            "Game options",
            invokeOptions,
            minHeight: 52,
            fontSize: 19);
        optionsBtn.CornerRadius = new CornerRadius(2);

        var heartPath = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(ConsoleThemeHelper.IconHeart),
            Width = 24,
            Height = 24,
            Stretch = Stretch.Uniform,
            Fill = game.IsFavorite ? new SolidColorBrush(Color.Parse("#FF4D5E")) : Brushes.Transparent,
            Stroke = new SolidColorBrush(Color.Parse("#FF4D5E")),
            StrokeThickness = 1.8
        };
        Action invokeFavorite = async () =>
        {
            var next = !game.IsFavorite;
            await _store.SetFavoriteAsync(game.Id, next, _lifetime.Token);
            _selectedGame = game with { IsFavorite = next };
            await ReloadLibraryAsync();
            RenderActiveSection();
        };
        var favBtn = new Button
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(2),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = heartPath
        };
        ToolTip.SetTip(favBtn, Loc.T("UiFavorite", "Favorite"));
        favBtn.Click += (_, _) => invokeFavorite();

        var actionsRow = new WrapPanel
        {
            ItemSpacing = 10,
            LineSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0)
        };
        actionsRow.Children.Add(playBtn);
        actionsRow.Children.Add(optionsBtn);
        actionsRow.Children.Add(favBtn);

        var actionsBand = new ConsoleGameBand("actions", topIdentityOrTrailerSlot);
        actionsBand.Items.Add(new ConsoleGameBandItem(playBtn, invokePrimary));
        actionsBand.Items.Add(new ConsoleGameBandItem(optionsBtn, invokeOptions));
        actionsBand.Items.Add(new ConsoleGameBandItem(favBtn, invokeFavorite));

        // Inline Copy Switcher when the game has multiple copies (matches Windows ControllerWindow.GamePage)
        if (activeCopies.Length > 1 && selectedCopy is not null)
        {
            Action cycleCopy = () =>
            {
                _gamePageSelectedCopyIndex = (_gamePageSelectedCopyIndex + 1) % activeCopies.Length;
                _uiSounds.Play(UiSound.Navigate);
                RenderActiveSection();
            };
            var copyBtn = ConsoleThemeHelper.MakeConsoleButton(
                $"{selectedCopy.DisplayLabel} ▸",
                cycleCopy,
                minHeight: 52,
                fontSize: 16);
            copyBtn.CornerRadius = new CornerRadius(2);
            actionsRow.Children.Add(copyBtn);
            actionsBand.Items.Add(new ConsoleGameBandItem(copyBtn, cycleCopy));
        }

        // Facts WrapPanel (PLAY TIME, LAST PLAYED, ORIGIN, RELEASE, STATUS, HOWLONGTOBEAT — matches Windows GamePage)
        var factsRow = new WrapPanel { ItemSpacing = 28, LineSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        TextBlock? hltbFactValueBlock = null;
        void AddFact(string label, string? value, bool isHltb = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var valBlock = new TextBlock { Text = value, FontSize = 16, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush };
            if (isHltb) hltbFactValueBlock = valBlock;
            factsRow.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                    valBlock
                }
            });
        }

        var copyPlaytime = selectedCopy is { PlaytimeSeconds: > 0 } ? selectedCopy.PlaytimeLabel : game.PlaytimeLabel;
        var copyLastPlayed = selectedCopy?.LastPlayedAtUtc ?? game.LastPlayedAtUtc;
        AddFact("Play time", copyPlaytime);
        AddFact("Last played", copyLastPlayed?.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) ?? "—");
        if (selectedCopy is not null)
        {
            var prov = string.Join(" · ", new[] { selectedCopy.ProvenanceBadgeText, selectedCopy.WillLaunchWithClientText }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            AddFact("Origin", prov);
        }
        AddFact("Release", snapshot?.GetDisplayValue(GameMetadataField.ReleaseDate));
        if (game.HasCompletionStatus)
            AddFact("Status", GameCompletionStatus.TranslateLabel(game.CompletionStatus));
        if (cachedHltb is { HasAnyEstimate: true })
            AddFact("HowLongToBeat", cachedHltb.CompactSummary, isHltb: true);

        // Genre chips (compact raised pills matching Windows GameChip)
        var genresRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var genresStr = snapshot?.GetDisplayValue(GameMetadataField.Genres);
        if (!string.IsNullOrWhiteSpace(genresStr))
        {
            foreach (var genre in genresStr.Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6))
            {
                genresRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(180, 32, 34, 42)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(9, 3),
                    Child = new TextBlock { Text = genre, FontSize = 13, Foreground = ConsoleThemeHelper.TextBrush }
                });
            }
        }

        // Scrollable 5-line Description with smooth bottom fade (matches Windows CreateGameDescription)
        var description = snapshot?.GetDisplayValue(GameMetadataField.Description);
        var descBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(description) ? "" : description,
            FontSize = 15.5,
            LineHeight = 22,
            Foreground = ConsoleThemeHelper.TextBrush,
            Opacity = 0.90,
            TextWrapping = TextWrapping.Wrap
        };
        _gamePageDescriptionScroll = new ScrollViewer
        {
            MaxHeight = 112,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            IsVisible = !string.IsNullOrWhiteSpace(description),
            Content = descBlock,
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.72),
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0)
                ]
            }
        };

        var leftHeroCol = new StackPanel
        {
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            Spacing = 9,
            Margin = new Thickness(0, 2, 0, 6),
            Children = { topIdentityOrTrailerSlot, metaStack }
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
        leftHeroCol.Children.Add(_gamePageDescriptionScroll);

        // ============================================================
        // BAND 2: Captures Carousel (borderless 16:9 tiles with bottom dissolve, matching Windows GamePage)
        // ============================================================
        var mediaStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var mediaScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = mediaStrip,
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.72),
                    new GradientStop(Color.FromArgb(165, 0, 0, 0), 0.88),
                    new GradientStop(Color.FromArgb(60, 0, 0, 0), 1.0)
                ]
            }
        };
        var mediaHeading = new TextBlock { Text = Loc.T("UiCaptures", "Captures"), FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush };
        var mediaSection = new StackPanel
        {
            Spacing = 10,
            IsVisible = false,
            Children = { mediaHeading, mediaScroller }
        };
        var screenshotsBand = new ConsoleGameBand("screenshots", mediaHeading, mediaScroller);

        // ============================================================
        // BAND 3: Achievements Summary Card (Focusable card opens Per-Game Achievements!)
        // ============================================================
        var achPct = achSummary.Total > 0
            ? Math.Clamp(achSummary.Percent >= 0 ? achSummary.Percent : 100d * achSummary.Unlocked / achSummary.Total, 0, 100)
            : 0d;
        var achSummaryText = new TextBlock
        {
            Text = achSummary.Total > 0
                ? $"{achSummary.Unlocked} / {achSummary.Total} unlocked ({achPct:0}%)"
                : "No achievements synced yet.",
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var achProgress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = achPct,
            Height = 6,
            Foreground = ConsoleThemeHelper.AccentBrush,
            Background = ConsoleThemeHelper.RaisedBrush
        };
        var achHighlights = new WrapPanel { ItemSpacing = 12, LineSpacing = 10 };
        Action openAllAch = () => OpenGameAchievementsPage(game);
        Action syncAch = () => _ = SyncGameAchievementsAsync(game, selectedCopy, achSummaryText, achProgress, achHighlights, ct);

        var syncAchBtn = ConsoleThemeHelper.MakeConsoleButton("Sync", syncAch, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 40, fontSize: 14);
        var viewAllAchBtn = ConsoleThemeHelper.MakeConsoleButton("View all achievements", openAllAch, primary: achSummary.Total > 0, iconData: ConsoleThemeHelper.IconTrophy, minHeight: 40, fontSize: 14);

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
        achCard.Cursor = new Cursor(StandardCursorType.Hand);
        achCard.PointerPressed += (_, _) => openAllAch();

        var achHeading = new TextBlock { Text = Loc.T("UiAchievements", "Achievements"), FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush };
        var band3Achievements = new StackPanel
        {
            Spacing = 12,
            Children = { achHeading, achCard }
        };
        var achievementsBand = new ConsoleGameBand("achievements", achHeading);
        achievementsBand.Items.Add(new ConsoleGameBandItem(achCard, openAllAch));
        achievementsBand.Items.Add(new ConsoleGameBandItem(syncAchBtn, syncAch));

        // ============================================================
        // BAND 4: Patch Notes & News (loaded via LocalDetailsDiskCache + SteamGameNewsService)
        // ============================================================
        var newsStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        var newsScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = newsStrip
        };
        var newsHeading = new TextBlock { Text = "Patch notes & news", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush };
        var band4News = new StackPanel
        {
            Spacing = 12,
            IsVisible = false,
            Children = { newsHeading, newsScroller }
        };
        var newsBand = new ConsoleGameBand("news", newsHeading, newsScroller);

        // ============================================================
        // BAND 5: Similar Games in Your Library (166×236 portrait cards)
        // ============================================================
        var relatedGames = FindRelatedGames(game, snapshot);
        StackPanel? band5Related = null;
        ConsoleGameBand? relatedBand = null;
        if (relatedGames.Count > 0)
        {
            var relStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var relScroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = relStrip
            };
            var relHeading = new TextBlock { Text = "Similar games in your library", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush };
            relatedBand = new ConsoleGameBand("library", relHeading, relScroller);

            foreach (var rg in relatedGames)
            {
                var captured = rg;
                var relCard = new Border
                {
                    Width = 166,
                    Height = 236,
                    CornerRadius = new CornerRadius(2),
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
                Action openRel = () => OpenGamePage(captured);
                relCard.PointerPressed += (_, _) => openRel();
                relStrip.Children.Add(relCard);
                relatedBand.Items.Add(new ConsoleGameBandItem(relCard, openRel, isCarouselCard: true));
            }
            band5Related = new StackPanel
            {
                Spacing = 12,
                Children = { relHeading, relScroller }
            };
        }

        // ============================================================
        // BAND 6: Similar Offers via GameOfferSimilarity.Find (matches Windows!)
        // ============================================================
        var gameGenres = GameOfferSimilarity.ReadList(snapshot?.GetDisplayValue(GameMetadataField.Genres));
        var gameCompanies = GameOfferSimilarity.ReadList(snapshot?.GetDisplayValue(GameMetadataField.Developers))
            .Concat(GameOfferSimilarity.ReadList(snapshot?.GetDisplayValue(GameMetadataField.Publishers)))
            .ToArray();
        var ownedTitles = _games.Select(g => g.Title).ToArray();
        var similarOffers = GameOfferSimilarity.Find(game.Title, gameGenres, gameCompanies, _cachedOffers, ownedTitles, DateTimeOffset.UtcNow, limit: 8)
            .Select(s => s.Offer)
            .ToArray();

        StackPanel? band6Offers = null;
        ConsoleGameBand? offersBand = null;
        if (similarOffers.Length > 0)
        {
            var offersStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var offersScroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = offersStrip
            };
            var offersHeading = new TextBlock { Text = "Similar offers", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush };
            offersBand = new ConsoleGameBand("offers", offersHeading, offersScroller);

            foreach (var offer in similarOffers)
            {
                var captured = offer;
                var oImg = new Image { Stretch = Stretch.UniformToFill };
                var imgUrl = captured.HeroImageUrl ?? captured.ImageUrl ?? captured.CoverImageUrl;

                var oCard = new Border
                {
                    Width = 320,
                    Height = 180,
                    CornerRadius = new CornerRadius(2),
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
                Action openOffer = () => OpenOfferDetailInConsole(captured);
                if (!string.IsNullOrWhiteSpace(imgUrl))
                {
                    ConsoleViewportMediaLoader.AttachLazyImage(
                        oImg,
                        oCard,
                        [imgUrl],
                        decodeWidth: AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth,
                        lifetimeToken: ct);
                }
                oCard.PointerPressed += (_, _) => openOffer();
                offersStrip.Children.Add(oCard);
                offersBand.Items.Add(new ConsoleGameBandItem(oCard, openOffer, isCarouselCard: true));
            }
            band6Offers = new StackPanel
            {
                Spacing = 12,
                Children = { offersHeading, offersScroller }
            };
        }

        // Rich Steam Information Band (headings, paragraphs, inline GIFs & WebM/MP4 videos)
        var richInfoHost = new StackPanel { Spacing = 6 };
        var richInfoHeading = new TextBlock
        {
            Text = Loc.T("UiInformation", "Information"),
            FontSize = 23,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush
        };
        var richInfoCard = ConsoleThemeHelper.MakeSectionSurface(richInfoHost, new Thickness(22, 18), cornerRadius: 4);
        richInfoCard.MaxWidth = 920;
        richInfoCard.HorizontalAlignment = HorizontalAlignment.Left;
        var richInfoSection = new StackPanel
        {
            Spacing = 12,
            IsVisible = false,
            Children = { richInfoHeading, richInfoCard }
        };

        // Register bands in vertical navigation order
        _gamePageBands.Add(actionsBand);
        _gamePageBands.Add(screenshotsBand);
        _gamePageBands.Add(achievementsBand);
        _gamePageBands.Add(newsBand);
        if (relatedBand is not null) _gamePageBands.Add(relatedBand);
        if (offersBand is not null) _gamePageBands.Add(offersBand);

        var pageStack = new StackPanel
        {
            Spacing = 20,
            Margin = new Thickness(0, 2, 12, 42),
            Children = { leftHeroCol, mediaSection, richInfoSection, band3Achievements, band4News }
        };
        if (band5Related is not null) pageStack.Children.Add(band5Related);
        if (band6Offers is not null) pageStack.Children.Add(band6Offers);

        _gamePageScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = pageStack
        };

        // Apply initial band focus ring immediately
        ApplyGamePageBandFocusVisuals(_gamePageBands.Where(b => b.Items.Count > 0).ToList(), scrollVertical: false);

        // Kick off async media/trailer, rich Steam description (GIFs/videos), Steam game news, HLTB, and achievements highlights
        _ = LoadGamePageMediaAndTrailerAsync(
            game, selectedCopy, heroTrailer, identitySlot, cornerTrailerBox, trailerRevealedTitle,
            trailerMuteBtn, trailerFullBtn, mediaStrip, mediaSection, screenshotsBand, ct);
        _ = LoadGamePageAchievementsHighlightsAsync(game, selectedCopy, achSummaryText, achProgress, achHighlights, ct);
        _ = LoadGamePageSteamNewsAsync(game, newsStrip, band4News, newsBand, ct);
        _ = LoadGamePageRichDescriptionAsync(game, description, descBlock, richInfoHost, richInfoSection, ct);
        if (cachedHltb is null && hltbFactValueBlock is null)
            _ = LoadGamePageHltbAsync(game, factsRow, ct);

        return _gamePageScroll;
    }

    private async Task LoadGamePageRichDescriptionAsync(
        Game game,
        string? savedPlain,
        TextBlock descBlock,
        StackPanel richInfoHost,
        StackPanel richInfoSection,
        CancellationToken ct)
    {
        if (_coreServices is not { } core) return;
        var lang = LocalizationService.SteamLanguage;
        var steamId = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId
            ?? game.MediaSteamAppId;

        if (!string.IsNullOrWhiteSpace(steamId)
            && core.DetailsCache.TryGetDescriptionHtml(steamId, lang, out var cachedHtml, out var isFresh)
            && !string.IsNullOrWhiteSpace(cachedHtml))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || _selectedGame?.Id != game.Id) return;
                SteamHtmlDescriptionRenderer.Render(richInfoHost, cachedHtml, savedPlain, ct);
                richInfoSection.IsVisible = richInfoHost.Children.Count > 0;
            });
            if (isFresh) return;
        }

        uint appId = 0;
        if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0)
        {
            try
            {
                var resolved = await core.MediaGallery.ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false);
                if (!uint.TryParse(resolved, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0)
                {
                    using var tp = new SteamStoreTrailerProvider();
                    appId = await tp.FindExactAppIdByTitleAsync(game.Title, ct).ConfigureAwait(false) ?? 0;
                }
                if (appId > 0) steamId = appId.ToString(CultureInfo.InvariantCulture);
            }
            catch (OperationCanceledException) { return; }
            catch { return; }
        }
        if (appId == 0 || ct.IsCancellationRequested) return;

        try
        {
            string? html = null;
            string? plain = savedPlain;
            var details = await core.StoreDetails.GetSteamDetailsAsync(appId, ct).ConfigureAwait(false);
            if (details is not null)
            {
                if (!string.IsNullOrWhiteSpace(details.DescriptionHtml)) html = details.DescriptionHtml;
                if (string.IsNullOrWhiteSpace(plain)) plain = details.Fields.GetValueOrDefault(GameMetadataField.Description)?.Trim();
            }
            if (string.IsNullOrWhiteSpace(html))
            {
                var storeMeta = await core.SteamWebApi.GetStoreMetadataAsync(appId, ct).ConfigureAwait(false);
                if (storeMeta is not null && !string.IsNullOrWhiteSpace(storeMeta.DescriptionHtml))
                    html = storeMeta.DescriptionHtml;
            }
            if (ct.IsCancellationRequested) return;

            if (!string.IsNullOrWhiteSpace(html) && !string.IsNullOrWhiteSpace(steamId))
                core.DetailsCache.SaveDescriptionHtml(steamId, lang, html);

            if (string.IsNullOrWhiteSpace(html) && string.IsNullOrWhiteSpace(plain)) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || _selectedGame?.Id != game.Id) return;
                if (string.IsNullOrWhiteSpace(descBlock.Text) && !string.IsNullOrWhiteSpace(plain))
                {
                    descBlock.Text = plain;
                    if (_gamePageDescriptionScroll is not null) _gamePageDescriptionScroll.IsVisible = true;
                }
                if (!string.IsNullOrWhiteSpace(html))
                {
                    SteamHtmlDescriptionRenderer.Render(richInfoHost, html, plain, ct);
                    richInfoSection.IsVisible = richInfoHost.Children.Count > 0;
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadGamePageHltbAsync(Game game, WrapPanel factsRow, CancellationToken ct)
    {
        if (_coreServices is not { } core || core.HowLongToBeatIndex.IsNegativeCacheFresh(game.Id)) return;
        try
        {
            using var svc = new HowLongToBeatService(_store);
            var result = await svc.GetOrFetchAsync(game.Id, game.Title, forceRefresh: false, ct: ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || result is null || !result.HasAnyEstimate) return;
            core.HowLongToBeatIndex.Set(result);
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || _selectedGame?.Id != game.Id) return;
                factsRow.Children.Add(new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "HOWLONGTOBEAT", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                        new TextBlock { Text = result.CompactSummary, FontSize = 17, Foreground = ConsoleThemeHelper.TextBrush }
                    }
                });
            });
        }
        catch { }
    }

    private async Task LoadGamePageSteamNewsAsync(
        Game game,
        StackPanel newsStrip,
        StackPanel band4News,
        ConsoleGameBand newsBand,
        CancellationToken ct)
    {
        var steamId = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game.MediaSteamAppId;
        if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0 || _coreServices is not { } core)
            return;

        var lang = LocalizationService.SteamLanguage;
        if (core.DetailsCache.TryGetGameNews(steamId!, lang, out var cached, out var isFresh))
        {
            Dispatcher.UIThread.Post(() => PopulateGamePageNewsBand(game, cached, newsStrip, band4News, newsBand, ct));
            if (isFresh) return;
        }

        try
        {
            var fresh = await core.SteamGameNews.GetAsync(appId, lang, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _closed) return;
            if (fresh.Count > 0)
            {
                core.DetailsCache.SaveGameNews(steamId!, lang, fresh);
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || _closed || _selectedGame?.Id != game.Id) return;
                    PopulateGamePageNewsBand(game, fresh, newsStrip, band4News, newsBand, ct);
                });
            }
        }
        catch { }
    }

    private void PopulateGamePageNewsBand(
        Game game,
        IReadOnlyList<NewsArticle> articles,
        StackPanel newsStrip,
        StackPanel band4News,
        ConsoleGameBand newsBand,
        CancellationToken ct)
    {
        newsStrip.Children.Clear();
        newsBand.Items.Clear();
        if (articles.Count == 0)
        {
            band4News.IsVisible = false;
            return;
        }

        var heroFallback = AvaloniaArtworkCache.GetHeroCandidates(game);
        foreach (var art in articles.Take(8))
        {
            var captured = art;
            var nImg = new Image { Stretch = Stretch.UniformToFill };
            var cands = new List<string>();
            if (!string.IsNullOrWhiteSpace(captured.ImageUrl)) cands.Add(captured.ImageUrl);
            cands.AddRange(heroFallback);

            var nCard = new Border
            {
                Width = 320,
                Height = 180,
                CornerRadius = new CornerRadius(2),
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
                                GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(230, 0, 0, 0), 1)]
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
                                new TextBlock { Text = captured.PublishedLabel, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#D0D0D8")) }
                            }
                        }
                    }
                }
            };
            Action openArt = () =>
            {
                if (!string.IsNullOrWhiteSpace(captured.ArticleUrl)) OpenUrlInEmbeddedBrowser(captured.ArticleUrl);
            };
            if (cands.Count > 0)
            {
                ConsoleViewportMediaLoader.AttachLazyImage(
                    nImg,
                    nCard,
                    cands,
                    decodeWidth: AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth,
                    lifetimeToken: ct);
            }
            nCard.PointerPressed += (_, _) => openArt();
            newsStrip.Children.Add(nCard);
            newsBand.Items.Add(new ConsoleGameBandItem(nCard, openArt, isCarouselCard: true));
        }

        band4News.IsVisible = true;
    }

    private async Task LoadGamePageMediaAndTrailerAsync(
        Game game,
        GameCopy? primaryCopy,
        VideoSurface heroTrailer,
        Grid identitySlot,
        Border cornerTrailerBox,
        TextBlock trailerRevealedTitle,
        Button muteBtn,
        Button fullBtn,
        StackPanel mediaStrip,
        StackPanel mediaSection,
        ConsoleGameBand screenshotsBand,
        CancellationToken ct)
    {
        try
        {
            var trailers = new List<(string Label, string Source, string? Thumbnail)>();
            var screenshots = new List<(string Label, string Source, bool IsLocal)>();

            if (_coreServices?.MediaGallery is { } gallery)
            {
                try
                {
                    var loadedShots = await gallery.LoadScreenshotsAsync(game, primaryCopy, ct).ConfigureAwait(false);
                    AppendMediaEntries(loadedShots, screenshots, game);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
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
                        trailers.Add((!string.IsNullOrWhiteSpace(asset.LocalPath) ? Path.GetFileNameWithoutExtension(asset.LocalPath) : "Trailer", src, null));
                }
                else if (asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
                {
                    var caption = FormatScreenshotCaption(item, game);
                    if (!string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath))
                    {
                        if (!screenshots.Any(s => string.Equals(s.Source, asset.LocalPath, StringComparison.OrdinalIgnoreCase)))
                            screenshots.Add((caption, asset.LocalPath, true));
                    }
                    else if (asset.SourceUri?.AbsoluteUri is { Length: > 0 } u && !screenshots.Any(s => string.Equals(s.Source, u, StringComparison.OrdinalIgnoreCase)))
                    {
                        screenshots.Add((caption, u, false));
                    }
                }
            }

            // Import official Steam Store trailers (MP4 / WebM / HLS / DASH + poster thumbnails)
            try
            {
                using var tp = new SteamStoreTrailerProvider();
                var steamIdText = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId
                    ?? game.MediaSteamAppId
                    ?? (_coreServices?.MediaGallery is { } mg ? await mg.ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false) : null);
                uint appId = 0;
                if (!uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0)
                {
                    if (!string.IsNullOrWhiteSpace(game.Title))
                        appId = await tp.FindExactAppIdByTitleAsync(game.Title, ct).ConfigureAwait(false) ?? 0;
                }
                if (appId > 0)
                {
                    var steamTrailers = await tp.FindPlayableTrailersForAppAsync(appId, ct).ConfigureAwait(false);
                    foreach (var st in steamTrailers.Take(3))
                    {
                        var src = st.PlayableUri.AbsoluteUri;
                        if (!trailers.Any(t => string.Equals(t.Source, src, StringComparison.OrdinalIgnoreCase)))
                            trailers.Add((st.DisplayName, src, st.ThumbnailUri?.AbsoluteUri));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            if (trailers.Count == 0)
            {
                var trailerUrl = await ResolvePlayableTrailerForGameAsync(game, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(trailerUrl))
                    trailers.Insert(0, ("Official Trailer", trailerUrl, null));
            }

            if (ct.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed || _selectedGame?.Id != game.Id) return;

                // Swap top-left identity logo -> compact 16:9 corner trailer after 3s (matching Windows ControllerWindow.GamePageTrailer)
                if (trailers.Count > 0 && !_accessibility.ReducedMotion)
                {
                    var firstTrailerSrc = trailers[0].Source;
                    _activeGamePageTrailerSource = firstTrailerSrc;
                    heroTrailer.PlaybackFailed += _ =>
                    {
                        if (ct.IsCancellationRequested) return;
                        heroTrailer.IsVisible = false;
                        cornerTrailerBox.IsVisible = false;
                        trailerRevealedTitle.IsVisible = false;
                        identitySlot.IsVisible = true;
                        muteBtn.IsVisible = false;
                        fullBtn.IsVisible = false;
                    };
                    _gamePageTrailerSwapTimer?.Stop();
                    _gamePageTrailerSwapTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _gamePageTrailerSwapTimer.Tick += (_, _) =>
                    {
                        _gamePageTrailerSwapTimer?.Stop();
                        if (ct.IsCancellationRequested || _closed || ActiveSection != ConsoleSection.GamePage || _selectedGame?.Id != game.Id)
                            return;
                        heroTrailer.MuteAndLoop = true;
                        heroTrailer.SetMuted(true);
                        heroTrailer.IsVisible = true;
                        identitySlot.IsVisible = false;
                        cornerTrailerBox.IsVisible = true;
                        trailerRevealedTitle.IsVisible = true;
                        muteBtn.IsVisible = true;
                        fullBtn.IsVisible = true;
                        heroTrailer.SetSource(firstTrailerSrc);
                    };
                    _gamePageTrailerSwapTimer.Start();
                }

                mediaStrip.Children.Clear();
                screenshotsBand.Items.Clear();

                foreach (var (label, src, thumb) in trailers.Take(3))
                {
                    var capturedSrc = src;
                    var capturedLabel = label;
                    var cardGrid = new Grid();
                    Image? poster = null;
                    if (!string.IsNullOrWhiteSpace(thumb))
                    {
                        poster = new Image { Stretch = Stretch.UniformToFill };
                        cardGrid.Children.Add(poster);
                        cardGrid.Children.Add(new Border { Background = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(110, 0, 0, 0)) });
                    }
                    cardGrid.Children.Add(new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 10,
                        Margin = new Thickness(12),
                        Children =
                        {
                            new Border
                            {
                                Width = 56,
                                Height = 56,
                                CornerRadius = new CornerRadius(28),
                                Background = new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)),
                                BorderBrush = ConsoleThemeHelper.AccentBrush,
                                BorderThickness = new Thickness(1.5),
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Child = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconPlay, 22, Brushes.White, filled: true)
                            },
                            new TextBlock
                            {
                                Text = capturedLabel,
                                FontSize = 14.5,
                                FontWeight = FontWeight.SemiBold,
                                Foreground = Brushes.White,
                                TextAlignment = TextAlignment.Center,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                MaxLines = 2
                            }
                        }
                    });
                    var tCard = new Border
                    {
                        Width = 336,
                        Height = 189,
                        CornerRadius = new CornerRadius(0),
                        ClipToBounds = true,
                        Background = ConsoleThemeHelper.SurfaceBrush,
                        BorderBrush = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = cardGrid
                    };
                    Action openVideo = () => ShowVideoLightbox($"{game.Title} — {capturedLabel}", capturedSrc);
                    if (poster is not null && !string.IsNullOrWhiteSpace(thumb))
                    {
                        ConsoleViewportMediaLoader.AttachLazyImage(
                            poster,
                            tCard,
                            [thumb],
                            decodeWidth: 420,
                            lifetimeToken: ct);
                    }
                    tCard.PointerPressed += (_, _) => openVideo();
                    mediaStrip.Children.Add(tCard);
                    screenshotsBand.Items.Add(new ConsoleGameBandItem(tCard, openVideo, isCarouselCard: true));
                }

                var shotList = screenshots.Take(10).ToArray();
                for (var i = 0; i < shotList.Length; i++)
                {
                    var idx = i;
                    var s = shotList[i];
                    var img = new Image { Stretch = Stretch.UniformToFill };
                    var sCard = new Border
                    {
                        Width = 336,
                        Height = 189,
                        CornerRadius = new CornerRadius(0),
                        ClipToBounds = true,
                        Background = ConsoleThemeHelper.RaisedBrush,
                        BorderBrush = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = img
                    };
                    ConsoleViewportMediaLoader.AttachLazyImage(
                        img,
                        sCard,
                        [s.Source],
                        decodeWidth: 420,
                        lifetimeToken: ct);
                    Action openShot = () => OpenScreenshotGalleryLightbox(shotList, idx);
                    sCard.PointerPressed += (_, _) => openShot();
                    mediaStrip.Children.Add(sCard);
                    screenshotsBand.Items.Add(new ConsoleGameBandItem(sCard, openShot, isCarouselCard: true));
                }

                mediaSection.IsVisible = mediaStrip.Children.Count > 0;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private Task<IReadOnlyList<GameAchievement>> LoadAllAchievementsForGameAsync(Game game, CancellationToken ct) =>
        LoadAllAchievementsForGameAsync(game, preferredCopy: null, ct);

    private async Task<IReadOnlyList<GameAchievement>> LoadAllAchievementsForGameAsync(Game game, GameCopy? preferredCopy, CancellationToken ct)
    {
        var (achievements, _) = await LoadAllAchievementsWithStatusForGameAsync(game, preferredCopy, ct).ConfigureAwait(false);
        return achievements;
    }

    private async Task<(IReadOnlyList<GameAchievement> Achievements, string Status)> LoadAllAchievementsWithStatusForGameAsync(Game game, GameCopy? preferredCopy, CancellationToken ct)
    {
        var copies = game.SourceCopies
            .Where(c => !c.IsRetired && c.Id > 0)
            .OrderByDescending(c => CoreAchievementProviders.SupportsStoreAchievements(c.Store) || string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var ordered = preferredCopy is { Id: > 0 }
            ? new[] { preferredCopy }.Concat(copies.Where(c => c.Id != preferredCopy.Id)).ToArray()
            : copies;

        string lastStatus = "";
        foreach (var copy in ordered)
        {
            var view = await _store.GetAchievementViewAsync(copy.Id, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(view.Status) && string.IsNullOrWhiteSpace(lastStatus))
                lastStatus = view.Status;
            if (view.Achievements.Count > 0)
                return (view.Achievements, view.Status);
        }
        return ([], lastStatus);
    }

    private async Task LoadGamePageAchievementsHighlightsAsync(
        Game game,
        GameCopy? preferredCopy,
        TextBlock summaryText,
        ProgressBar progressBar,
        WrapPanel highlightsHost,
        CancellationToken ct)
    {
        try
        {
            var (list, statusMessage) = await LoadAllAchievementsWithStatusForGameAsync(game, preferredCopy, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            if (list.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(statusMessage))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested || _closed) return;
                        summaryText.Text = statusMessage;
                    });
                }
                return;
            }

            var unlocked = list.Where(a => a.IsUnlocked).ToArray();
            var pct = list.Count > 0 ? unlocked.Length * 100.0 / list.Count : 0;
            var recent = unlocked.OrderByDescending(a => a.UnlockedAtUtc ?? DateTimeOffset.MinValue).FirstOrDefault();
            var rarest = unlocked.Where(a => a.RarityPercent is > 0).OrderBy(a => a.RarityPercent).FirstOrDefault();
            var nextLocked = unlocked.Length == 0
                ? list.Where(a => !a.IsUnlocked).OrderByDescending(a => a.RarityPercent ?? 0).FirstOrDefault()
                : null;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) return;
                _achievementSummaries[game.Id] = (unlocked.Length, list.Count, pct);
                summaryText.Text = $"{unlocked.Length} / {list.Count} unlocked ({pct:0}%)";
                progressBar.Value = pct;
                highlightsHost.Children.Clear();

                void AddHighlight(string tag, GameAchievement? a)
                {
                    if (a is null) return;
                    var fallbackIcon = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 22, a.IsUnlocked ? ConsoleThemeHelper.GoldBrush : ConsoleThemeHelper.MutedBrush, 1.6);
                    var img = new Image { Stretch = Stretch.UniformToFill, Opacity = a.IsUnlocked ? 1.0 : 0.55 };
                    var iconSources = BuildAchievementIconSources(a.IconUrl);
                    if (iconSources.Length > 0)
                        AvaloniaArtworkCache.LoadIntoImage(img, iconSources, 96, ok => { if (ok) fallbackIcon.IsVisible = false; }, ct);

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
                                new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(3), ClipToBounds = true, Background = ConsoleThemeHelper.SurfaceBrush, Child = new Grid { Children = { fallbackIcon, img } } },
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
                if (recent is null && nextLocked is not null)
                    AddHighlight("Next achievement", nextLocked);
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
        var targetCopy = primaryCopy is { Id: > 0 } && (CoreAchievementProviders.SupportsStoreAchievements(primaryCopy.Store) || string.Equals(primaryCopy.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            ? primaryCopy
            : ResolveAchievementCopy(game);
        if (_coreServices?.AchievementSync is not { } sync || targetCopy is null) return;
        summaryText.Text = "Syncing achievements…";
        try
        {
            await sync.SyncAsync(targetCopy, ct, forceRefresh: true);
            await LoadGamePageAchievementsHighlightsAsync(game, targetCopy, summaryText, progressBar, highlightsHost, ct);
            try { _consoleTrophies = await _store.GetConsoleTrophiesAsync(ct); } catch { }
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
