using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

public static class ActivityTimeline
{
    public static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) GetWindow(ActivityPeriod period, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var count = period == ActivityPeriod.Year ? 52 : period == ActivityPeriod.Fortnight ? 14 : 7;
        var days = period == ActivityPeriod.Year ? 7 : 1;
        var first = FirstDay(period, today, count);
        return (Boundary(first, zone), Boundary(first.AddDays(count * days), zone));
    }

    public static IReadOnlyList<ActivityBar> Build(IEnumerable<ActivitySession> sessions, ActivityPeriod period, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var count = period == ActivityPeriod.Year ? 52 : period == ActivityPeriod.Fortnight ? 14 : 7;
        var days = period == ActivityPeriod.Year ? 7 : 1;
        var first = FirstDay(period, today, count);
        var source = sessions.Where(session => session.Seconds > 0 && session.StartedAt < now).ToArray();
        var bars = new List<ActivityBar>();
        for (var index = 0; index < count; index++)
        {
            var day = first.AddDays(index * days);
            var start = Boundary(day, zone); var end = Boundary(day.AddDays(days), zone);
            var totals = new Dictionary<long, (string Title, double Seconds)>();
            var sessionCount = 0;
            foreach (var session in source)
            {
                var recordedEnd = session.EndedAt ?? session.StartedAt.AddSeconds(session.Seconds);
                if (recordedEnd > now) recordedEnd = now;
                var span = (recordedEnd - session.StartedAt).TotalSeconds;
                if (span <= 0) continue;
                var overlapStart = session.StartedAt > start ? session.StartedAt : start;
                var overlapEnd = recordedEnd < end ? recordedEnd : end;
                var overlap = (overlapEnd - overlapStart).TotalSeconds;
                if (overlap <= 0) continue;
                sessionCount++;
                var previous = totals.GetValueOrDefault(session.GameId);
                totals[session.GameId] = (session.Title, previous.Seconds + session.Seconds * overlap / span);
            }
            var ranked = totals.Select(pair => new ActivityGameTime(pair.Key, pair.Value.Title, (long)Math.Round(pair.Value.Seconds)))
                .OrderByDescending(game => game.Seconds).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            var label = days == 7 ? $"{day:d MMM} – {day.AddDays(6):d MMM yyyy}" : day.ToString("d MMM yyyy");
            bars.Add(new ActivityBar(label, sessionCount, 3) { StartsAt = start, EndsAt = end, DurationSeconds = ranked.Sum(game => game.Seconds), TopGames = ranked.Take(3).ToArray() });
        }
        var max = Math.Max(1, bars.Max(bar => bar.DurationSeconds));
        return bars.Select(bar => bar with { Height = bar.DurationSeconds == 0 ? 3 : Math.Max(9, 52d * bar.DurationSeconds / max) }).ToArray();
    }

    private static DateTime FirstDay(ActivityPeriod period, DateTime today, int count) => period == ActivityPeriod.Year
        ? today.AddDays(-(((int)today.DayOfWeek + 6) % 7) - 7 * 51)
        : today.AddDays(1 - count);

    private static DateTimeOffset Boundary(DateTime day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }
}
