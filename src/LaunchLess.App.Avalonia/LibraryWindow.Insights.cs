using Avalonia.Interactivity;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private LibraryInsightsWindow? _insightsDialog;

    private async void ActivityClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var profile = await session.Store.GetProfileAsync(ct);
            var sessions = await session.Store.GetAllProfileSessionsAsync(ct);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var streaks = ProfileAnalyticsService.ComputeStreaks(sessions, today);
            var heatmap = ProfileAnalyticsService.BuildHeatmap(sessions, today);
            var latestReview = ProfileAnalyticsService.BuildYearInReview(sessions);
            var sections = new List<InsightSection>
            {
                new("Overview",
                [
                    new("Play streak", $"Current · {streaks.CurrentStreakLabel}    Best · {streaks.LongestStreakLabel}"),
                    new("Playtime", $"Tracked · {profile.LocalSessionTimeLabel}    From stores · {profile.RemoteProviderTimeLabel}"),
                    new("Library", $"{profile.GamesTotal:N0} games · {profile.InstalledGamesCount:N0} installed · {profile.PlayedGamesCount:N0} played"),
                    new("Achievements", profile.AchievementCountLabel)
                ], heatmap),
                new("Most played", RowsOrEmpty(profile.MostPlayedOverall.Select(game =>
                    new InsightRow(game.Game.Title, $"{game.PlaytimeLabel} · {game.SubtitleLabel}")), "No playtime recorded.")),
                new("Stores", RowsOrEmpty(profile.StoreBreakdown.Select(store =>
                    new InsightRow(store.DisplayName, store.SummaryLabel)), "No stores in this profile."))
            };
            foreach (var year in latestReview.AvailableYears)
            {
                var review = year == latestReview.Year ? latestReview : ProfileAnalyticsService.BuildYearInReview(sessions, year);
                var rows = new List<InsightRow>();
                if (review.HasData)
                {
                    rows.Add(new("Year in review", $"{review.TotalTimeLabel} · {review.SessionCount:N0} sessions · {review.ActiveDaysCount:N0} active days"));
                    rows.AddRange(review.TopGames.Select(game => new InsightRow(game.Title, game.DetailLabel)));
                }
                sections.Add(new(year.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    RowsOrEmpty(rows, "No local sessions this year.")));
            }
            var sessionLabel = profile.SessionsTotal == 1 ? "session" : "sessions";
            await ShowInsightsAsync("Activity", "Profile activity", $"{profile.PlaytimeLabel} played · {profile.SessionsTotal:N0} {sessionLabel}", sections);
        });
    }

    private async void AchievementsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _gamesView.SelectedItem is not LibraryEntry { Game: { } game }) return;
        await RunLibraryOperationAsync(async () =>
        {
            var sections = new List<InsightSection>();
            foreach (var copy in game.SourceCopies.Where(copy => !copy.IsRetired && copy.Id > 0))
            {
                var view = await session.Store.GetAchievementViewAsync(copy.Id, _closing.Token);
                if (view.Achievements.Count == 0) continue;
                var rows = view.Achievements.OrderByDescending(achievement => achievement.IsUnlocked)
                    .ThenBy(achievement => achievement.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(achievement => new InsightRow(achievement.Name, string.Join(" · ", new[]
                    {
                        achievement.StateLabel, achievement.UnlockedAtLabel, achievement.MetadataLabel, achievement.Description
                    }.Where(text => !string.IsNullOrWhiteSpace(text)))))
                    .ToArray();
                var unlocked = view.Achievements.Count(achievement => achievement.IsUnlocked);
                sections.Add(new($"{GameCopy.StoreLabel(view.Provider)} · {unlocked:N0}/{rows.Length:N0}", rows));
            }
            if (sections.Count == 0) sections.Add(new("Achievements", [new("No achievements saved for this game.", "")]));
            await ShowInsightsAsync("Achievements", game.Title, "", sections);
        });
    }

    private async Task ShowInsightsAsync(string title, string heading, string summary, IReadOnlyList<InsightSection> sections)
    {
        if (_closed) return;
        var dialog = new LibraryInsightsWindow(title, heading, summary, sections);
        _insightsDialog = dialog;
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally
        {
            _insightsDialog = null;
            if (!_closed) _gamesView.Focus();
        }
    }

    private static IReadOnlyList<InsightRow> RowsOrEmpty(IEnumerable<InsightRow> rows, string empty)
    {
        var available = rows.ToArray();
        return available.Length == 0 ? [new(empty, "")] : available;
    }
}
