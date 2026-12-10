using LaunchLess.Desktop.Services;
using System.Globalization;

namespace LaunchLess.Desktop.Models;

public sealed record LocalGameActivity(
    long GameId,
    int SessionCount,
    long TrackedSeconds,
    DateTimeOffset? LastPlayedAtUtc);

public sealed record ActivityGameSummary(
    Game Game,
    int SessionCount,
    long TrackedSeconds,
    DateTimeOffset? LastPlayedAtUtc)
{
    public long Id => Game.Id;
    public string Title => Game.Title;
    public string TrackedTimeLabel => Game.FormatDuration(TrackedSeconds);
    public string LastPlayedLabel => LastPlayedAtUtc is { } played
        ? LocalizationService.FormatKey("ActivityLastSession", played.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture))
        : LocalizationService.TranslateKey("ActivityNoLocalSessions");
    public string SessionCountLabel => LocalizationService.FormatKey("ActivityTrackedSessions", SessionCount);
}

public enum SurpriseGameScope
{
    Installed,
    NoLocalSession,
    Library
}

public sealed record SimilarGameRecommendation(
    Game Game,
    string Reason,
    int Score,
    IReadOnlyList<string>? MatchedGenres = null)
{
    public IReadOnlyList<string> DisplayGenres => MatchedGenres ?? [];
    public bool HasMatchedGenres => DisplayGenres.Count > 0;
    public IReadOnlyList<string> StoreIcons
    {
        get
        {
            var active = Game.SourceCopies.Where(copy => !copy.IsRetired).ToArray();
            var copies = active.Length > 0 ? active : Game.SourceCopies;
            return copies
                .Select(copy => copy.Store)
                .Where(store => Services.Storefronts.StoreLogoAssets.AssetFor(store) is not null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }
    public bool HasStoreIcons => StoreIcons.Count > 0;
}
