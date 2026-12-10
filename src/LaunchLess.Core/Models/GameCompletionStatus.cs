using LaunchLess.Desktop.Services;
using System.Globalization;

namespace LaunchLess.Desktop.Models;

public static class GameCompletionStatus
{
    public const string None = "None";
    public const string PlanToPlay = "PlanToPlay";
    public const string Playing = "Playing";
    public const string OnHold = "OnHold";
    public const string Beaten = "Beaten";
    public const string Completed = "Completed";
    public const string Abandoned = "Abandoned";

    public static IReadOnlyList<string> AllIds { get; } =
    [
        None, PlanToPlay, Playing, OnHold, Beaten, Completed, Abandoned
    ];

    public static string Normalize(string? status) => status?.Trim() switch
    {
        PlanToPlay => PlanToPlay,
        Playing => Playing,
        OnHold => OnHold,
        Beaten => Beaten,
        Completed => Completed,
        Abandoned => Abandoned,
        _ => None
    };

    public static bool IsValid(string? status) => status?.Trim() is
        None or PlanToPlay or Playing or OnHold or Beaten or Completed or Abandoned;

    public static string ResourceKey(string? status) => Normalize(status) switch
    {
        PlanToPlay => "CompletionStatusPlanToPlay",
        Playing => "CompletionStatusPlaying",
        OnHold => "CompletionStatusOnHold",
        Beaten => "CompletionStatusBeaten",
        Completed => "CompletionStatusCompleted",
        Abandoned => "CompletionStatusAbandoned",
        _ => "CompletionStatusNone"
    };

    public static string TranslateLabel(string? status) =>
        LocalizationService.TranslateKey(ResourceKey(status));
}

public sealed record GameNote(
    long GameId,
    string Content,
    DateTimeOffset? UpdatedAtUtc)
{
    public const int MaximumLength = 64 * 1024;
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
}

public sealed record GameHowLongToBeat(
    long GameId,
    string? HltbGameId,
    string MatchedTitle,
    int? MainStoryMinutes,
    int? MainExtraMinutes,
    int? CompletionistMinutes,
    DateTimeOffset ObservedAtUtc)
{
    public DateTimeOffset? NotFoundObservedAtUtc { get; init; }
    public bool HasAnyEstimate => MainStoryMinutes is > 0 || MainExtraMinutes is > 0 || CompletionistMinutes is > 0;
    public bool IsNegativeCacheEntry => !HasAnyEstimate && NotFoundObservedAtUtc.HasValue;

    public string MainStoryLabel => FormatMinutes(MainStoryMinutes);
    public string MainExtraLabel => FormatMinutes(MainExtraMinutes);
    public string CompletionistLabel => FormatMinutes(CompletionistMinutes);

    public string CompactSummary
    {
        get
        {
            var parts = new List<string>(3);
            if (MainStoryMinutes is > 0) parts.Add($"{LocalizationService.TranslateKey("HltbMainShort")} {FormatMinutes(MainStoryMinutes)}");
            if (MainExtraMinutes is > 0) parts.Add($"{LocalizationService.TranslateKey("HltbMainExtraShort")} {FormatMinutes(MainExtraMinutes)}");
            if (CompletionistMinutes is > 0) parts.Add($"{LocalizationService.TranslateKey("HltbCompletionistShort")} {FormatMinutes(CompletionistMinutes)}");
            return parts.Count > 0 ? string.Join(" · ", parts) : LocalizationService.TranslateKey("HltbNoData");
        }
    }

    public static string FormatMinutes(int? minutes)
    {
        if (minutes is not > 0) return "—";
        var hours = minutes.Value / 60d;
        var unit = LocalizationService.Translate("h");
        if (hours < 1d) return $"{minutes.Value} {LocalizationService.Translate("min")}";
        var roundedHalf = Math.Round(hours * 2d, MidpointRounding.AwayFromZero) / 2d;
        return roundedHalf % 1d == 0
            ? $"{roundedHalf.ToString("0", CultureInfo.CurrentCulture)} {unit}"
            : $"{roundedHalf.ToString("0.#", CultureInfo.CurrentCulture)} {unit}";
    }
}
