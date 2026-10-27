namespace LauncherLess.Desktop.Models;

public sealed record Game(
    long Id,
    string Title,
    string Platform,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string? CoverPath,
    string Tags,
    bool IsFavorite,
    bool IsHidden,
    long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    string Collections)
{
    public string PlaytimeLabel => FormatDuration(PlaytimeSeconds);

    public string LastPlayedLabel => LastPlayedAtUtc is null
        ? "Todavía no has jugado"
        : $"Última partida {LastPlayedAtUtc.Value.ToLocalTime():d MMM yyyy}";

    public string Initials => string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => char.ToUpperInvariant(word[0])));

    public bool IsInstalled => File.Exists(ExecutablePath);

    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds < 60)
        {
            return "0 h";
        }

        var totalMinutes = totalSeconds / 60;
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        return hours == 0 ? $"{minutes} min" : minutes == 0 ? $"{hours} h" : $"{hours} h {minutes} min";
    }
}

public sealed record GameDraft(
    string Title,
    string Platform,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string? CoverPath,
    string Tags,
    string Collection);

public sealed record ActivityBar(string Label, int Sessions, double Height);

public sealed record ProfileData(
    int GamesTotal,
    long PlaytimeSeconds,
    int SessionsTotal,
    int SessionsLastYear,
    IReadOnlyList<Game> RecentlyPlayed,
    IReadOnlyList<Game> MostPlayed,
    IReadOnlyList<ActivityBar> ActivityWeeks)
{
    public string PlaytimeLabel => Game.FormatDuration(PlaytimeSeconds);
}
