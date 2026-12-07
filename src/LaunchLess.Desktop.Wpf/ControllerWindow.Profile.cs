using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private const string ProfileNameKey = "profile.displayName";
    private const string ProfileAvatarKey = "profile.avatarPath";
    private const string ProfileScopeKey = "profile.consoleScope";
    private const string ProfileChooseImageTag = "profile:choose-image";
    private const string ProfileRemoveImageTag = "profile:remove-image";
    private const string ProfileRenameTag = "profile:rename";
    private const string ProfileScopeTag = "profile-scope";
    private const int AvatarInputLimitBytes = 20 * 1024 * 1024;
    private const double AvatarCropViewport = 420;
    private int _profileSummaryGeneration;
    private string _profileScopeReturnTag = ProfileChooseImageTag;
    private DateTime _profileLastSampleUtc;

    private bool HandleConsoleProfileDirectionalInput(FrameworkElement? focused, ControllerAction action)
    {
        if (focused is not Button button || button.Tag is not string tag
            || action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right))
            return false;

        if (tag == ProfileScopeTag)
        {
            if (action == ControllerAction.Right) return true;
            if (action == ControllerAction.Down)
            {
                var target = FindProfileButton(ProfileChooseImageTag);
                if (target is not null) FocusProfileButton(target);
                return true;
            }
            if (action == ControllerAction.Left)
            {
                var target = FindProfileButton(_profileScopeReturnTag) ?? FindProfileButton(ProfileChooseImageTag);
                if (target is not null) FocusProfileButton(target);
                return true;
            }
            return false;
        }

        if (tag is not (ProfileChooseImageTag or ProfileRemoveImageTag or ProfileRenameTag)) return false;

        if (action == ControllerAction.Right)
        {
            var selector = FindProfileButton(ProfileScopeTag);
            if (selector is not null)
            {
                _profileScopeReturnTag = tag;
                FocusProfileButton(selector);
            }
            return true;
        }

        string? targetTag = action switch
        {
            ControllerAction.Down when tag == ProfileChooseImageTag =>
                FindProfileButton(ProfileRemoveImageTag) is null ? ProfileRenameTag : ProfileRemoveImageTag,
            ControllerAction.Down when tag == ProfileRemoveImageTag => ProfileRenameTag,
            ControllerAction.Up when tag == ProfileRenameTag =>
                FindProfileButton(ProfileRemoveImageTag) is null ? ProfileChooseImageTag : ProfileRemoveImageTag,
            ControllerAction.Up when tag == ProfileRemoveImageTag => ProfileChooseImageTag,
            _ => null
        };
        if (targetTag is null) return false;
        var next = FindProfileButton(targetTag);
        if (next is not null) FocusProfileButton(next);
        return true;
    }

    private Button? FindProfileButton(string tag) => Descendants(_body).OfType<Button>()
        .FirstOrDefault(candidate => Equals(candidate.Tag, tag) && candidate.IsVisible && candidate.IsEnabled);

    private void FocusProfileButton(Button button)
    {
        button.Focus();
        BringConsoleFocusIntoView(button);
    }

    private void ControllerProfileSampled(ControllerSample sample)
    {
        var now = DateTime.UtcNow;
        var viewport = _achievementPage ? _achievementListScroll : _bodyScroll;
        if (_closed || !IsVisible || !IsActive || (_screen != "Perfil" && !_achievementPage) || _modal is not null || viewport.Visibility != Visibility.Visible)
        {
            _profileLastSampleUtc = default;
            return;
        }

        var elapsed = _profileLastSampleUtc == default
            ? 1d / 60
            : Math.Clamp((now - _profileLastSampleUtc).TotalSeconds, .001, .08);
        _profileLastSampleUtc = now;

        var scroll = _achievementPage ? (sample.RightTrigger > 16000 ? 1d : 0d) : BrowserAxis(sample.RightY);
        if (scroll != 0)
            viewport.ScrollToVerticalOffset(viewport.VerticalOffset + scroll * 1100 * elapsed);
    }

    private void RenderConsoleProfile()
    {
        var singleColumn = Width < 1020 || _accessibilitySettings.TextScale >= 150;
        var layout = new Grid
        {
            Margin = new Thickness(0, 4, 0, 8)
        };
        if (singleColumn)
        {
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        else
        {
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(Width * .13, 176, 218)) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var identity = BuildProfileIdentity(singleColumn, out var avatar, out var initials, out var name, out var removeAvatar);
        identity.Margin = singleColumn ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 18, 0);
        Grid.SetColumn(identity, 0);
        if (singleColumn) Grid.SetRow(identity, 0);
        layout.Children.Add(identity);

        var content = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        if (singleColumn) Grid.SetRow(content, 1);
        else Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        _body.Children.Add(layout);

        var generation = _generation;
        var scopeOptions = new (string Id, string Label)[]
        {
            ("all", "Biblioteca completa"),
            ("controller", "Juegos compatibles con mando")
        };
        var scopeSelector = CreateConsoleValueSelector("profile-scope", "Alcance de estadísticas",
            "Elige qué juegos se incluyen en el resumen.", "Perfil", "all", scopeOptions, value =>
            {
                _ = Safe(async () =>
                {
                    await _store.SetPreferenceAsync(ProfileScopeKey, value);
                    await LoadConsoleProfileSummaryAsync(generation, value, content, sideBySide: !singleColumn);
                });
            }, compact: true);
        var summaryHeader = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        summaryHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        summaryHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var summaryTitle = Text("Resumen del jugador", 28);
        summaryTitle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(summaryTitle, 0);
        summaryHeader.Children.Add(summaryTitle);
        scopeSelector.Row.Margin = new Thickness(0);
        scopeSelector.Row.IsEnabled = false;
        scopeSelector.Row.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(scopeSelector.Row, 1);
        summaryHeader.Children.Add(scopeSelector.Row);
        content.Children.Add(summaryHeader);

        _ = InitializeProfileIdentityAsync(generation, avatar, initials, name, removeAvatar);
        _ = InitializeConsoleProfileSummaryAsync(generation, content, scopeSelector.Row, scopeSelector.UpdateValue, sideBySide: !singleColumn);
        FocusFirst(layout);
    }

    private Border BuildProfileIdentity(bool horizontal, out Image avatar, out TextBlock initials, out TextBlock name, out Button removeAvatar)
    {
        var avatarSize = horizontal ? 76d : 104d;
        avatar = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        initials = new TextBlock
        {
            Text = "J",
            FontSize = horizontal ? 30 : 38,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        var avatarCircle = new Grid
        {
            Width = avatarSize,
            Height = avatarSize,
            HorizontalAlignment = horizontal ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            Clip = new EllipseGeometry(new Rect(0, 0, avatarSize, avatarSize)),
            Margin = horizontal ? new Thickness(0, 0, 14, 0) : new Thickness(0, 2, 0, 10)
        };
        avatarCircle.SetResourceReference(Panel.BackgroundProperty, "AccentBrush");
        avatarCircle.Children.Add(initials);
        avatar.Clip = new EllipseGeometry(new Rect(0, 0, avatarSize, avatarSize));
        avatarCircle.Children.Add(avatar);

        name = new TextBlock
        {
            Text = LocalizationService.Translate("Jugador"),
            FontSize = horizontal ? 23 : 21,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = horizontal ? TextAlignment.Left : TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2)
        };
        var avatarElement = avatar;
        var initialsElement = initials;
        var nameElement = name;
        var heading = Text("Perfil de jugador", 15);
        heading.HorizontalAlignment = horizontal ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        heading.Margin = new Thickness(0, 0, 0, horizontal ? 0 : 10);
        heading.Opacity = .72;

        Panel actions = horizontal
            ? new WrapPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right }
            : new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        Button? removeAvatarReference = null;
        var removeButton = Button("Quitar imagen", () => _ = Safe(() => RemoveProfileAvatarAsync(avatarElement, initialsElement, nameElement, removeAvatarReference)));
        removeButton.Tag = ProfileRemoveImageTag;
        removeButton.GotKeyboardFocus += (_, _) => _profileScopeReturnTag = ProfileRemoveImageTag;
        removeAvatarReference = removeButton;
        removeButton.IsEnabled = false;
        removeAvatar = removeButton;
        var chooseAvatar = Button("Elige una imagen desde este PC", () => ChooseProfileAvatar(avatarElement, initialsElement, removeButton));
        chooseAvatar.Tag = ProfileChooseImageTag;
        chooseAvatar.GotKeyboardFocus += (_, _) => _profileScopeReturnTag = ProfileChooseImageTag;
        chooseAvatar.FontSize = 16;
        chooseAvatar.MinHeight = 44;
        chooseAvatar.Padding = new Thickness(9, 6, 9, 6);
        chooseAvatar.Margin = horizontal ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 0, 3);
        if (horizontal) chooseAvatar.MaxWidth = 250;
        chooseAvatar.HorizontalContentAlignment = HorizontalAlignment.Center;
        chooseAvatar.Content = new TextBlock
        {
            Text = LocalizationService.Translate("Elige una imagen desde este PC"),
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(chooseAvatar, LocalizationService.Translate("Elige una imagen desde este PC"));
        actions.Children.Add(chooseAvatar);
        StyleProfileAction(removeButton, horizontal);
        actions.Children.Add(removeButton);
        var renameButton = Button("Cambiar nombre", () => Keyboard("Nombre del jugador", nameElement.Text, value => _ = Safe(async () =>
        {
            var clean = value.Trim();
            if (clean.Length is < 1 or > 32) throw new InvalidOperationException("El nombre debe tener entre 1 y 32 caracteres.");
            await _store.SetPreferenceAsync(ProfileNameKey, clean);
            nameElement.Text = clean;
            initialsElement.Text = GetProfileInitials(clean);
        }), profileName: true));
        renameButton.Tag = ProfileRenameTag;
        renameButton.GotKeyboardFocus += (_, _) => _profileScopeReturnTag = ProfileRenameTag;
        StyleProfileAction(renameButton, horizontal);
        if (horizontal) renameButton.Margin = new Thickness(0);
        actions.Children.Add(renameButton);

        var manageProfiles = Button("Cambiar o administrar perfiles", () => _ = Safe(ManageLocalProfilesAsync));
        manageProfiles.Tag = "profile:manage";
        manageProfiles.GotKeyboardFocus += (_, _) => _profileScopeReturnTag = "profile:manage";
        StyleProfileAction(manageProfiles, horizontal);
        actions.Children.Add(manageProfiles);

        var identityContent = new Grid { VerticalAlignment = VerticalAlignment.Top };
        if (horizontal)
        {
            identityContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 320, Margin = new Thickness(0, 0, 16, 0) };
            labels.Children.Add(name);
            labels.Children.Add(heading);
            Grid.SetColumn(avatarCircle, 0);
            Grid.SetColumn(labels, 1);
            Grid.SetColumn(actions, 2);
            identityContent.Children.Add(avatarCircle);
            identityContent.Children.Add(labels);
            identityContent.Children.Add(actions);
        }
        else
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            stack.Children.Add(avatarCircle);
            stack.Children.Add(name);
            stack.Children.Add(heading);
            stack.Children.Add(actions);
            identityContent.Children.Add(stack);
        }

        var identity = new Border { Padding = horizontal ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 12, 0), Child = identityContent };
        identity.Background = Brushes.Transparent;
        identity.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        identity.BorderThickness = horizontal ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        return identity;

        static void StyleProfileAction(Button button, bool isHorizontal)
        {
            button.FontSize = 16;
            button.MinHeight = 42;
            button.Padding = new Thickness(9, 5, 9, 5);
            if (isHorizontal)
            {
                button.Margin = new Thickness(0, 0, 8, 0);
            }
            else
            {
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.Margin = new Thickness(0, 0, 0, 3);
            }
        }
    }

    private async Task InitializeProfileIdentityAsync(int generation, Image avatar, TextBlock initials, TextBlock name, Button removeAvatar)
    {
        try
        {
            var values = await Task.WhenAll(_store.GetPreferenceAsync(ProfileNameKey), _store.GetPreferenceAsync(ProfileAvatarKey));
            var profile = await _store.GetActiveLocalProfileAsync();
            if (!IsCurrentProfile(generation)) return;
            var playerName = profile.Name.Trim();
            name.Text = string.IsNullOrWhiteSpace(playerName) ? LocalizationService.Translate("Jugador") : playerName;
            initials.Text = GetProfileInitials(name.Text);
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var imagePath = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile);
                if (File.Exists(imagePath))
                {
                    AnimatedAvatar.StopImageAnimation(avatar);
                    if (AnimatedGifDecoder.IsGif(imagePath) && AnimatedGifDecoder.Decode(imagePath, 256) is { Count: > 1 } gifFrames)
                    {
                        AnimatedAvatar.AnimateImage(avatar, gifFrames, () => !_reducedMotion && !SystemParameters.HighContrast,
                            AvatarCropMetadata.LoadSidecar(imagePath));
                    }
                    else
                    {
                        avatar.Source = DecodeProfileImage(imagePath);
                    }
                    avatar.Visibility = Visibility.Visible;
                    initials.Visibility = Visibility.Collapsed;
                    removeAvatar.IsEnabled = true;
                }
            }
        }
        catch (Exception error) { if (IsCurrentProfile(generation)) Fail(error); }
    }

    private async Task InitializeConsoleProfileSummaryAsync(int generation, StackPanel content, Button scopeSelector,
        Action<string> updateScopeValue, bool sideBySide)
    {
        try
        {
            var scope = await _store.GetPreferenceAsync(ProfileScopeKey) == "controller" ? "controller" : "all";
            if (!IsCurrentProfile(generation)) return;
            updateScopeValue(scope);
            scopeSelector.IsEnabled = true;
            await LoadConsoleProfileSummaryAsync(generation, scope, content, sideBySide);
        }
        catch (Exception error) { if (IsCurrentProfile(generation)) Fail(error); }
    }

    private async Task LoadConsoleProfileSummaryAsync(int generation, string scope, StackPanel content, bool sideBySide)
    {
        var request = ++_profileSummaryGeneration;
        var (data, allSessions) = await Task.Run(async () =>
        {
            IReadOnlyCollection<long>? gameIds = null;
            if (scope == "controller")
            {
                var compatible = await _library.LoadAsync(_partial, new ControllerFilter("profile-compatible", "Juegos compatibles con mando"));
                gameIds = compatible.Select(game => game.Id).Distinct().ToArray();
            }
            var profile = await _store.GetProfileForGamesAsync(gameIds, resumeAfterDays: _vm.ActivityResumeAfterDays);
            var sessions = await _store.GetAllProfileSessionsAsync();
            if (gameIds is not null)
            {
                var allowed = gameIds.ToHashSet();
                sessions = sessions.Where(s => allowed.Contains(s.GameId)).ToArray();
            }
            return (profile, sessions);
        });
        if (!IsCurrentProfile(generation) || request != _profileSummaryGeneration) return;
        while (content.Children.Count > 1) content.Children.RemoveAt(1);
        AddProfileMetrics(content, data);
        AddProfileActivity(content, data);
        AddProfileAnalytics(content, allSessions, sideBySide);
        var mostPlayedItems = data.MostPlayedOverall.Count > 0
            ? data.MostPlayedOverall.Select(entry => (entry.Game, string.IsNullOrWhiteSpace(entry.SubtitleLabel)
                ? entry.PlaytimeLabel : entry.PlaytimeLabel + " · " + entry.SubtitleLabel))
            : data.MostPlayed.Select(summary => (summary.Game, summary.TrackedTimeLabel + " · " + summary.LastPlayedLabel));
        var recentlyPlayedItems = data.RecentlyPlayedOverall.Count > 0
            ? data.RecentlyPlayedOverall.Select(game => (game, game.PlaytimeSeconds > 0
                ? game.PlaytimeLabel + " · " + game.LastPlayedLabel : game.LastPlayedLabel))
            : data.RecentlyPlayed.Select(summary => (summary.Game, summary.TrackedTimeLabel + " · " + summary.LastPlayedLabel));
        if (sideBySide)
        {
            var games = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            games.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            games.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mostPlayed = AddProfileGameRows(games, LocalizationService.Translate("Más jugados"), mostPlayedItems, maxItems: 5);
            var recentlyPlayed = AddProfileGameRows(games, LocalizationService.Translate("Jugados recientemente"), recentlyPlayedItems, maxItems: 5);
            Grid.SetColumn(mostPlayed, 0);
            Grid.SetColumn(recentlyPlayed, 1);
            mostPlayed.Margin = new Thickness(0, 0, 6, 5);
            recentlyPlayed.Margin = new Thickness(6, 0, 0, 5);
            content.Children.Add(games);

            var followUp = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            followUp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            followUp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var pending = AddPendingProfileGames(followUp, LocalizationService.TranslateKey("ProfilePendingInProfileTitle"), data.PendingLocalGames);
            var toResume = AddProfileGames(followUp, LocalizationService.TranslateKey("ActivityResumeTitle"), data.GamesToResume);
            Grid.SetColumn(pending, 0);
            Grid.SetColumn(toResume, 1);
            pending.Margin = new Thickness(0, 0, 6, 5);
            toResume.Margin = new Thickness(6, 0, 0, 5);
            content.Children.Add(followUp);
        }
        else
        {
            AddProfileGameRows(content, LocalizationService.Translate("Más jugados"), mostPlayedItems, maxItems: 5);
            AddProfileGameRows(content, LocalizationService.Translate("Jugados recientemente"), recentlyPlayedItems, maxItems: 5);
            AddPendingProfileGames(content, LocalizationService.TranslateKey("ProfilePendingInProfileTitle"), data.PendingLocalGames);
            AddProfileGames(content, LocalizationService.TranslateKey("ActivityResumeTitle"), data.GamesToResume);
        }
        content.Children.Add(ProfileMessage(LocalizationService.TranslateKey("ProfileLocalSessionsDisclaimer")));
        AddProfileAchievements(content, data, sideBySide);
        if (scope == "controller" && data.GamesTotal == 0)
            content.Children.Add(ProfileMessage(LocalizationService.Translate("No hay juegos con compatibilidad verificada para este mando.")));
        ScheduleAccessibilityAppearance();
    }

    private void AddProfileMetrics(Panel panel, ProfileData data)
    {
        var metrics = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var metricIndex = 0;
        AddMetric(LocalizationService.TranslateKey("ActivityTrackedTime"), data.LocalSessionTimeLabel);
        AddMetric(LocalizationService.TranslateKey("ActivityStoreTime"), data.RemoteProviderTimeLabel);
        AddMetric(LocalizationService.Translate("Juegos en la biblioteca"), data.GamesTotal.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));
        AddMetric(LocalizationService.Translate("Logros desbloqueados"), data.AchievementsTotal == 0
            ? data.AchievementsUnlocked.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)
            : data.AchievementCountLabel);
        AddMetric(LocalizationService.Translate("100% completed games"), data.AchievementsHundredPercentGames.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));

        void AddMetric(string label, string value)
        {
            var text = new StackPanel();
            var amount = RawText(value, 25);
            amount.FontWeight = FontWeights.SemiBold;
            amount.Margin = new Thickness(0, 0, 0, 2);
            var caption = RawText(label, 14);
            caption.Opacity = .76;
            caption.Margin = new Thickness(0);
            text.Children.Add(amount);
            text.Children.Add(caption);
            var row = metricIndex / 2;
            var column = metricIndex % 2;
            var cell = new Border
            {
                Child = text,
                Padding = new Thickness(12, 9, 12, 9),
                BorderThickness = new Thickness(column == 0 ? 0 : 1, 0, 0, row == 0 ? 1 : 0)
            };
            cell.Background = Brushes.Transparent;
            cell.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            while (metrics.RowDefinitions.Count <= row)
                metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, column);
            metrics.Children.Add(cell);
            metricIndex++;
        }
        AddSectionCard(panel, metrics, LocalizationService.Translate("Resumen del jugador"));
    }

    private void AddProfileAnalytics(Panel panel, IReadOnlyList<ProfileSessionRecord> sessions, bool sideBySide)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var streaks = ProfileAnalyticsService.ComputeStreaks(sessions, today);
        var heatmap = ProfileAnalyticsService.BuildHeatmap(sessions, today);
        var review = ProfileAnalyticsService.BuildYearInReview(sessions, _vm.SelectedYearInReviewYear);

        // Card 1: Play streaks & 52-week heatmap
        var streakPanel = new StackPanel();
        var streakTitle = RawText(LocalizationService.TranslateKey("ProfileStreaksHeatmapTitle"), 20);
        streakTitle.FontWeight = FontWeights.SemiBold;
        streakTitle.Margin = new Thickness(0, 0, 0, 2);
        streakPanel.Children.Add(streakTitle);

        var streakSub = RawText(heatmap.SummaryLabel, 14);
        streakSub.Opacity = 0.76;
        streakSub.Margin = new Thickness(0, 0, 0, 10);
        streakPanel.Children.Add(streakSub);

        var kpiGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        for (var i = 0; i < 4; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddKpi(kpiGrid, 0, streaks.CurrentStreakLabel, LocalizationService.TranslateKey("ProfileStreakCurrentLabel"));
        AddKpi(kpiGrid, 1, streaks.LongestStreakLabel, LocalizationService.TranslateKey("ProfileStreakLongestLabel"));
        AddKpi(kpiGrid, 2, streaks.AverageActiveDayLabel, LocalizationService.TranslateKey("ProfileStreakAvgDayLabel"));
        AddKpi(kpiGrid, 3, streaks.BusiestWeekdayLabel, LocalizationService.TranslateKey("ProfileStreakBestWeekdayLabel"));
        streakPanel.Children.Add(kpiGrid);

        // Compact 52-week visual calendar grid (Viewbox avoids swallowing scroll wheel events)
        var heatmapBox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var weeksRow = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var week in heatmap.Weeks)
        {
            var col = new StackPanel { Margin = new Thickness(0, 0, 2, 0) };
            var month = new TextBlock
            {
                Text = week.MonthHeader,
                FontSize = 10,
                Height = 14,
                Opacity = 0.72
            };
            month.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            col.Children.Add(month);
            foreach (var day in week.Days)
            {
                var cell = new Border
                {
                    Width = 10,
                    Height = 10,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(0, 0, 0, 2),
                    ToolTip = day.TooltipText
                };
                ToolTipService.SetInitialShowDelay(cell, 80);
                ToolTipService.SetBetweenShowDelay(cell, 2000);
                ToolTipService.SetShowDuration(cell, 15000);
                if (day.IsFuture)
                {
                    cell.Background = Brushes.Transparent;
                    cell.IsHitTestVisible = false;
                }
                else if (day.Level == 0)
                {
                    cell.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
                    cell.Opacity = 0.55;
                }
                else
                {
                    cell.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                    cell.Opacity = day.Level switch { 1 => 0.35, 2 => 0.58, 3 => 0.80, _ => 1.0 };
                }
                col.Children.Add(cell);
            }
            weeksRow.Children.Add(col);
        }
        heatmapBox.Child = weeksRow;
        streakPanel.Children.Add(heatmapBox);

        // Card 2: Year in Review
        var reviewContainer = new StackPanel();
        void PopulateYearReview(YearInReviewSummary currentReview)
        {
            reviewContainer.Children.Clear();
            var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            if (currentReview.AvailableYears.Count > 1)
            {
                var yearButtons = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(yearButtons, Dock.Right);
                foreach (var y in currentReview.AvailableYears.Take(4))
                {
                    var capturedYear = y;
                    var yBtn = RawButton(y.ToString(System.Globalization.CultureInfo.InvariantCulture), () =>
                    {
                        _vm.SelectedYearInReviewYear = capturedYear;
                        PopulateYearReview(ProfileAnalyticsService.BuildYearInReview(sessions, capturedYear));
                    });
                    yBtn.MinHeight = 32;
                    yBtn.MinWidth = 64;
                    yBtn.FontSize = 14;
                    yBtn.Padding = new Thickness(10, 4, 10, 4);
                    yBtn.Margin = new Thickness(6, 0, 0, 0);
                    if (y == currentReview.Year)
                        yBtn.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                    yearButtons.Children.Add(yBtn);
                }
                headerRow.Children.Add(yearButtons);
            }
            var reviewTitle = RawText($"{LocalizationService.TranslateKey("YearInReviewTitle")} · {currentReview.Year}", 20);
            reviewTitle.FontWeight = FontWeights.SemiBold;
            reviewTitle.Margin = new Thickness(0);
            reviewTitle.VerticalAlignment = VerticalAlignment.Center;
            headerRow.Children.Add(reviewTitle);
            reviewContainer.Children.Add(headerRow);

            if (!currentReview.HasData)
            {
                var empty = RawText(LocalizationService.TranslateKey("YearInReviewEmpty"), 15);
                empty.Opacity = 0.72;
                reviewContainer.Children.Add(empty);
                return;
            }

            var reviewKpis = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            for (var i = 0; i < 4; i++) reviewKpis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AddKpi(reviewKpis, 0, currentReview.TotalTimeLabel, LocalizationService.TranslateKey("YearInReviewTotalTime"));
            AddKpi(reviewKpis, 1, currentReview.DistinctGamesCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), LocalizationService.TranslateKey("YearInReviewDistinctGames"));
            AddKpi(reviewKpis, 2, currentReview.ActiveDaysCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), LocalizationService.TranslateKey("YearInReviewActiveDays"));
            AddKpi(reviewKpis, 3, currentReview.PeakMonthSummary, LocalizationService.TranslateKey("YearInReviewPeakMonth"));
            reviewContainer.Children.Add(reviewKpis);

            var highlights = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(currentReview.FavoriteStoreLabel) && currentReview.FavoriteStoreLabel != "—")
                highlights.Add($"{LocalizationService.TranslateKey("YearInReviewFavoriteStore")} {currentReview.FavoriteStoreLabel}");
            if (!string.IsNullOrWhiteSpace(currentReview.FavoriteTagLabel) && currentReview.FavoriteTagLabel != "—")
                highlights.Add($"{LocalizationService.TranslateKey("YearInReviewFavoriteTag")} {currentReview.FavoriteTagLabel}");
            if (currentReview.LongestSessionSeconds > 0)
                highlights.Add($"{LocalizationService.TranslateKey("YearInReviewLongestSession")} {currentReview.LongestSessionLabel}");
            if (highlights.Count > 0)
            {
                var hlText = RawText(string.Join("  ·  ", highlights), 14);
                hlText.Opacity = 0.84;
                hlText.Margin = new Thickness(0, 0, 0, 10);
                reviewContainer.Children.Add(hlText);
            }

            if (currentReview.TopGames.Count > 0)
            {
                var topTitle = RawText(LocalizationService.TranslateKey("YearInReviewTopGamesTitle"), 15);
                topTitle.FontWeight = FontWeights.SemiBold;
                topTitle.Margin = new Thickness(0, 0, 0, 6);
                reviewContainer.Children.Add(topTitle);

                foreach (var game in currentReview.TopGames)
                {
                    var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var rank = RawText(game.RankLabel, 14);
                    rank.FontWeight = FontWeights.Bold;
                    rank.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                    rank.Margin = new Thickness(0);
                    Grid.SetColumn(rank, 0);
                    row.Children.Add(rank);

                    var name = RawText(game.Title, 15);
                    name.FontWeight = FontWeights.SemiBold;
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    name.Margin = new Thickness(0, 0, 10, 0);
                    Grid.SetColumn(name, 1);
                    row.Children.Add(name);

                    var detail = RawText($"{game.DurationLabel} ({game.ShareLabel})", 14);
                    detail.Opacity = 0.78;
                    detail.Margin = new Thickness(0);
                    Grid.SetColumn(detail, 2);
                    row.Children.Add(detail);
                    reviewContainer.Children.Add(row);
                }
            }
        }
        PopulateYearReview(review);

        if (sideBySide)
        {
            var analyticsGrid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            analyticsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            analyticsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var leftCard = CreateSectionCard(streakPanel, LocalizationService.TranslateKey("ProfileStreaksHeatmapTitle"));
            var rightCard = CreateSectionCard(reviewContainer, LocalizationService.TranslateKey("YearInReviewTitle"));
            Grid.SetColumn(leftCard, 0);
            Grid.SetColumn(rightCard, 1);
            leftCard.Margin = new Thickness(0, 0, 6, 8);
            rightCard.Margin = new Thickness(6, 0, 0, 8);
            analyticsGrid.Children.Add(leftCard);
            analyticsGrid.Children.Add(rightCard);
            panel.Children.Add(analyticsGrid);
        }
        else
        {
            AddSectionCard(panel, streakPanel, LocalizationService.TranslateKey("ProfileStreaksHeatmapTitle"));
            AddSectionCard(panel, reviewContainer, LocalizationService.TranslateKey("YearInReviewTitle"));
        }

        void AddKpi(Grid target, int col, string val, string cap)
        {
            var box = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(col == 0 ? 0 : 4, 0, col == 3 ? 0 : 4, 0)
            };
            box.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            var sp = new StackPanel();
            var v = RawText(val, 17);
            v.FontWeight = FontWeights.SemiBold;
            v.Margin = new Thickness(0, 0, 0, 2);
            var c = RawText(cap, 12);
            c.Opacity = 0.74;
            c.Margin = new Thickness(0);
            sp.Children.Add(v);
            sp.Children.Add(c);
            box.Child = sp;
            Grid.SetColumn(box, col);
            target.Children.Add(box);
        }
    }

    private Border CreateSectionCard(UIElement body, string automationName)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 13, 16, 13),
            Margin = new Thickness(0, 0, 0, 8),
            Child = body
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        AutomationProperties.SetName(card, automationName);
        return card;
    }

    private void AddProfileActivity(Panel panel, ProfileData data)
    {
        var section = new StackPanel();
        section.Children.Add(Text("Actividad de juego", 22));
        section.Children.Add(Text("Sesiones registradas", 14));
        section.Children.Add(RawText(data.SessionsTotal.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), 14));
        if (data.ActivityWeeks.Count == 0)
        {
            section.Children.Add(Text("Todavía no hay actividad de juego.", 16));
        }
        else
        {
            var bars = new UniformGrid { Rows = 1, Columns = data.ActivityWeeks.Count, Height = 46, Margin = new Thickness(0, 4, 0, 2) };
            foreach (var activity in data.ActivityWeeks)
            {
                var rail = new Grid { Height = 42, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(1, 0, 1, 0), ToolTip = activity.Tooltip };
                var bar = new Border { Height = Math.Clamp(activity.Height, 3, 40), VerticalAlignment = VerticalAlignment.Bottom, Opacity = activity.DurationSeconds == 0 ? .2 : .9 };
                bar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                rail.Children.Add(bar);
                bars.Children.Add(rail);
            }
            section.Children.Add(bars);
        }
        AddSectionCard(panel, section);
    }

    private Border AddProfileGames(Panel panel, string title, IReadOnlyList<ActivityGameSummary> games) =>
        AddProfileGameRows(panel, title, games.Select(summary => (summary.Game, summary.TrackedTimeLabel + " · " + summary.LastPlayedLabel)));

    private Border AddPendingProfileGames(Panel panel, string title, IReadOnlyList<Game> games) =>
        AddProfileGameRows(panel, title, games.Select(game => (game, LocalizationService.TranslateKey("ActivityNoLocalSessions"))));

    private Border AddProfileGameRows(Panel panel, string title, IEnumerable<(Game Game, string Detail)> source, int maxItems = 6)
    {
        var games = source.ToArray();
        var section = new StackPanel();
        section.Children.Add(RawText(title, 22));
        if (games.Length == 0)
        {
            section.Children.Add(RawText(LocalizationService.TranslateKey("ProfileNoGamesToShow"), 16));
        }
        else
        {
            foreach (var (game, detail) in games.Take(maxItems))
            {
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 5), MinHeight = 50 };
                var cover = new Grid { Width = 36, Height = 48, Margin = new Thickness(0, 0, 10, 0), ClipToBounds = true };
                cover.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
                var image = new Image
                {
                    Source = game.ArtworkSource is { } artwork ? _images.Convert(artwork, typeof(ImageSource), 120, System.Globalization.CultureInfo.CurrentCulture) as ImageSource : null,
                    Stretch = Stretch.UniformToFill
                };
                cover.Children.Add(image);
                DockPanel.SetDock(cover, Dock.Left);
                row.Children.Add(cover);
                var name = RawText(game.Title, 16);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.Margin = new Thickness(0, 1, 12, 1);
                var played = RawText(detail, 13);
                played.Opacity = .72;
                played.Margin = new Thickness(0, 0, 12, 1);
                var labels = new StackPanel();
                labels.Children.Add(name);
                labels.Children.Add(played);
                row.Children.Add(labels);
                if (UsesModernConsolePresentation)
                {
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 0) };
                    divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                    section.Children.Add(divider);
                }
                var action = new Button
                {
                    Content = row,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 50,
                    FocusVisualStyle = null
                };
                ConsoleComponents.StyleButton(action, UsesModernConsolePresentation);
                action.SetResourceReference(ForegroundProperty, "TextBrush");
                AutomationProperties.SetName(action, game.Title + " · " + detail);
                action.Click += (_, _) => OpenProfileGame(game);
                action.GotKeyboardFocus += (_, _) => { BringConsoleFocusIntoView(action); MoveConsoleFocus(action); };
                section.Children.Add(action);
            }
        }
        return AddSectionCard(panel, section);
    }

    private void OpenProfileGame(Game game)
    {
        var current = _vm.FindLibraryGame(game.Id) ?? game;
        _detail = current;
        _vm.SelectLibraryGameCommand.Execute(current);
        Render();
    }

    private void OpenProfileGameById(long gameId)
    {
        if (gameId <= 0) return;
        if (_vm.FindLibraryGame(gameId) is { } game) OpenProfileGame(game);
    }

    private void AddProfileAchievements(Panel panel, ProfileData data, bool sideBySide)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var summary = new StackPanel();

        var header = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = Text("Logros", 22);
        heading.Margin = new Thickness(0, 4, 0, 2);
        titleStack.Children.Add(heading);
        if (data.GamesWithAchievementsCount > 0)
        {
            var meta = LocalizationService.FormatKey("ProfileAchievementGamesTracked",
                data.GamesWithAchievementsCount, data.AchievementsHundredPercentGames, data.AverageAchievementCompletionPercent);
            if (data.EpicAchievementXp > 0) meta += " · " + data.EpicXpLabel;
            var subtitle = RawText(meta, 13);
            subtitle.Opacity = .72;
            subtitle.Margin = new Thickness(0);
            titleStack.Children.Add(subtitle);
        }
        else if (data.AchievementsTotal == 0)
        {
            var empty = RawText(LocalizationService.TranslateKey("ProfileAchievementsEmptyMost"), 14);
            empty.Opacity = .72;
            empty.Margin = new Thickness(0, 2, 0, 0);
            titleStack.Children.Add(empty);
        }
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var statsStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 0, 0) };
        var percentText = RawText($"{data.OverallAchievementPercent}%", 24);
        percentText.FontWeight = FontWeights.SemiBold;
        percentText.HorizontalAlignment = HorizontalAlignment.Right;
        percentText.Margin = new Thickness(0);
        var countText = RawText(data.AchievementsTotal == 0
            ? data.AchievementsUnlocked.ToString("N0", culture)
            : data.AchievementCountLabel, 13);
        countText.Opacity = .72;
        countText.HorizontalAlignment = HorizontalAlignment.Right;
        countText.Margin = new Thickness(0, 1, 0, 0);
        statsStack.Children.Add(percentText);
        statsStack.Children.Add(countText);
        Grid.SetColumn(statsStack, 1);
        header.Children.Add(statsStack);
        summary.Children.Add(header);

        summary.Children.Add(CreateProfileProgressBar(data.OverallAchievementRatio, height: 10, new Thickness(0, 8, 0, 12)));

        var trophies = new UniformGrid { Columns = sideBySide ? 4 : 2, Margin = new Thickness(0, 2, 0, 4) };
        var trophyRows = new (string Grade, int Unlocked, int Total)[]
        {
            ("Platinum", data.AchievementsHundredPercentGames, data.GamesWithAchievementsCount),
            ("Gold", data.TrophyGoldUnlocked, data.TrophyGoldTotal),
            ("Silver", data.TrophySilverUnlocked, data.TrophySilverTotal),
            ("Bronze", data.TrophyBronzeUnlocked, data.TrophyBronzeTotal)
        };
        foreach (var (grade, unlocked, total) in trophyRows)
        {
            var cell = new DockPanel { Margin = new Thickness(0, 2, 12, 6) };
            var icon = ControllerIcons.Create("Logros", 22);
            icon.Stroke = TrophyBrush(grade);
            icon.Margin = new Thickness(0, 2, 8, 0);
            icon.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(icon, Dock.Left);
            cell.Children.Add(icon);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var valueText = RawText($"{unlocked:N0} / {total:N0}", 17);
            valueText.FontWeight = FontWeights.SemiBold;
            valueText.Margin = new Thickness(0);
            var gradeLabel = RawText(ConsoleTrophies.GradeLabel(grade), 13);
            gradeLabel.Opacity = .72;
            gradeLabel.Margin = new Thickness(0, 1, 0, 0);
            labels.Children.Add(valueText);
            labels.Children.Add(gradeLabel);
            cell.Children.Add(labels);
            AutomationProperties.SetName(cell, $"{ConsoleTrophies.GradeLabel(grade)} {unlocked:N0} / {total:N0}");
            trophies.Children.Add(cell);
        }
        summary.Children.Add(trophies);
        AddSectionCard(panel, summary, LocalizationService.Translate("Logros"));

        if (sideBySide)
        {
            var feed = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            feed.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            feed.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var recentCard = AddProfileAchievementFeed(feed, LocalizationService.Translate("Logros recientes"),
                data.RecentAchievements, LocalizationService.Translate("No hay logros verificados recientes."), rarest: false);
            var rarestCard = AddProfileAchievementFeed(feed, LocalizationService.TranslateKey("ProfileRarestAchievementsTitle"),
                data.RarestAchievements, LocalizationService.TranslateKey("ProfileRarestAchievementsEmpty"), rarest: true);
            Grid.SetColumn(recentCard, 0);
            Grid.SetColumn(rarestCard, 1);
            recentCard.Margin = new Thickness(0, 0, 6, 5);
            rarestCard.Margin = new Thickness(6, 0, 0, 5);
            panel.Children.Add(feed);
        }
        else
        {
            AddProfileAchievementFeed(panel, LocalizationService.Translate("Logros recientes"),
                data.RecentAchievements, LocalizationService.Translate("No hay logros verificados recientes."), rarest: false);
            AddProfileAchievementFeed(panel, LocalizationService.TranslateKey("ProfileRarestAchievementsTitle"),
                data.RarestAchievements, LocalizationService.TranslateKey("ProfileRarestAchievementsEmpty"), rarest: true);
        }

        if (data.TopAchievementGames.Count > 0)
            AddProfileAchievementGames(panel, data.TopAchievementGames);
    }

    private Border AddProfileAchievementFeed(Panel panel, string title, IReadOnlyList<AchievementRecentUnlock> items, string emptyMessage, bool rarest)
    {
        var section = new StackPanel();
        var heading = RawText(title, 20);
        heading.Margin = new Thickness(0, 4, 0, 10);
        section.Children.Add(heading);
        if (items.Count == 0)
        {
            var empty = RawText(emptyMessage, 15);
            empty.Opacity = .72;
            section.Children.Add(empty);
        }
        else
        {
            foreach (var achievement in items.Take(5))
            {
                var grade = ProfileAchievementGrade(achievement.RarityPercent);
                if (UsesModernConsolePresentation)
                {
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 0) };
                    divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                    section.Children.Add(divider);
                }

                var row = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 46 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var artFrame = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 10, 0),
                    ClipToBounds = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                artFrame.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
                if (rarest && grade.Length > 0) artFrame.BorderBrush = TrophyBrush(grade);
                else artFrame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                var artGrid = new Grid();
                var fallbackIcon = ControllerIcons.Create("Logros", 18);
                fallbackIcon.Stroke = TrophyBrush(grade);
                fallbackIcon.HorizontalAlignment = HorizontalAlignment.Center;
                fallbackIcon.VerticalAlignment = VerticalAlignment.Center;
                artGrid.Children.Add(fallbackIcon);
                if (achievement.IconUrl is { } iconUrl
                    && _images.Convert(iconUrl, typeof(ImageSource), 72, System.Globalization.CultureInfo.CurrentCulture) is ImageSource iconSource)
                {
                    artGrid.Children.Add(new Image { Source = iconSource, Stretch = Stretch.UniformToFill });
                }
                artFrame.Child = artGrid;
                Grid.SetColumn(artFrame, 0);
                row.Children.Add(artFrame);

                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                var nameText = RawText(achievement.AchievementName, 15);
                nameText.FontWeight = FontWeights.SemiBold;
                nameText.TextWrapping = TextWrapping.NoWrap;
                nameText.TextTrimming = TextTrimming.CharacterEllipsis;
                nameText.Margin = new Thickness(0, 0, 0, 2);
                labels.Children.Add(nameText);

                var metaRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var storeLogo = CreateThemedStoreLogo(achievement.Provider, 13);
                if (storeLogo is not null)
                {
                    storeLogo.Margin = new Thickness(0, 0, 6, 0);
                    storeLogo.Opacity = .82;
                    metaRow.Children.Add(storeLogo);
                }
                var detailText = rarest
                    ? (storeLogo is null ? achievement.GameTitle + " · " + achievement.ProviderLabel : achievement.GameTitle)
                    : (storeLogo is null
                        ? achievement.GameTitle + " · " + achievement.DetailLabel
                        : $"{achievement.GameTitle} · {achievement.UnlockedAtUtc.ToLocalTime():d MMM yyyy}");
                var metaText = RawText(detailText, 12);
                metaText.Opacity = .72;
                metaText.TextWrapping = TextWrapping.NoWrap;
                metaText.TextTrimming = TextTrimming.CharacterEllipsis;
                metaText.Margin = new Thickness(0);
                metaRow.Children.Add(metaText);
                labels.Children.Add(metaRow);
                Grid.SetColumn(labels, 1);
                row.Children.Add(labels);

                if (achievement.HasRarity)
                {
                    var badgeHost = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    if (rarest && grade.Length > 0)
                    {
                        var gradeIcon = ControllerIcons.Create("Logros", 15);
                        gradeIcon.Stroke = TrophyBrush(grade);
                        gradeIcon.Margin = new Thickness(0, 0, 6, 0);
                        gradeIcon.VerticalAlignment = VerticalAlignment.Center;
                        badgeHost.Children.Add(gradeIcon);
                    }
                    var badge = new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(8, 3, 8, 3),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var badgeText = new TextBlock
                    {
                        Text = achievement.RarityLabel,
                        FontSize = 12,
                        FontWeight = rarest ? FontWeights.Bold : FontWeights.SemiBold
                    };
                    if (rarest)
                    {
                        badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
                    }
                    else
                    {
                        badge.Background = Brushes.Transparent;
                        badge.BorderThickness = new Thickness(1);
                        badge.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                        badgeText.Opacity = .86;
                    }
                    badge.Child = badgeText;
                    badgeHost.Children.Add(badge);
                    Grid.SetColumn(badgeHost, 2);
                    row.Children.Add(badgeHost);
                }

                var action = new Button
                {
                    Content = row,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 50,
                    FocusVisualStyle = null
                };
                ConsoleComponents.StyleButton(action, UsesModernConsolePresentation);
                action.SetResourceReference(ForegroundProperty, "TextBrush");
                AutomationProperties.SetName(action, achievement.HasRarity
                    ? $"{achievement.AchievementName} · {achievement.GameTitle} · {achievement.RarityLabel}"
                    : $"{achievement.AchievementName} · {achievement.GameTitle}");
                var targetGameId = achievement.GameId;
                action.Click += (_, _) => OpenProfileGameById(targetGameId);
                action.GotKeyboardFocus += (_, _) => { BringConsoleFocusIntoView(action); MoveConsoleFocus(action); };
                section.Children.Add(action);
            }
        }
        return AddSectionCard(panel, section, title);
    }

    private void AddProfileAchievementGames(Panel panel, IReadOnlyList<ProfileAchievementGameSummary> games)
    {
        var section = new StackPanel();
        var title = LocalizationService.TranslateKey("ProfileAchievementsShowcaseTitle");
        var heading = RawText(title, 20);
        heading.Margin = new Thickness(0, 4, 0, 10);
        section.Children.Add(heading);
        foreach (var entry in games.Take(5))
        {
            if (UsesModernConsolePresentation)
            {
                var divider = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 0) };
                divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                section.Children.Add(divider);
            }
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 50 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cover = new Grid { Width = 36, Height = 48, Margin = new Thickness(0, 0, 10, 0), ClipToBounds = true };
            cover.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
            cover.Children.Add(new Image
            {
                Source = entry.Game.ArtworkSource is { } artwork
                    ? _images.Convert(artwork, typeof(ImageSource), 120, System.Globalization.CultureInfo.CurrentCulture) as ImageSource
                    : null,
                Stretch = Stretch.UniformToFill
            });
            Grid.SetColumn(cover, 0);
            row.Children.Add(cover);

            var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var storeLogo = CreateThemedStoreLogo(entry.Provider, 13);
            if (storeLogo is not null)
            {
                storeLogo.Margin = new Thickness(0, 0, 6, 0);
                storeLogo.Opacity = .82;
                titleRow.Children.Add(storeLogo);
            }
            var name = RawText(entry.Game.Title, 15);
            name.FontWeight = FontWeights.SemiBold;
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.Margin = new Thickness(0);
            titleRow.Children.Add(name);
            middle.Children.Add(titleRow);
            middle.Children.Add(CreateProfileProgressBar(entry.CompletionRatio, height: 6, new Thickness(0, 7, 0, 0)));
            Grid.SetColumn(middle, 1);
            row.Children.Add(middle);

            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            var pct = RawText(entry.PercentLabel, 15);
            pct.FontWeight = FontWeights.SemiBold;
            pct.HorizontalAlignment = HorizontalAlignment.Right;
            pct.Margin = new Thickness(0);
            var counts = RawText(entry.CountLabel, 12);
            counts.Opacity = .72;
            counts.HorizontalAlignment = HorizontalAlignment.Right;
            counts.Margin = new Thickness(0, 1, 0, 0);
            right.Children.Add(pct);
            right.Children.Add(counts);
            Grid.SetColumn(right, 2);
            row.Children.Add(right);

            var action = new Button
            {
                Content = row,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 52,
                FocusVisualStyle = null
            };
            ConsoleComponents.StyleButton(action, UsesModernConsolePresentation);
            action.SetResourceReference(ForegroundProperty, "TextBrush");
            AutomationProperties.SetName(action, $"{entry.Game.Title} · {entry.CountLabel} · {entry.PercentLabel}");
            var targetGame = entry.Game;
            action.Click += (_, _) => OpenProfileGame(targetGame);
            action.GotKeyboardFocus += (_, _) => { BringConsoleFocusIntoView(action); MoveConsoleFocus(action); };
            section.Children.Add(action);
        }
        AddSectionCard(panel, section, title);
    }

    private static Grid CreateProfileProgressBar(double ratio, double height, Thickness margin)
    {
        var clamped = Math.Clamp(ratio, 0d, 1d);
        var host = new Grid { Height = height, Margin = margin };
        var track = new Border { CornerRadius = new CornerRadius(height / 2), Opacity = .45 };
        track.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        host.Children.Add(track);
        if (clamped > 0d)
        {
            var fillGrid = new Grid();
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, clamped), GridUnitType.Star) });
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0d, 1d - clamped), GridUnitType.Star) });
            var fill = new Border { CornerRadius = new CornerRadius(height / 2) };
            fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            Grid.SetColumn(fill, 0);
            fillGrid.Children.Add(fill);
            host.Children.Add(fillGrid);
        }
        return host;
    }

    private static FrameworkElement? CreateThemedStoreLogo(string provider, double size)
    {
        var logo = StoreLogos.Create(provider, size, Brushes.White);
        if (logo is Viewbox { Child: System.Windows.Shapes.Path path })
            path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextBrush");
        return logo;
    }

    private static string ProfileAchievementGrade(double? rarityPercent) => rarityPercent switch
    {
        >= 0 and < 5 => "Gold",
        >= 5 and < 25 => "Silver",
        >= 25 and <= 100 => "Bronze",
        _ => ""
    };

    private Border AddSectionCard(Panel panel, Panel content, string? accessibleName = null)
    {
        var title = accessibleName ?? (content.Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? LocalizationService.Translate("Perfil"));
        var section = new Grid();
        section.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        section.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(content, 0);
        section.Children.Add(content);
        var divider = new Border { Height = 1, Margin = new Thickness(0, 5, 0, 0) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        Grid.SetRow(divider, 1);
        section.Children.Add(divider);
        var card = new Border
        {
            Child = section,
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 8, 8, 7),
            Margin = new Thickness(0, 0, 0, 5),
            Focusable = true,
            FocusVisualStyle = null
        };
        KeyboardNavigation.SetIsTabStop(card, true);
        AutomationProperties.SetName(card, title);
        card.GotKeyboardFocus += (_, _) => { BringConsoleFocusIntoView(card); MoveConsoleFocus(card); };
        panel.Children.Add(card);
        return card;
    }

    private Border ProfileMessage(string message)
    {
        var text = RawText(message, 18);
        text.Margin = new Thickness(0);
        var card = new Border { Child = text, Padding = new Thickness(8, 10, 8, 10), Margin = new Thickness(0, 0, 0, 8) };
        card.Background = Brushes.Transparent;
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.BorderThickness = new Thickness(0, 0, 0, 1);
        return card;
    }

    private async Task RemoveProfileAvatarAsync(Image avatar, TextBlock initials, TextBlock name, Button? removeButton = null)
    {
        var profile = await _store.GetActiveLocalProfileAsync();
        await _store.DeletePreferencesAsync([ProfileAvatarKey]);
        try
        {
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile);
                if (File.Exists(path)) File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        AnimatedAvatar.StopImageAnimation(avatar);
        avatar.Source = null;
        avatar.Visibility = Visibility.Collapsed;
        initials.Text = GetProfileInitials(name.Text);
        initials.Visibility = Visibility.Visible;
        if (removeButton is not null) removeButton.IsEnabled = false;
    }

    private async Task ManageLocalProfilesAsync()
    {
        DiscardControllerAppearanceDraft();
        var picker = new StartupProfileWindow(_store, this);
        picker.ShowDialog();
        if (_closed) return;
        if (SwitchProfileSessionAsync is { } switchSession && _store.Profiles is { } profiles)
        {
            // another profile (or the next one, when this one was deleted) opens its own session in place of this one
            var bound = await _store.GetActiveLocalProfileIdAsync();
            var target = picker.SelectedProfileId is { } chosen && chosen != bound ? chosen
                : await _store.IsLocalProfileRemovedAsync() ? await profiles.GetActiveProfileIdAsync() : null;
            if (target is null) return;
            Topmost = true;
            try { await switchSession(target); }
            finally { if (!_closed) Topmost = false; }
            return;
        }
        if (!picker.ProfileChanged) return;
        await ReloadAfterLocalProfileSwitchAsync();
    }

    private async Task ReloadAfterLocalProfileSwitchAsync()
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        ++_generation;
        _refreshing = false;
        _preparedLibraries.Clear();
        InvalidateHome();
        _homeLogos.Clear();
        _homeMediaSteamIds.Clear();
        _homePromotionalBackgrounds.Clear();
        _homeChosenCopies.Clear();
        _focusedGame = null;
        _detail = null;
        _achievementPage = false;
        _page = 0;
        _lastSignature = "";
        _pendingViewPosition = null;
        _viewPositions.Clear();
        _viewScrollOffsets.Clear();
        _screenFilters.Clear();
        _vm.SelectedGameCopy = null;
        _vm.SelectedGame = null;
        await AppearancePaletteService.LoadAsync(_store);
        _partial = await _store.GetPreferenceAsync("controller.partial") != "false";
        _libraryCompatibleOnly = await _store.GetPreferenceAsync(LibraryCompatibleOnlyPreferenceKey) == "true";
        _reducedMotion = await _store.GetPreferenceAsync("controller.reducedMotion") == "true";
        await LoadNotificationPreferencesAsync();
        _accessibilitySettings = await ConsoleAccessibilitySettings.LoadAsync(_store);
        _consolePaletteLinked = await _store.GetPreferenceAsync("controller.appearance.linked") != "false";
        _consoleSurfacePalette = AppearancePaletteService.NormalizeSurface(await _store.GetPreferenceAsync("controller.appearance.surface"));
        _consoleAccentPalette = AppearancePaletteService.NormalizeAccent(await _store.GetPreferenceAsync("controller.appearance.accent"));
        _consoleIconColor = NormalizeConsoleIconColor(await _store.GetPreferenceAsync("controller.appearance.iconColor"));
        _consoleGridSize = NormalizeConsoleGrid(await _store.GetPreferenceAsync("controller.library.gridSize"));
        ApplyHomeTilePreferences(await _store.GetControllerPreferencesAsync());
        _focusedHomeTile = null;
        _surpriseIdeas = [];
        _surprisePick = null;
        var savedAmbientMode = await _store.GetPreferenceAsync("controller.background.mode");
        _ambientMode = NormalizeConsoleBackgroundMode(savedAmbientMode, allowLocal: true);
        _homeBackgroundMode = NormalizeConsoleBackgroundMode(
            await _store.GetPreferenceAsync(HomeBackgroundPreferenceKey), allowLocal: true, fallback: _ambientMode);
        _ambientIntensity = await _store.GetPreferenceAsync("controller.background.intensity") switch
        {
            "subtle" => "subtle", "intense" => "intense", _ => "normal"
        };
        _ambientVisual.ParticleDensity = await _store.GetPreferenceAsync("controller.background.particles") switch
        {
            "none" => 0, "reduced" => .5, _ => 1
        };
        _ambientStyle = ConsoleAmbientBackground.NormalizeStyle(await _store.GetPreferenceAsync(ConsoleAmbientBackground.PreferenceKey));
        _ambientVisual.StyleId = _ambientStyle;
        _backgroundShading = NormalizeBackgroundShading(await _store.GetPreferenceAsync("controller.background.shading"));
        _localBackgroundPath = await _store.GetPreferenceAsync("controller.background.localImage") ?? "";
        _localBackgroundZoom = NormalizeBackgroundZoom(await _store.GetPreferenceAsync("controller.background.localZoom"));
        _localBackgroundX = NormalizeBackgroundOffset(await _store.GetPreferenceAsync("controller.background.localX"));
        _localBackgroundY = NormalizeBackgroundOffset(await _store.GetPreferenceAsync("controller.background.localY"));
        _localBackgroundImage = await LoadConsoleBackgroundImageAsync(_localBackgroundPath);
        _localBackground.Source = _localBackgroundImage;
        _navigationOrder = ControllerNavigationOrder.Normalize(await _store.GetPreferenceAsync(ControllerAppearancePreferences.NavigationOrderPreference), NavigationSections);
        ApplyNavigationOrder(_navigationOrder);
        _labels = NormalizeControllerLabels(await _store.GetPreferenceAsync("controller.labels"));
        var last = await _store.GetPreferenceAsync("controller.lastPreset");
        _filter = (await _library.PresetsAsync()).FirstOrDefault(preset => preset.Id == last)
            ?? new ControllerFilter("current", "Biblioteca");
        _screenFilters["Inicio"] = _filter;
        _screenFilters["Biblioteca"] = _filter;
        ApplyConsolePalette();
        ApplyAccessibilityAppearance();
        _input.NavigationRepeat = _accessibilitySettings.NavigationRepeat;
        await _vm.LoadAsync();
        await GoCoreAsync(_screen, useCurrentFilter: false);
    }

    private void ChooseProfileAvatar(Image avatar, TextBlock initials, Button removeAvatar)
    {
        ShowConsoleImageBrowserModal(
            LocalizationService.Translate("Elige una imagen desde este PC"),
            includeGif: true,
            selectFolder: false,
            filePath =>
            {
                try { ShowProfileAvatarCrop(DecodeProfileImage(filePath), AnimatedAvatarSourceFile(filePath), avatar, initials, removeAvatar); }
                catch (Exception error) { Fail(error); }
            });
    }

    private Slider? _avatarCropZoomSlider;
    private Border? _avatarCropZoomBar;
    private bool _avatarCropEditingZoom;

    private void SetAvatarCropZoomEditing(bool editing)
    {
        _avatarCropEditingZoom = editing && _avatarCropZoomSlider is not null;
        if (_avatarCropZoomBar is null) return;
        if (_avatarCropEditingZoom)
        {
            _avatarCropZoomBar.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            _avatarCropZoomBar.BorderThickness = new Thickness(2);
        }
        else
        {
            _avatarCropZoomBar.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            _avatarCropZoomBar.BorderThickness = new Thickness(1);
        }
    }

    private bool ExitAvatarCropZoomEditing()
    {
        if (!_avatarCropEditingZoom) return false;
        SetAvatarCropZoomEditing(false);
        _avatarCropZoomSlider?.Focus();
        return true;
    }

    private bool HandleAvatarCropZoomInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_avatarCropZoomSlider is not { IsVisible: true, IsEnabled: true } slider
            || !ReferenceEquals(focused, slider))
            return false;

        if (action == ControllerAction.Confirm)
        {
            SetAvatarCropZoomEditing(!_avatarCropEditingZoom);
            return true;
        }
        if (action == ControllerAction.Back)
            return ExitAvatarCropZoomEditing();
        if (_avatarCropEditingZoom)
        {
            if (action is ControllerAction.Left or ControllerAction.Right)
            {
                slider.SetCurrentValue(Slider.ValueProperty,
                    Math.Clamp(slider.Value + (action == ControllerAction.Right ? 1 : -1) * slider.SmallChange,
                        slider.Minimum, slider.Maximum));
                return true;
            }
            if (action is ControllerAction.Up or ControllerAction.Down) return true;
        }
        if (action is ControllerAction.Left or ControllerAction.Right)
        {
            var direction = action == ControllerAction.Left ? FocusNavigationDirection.Left : FocusNavigationDirection.Right;
            if (slider.PredictFocus(direction) is FrameworkElement sibling && _modal is not null && IsInside(sibling, _modal))
            {
                sibling.Focus();
                BringConsoleFocusIntoView(sibling);
            }
            return true;
        }
        return false;
    }

    private void ShowProfileAvatarCrop(BitmapSource source, string? sourceGifPath, Image avatar, TextBlock initials, Button removeAvatar) =>
        ShowConsoleAvatarCropModal(source, sourceGifPath, cropRect =>
            _ = Safe(async () => await SaveProfileAvatarAsync(source, sourceGifPath, () => cropRect, avatar, initials, removeAvatar)));

    private void ShowConsoleAvatarCropModal(BitmapSource source, string? sourceGifPath, Action<Rect> onConfirm)
    {
        var baseScale = AvatarCropViewport / Math.Min(source.PixelWidth, source.PixelHeight);
        var zoom = 1d;
        var imageWidth = source.PixelWidth * baseScale;
        var imageHeight = source.PixelHeight * baseScale;
        var left = (AvatarCropViewport - imageWidth) / 2;
        var top = (AvatarCropViewport - imageHeight) / 2;
        var image = new Image { Source = source, Width = imageWidth, Height = imageHeight, Stretch = Stretch.Fill, RenderTransform = new TranslateTransform(left, top) };
        if (sourceGifPath is not null && AnimatedGifDecoder.Decode(sourceGifPath, 512) is { Count: > 1 } previewFrames)
            AnimatedAvatar.AnimateImage(image, previewFrames, () => !_reducedMotion && !SystemParameters.HighContrast);
        var crop = new Canvas
        {
            Width = AvatarCropViewport,
            Height = AvatarCropViewport,
            Clip = new EllipseGeometry(new Rect(0, 0, AvatarCropViewport, AvatarCropViewport)),
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll,
            Focusable = false,
            FocusVisualStyle = null
        };
        crop.Children.Add(image);

        var ring = new System.Windows.Shapes.Ellipse
        {
            Width = AvatarCropViewport,
            Height = AvatarCropViewport,
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        ring.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "LineBrush");

        var previewHost = new Grid
        {
            Width = AvatarCropViewport,
            Height = AvatarCropViewport,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 10)
        };
        previewHost.Children.Add(crop);
        previewHost.Children.Add(ring);

        var panel = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = Text("Ajustar encuadre", 26);
        title.Margin = new Thickness(0);
        header.Children.Add(title);
        panel.Children.Add(header);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        panel.Children.Add(divider);

        panel.Children.Add(previewHost);

        var instruction = RawText(LocalizationService.TranslateKey("AvatarCropConsoleInstruction"), 15);
        instruction.HorizontalAlignment = HorizontalAlignment.Center;
        instruction.TextAlignment = TextAlignment.Center;
        instruction.Margin = new Thickness(0, 0, 0, 12);
        instruction.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(instruction);

        var zoomPercent = RawText("100%", 15);
        zoomPercent.Width = 48;
        zoomPercent.TextAlignment = TextAlignment.Right;
        zoomPercent.VerticalAlignment = VerticalAlignment.Center;
        zoomPercent.Margin = new Thickness(10, 0, 0, 0);
        zoomPercent.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        var slider = new Slider
        {
            Minimum = 1,
            Maximum = 3,
            Value = zoom,
            SmallChange = .1,
            LargeChange = .25,
            Height = 32,
            IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0)
        };
        slider.SetResourceReference(StyleProperty, "AudioVolumeSlider");
        AutomationProperties.SetName(slider, LocalizationService.Translate("Acercar imagen"));

        var zoomOut = RawButton("−", () => slider.Value = Math.Clamp(slider.Value - .15, slider.Minimum, slider.Maximum));
        zoomOut.MinWidth = 44; zoomOut.MinHeight = 38; zoomOut.Padding = new Thickness(0); zoomOut.Margin = new Thickness(0);
        var zoomIn = RawButton("+", () => slider.Value = Math.Clamp(slider.Value + .15, slider.Minimum, slider.Maximum));
        zoomIn.MinWidth = 44; zoomIn.MinHeight = 38; zoomIn.Padding = new Thickness(0); zoomIn.Margin = new Thickness(0);

        var zoomBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 0, 12)
        };
        zoomBar.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        zoomBar.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var zoomRow = new DockPanel();
        var zoomLabel = Text("Acercar imagen", 15);
        zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        zoomLabel.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(zoomLabel, Dock.Left);
        zoomRow.Children.Add(zoomLabel);
        DockPanel.SetDock(zoomOut, Dock.Left);
        zoomRow.Children.Add(zoomOut);
        DockPanel.SetDock(zoomPercent, Dock.Right);
        zoomRow.Children.Add(zoomPercent);
        DockPanel.SetDock(zoomIn, Dock.Right);
        zoomRow.Children.Add(zoomIn);
        zoomRow.Children.Add(slider);
        zoomBar.Child = zoomRow;
        panel.Children.Add(zoomBar);

        var directions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (glyph, dx, dy) in new[] { ("←", -18d, 0d), ("↑", 0d, -18d), ("↓", 0d, 18d), ("→", 18d, 0d) })
        {
            var step = RawButton(glyph, () => MoveCrop(dx, dy));
            step.MinWidth = 54;
            step.MinHeight = 40;
            step.Padding = new Thickness(0);
            step.Margin = new Thickness(4, 0, 4, 0);
            directions.Children.Add(step);
        }
        panel.Children.Add(directions);

        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 12, 0, 0) };
        var reset = RawButton(LocalizationService.TranslateKey("AvatarCropReset"), ResetCrop);
        reset.MinHeight = 44; reset.Margin = new Thickness(0);
        DockPanel.SetDock(reset, Dock.Left);
        footer.Children.Add(reset);

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = Button("Cancelar", Dismiss);
        cancel.MinHeight = 44; cancel.Margin = new Thickness(0, 0, 10, 0);
        var save = Button("Guardar imagen", () => onConfirm(new Rect(left, top, imageWidth, imageHeight)));
        save.MinHeight = 44; save.Margin = new Thickness(0);
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        rightActions.Children.Add(cancel);
        rightActions.Children.Add(save);
        DockPanel.SetDock(rightActions, Dock.Right);
        footer.Children.Add(rightActions);

        var dragging = false;
        var previous = new Point();
        crop.MouseLeftButtonDown += (_, e) => { dragging = true; previous = e.GetPosition(crop); crop.CaptureMouse(); e.Handled = true; };
        crop.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var current = e.GetPosition(crop);
            MoveCrop(current.X - previous.X, current.Y - previous.Y);
            previous = current;
        };
        crop.MouseLeftButtonUp += (_, _) => { dragging = false; crop.ReleaseMouseCapture(); };
        previewHost.PreviewMouseWheel += (_, e) =>
        {
            slider.Value = Math.Clamp(slider.Value + (e.Delta > 0 ? .12 : -.12), slider.Minimum, slider.Maximum);
            e.Handled = true;
        };
        slider.ValueChanged += (_, _) =>
        {
            var centerX = left + imageWidth / 2;
            var centerY = top + imageHeight / 2;
            zoom = slider.Value;
            zoomPercent.Text = $"{Math.Round(zoom * 100d)}%";
            imageWidth = source.PixelWidth * baseScale * zoom;
            imageHeight = source.PixelHeight * baseScale * zoom;
            image.Width = imageWidth;
            image.Height = imageHeight;
            left = centerX - imageWidth / 2;
            top = centerY - imageHeight / 2;
            ClampCrop();
        };
        _avatarCropZoomSlider = slider;
        _avatarCropZoomBar = zoomBar;
        SetAvatarCropZoomEditing(false);
        slider.LostKeyboardFocus += (_, _) => SetAvatarCropZoomEditing(false);

        var lastSampleUtc = DateTime.UtcNow;
        void CropSampled(ControllerSample sample)
        {
            if (_closed || !panel.IsVisible || !IsActive) return;
            var now = DateTime.UtcNow;
            var dt = Math.Clamp((now - lastSampleUtc).TotalSeconds, 0.001, 0.08);
            lastSampleUtc = now;

            var panX = BrowserAxis(sample.LeftX);
            var panY = BrowserAxis(sample.LeftY);
            var zoomInTrigger = sample.RightTrigger > 4000 ? sample.RightTrigger / 32767.0 : 0.0;
            var zoomOutTrigger = sample.LeftTrigger > 4000 ? sample.LeftTrigger / 32767.0 : 0.0;
            var zoomDelta = (zoomInTrigger - zoomOutTrigger) * 1.4 * dt;

            if (panX != 0 || panY != 0 || Math.Abs(zoomDelta) > 0.0001)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || !panel.IsLoaded) return;
                    if (Math.Abs(zoomDelta) > 0.0001)
                        slider.Value = Math.Clamp(slider.Value + zoomDelta, slider.Minimum, slider.Maximum);
                    if (panX != 0 || panY != 0)
                        MoveCrop(-panX * 260 * dt, -panY * 260 * dt);
                }));
            }
        }
        _input.Sampled += CropSampled;

        panel.Unloaded += (_, _) =>
        {
            _input.Sampled -= CropSampled;
            AnimatedAvatar.StopImageAnimation(image);
            if (!ReferenceEquals(_avatarCropZoomSlider, slider)) return;
            SetAvatarCropZoomEditing(false);
            _avatarCropZoomSlider = null;
            _avatarCropZoomBar = null;
        };
        ShowModal(panel, pushCurrentModal: _modal is not null, backRow: false, width: 620, footer: footer);

        void ResetCrop()
        {
            slider.Value = 1d;
            zoom = 1d;
            zoomPercent.Text = "100%";
            imageWidth = source.PixelWidth * baseScale;
            imageHeight = source.PixelHeight * baseScale;
            image.Width = imageWidth;
            image.Height = imageHeight;
            left = (AvatarCropViewport - imageWidth) / 2;
            top = (AvatarCropViewport - imageHeight) / 2;
            ClampCrop();
        }

        void MoveCrop(double dx, double dy)
        {
            left += dx;
            top += dy;
            ClampCrop();
        }

        void ClampCrop()
        {
            left = Math.Clamp(left, AvatarCropViewport - imageWidth, 0);
            top = Math.Clamp(top, AvatarCropViewport - imageHeight, 0);
            ((TranslateTransform)image.RenderTransform).X = left;
            ((TranslateTransform)image.RenderTransform).Y = top;
        }
    }

    private async Task SaveProfileAvatarAsync(BitmapSource source, string? sourceGifPath, Func<Rect> readCrop, Image avatar, TextBlock initials, Button removeAvatar)
    {
        var profile = await _store.GetActiveLocalProfileAsync();
        var isAnimated = sourceGifPath is not null;
        var relativePath = isAnimated
            ? LocalProfileAvatarStorage.AnimatedRelativePathFor(profile.Id)
            : LocalProfileAvatarStorage.RelativePathFor(profile.Id);
        var target = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile with { AvatarPath = relativePath }, createPath: true);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".avatar-" + Guid.NewGuid().ToString("N") + (isAnimated ? ".gif" : ".png"));
        var previous = Path.Combine(directory, ".avatar-" + Guid.NewGuid().ToString("N") + ".bak");
        var hadPrevious = File.Exists(target);
        string? croppedGifTemp = null;
        try
        {
            var cropRect = readCrop();
            AvatarCropMetadata? gifCrop = null;
            string? sourceHash = null;
            if (isAnimated)
            {
                gifCrop = AvatarCropMetadataWpf.FromCropRect(cropRect, AvatarCropViewport);
                var sourceInfo = new FileInfo(sourceGifPath!);
                if (sourceInfo.Exists && sourceInfo.Length <= AnimatedAvatarLimitBytes)
                {
                    // Preserve original GIF untouched and apply crop metadata at render time without re-encoding.
                    File.Copy(sourceGifPath!, temp, overwrite: true);
                }
                else
                {
                    croppedGifTemp = AvatarGifCropper.CropGifToTempFile(sourceGifPath!, cropRect, AvatarCropViewport);
                    File.Move(croppedGifTemp, temp, overwrite: true);
                    croppedGifTemp = null;
                    gifCrop = null;
                }
                var libraryEntry = await UserAvatarLibraryService.AddFileAsync(_store.AppDataRoot, temp, Path.GetFileName(sourceGifPath!));
                sourceHash = libraryEntry.Hash;
            }
            else
            {
                var bitmap = AvatarGifCropper.CropStill(source, cropRect, AvatarCropViewport);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                encoder.Save(output);
                var libraryEntry = await UserAvatarLibraryService.AddStillBitmapAsync(_store.AppDataRoot, bitmap, "avatar.png");
                sourceHash = libraryEntry.Hash;
            }
            var avatarSource = DecodeProfileImage(temp);

            if (hadPrevious) File.Copy(target, previous, overwrite: true);
            File.Move(temp, target, overwrite: true);
            AvatarCropMetadata.SaveSidecar(target, isAnimated ? gifCrop : null);
            await _store.SetPreferenceAsync(ProfileAvatarKey, relativePath);
            if (sourceHash is not null)
                await _store.SetLocalProfilePreferencesAsync(profile.Id, new Dictionary<string, string>
                {
                    [UserAvatarLibraryService.SourceHashPreferenceKey] = sourceHash,
                    [SteamAvatarSyncService.FollowSteamAvatarKey] = "false"
                });
            LocalProfileAvatarStorage.DeleteOtherFormat(_store.AppDataRoot, profile, relativePath);
            AnimatedAvatar.StopImageAnimation(avatar);
            if (isAnimated && AnimatedGifDecoder.Decode(target, 256) is { Count: > 1 } gifFrames)
            {
                AnimatedAvatar.AnimateImage(avatar, gifFrames, () => !_reducedMotion && !SystemParameters.HighContrast, gifCrop);
            }
            else
            {
                avatar.Source = avatarSource;
            }
            avatar.Visibility = Visibility.Visible;
            initials.Visibility = Visibility.Collapsed;
            removeAvatar.IsEnabled = true;
            Dismiss();
        }
        catch
        {
            if (File.Exists(previous)) File.Copy(previous, target, overwrite: true);
            else if (!hadPrevious && File.Exists(target)) File.Delete(target);
            throw;
        }
        finally
        {
            if (croppedGifTemp is not null && File.Exists(croppedGifTemp)) File.Delete(croppedGifTemp);
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(previous)) File.Delete(previous);
        }
    }

    internal static BitmapSource DecodeProfileImage(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0) throw new InvalidDataException("No se pudo leer la imagen seleccionada.");
        if (info.Length > AvatarInputLimitBytes) throw new InvalidDataException("La imagen supera el tamaño máximo de 20 MB.");
        var extension = Path.GetExtension(path);
        if (!new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Selecciona una imagen JPG, PNG, BMP o GIF.");

        using (var metadata = File.OpenRead(path))
        {
            var decoder = BitmapDecoder.Create(metadata, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("No se pudo leer la imagen seleccionada.");
            var frame = decoder.Frames[0];
            if (frame.PixelWidth < 16 || frame.PixelHeight < 16 || frame.PixelWidth > 12_000 || frame.PixelHeight > 12_000
                || (long)frame.PixelWidth * frame.PixelHeight > 60_000_000)
                throw new InvalidDataException("La imagen es demasiado grande para el recorte.");
        }

        using var input = File.OpenRead(path);
        var loaded = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var normalized = new FormatConvertedBitmap(loaded, PixelFormats.Pbgra32, null, 0);
        normalized.Freeze();
        return normalized;
    }

    private bool IsCurrentProfile(int generation) => !_closed && generation == _generation && _screen == "Perfil";
    private static string GetProfileInitials(string value) => string.Concat(value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(part => char.ToUpperInvariant(part[0])));
}
