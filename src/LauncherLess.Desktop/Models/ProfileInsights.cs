using LauncherLess.Desktop.Services;
using System.Globalization;

namespace LauncherLess.Desktop.Models;

public sealed record ProfilePlaytimeGame(
    int Rank,
    Game Game,
    long TotalPlaytimeSeconds,
    long LocalPlaytimeSeconds,
    long StorePlaytimeSeconds,
    int LocalSessionCount,
    double BarRatio)
{
    public long Id => Game.Id;
    public string RankLabel => $"#{Rank}";
    public string PlaytimeLabel => Game.FormatDuration(TotalPlaytimeSeconds);
    public string SubtitleLabel
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(Game.SourcesLabel)) parts.Add(Game.SourcesLabel);
            if (LocalSessionCount > 0) parts.Add(LocalizationService.FormatKey("ActivityTrackedSessions", LocalSessionCount));
            else if (Game.LastPlayedAtUtc is { } last)
                parts.Add(LocalizationService.Format("Última partida {0}", last.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)));
            return string.Join(" · ", parts);
        }
    }
}

public sealed record ProfileAchievementGameSummary(
    Game Game,
    string Provider,
    int UnlockedCount,
    int TotalCount,
    DateTimeOffset? LastUnlockedAtUtc)
{
    public long GameId => Game.Id;
    public double CompletionRatio => TotalCount > 0 ? Math.Clamp((double)UnlockedCount / TotalCount, 0d, 1d) : 0d;
    public int CompletionPercent => (int)Math.Round(CompletionRatio * 100d);
    public bool IsCompleted => TotalCount > 0 && UnlockedCount >= TotalCount;
    public string ProviderLabel => GameCopy.StoreLabel(Provider);
    public string CountLabel => $"{UnlockedCount:N0} / {TotalCount:N0}";
    public string PercentLabel => $"{CompletionPercent}%";
    public string DetailLabel => $"{ProviderLabel} · {CountLabel}";
}

public sealed record ProfileStoreBreakdown(
    string Store,
    int GameCount,
    long PlaytimeSeconds,
    int InstalledCount,
    double ShareRatio,
    double LibrarySharePercent)
{
    public string DisplayName => GameCopy.StoreLabel(Store);
    public string GameCountLabel => LocalizationService.FormatKey("ProfileStoreGamesCount", GameCount);
    public string PlaytimeLabel => PlaytimeSeconds > 0 ? Game.FormatDuration(PlaytimeSeconds) : "";
    public string SummaryLabel
    {
        get
        {
            var parts = new List<string>(3) { GameCountLabel };
            if (InstalledCount > 0) parts.Add(LocalizationService.FormatKey("ProfileStoreInstalledCount", InstalledCount));
            if (PlaytimeSeconds > 0) parts.Add(Game.FormatDuration(PlaytimeSeconds));
            return string.Join(" · ", parts);
        }
    }
    public string PercentLabel => $"{Math.Round(LibrarySharePercent):0}%";
}

public sealed record ProfileTagStat(
    string Name,
    int GameCount,
    double ShareRatio)
{
    public string CountLabel => GameCount.ToString("N0", CultureInfo.CurrentCulture);
}
