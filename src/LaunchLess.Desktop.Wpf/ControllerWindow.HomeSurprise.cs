using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

// Surprise me: not sure what to play? A few ideas sit under the rail, and the page turns a wheel of covers that stops on one game
// of the pool the profile chose (installed, not played yet, or all). The pick can be played, opened or spun again.
public sealed partial class ControllerWindow
{
    private const int SurpriseIdeasShown = 4;

    private IReadOnlyList<Game> _surpriseIdeas = [];
    private string _surpriseIdeasKey = "";
    private Game? _surprisePick;
    private Game? _surprisePreset;
    private long? _surpriseLastPickId;
    private bool _surpriseSpinning;
    private SurpriseWheelView? _surpriseWheel;
    private SurpriseDurationBucket _surpriseDurationBucket = SurpriseDurationBucket.Any;
    private bool? _surpriseIncludeWithoutHltb;
    private readonly Random _surpriseRandom = new();
    private readonly Dictionary<SurprisePool, Button> _surprisePoolButtons = [];

    // ---- the panel under the rail ----

    private HomeTileContent BuildSurpriseTileContent()
    {
        var library = _games.Where(game => !game.IsHidden).ToArray();
        var installed = library.Count(game => game.IsInstalled);
        var fresh = SurprisePoolSelector.Candidates(library, SurprisePool.NotPlayed, _vm.LocalGameActivityById).Count;
        string about;
        if (library.Length == 0) about = LocalizationService.TranslateKey("SurpriseAboutEmpty");
        else if (installed > 0)
            about = fresh > 0
                ? LocalizationService.FormatKey("SurpriseAboutInstalled", installed, fresh)
                : LocalizationService.FormatKey("SurpriseAboutInstalledOnly", installed);
        else about = LocalizationService.FormatKey("SurpriseAboutAll", library.Length);

        // the ideas are pictures: games with art come first, and the rest fill in when there are too few of them
        var candidates = (installed > 0 ? library.Where(game => game.IsInstalled) : library).ToArray();
        var withArt = candidates.Where(game => game.HeroArtworkSource is not null || game.ArtworkSource is not null).ToArray();
        var pool = withArt.Length >= SurpriseIdeasShown ? withArt : candidates;
        var key = pool.Length + ":" + (pool.Length > 0 ? pool.Min(game => game.Id) + ":" + pool.Max(game => game.Id) : "");
        if (key != _surpriseIdeasKey || _surpriseIdeas.Count == 0)
        {
            _surpriseIdeasKey = key;
            _surpriseIdeas = SurprisePoolSelector.Pick(pool, SurpriseIdeasShown, _surpriseRandom);
        }
        if (_surpriseIdeas.Count > 0) about += " " + LocalizationService.TranslateKey("SurpriseAboutIdeas");
        var stats = new List<(string Value, string Label)>
        {
            (installed.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("SurpriseStatInstalled")),
            (library.Length.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("SurpriseStatGames"))
        };
        var cards = _surpriseIdeas.Select(game => new HomeTileCardSpec(
            game.Title, game.IsInstalled ? LocalizationService.TranslateKey("SurpriseGameInstalled") : null, "Sorpresa",
            () => GameTileImage(game), () => OpenSurpriseWithPreset(game))).ToArray();
        return new HomeTileContent(LocalizationService.TranslateKey("SurpriseHeadline"), about, stats, cards);
    }

    private void OpenSurpriseWithPreset(Game game)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _focusedHomeTile = HomeTileKind.Surprise;
        PrepareSurprisePage(game);
        Go(SurpriseScreen);
    }

    // A fresh visit spins for a game; the preset (picked from the ideas) is the one the spin lands on.
    private void PrepareSurprisePage(Game? preset)
    {
        _surprisePick = null;
        _surprisePreset = preset;
        _homePageFocusTag = null;
    }

    // ---- the page ----

    // the room the page has for the wheel: all the width of the body, and the height left under the title and the pools
    private double SurpriseWheelWidth()
    {
        var width = _bodyScroll.ViewportWidth;
        if (!double.IsFinite(width) || width <= 0) width = _bodyScroll.ActualWidth;
        if (!double.IsFinite(width) || width <= 0) width = Width - 80;
        return Math.Clamp(width - 8, 720, 3840);
    }

    private void RenderSurprisePage()
    {
        CancelSurpriseSpin();
        _surprisePoolButtons.Clear();
        var pool = EffectiveSurprisePool;
        if (_surprisePreset is { } preset && pool == SurprisePool.Installed && !preset.IsInstalled) pool = SurprisePool.All;
        var selectionCriteria = new SurpriseSelectionCriteria(
            Pool: SurpriseSelectionService.FromLegacyConsolePool(pool),
            DurationBucket: _surpriseDurationBucket,
            DurationMetric: SurpriseDurationMetric.MainStory,
            IncludeGamesWithoutHltb: _surpriseIncludeWithoutHltb,
            ExcludeLastPickedGameId: _surpriseLastPickId);
        var (candidates, excludedMissingHltb) = SurpriseSelectionService.EvaluateCandidates(
            _games,
            selectionCriteria,
            _vm.HltbIndex,
            _vm.LocalGameActivityById);
        var generation = _generation;

        var column = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var header = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 960 };
        var title = new TextBlock { Text = LocalizationService.TranslateKey("SurprisePageTitle"), FontSize = 40, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        header.Children.Add(title);
        var hint = new TextBlock
        {
            Text = LocalizationService.TranslateKey("SurprisePageHint"), FontSize = 19, Opacity = .78, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 14)
        };
        header.Children.Add(hint);

        var pills = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var option in new[] { SurprisePool.Installed, SurprisePool.NotPlayed, SurprisePool.All })
        {
            var selected = option == pool;
            var pill = RawButton(SurprisePoolLabel(option), () => _ = Safe(async () =>
            {
                if (option != EffectiveSurprisePool && !await SetSurprisePoolAsync(option)) return;
                _surprisePick = null;
                _surprisePreset = null;
                _homePageFocusTag = "surprise-pool:" + SurprisePoolSelector.Serialize(option);
                Render();
            }));
            pill.Tag = "surprise-pool:" + SurprisePoolSelector.Serialize(option);
            pill.FontSize = 20;
            pill.MinHeight = 48;
            if (selected) pill.SetResourceReference(BackgroundProperty, "SelectedBrush");
            AutomationProperties.SetItemStatus(pill, selected ? LocalizationService.TranslateKey("SurprisePoolSelected") : "");
            _surprisePoolButtons[option] = pill;
            pills.Children.Add(pill);
        }
        header.Children.Add(pills);

        // Duration filter pills (Any | Short <= 5 h | Medium 5-15 h | Long 15-40 h) + optional Include without HLTB toggle
        var durationPills = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var bucket in new[] { SurpriseDurationBucket.Any, SurpriseDurationBucket.Short, SurpriseDurationBucket.Medium, SurpriseDurationBucket.Long })
        {
            var captured = bucket;
            var selected = _surpriseDurationBucket == bucket;
            var dPill = RawButton(SurpriseSelectionService.DurationBucketLabel(bucket), () =>
            {
                if (_surpriseDurationBucket == captured) return;
                _surpriseDurationBucket = captured;
                _surpriseIncludeWithoutHltb = null;
                _surprisePick = null;
                _surprisePreset = null;
                _homePageFocusTag = "surprise-duration:" + captured;
                Render();
            });
            dPill.Tag = "surprise-duration:" + bucket;
            dPill.FontSize = 15;
            dPill.MinHeight = 38;
            dPill.Padding = new Thickness(12, 4, 12, 4);
            if (selected) dPill.SetResourceReference(BackgroundProperty, "SelectedBrush");
            durationPills.Children.Add(dPill);
        }
        if (_surpriseDurationBucket != SurpriseDurationBucket.Any)
        {
            var includeMissing = selectionCriteria.EffectiveIncludeWithoutHltb;
            var toggleBtn = RawButton(
                LocalizationService.TranslateKey("SurpriseIncludeWithoutHltb") + (includeMissing ? "  ✓" : ""),
                () =>
                {
                    _surpriseIncludeWithoutHltb = !includeMissing;
                    _surprisePick = null;
                    _surprisePreset = null;
                    _homePageFocusTag = "surprise-include-no-hltb";
                    Render();
                });
            toggleBtn.Tag = "surprise-include-no-hltb";
            toggleBtn.FontSize = 15;
            toggleBtn.MinHeight = 38;
            toggleBtn.Padding = new Thickness(12, 4, 12, 4);
            if (includeMissing) toggleBtn.SetResourceReference(BackgroundProperty, "SelectedBrush");
            durationPills.Children.Add(toggleBtn);
        }
        header.Children.Add(durationPills);
        column.Children.Add(header);

        // the wheel takes what the page leaves under the title and the pools (smaller windows get smaller covers)
        var wheelWidth = SurpriseWheelWidth();
        var geometry = new SurpriseWheelGeometry(wheelWidth, SurpriseWheelGeometry.CoverHeightFor(wheelWidth, LibraryViewportHeight - 190 * Math.Max(1, LibraryTextScale)));
        var wheel = _surpriseWheel = new SurpriseWheelView(geometry, game => ResolveArtwork(game.ArtworkSource, 300));
        var wheelHost = new Grid { Width = geometry.Width, Height = geometry.Height, HorizontalAlignment = HorizontalAlignment.Center };
        wheelHost.Children.Add(wheel);
        var emptyNote = new TextBlock
        {
            FontSize = 24, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, MaxWidth = 640,
            Margin = new Thickness(0, geometry.ApexY, 0, 0), Visibility = Visibility.Collapsed
        };
        wheelHost.Children.Add(emptyNote);

        // the name, facts and buttons sit in the hollow of the arc, under the cover at the top
        var info = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, MaxWidth = 640,
            Margin = new Thickness(0, geometry.TextTop, 0, 0)
        };
        var name = new TextBlock
        {
            FontSize = 36, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, MinHeight = 48
        };
        var facts = new TextBlock
        {
            FontSize = 19, Opacity = .78, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 4, 0, 12), MinHeight = 26
        };
        info.Children.Add(name);
        info.Children.Add(facts);

        // play, details and "spin again" always share one row; the last one is only an icon
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0 };
        var play = RawButton("", () => { });
        play.IsEnabled = false;
        var details = RawButton(LocalizationService.TranslateKey("SurpriseDetails"), () => { });
        details.MinHeight = 58;
        details.IsEnabled = false;
        var again = RawButton("", () => { });
        again.IsEnabled = false;
        var againIcon = ControllerIcons.Create("Sorpresa", 26);
        againIcon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = again });
        again.Content = againIcon;
        again.MinWidth = 58; again.MinHeight = 58; again.Padding = new Thickness(0);
        var againLabel = LocalizationService.TranslateKey("SurpriseSpinAgain");
        AutomationProperties.SetName(again, againLabel);
        again.ToolTip = againLabel;
        ToolTipService.SetIsEnabled(again, true);
        actions.Children.Add(play);
        actions.Children.Add(details);
        actions.Children.Add(again);
        info.Children.Add(actions);
        wheelHost.Children.Add(info);
        column.Children.Add(wheelHost);
        _body.Children.Add(column);

        void Land(Game? pick)
        {
            _surpriseSpinning = false;
            actions.Opacity = 1;
            if (pick is null)
            {
                wheel.Visibility = Visibility.Collapsed;
                emptyNote.Visibility = Visibility.Visible;
                emptyNote.Text = LocalizationService.TranslateKey(pool switch
                {
                    SurprisePool.Installed => "SurpriseNoInstalled",
                    SurprisePool.NotPlayed => "SurpriseAllPlayed",
                    _ => "SurpriseNoGames"
                });
                hint.Text = LocalizationService.TranslateKey("SurpriseTryAnother");
                name.Text = "";
                facts.Text = "";
                actions.Visibility = Visibility.Collapsed;
                ShowHomePageBackground(null);
                _surprisePick = null;
                return;
            }
            _surprisePick = pick;
            _surpriseLastPickId = pick.Id;
            play.IsEnabled = true;
            details.IsEnabled = true;
            again.IsEnabled = true;
            hint.Text = LocalizationService.TranslateKey("SurprisePageHint");
            // a game kept from before (back from its details) or a page without motion shows the wheel already at rest
            if (!ReferenceEquals(wheel.Center, pick) || wheel.IsSpinning) wheel.ShowResting(candidates, pick, _surpriseRandom);
            name.Text = pick.Title;
            AutomationProperties.SetLiveSetting(name, AutomationLiveSetting.Assertive);
            AutomationProperties.SetName(wheel, LocalizationService.FormatKey("SurpriseWheelLanded", pick.Title));
            var parts = new List<string>
            {
                LocalizationService.TranslateKey(pick.IsInstalled ? "SurpriseGameInstalled" : "SurpriseGameNotInstalled"),
                pick.PlaytimeSeconds > 0
                    ? LocalizationService.FormatKey("SurprisePlayedFor", Game.FormatDuration(pick.PlaytimeSeconds))
                    : LocalizationService.TranslateKey("SurpriseNeverPlayed")
            };
            if (pick.LastPlayedAtUtc.HasValue)
                parts.Add(LocalizationService.FormatKey("SurpriseLastPlayed", ActivityAgoLabel(pick.LastPlayedAtUtc).ToLower(CultureInfo.CurrentCulture)));
            if (_vm.HltbIndex.TryGet(pick.Id, out var hltb) && hltb.MainStoryMinutes is > 0)
                parts.Add("HLTB: ~" + GameHowLongToBeat.FormatMinutes(hltb.MainStoryMinutes));
            if (_surpriseDurationBucket != SurpriseDurationBucket.Any || excludedMissingHltb > 0)
            {
                parts.Add(LocalizationService.FormatKey("SurpriseExplainPoolCount", candidates.Count));
                if (excludedMissingHltb > 0)
                    parts.Add(LocalizationService.FormatKey("SurpriseExplainExcludedNoHltb", excludedMissingHltb));
            }
            facts.Text = string.Join("  ·  ", parts);
            var playCopy = ChoosePlayCopy(pick);
            play.Content = playCopy is null ? LocalizationService.TranslateKey("SurpriseShowDetails") : LocalizationService.Translate(InitialActionLabel(playCopy));
            play.Tag = "surprise-play";
            play.SetResourceReference(StyleProperty, "PrimaryButton");
            play.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            play.MinWidth = 190;
            play.MinHeight = 58;
            AutomationProperties.SetName(play, play.Content as string ?? "");
            details.Tag = "surprise-details";
            again.Tag = "surprise-again";
            AddClick(play, () =>
            {
                if (_surpriseSpinning) return;
                if (playCopy is null) { OpenSurprisePickDetails(pick); return; }
                _ = Safe(() => RunPrimaryActionAsync(pick, playCopy));
            });
            AddClick(details, () => { if (!_surpriseSpinning) OpenSurprisePickDetails(pick); });
            AddClick(again, () => { if (_surpriseSpinning) return; _surprisePick = null; _surprisePreset = null; _homePageFocusTag = "surprise-again"; Render(); });
            ShowHomePageBackground(ResolveArtwork(pick.HeroArtworkSource));
            var rememberedTag = _homePageFocusTag;
            _homePageFocusTag = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closed || _modal is not null || _screen != SurpriseScreen || generation != _generation) return;
                var focusTarget = rememberedTag is not null && FindSurpriseButton(column, rememberedTag) is { } remembered ? remembered : play;
                focusTarget.Focus();
                BringConsoleFocusIntoView(focusTarget);
            }));
        }

        // a game already picked (coming back from its details, or after a redraw) stays; otherwise the page spins
        if (_surprisePick is { } kept && candidates.Any(game => game.Id == kept.Id))
        {
            Land(kept);
            return;
        }
        if (candidates.Count == 0)
        {
            Land(null);
            FocusSurprisePill(pool, generation);
            return;
        }
        var chosen = _surprisePreset is { } wanted && candidates.Any(game => game.Id == wanted.Id)
            ? candidates.First(game => game.Id == wanted.Id)
            : PickSurpriseGame(candidates);
        _surprisePreset = null;
        if (!MotionEnabled || candidates.Count == 1)
        {
            Land(chosen);
            return;
        }

        var spin = SurpriseWheelSpin<Game>.Create(candidates, chosen, _surpriseRandom, geometry.VisibleEachSide,
            travel: 30 + _surpriseRandom.Next(0, 12), seconds: 3.2 + _surpriseRandom.NextDouble() * .8);
        // the covers seen first and where it will stop are decoded before the wheel moves, so it never shows an empty card
        foreach (var game in wheel.GamesToPrepare(spin)) _ = ResolveArtwork(game.ArtworkSource, 300);
        _surpriseSpinning = true;
        play.IsEnabled = false;
        details.IsEnabled = false;
        again.IsEnabled = false;
        name.Text = "";
        facts.Text = "";
        actions.Opacity = .35;
        wheel.CoversCrossed += _ => { if (_surpriseSpinning && !_closed) PlayConsoleSound(Services.Media.UiSound.Navigate); };
        wheel.Spin(spin, () =>
        {
            if (_closed || _screen != SurpriseScreen || generation != _generation || !ReferenceEquals(_surpriseWheel, wheel))
            {
                _surpriseSpinning = false;
                return;
            }
            Land(chosen);
        });
        FocusSurprisePill(pool, generation);
    }

    private void FocusSurprisePill(SurprisePool pool, int generation)
    {
        if (!_surprisePoolButtons.TryGetValue(pool, out var pill)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _modal is not null || _screen != SurpriseScreen || generation != _generation) return;
            if (System.Windows.Input.Keyboard.FocusedElement is Button { Tag: string current } && current.StartsWith("surprise-", StringComparison.Ordinal)) return;
            pill.Focus();
            BringConsoleFocusIntoView(pill);
        }));
    }

    private static Button? FindSurpriseButton(DependencyObject root, string tag) =>
        Descendants(root).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, tag));

    // the buttons are built with nothing to do; the pick decides what each one does, once it has landed
    private static void AddClick(Button button, Action action) => button.Click += (_, _) => action();

    private Game PickSurpriseGame(IReadOnlyList<Game> candidates)
    {
        var options = candidates.Count > 1 && _surpriseLastPickId is { } last ? candidates.Where(game => game.Id != last).ToArray() : candidates.ToArray();
        return options[_surpriseRandom.Next(options.Length)];
    }

    private void OpenSurprisePickDetails(Game game)
    {
        _homePageFocusTag = "surprise-details";
        OpenGameDetails(game);
    }

    // A while the wheel turns, Accept makes it settle on its winner at once (the winner was decided before it started)
    private bool SkipSurpriseSpin()
    {
        if (!_surpriseSpinning || _surpriseWheel is not { IsSpinning: true } wheel) return false;
        wheel.Skip();
        return true;
    }

    private void CancelSurpriseSpin()
    {
        _surpriseWheel?.Cancel();
        _surpriseWheel = null;
        _surpriseSpinning = false;
    }

    private static string SurprisePoolLabel(SurprisePool pool) => LocalizationService.TranslateKey(pool switch
    {
        SurprisePool.NotPlayed => "SurprisePoolNotPlayed",
        SurprisePool.All => "SurprisePoolAll",
        _ => "SurprisePoolInstalled"
    });
}
