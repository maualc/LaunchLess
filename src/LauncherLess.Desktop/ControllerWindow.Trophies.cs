using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _rareTrophyClosing;
    private bool _steamRarityRunning;
    private DateTimeOffset _steamRarityLastAttemptUtc;

    private async Task BackfillConsoleSteamRarityAsync(CancellationToken ct, IReadOnlySet<uint> appIds)
    {
        if ((_consoleTrophyEntries ?? []).All(entry => entry.Achievement.Provider != "Steam" || entry.Achievement.RarityPercent.HasValue)) return;
        if (_steamRarityRunning || DateTimeOffset.UtcNow - _steamRarityLastAttemptUtc < TimeSpan.FromMinutes(10)) return;
        _steamRarityRunning = true;
        _steamRarityLastAttemptUtc = DateTimeOffset.UtcNow;
        var status = LocalizationService.Translate("Cargando rareza de los logros de Steam…");
        try
        {
            _notice.Text = status;
            var result = await Task.Run(() => Services.Achievements.SteamAchievementRarity.BackfillAsync(_store, ct, appIds: appIds), ct);
            ct.ThrowIfCancellationRequested();
            if (_closed || result.Updated == 0) return;
            _trophyLibraryGames = null; _trophyLibraryProgress = null;
            if (_achievementPage && _vm.SelectedGameCopy?.Store == "Steam")
                await _vm.ReloadSelectedAchievementCacheAsync();
            else if (_screen == "Logros" && _detail is null && _modal is null)
            {
                if (System.Windows.Input.Keyboard.FocusedElement is Button { Tag: long gameId })
                { _focusedTrophyGame = gameId; _restoreTrophyFocus = true; }
                Render();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _steamRarityLastAttemptUtc = DateTimeOffset.MinValue; }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine("Steam rarity backfill: " + error.GetType().Name); }
        finally
        {
            _steamRarityRunning = false;
            if (!_closed && _notice.Text == status) _notice.Text = "";
        }
    }

    private void AnimateTrophyEntrance(FrameworkElement content, bool detail)
    {
        if (!MotionEnabled) return;
        // Start after layout and accessibility updates, so rendering the new page
        // cannot consume the transition before the user sees its first frame.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !content.IsVisible || !MotionEnabled) return;
            var slide = new TranslateTransform();
            content.RenderTransform = slide;
            content.BeginAnimation(OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(240))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
            slide.BeginAnimation(detail ? TranslateTransform.YProperty : TranslateTransform.XProperty,
                new DoubleAnimation(detail ? 16 : 28, 0, TimeSpan.FromMilliseconds(300))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }));
    }

    private void CloseRareTrophy()
    {
        if (_rareTrophyClosing) return;
        if (!MotionEnabled || _modal is not Grid { Tag: "rare-trophy-detail" } overlay) { Dismiss(); return; }
        _rareTrophyClosing = true;
        var fade = new DoubleAnimation(overlay.Opacity, 0, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            _rareTrophyClosing = false;
            if (ReferenceEquals(_modal, overlay)) Dismiss();
        };
        overlay.BeginAnimation(OpacityProperty, fade);
    }

    private static Brush TrophyBrush(string grade) => (Brush)new BrushConverter().ConvertFromString(grade switch
    {
        "Gold" => "#E8C46A", "Silver" => "#C0C4CC", "Bronze" => "#D79A70", _ => "#C8D9FF"
    })!;

    private static StackPanel CreateTrophyGradeCounts(IReadOnlyList<GameAchievement> achievements, double size, bool totals)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var grade in new[] { "Gold", "Silver", "Bronze" })
        {
            var matches = achievements.Where(item => item.IsVerified && ConsoleTrophies.Grade(item) == grade).ToArray();
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 16, 0) };
            var icon = ControllerIcons.Create("Logros", size + 2); icon.Stroke = TrophyBrush(grade);
            cell.Children.Add(icon);
            cell.Children.Add(new TextBlock { Text = totals ? $" {matches.Count(item => item.IsUnlocked)} / {matches.Length}" : $" {matches.Count(item => item.IsUnlocked)}", FontSize = size });
            AutomationProperties.SetName(cell, ConsoleTrophies.GradeLabel(grade) + " " + matches.Count(item => item.IsUnlocked) + " / " + matches.Length);
            row.Children.Add(cell);
        }
        return row;
    }

    private Grid TrophyArtwork(GameAchievement achievement, double size)
    {
        var art = new Grid { Width = size, Height = size };
        var fallback = ControllerIcons.Create("Logros", size * .5);
        fallback.Stroke = TrophyBrush(ConsoleTrophies.Grade(achievement));
        fallback.VerticalAlignment = VerticalAlignment.Center; fallback.HorizontalAlignment = HorizontalAlignment.Center;
        art.Children.Add(fallback);
        if (achievement.IconUrl is { } icon)
            art.Children.Add(new Image { Source = _images.Convert(icon, typeof(ImageSource), 256, CultureInfo.CurrentCulture) as ImageSource, Stretch = Stretch.Uniform });
        return art;
    }

    private FrameworkElement CreateTrophyOverview(Game[] games, Dictionary<long, (int Unlocked, int Total, double Percent)> progress)
    {
        var compact = ActualHeight < 850;
        var gameIds = games.Select(game => game.Id).ToHashSet();
        // A catalog can be linked to several local copies. Count each definition once.
        var entries = (_consoleTrophyEntries ?? []).Where(entry => gameIds.Contains(entry.GameId))
            .DistinctBy(entry => entry.DefinitionId).ToArray();
        var achievements = entries.Select(entry => entry.Achievement).ToArray();
        var root = new Grid { Margin = new Thickness(0, 0, 24, 6), Tag = "trophy-overview" };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var summary = new StackPanel { Margin = new Thickness(8, 0, 0, compact ? 10 : 16) };
        var earned = RawText($"{achievements.Count(item => item.IsUnlocked):N0} / {achievements.Length:N0}", compact ? 24 : 30);
        earned.Margin = new Thickness(0, 0, 0, compact ? 8 : 12);
        summary.Children.Add(earned);
        var grades = new UniformGrid { Columns = compact ? 4 : 2, Rows = compact ? 1 : 2, Margin = new Thickness(0, compact ? 6 : 10, 0, 0) };
        foreach (var grade in new[] { "Platinum", "Gold", "Silver", "Bronze" })
        {
            var matching = achievements.Where(item => ConsoleTrophies.Grade(item) == grade).ToArray();
            var total = grade == "Platinum" ? games.Count(game => progress[game.Id].Total > 0) : matching.Length;
            var count = grade == "Platinum" ? games.Count(game => progress[game.Id] is { Total: > 0, Percent: >= 100 }) : matching.Count(item => item.IsUnlocked);
            var cell = new DockPanel { Margin = new Thickness(0, 0, compact ? 4 : 10, compact ? 8 : 14) };
            var icon = ControllerIcons.Create("Logros", compact ? 16 : 27); icon.Stroke = TrophyBrush(grade);
            icon.Margin = new Thickness(0, 4, compact ? 4 : 10, 0); DockPanel.SetDock(icon, Dock.Left); cell.Children.Add(icon);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = compact ? $"{count:N0}/{total:N0}" : $"{count:N0} / {total:N0}", FontSize = compact ? 16 : 22 });
            var label = RawText(ConsoleTrophies.GradeLabel(grade), compact ? 12 : 14); label.Margin = new Thickness(0, 4, 0, 0);
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); text.Children.Add(label);
            cell.Children.Add(text); grades.Children.Add(cell);
        }
        summary.Children.Add(grades);
        root.Children.Add(summary);
        var title = Text("Tus logros más raros", compact ? 18 : 21); title.Margin = new Thickness(8, 2, 0, compact ? 6 : 10);
        Grid.SetRow(title, 1); root.Children.Add(title);
        var rarest = entries.Where(entry => entry.Achievement.IsUnlocked && entry.Achievement.RarityPercent is >= 0 and <= 100)
            .OrderBy(entry => entry.Achievement.RarityPercent).ThenByDescending(entry => entry.Achievement.UnlockedAtUtc)
            .ThenBy(entry => entry.DefinitionId).Take(12).ToArray();
        var icons = new UniformGrid { Rows = 3, Columns = 4, Tag = "rarest-trophies" };
        foreach (var entry in rarest)
        {
            var game = games.First(game => game.Id == entry.GameId);
            var achievement = entry.Achievement;
            Button button = null!;
            button = RawButton(achievement.Name + " · " + game.Title, () => ShowRareTrophy(game.Title, achievement, button));
            ConsoleComponents.StyleCardButton(button, UsesModernConsolePresentation);
            button.Tag = "rare-trophy-" + entry.DefinitionId;
            button.MinHeight = 0;
            button.Padding = new Thickness(6); button.Margin = new Thickness(4);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch; button.VerticalContentAlignment = VerticalAlignment.Stretch;
            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition());
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var art = new Viewbox { Stretch = Stretch.Uniform, Child = TrophyArtwork(achievement, 96) };
            content.Children.Add(art);
            var percent = RawText($"{achievement.RarityPercent:0.#}%", 14); percent.HorizontalAlignment = HorizontalAlignment.Center;
            if (compact) percent.Visibility = Visibility.Collapsed;
            percent.Margin = new Thickness(0, 4, 0, 0); Grid.SetRow(percent, 1); content.Children.Add(percent);
            button.Content = content; icons.Children.Add(button);
        }
        Grid.SetRow(icons, 2); root.Children.Add(icons);
        if (rarest.Length == 0)
        {
            var empty = Text("Aquí aparecerán tus logros conseguidos con rareza conocida.", 18);
            empty.VerticalAlignment = VerticalAlignment.Center; empty.Margin = new Thickness(8);
            Grid.SetRow(empty, 2); root.Children.Add(empty);
        }
        return root;
    }

    private static ListBoxItem? ParentListItem(DependencyObject? element)
    {
        for (var current = element; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (current is ListBoxItem item) return item;
        return null;
    }

    private bool TryOpenAchievementDetail(FrameworkElement? focused)
    {
        if (!_achievementPage || _modal is not null || _detail is not { } game) return false;
        if (_achievementListScroll.Content is not ListBox list) return false;
        var item = ParentListItem(focused);
        if (item is not null)
        {
            if (!ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), list)) return false;
        }
        else if (ReferenceEquals(focused, list) && list.SelectedItem is not null)
        {
            list.UpdateLayout();
            item = list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as ListBoxItem;
        }
        if (item is null) return false;
        var achievement = item.Content as GameAchievement ?? item.DataContext as GameAchievement;
        if (achievement is null) return false;
        list.SelectedItem = achievement;
        item.Focus();
        PlayConsoleSound(Services.Media.UiSound.Confirm);
        ShowRareTrophy(game.Title, achievement, item);
        return true;
    }

    private void ShowRareTrophy(string gameTitle, GameAchievement achievement, IInputElement? origin = null)
    {
        Dismiss();
        _rareTrophyClosing = false;
        _returnFocus = origin ?? System.Windows.Input.Keyboard.FocusedElement;
        var content = new StackPanel
        {
            MaxWidth = 760,
            Margin = new Thickness(40, 24, 40, 24),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(TrophyArtwork(achievement, 128));
        void Line(string value, int size, bool muted = false)
        {
            var text = RawText(value, size); text.TextWrapping = TextWrapping.Wrap;
            text.TextAlignment = TextAlignment.Center; text.Margin = new Thickness(0, 12, 0, 0);
            if (muted) text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(text);
        }
        Line(achievement.Name, 30);
        Line(string.IsNullOrWhiteSpace(achievement.Provider) ? gameTitle : gameTitle + " · " + achievement.Provider, 18, true);
        if (!string.IsNullOrWhiteSpace(achievement.Description))
            Line(achievement.Description, 21);
        var grade = ConsoleTrophies.Grade(achievement);
        var rarity = achievement.RarityPercent is >= 0 and <= 100
            ? $"{achievement.RarityPercent.Value:0.#}%"
            : "";
        if (grade.Length > 0 || rarity.Length > 0)
        {
            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0),
                Tag = "trophy-grade-row"
            };
            if (grade.Length > 0)
            {
                var icon = ControllerIcons.Create("Logros", 20);
                icon.Stroke = TrophyBrush(grade);
                icon.VerticalAlignment = VerticalAlignment.Center;
                icon.Tag = "trophy-grade-icon:" + grade;
                AutomationProperties.SetName(icon, ConsoleTrophies.GradeLabel(grade));
                metaRow.Children.Add(icon);
            }
            if (rarity.Length > 0)
            {
                var rarityText = RawText(rarity, 19);
                rarityText.VerticalAlignment = VerticalAlignment.Center;
                if (grade.Length > 0) rarityText.Margin = new Thickness(8, 0, 0, 0);
                metaRow.Children.Add(rarityText);
            }
            AutomationProperties.SetName(metaRow, ConsoleTrophies.GradeSummary(achievement));
            content.Children.Add(metaRow);
        }
        if (achievement.IsUnlocked && achievement.UnlockedAtUtc is { } date)
            Line(LocalizationService.Translate("Conseguido") + " " + date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), 18, true);
        else if (!string.IsNullOrWhiteSpace(achievement.StateLabel))
        {
            var status = !achievement.IsUnlocked && achievement.ProgressValue is { } current && achievement.ProgressTarget is > 0
                ? $"{achievement.StateLabel} · {current:N0} / {achievement.ProgressTarget.Value:N0}"
                : achievement.StateLabel;
            Line(status, 18, true);
        }
        var scrim = new Grid { Background = new SolidColorBrush(Color.FromArgb(235, 0, 0, 0)), Tag = "rare-trophy-detail", Focusable = true, FocusVisualStyle = null };
        AutomationProperties.SetName(scrim, achievement.Name);
        var scrimPressed = false;
        scrim.MouseLeftButtonDown += (_, e) => { scrimPressed = true; e.Handled = true; };
        scrim.MouseLeftButtonUp += (_, e) =>
        {
            if (!scrimPressed) return;
            scrimPressed = false;
            CloseRareTrophy();
            e.Handled = true;
        };
        var backHint = new StackPanel
        {
            Tag = "rare-trophy-back-hint", Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(40, 0, 40, 24), IsHitTestVisible = false
        };
        backHint.Children.Add(ControllerIcons.CreateFaceButton("Circle", 22));
        var backLabel = Text("Volver", 18);
        backLabel.Margin = new Thickness(8, 0, 0, 0);
        backLabel.VerticalAlignment = VerticalAlignment.Center;
        backHint.Children.Add(backLabel);
        scrim.Children.Add(backHint);
        scrim.Children.Add(content); _modal = scrim; _root.Children.Add(scrim); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(scrim, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(scrim, KeyboardNavigationMode.Cycle);
        AnimateTrophyEntrance(content, true);
        if (MotionEnabled)
            scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
        scrim.Focus(); ScheduleAccessibilityAppearance();
    }
}
