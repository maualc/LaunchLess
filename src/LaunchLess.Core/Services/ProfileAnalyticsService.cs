using System.Globalization;
using System.Text;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public sealed record ProfileSessionRecord(
    long GameId,
    string GameTitle,
    string Provider,
    string Tags,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    long DurationSeconds);

public sealed record ProfileStreakSummary(
    int CurrentStreakDays,
    int LongestStreakDays,
    DateOnly? LongestStreakStart,
    DateOnly? LongestStreakEnd,
    int TotalActiveDays,
    long AverageActiveDaySeconds,
    string BusiestWeekdayLabel)
{
    public static ProfileStreakSummary Empty { get; } = new(0, 0, null, null, 0, 0, "—");

    public string CurrentStreakLabel => LocalizationService.FormatKey(
        CurrentStreakDays == 1 ? "ProfileStreakOneDay" : "ProfileStreakDaysLong", CurrentStreakDays);

    public string LongestStreakLabel => LocalizationService.FormatKey(
        LongestStreakDays == 1 ? "ProfileStreakOneDay" : "ProfileStreakDaysLong", LongestStreakDays);

    public string AverageActiveDayLabel => AverageActiveDaySeconds > 0 ? Game.FormatDuration(AverageActiveDaySeconds) : "0m";
}

public sealed record HeatmapDayGame(string Title, long DurationSeconds);

public sealed record HeatmapDayCell(
    DateOnly Date,
    long DurationSeconds,
    int SessionCount,
    int Level,
    string TopGameTitle,
    bool IsFuture,
    IReadOnlyList<HeatmapDayGame>? Games = null)
{
    public string? TooltipText
    {
        get
        {
            if (IsFuture) return null;
            var uiCulture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
            var rawDate = Date.ToString("dddd, d MMM yyyy", uiCulture);
            var dateStr = string.IsNullOrEmpty(rawDate) ? rawDate : char.ToUpper(rawDate[0], uiCulture) + rawDate[1..];
            if (DurationSeconds <= 0)
                return $"{dateStr}\n{LocalizationService.TranslateKey("ProfileHeatmapNoSessionsShort")}";

            var sb = new StringBuilder();
            sb.AppendLine(dateStr);
            var duration = Game.FormatDuration(DurationSeconds);
            sb.Append(LocalizationService.FormatKey("ProfileHeatmapDayPlayedShort", duration, SessionCount));
            if (Games is { Count: > 0 })
            {
                foreach (var g in Games.Take(8))
                    sb.Append($"\n• {g.Title} — {Game.FormatDuration(g.DurationSeconds)}");
                if (Games.Count > 8)
                    sb.Append($"\n+{Games.Count - 8}");
            }
            else if (!string.IsNullOrWhiteSpace(TopGameTitle))
            {
                sb.Append($"\n• {TopGameTitle} — {duration}");
            }
            return sb.ToString();
        }
    }
}

public sealed record HeatmapWeekColumn(IReadOnlyList<HeatmapDayCell> Days, string MonthHeader);

public sealed record ProfileHeatmapData(
    IReadOnlyList<HeatmapWeekColumn> Weeks,
    int ActiveDaysInWindow,
    long TotalSecondsInWindow)
{
    public static ProfileHeatmapData Empty { get; } = new([], 0, 0);

    public string SummaryLabel => ActiveDaysInWindow == 0
        ? LocalizationService.TranslateKey("ProfileHeatmapEmptySummary")
        : LocalizationService.FormatKey("ProfileHeatmapSummary", ActiveDaysInWindow, Game.FormatDuration(TotalSecondsInWindow));
}

public sealed record YearInReviewTopGame(
    int Rank,
    long GameId,
    string Title,
    long DurationSeconds,
    int SessionCount,
    double SharePercent,
    double BarRatio)
{
    public string RankLabel => $"#{Rank}";
    public string DurationLabel => Game.FormatDuration(DurationSeconds);
    public string ShareLabel => $"{Math.Round(SharePercent):0}%";
    public string DetailLabel => $"{DurationLabel} · {LocalizationService.FormatKey("ActivityTrackedSessions", SessionCount)}";
}

public sealed record YearInReviewSummary(
    int Year,
    IReadOnlyList<int> AvailableYears,
    long TotalSeconds,
    int SessionCount,
    int DistinctGamesCount,
    int ActiveDaysCount,
    long LongestSessionSeconds,
    string LongestSessionGameTitle,
    string FavoriteStoreLabel,
    string FavoriteTagLabel,
    string PeakMonthLabel,
    long PeakMonthSeconds,
    IReadOnlyList<YearInReviewTopGame> TopGames)
{
    public bool HasData => TotalSeconds > 0 && SessionCount > 0;
    public string TotalTimeLabel => TotalSeconds > 0 ? Game.FormatDuration(TotalSeconds) : "0h";
    public string LongestSessionLabel => LongestSessionSeconds > 0
        ? $"{Game.FormatDuration(LongestSessionSeconds)} ({LongestSessionGameTitle})"
        : "—";
    public string PeakMonthSummary => PeakMonthSeconds > 0
        ? $"{PeakMonthLabel} · {Game.FormatDuration(PeakMonthSeconds)}"
        : "—";

    public string FormatShareableSummary(string profileName)
    {
        var sb = new StringBuilder();
        sb.AppendLine(LocalizationService.FormatKey("YearInReviewShareHeader", profileName, Year));
        sb.AppendLine($"• {LocalizationService.TranslateKey("YearInReviewTotalTime")}: {TotalTimeLabel} ({SessionCount:N0} {LocalizationService.TranslateKey("YearInReviewSessionsUnit")})");
        sb.AppendLine($"• {LocalizationService.TranslateKey("YearInReviewDistinctGames")}: {DistinctGamesCount:N0} · {LocalizationService.TranslateKey("YearInReviewActiveDays")}: {ActiveDaysCount:N0}");
        if (!string.IsNullOrWhiteSpace(FavoriteStoreLabel) && FavoriteStoreLabel != "—")
            sb.AppendLine($"• {LocalizationService.TranslateKey("YearInReviewFavoriteStore")}: {FavoriteStoreLabel}");
        if (!string.IsNullOrWhiteSpace(PeakMonthLabel) && PeakMonthSeconds > 0)
            sb.AppendLine($"• {LocalizationService.TranslateKey("YearInReviewPeakMonth")}: {PeakMonthSummary}");
        if (TopGames.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(LocalizationService.TranslateKey("YearInReviewTopGamesTitle") + ":");
            foreach (var g in TopGames)
                sb.AppendLine($"  {g.RankLabel} {g.Title} — {g.DurationLabel} ({g.ShareLabel})");
        }
        return sb.ToString().TrimEnd();
    }
}

public static class ProfileAnalyticsService
{
    public static ProfileStreakSummary ComputeStreaks(
        IEnumerable<ProfileSessionRecord> sessions,
        DateOnly todayLocal,
        TimeZoneInfo? zone = null)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var dailySeconds = AggregateByLocalDay(sessions, tz);
        if (dailySeconds.Count == 0) return ProfileStreakSummary.Empty;

        var activeDays = dailySeconds.Keys.OrderBy(d => d).ToArray();
        var activeSet = dailySeconds.Keys.ToHashSet();

        // Current streak: counts backwards from today if played today, else from yesterday.
        var cursor = activeSet.Contains(todayLocal)
            ? todayLocal
            : activeSet.Contains(todayLocal.AddDays(-1))
                ? todayLocal.AddDays(-1)
                : default;

        var currentStreak = 0;
        if (cursor != default)
        {
            while (activeSet.Contains(cursor))
            {
                currentStreak++;
                cursor = cursor.AddDays(-1);
            }
        }

        // Longest historical streak
        var longestStreak = 0;
        DateOnly? longestStart = null;
        DateOnly? longestEnd = null;
        var runLength = 0;
        DateOnly runStart = default;

        for (var i = 0; i < activeDays.Length; i++)
        {
            var day = activeDays[i];
            if (i == 0 || day != activeDays[i - 1].AddDays(1))
            {
                runStart = day;
                runLength = 1;
            }
            else
            {
                runLength++;
            }

            if (runLength > longestStreak)
            {
                longestStreak = runLength;
                longestStart = runStart;
                longestEnd = day;
            }
        }

        // Busiest day of week
        var byWeekday = new long[7];
        long totalSeconds = 0;
        foreach (var (day, entry) in dailySeconds)
        {
            byWeekday[(int)day.DayOfWeek] += entry.Seconds;
            totalSeconds += entry.Seconds;
        }
        var bestDayIndex = 0;
        for (var i = 1; i < 7; i++)
            if (byWeekday[i] > byWeekday[bestDayIndex]) bestDayIndex = i;

        var uiCulture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
        var weekdayName = uiCulture.DateTimeFormat.GetDayName((DayOfWeek)bestDayIndex);
        if (!string.IsNullOrEmpty(weekdayName))
            weekdayName = char.ToUpper(weekdayName[0], uiCulture) + weekdayName[1..];

        var avgSeconds = activeDays.Length > 0 ? totalSeconds / activeDays.Length : 0;
        return new ProfileStreakSummary(
            currentStreak,
            longestStreak,
            longestStart,
            longestEnd,
            activeDays.Length,
            avgSeconds,
            weekdayName);
    }

    public static ProfileHeatmapData BuildHeatmap(
        IEnumerable<ProfileSessionRecord> sessions,
        DateOnly todayLocal,
        TimeZoneInfo? zone = null,
        int weekCount = 52)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var weeks = Math.Clamp(weekCount, 12, 53);
        var daily = AggregateByLocalDay(sessions, tz);

        // Align end of grid to the Sunday of todayLocal's week (Monday = 0 .. Sunday = 6)
        var todayDow = ((int)todayLocal.DayOfWeek + 6) % 7;
        var weekStartOfToday = todayLocal.AddDays(-todayDow);
        var firstDay = weekStartOfToday.AddDays(-7 * (weeks - 1));

        // Determine thresholds from non-zero days inside window
        var windowSeconds = new List<long>();
        var totalWindowSeconds = 0L;
        var activeDays = 0;
        for (var d = firstDay; d <= todayLocal; d = d.AddDays(1))
        {
            if (daily.TryGetValue(d, out var info) && info.Seconds > 0)
            {
                windowSeconds.Add(info.Seconds);
                totalWindowSeconds += info.Seconds;
                activeDays++;
            }
        }

        var maxSec = windowSeconds.Count > 0 ? windowSeconds.Max() : 0L;
        var uiCulture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
        var columns = new List<HeatmapWeekColumn>(weeks);
        var lastMonthShown = -1;

        for (var w = 0; w < weeks; w++)
        {
            var colStart = firstDay.AddDays(w * 7);
            var monthHeader = "";
            if (colStart.Month != lastMonthShown)
            {
                monthHeader = colStart.ToString("MMM", uiCulture);
                lastMonthShown = colStart.Month;
            }

            var cells = new List<HeatmapDayCell>(7);
            for (var dow = 0; dow < 7; dow++)
            {
                var date = colStart.AddDays(dow);
                if (date > todayLocal)
                {
                    cells.Add(new HeatmapDayCell(date, 0, 0, 0, "", IsFuture: true));
                    continue;
                }
                if (daily.TryGetValue(date, out var info) && info.Seconds > 0)
                {
                    var level = ComputeIntensityLevel(info.Seconds, maxSec);
                    cells.Add(new HeatmapDayCell(date, info.Seconds, info.Sessions, level, info.TopGame, IsFuture: false, info.Games));
                }
                else
                {
                    cells.Add(new HeatmapDayCell(date, 0, 0, 0, "", IsFuture: false));
                }
            }
            columns.Add(new HeatmapWeekColumn(cells, monthHeader));
        }

        return new ProfileHeatmapData(columns, activeDays, totalWindowSeconds);
    }

    public static YearInReviewSummary BuildYearInReview(
        IEnumerable<ProfileSessionRecord> sessions,
        int? requestedYear = null,
        TimeZoneInfo? zone = null)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var all = sessions.Where(s => s.DurationSeconds > 0).ToArray();

        var yearsSet = new SortedSet<int> { TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).Year };
        foreach (var s in all)
            yearsSet.Add(TimeZoneInfo.ConvertTime(s.StartedAtUtc, tz).Year);

        var availableYears = yearsSet.Reverse().ToArray();
        var year = requestedYear is { } ry && yearsSet.Contains(ry) ? ry : availableYears[0];

        var inYear = all.Where(s => TimeZoneInfo.ConvertTime(s.StartedAtUtc, tz).Year == year).ToArray();
        if (inYear.Length == 0)
        {
            return new YearInReviewSummary(year, availableYears, 0, 0, 0, 0, 0, "", "—", "—", "—", 0, []);
        }

        long totalSeconds = 0;
        var activeDays = new HashSet<DateOnly>();
        var byGame = new Dictionary<long, (string Title, long Seconds, int Sessions)>();
        var byStore = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var byTag = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var byMonth = new long[12];
        long longestSessionSec = 0;
        var longestSessionTitle = "";

        foreach (var s in inYear)
        {
            var localStart = TimeZoneInfo.ConvertTime(s.StartedAtUtc, tz);
            totalSeconds += s.DurationSeconds;
            activeDays.Add(DateOnly.FromDateTime(localStart.Date));
            byMonth[localStart.Month - 1] += s.DurationSeconds;

            if (s.DurationSeconds > longestSessionSec)
            {
                longestSessionSec = s.DurationSeconds;
                longestSessionTitle = s.GameTitle;
            }

            if (byGame.TryGetValue(s.GameId, out var prev))
                byGame[s.GameId] = (prev.Title, prev.Seconds + s.DurationSeconds, prev.Sessions + 1);
            else
                byGame[s.GameId] = (s.GameTitle, s.DurationSeconds, 1);

            var store = string.IsNullOrWhiteSpace(s.Provider) ? "Local" : GameCopy.StoreLabel(s.Provider);
            byStore[store] = byStore.GetValueOrDefault(store) + s.DurationSeconds;

            if (!string.IsNullOrWhiteSpace(s.Tags))
            {
                foreach (var rawTag in s.Tags.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (rawTag.Length > 0)
                        byTag[rawTag] = byTag.GetValueOrDefault(rawTag) + s.DurationSeconds;
                }
            }
        }

        var favoriteStore = byStore.Count > 0
            ? byStore.OrderByDescending(p => p.Value).First().Key
            : "—";
        var favoriteTag = byTag.Count > 0
            ? byTag.OrderByDescending(p => p.Value).First().Key
            : "—";

        var peakMonthIdx = 0;
        for (var m = 1; m < 12; m++)
            if (byMonth[m] > byMonth[peakMonthIdx]) peakMonthIdx = m;

        var uiCulture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
        var peakMonthName = uiCulture.DateTimeFormat.GetMonthName(peakMonthIdx + 1);
        if (!string.IsNullOrEmpty(peakMonthName))
            peakMonthName = char.ToUpper(peakMonthName[0], uiCulture) + peakMonthName[1..];

        var rankedGames = byGame
            .OrderByDescending(p => p.Value.Seconds)
            .ThenBy(p => p.Value.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(5)
            .ToArray();
        var topMax = rankedGames.Length > 0 ? Math.Max(1L, rankedGames[0].Value.Seconds) : 1L;
        var topList = rankedGames.Select((entry, index) => new YearInReviewTopGame(
            index + 1,
            entry.Key,
            entry.Value.Title,
            entry.Value.Seconds,
            entry.Value.Sessions,
            totalSeconds > 0 ? entry.Value.Seconds * 100.0 / totalSeconds : 0,
            Math.Clamp((double)entry.Value.Seconds / topMax, 0.05, 1.0))).ToArray();

        return new YearInReviewSummary(
            year,
            availableYears,
            totalSeconds,
            inYear.Length,
            byGame.Count,
            activeDays.Count,
            longestSessionSec,
            longestSessionTitle,
            favoriteStore,
            favoriteTag,
            peakMonthName,
            byMonth[peakMonthIdx],
            topList);
    }

    private static int ComputeIntensityLevel(long seconds, long maxSeconds)
    {
        if (seconds <= 0) return 0;
        if (maxSeconds <= 0) return 1;
        var ratio = (double)seconds / maxSeconds;
        if (ratio >= 0.75) return 4;
        if (ratio >= 0.45) return 3;
        if (ratio >= 0.20) return 2;
        return 1;
    }

    private static Dictionary<DateOnly, (long Seconds, int Sessions, string TopGame, IReadOnlyList<HeatmapDayGame> Games)> AggregateByLocalDay(
        IEnumerable<ProfileSessionRecord> sessions,
        TimeZoneInfo tz)
    {
        var byDayGames = new Dictionary<DateOnly, (long Total, int Sessions, Dictionary<string, long> PerGame)>();
        foreach (var s in sessions)
        {
            if (s.DurationSeconds <= 0) continue;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.StartedAtUtc, tz).Date);
            if (!byDayGames.TryGetValue(day, out var bucket))
            {
                bucket = (0, 0, new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase));
            }
            bucket.Total += s.DurationSeconds;
            bucket.Sessions++;
            if (!string.IsNullOrWhiteSpace(s.GameTitle))
                bucket.PerGame[s.GameTitle] = bucket.PerGame.GetValueOrDefault(s.GameTitle) + s.DurationSeconds;
            byDayGames[day] = bucket;
        }

        var result = new Dictionary<DateOnly, (long Seconds, int Sessions, string TopGame, IReadOnlyList<HeatmapDayGame> Games)>(byDayGames.Count);
        foreach (var (day, bucket) in byDayGames)
        {
            var games = bucket.PerGame
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new HeatmapDayGame(p.Key, p.Value))
                .ToArray();
            var topGame = games.Length > 0 ? games[0].Title : "";
            result[day] = (bucket.Total, bucket.Sessions, topGame, games);
        }
        return result;
    }
}
