using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public enum SurprisePoolKind
{
    Installed = 0,
    NotPlayed = 1,
    PlanToPlay = 2,
    CurrentFilter = 3,
    All = 4
}

public enum SurpriseDurationBucket
{
    Any = 0,
    Short = 1,       // <= 5 h (<= 300 min)
    Medium = 2,      // 5–15 h (301–900 min)
    Long = 3,        // 15–40 h (901–2400 min)
    Epic = 4,        // > 40 h (> 2400 min)
    CustomMaxMinutes = 5
}

public enum SurpriseDurationMetric
{
    MainStory = 0,
    MainPlusExtra = 1
}

public sealed record SurpriseSelectionCriteria(
    SurprisePoolKind Pool = SurprisePoolKind.Installed,
    SurpriseDurationBucket DurationBucket = SurpriseDurationBucket.Any,
    SurpriseDurationMetric DurationMetric = SurpriseDurationMetric.MainStory,
    bool? IncludeGamesWithoutHltb = null,
    int? CustomMaxMinutes = null,
    long? ExcludeLastPickedGameId = null)
{
    /// <summary>
    /// Defaults to false when a duration filter is active, and true when DurationBucket is Any.
    /// </summary>
    public bool EffectiveIncludeWithoutHltb =>
        IncludeGamesWithoutHltb ?? (DurationBucket == SurpriseDurationBucket.Any);
}

public sealed record SurpriseSelectionResult(
    Game? Winner,
    IReadOnlyList<Game> EligibleCandidates,
    int EligibleCount,
    int ExcludedMissingHltbCount,
    string ExplanationSummary);

/// <summary>
/// Unified explainable Surprise Wheel selection engine shared by Desktop and Console.
/// Guarantees exact parity on NotPlayed definition, HLTB duration buckets, missing-HLTB accounting,
/// and non-repetition of the previous winner when more than 1 candidate exists.
/// </summary>
public static class SurpriseSelectionService
{
    public static bool IsNotPlayed(Game game, IReadOnlyDictionary<long, LocalGameActivity>? localActivity) =>
        game.PlaytimeSeconds <= 0
        && game.LastPlayedAtUtc is null
        && (localActivity is null || !localActivity.ContainsKey(game.Id));

    public static int? GetMetricMinutes(
        Game game,
        HowLongToBeatLibraryIndex? hltbIndex,
        SurpriseDurationMetric metric)
    {
        if (hltbIndex is not null && hltbIndex.TryGet(game.Id, out var hltb))
        {
            return metric == SurpriseDurationMetric.MainPlusExtra
                ? (hltb.MainExtraMinutes is > 0 ? hltb.MainExtraMinutes : hltb.MainStoryMinutes)
                : (hltb.MainStoryMinutes is > 0 ? hltb.MainStoryMinutes : hltb.MainExtraMinutes);
        }
        return game.HltbMainMinutes is > 0 ? game.HltbMainMinutes : null;
    }

    public static (IReadOnlyList<Game> Eligible, int ExcludedMissingHltbCount) EvaluateCandidates(
        IReadOnlyList<Game> sourceGames,
        SurpriseSelectionCriteria criteria,
        HowLongToBeatLibraryIndex? hltbIndex = null,
        IReadOnlyDictionary<long, LocalGameActivity>? localActivity = null)
    {
        var eligible = new List<Game>(Math.Min(sourceGames.Count, 256));
        var seen = new HashSet<long>(sourceGames.Count);
        var excludedMissingHltb = 0;
        var hasDurationFilter = criteria.DurationBucket != SurpriseDurationBucket.Any;
        var includeWithoutHltb = criteria.EffectiveIncludeWithoutHltb;

        for (var i = 0; i < sourceGames.Count; i++)
        {
            var game = sourceGames[i];
            if (game.IsHidden || !seen.Add(game.Id)) continue;

            var matchesPool = criteria.Pool switch
            {
                SurprisePoolKind.Installed => game.IsInstalled,
                SurprisePoolKind.NotPlayed => IsNotPlayed(game, localActivity),
                SurprisePoolKind.PlanToPlay => string.Equals(GameCompletionStatus.Normalize(game.CompletionStatus), GameCompletionStatus.PlanToPlay, StringComparison.Ordinal),
                SurprisePoolKind.CurrentFilter => true,
                _ => true
            };
            if (!matchesPool) continue;

            if (hasDurationFilter)
            {
                var minutes = GetMetricMinutes(game, hltbIndex, criteria.DurationMetric);
                if (minutes is null or <= 0)
                {
                    if (!includeWithoutHltb)
                    {
                        excludedMissingHltb++;
                        continue;
                    }
                }
                else if (!MatchesDurationBucket(minutes.Value, criteria.DurationBucket, criteria.CustomMaxMinutes))
                {
                    continue;
                }
            }

            eligible.Add(game);
        }

        eligible.Sort((a, b) => a.Id.CompareTo(b.Id));
        return (eligible, excludedMissingHltb);
    }

    public static SurpriseSelectionResult Choose(
        IReadOnlyList<Game> sourceGames,
        SurpriseSelectionCriteria criteria,
        HowLongToBeatLibraryIndex? hltbIndex = null,
        IReadOnlyDictionary<long, LocalGameActivity>? localActivity = null,
        Random? random = null)
    {
        var (eligible, excludedMissingHltb) = EvaluateCandidates(sourceGames, criteria, hltbIndex, localActivity);
        if (eligible.Count == 0)
        {
            var emptyReason = BuildExplanation(null, 0, excludedMissingHltb, criteria, hltbIndex);
            return new SurpriseSelectionResult(null, eligible, 0, excludedMissingHltb, emptyReason);
        }

        random ??= Random.Shared;
        Game winner;
        if (eligible.Count > 1 && criteria.ExcludeLastPickedGameId is { } lastId)
        {
            var withoutLast = new List<Game>(eligible.Count - 1);
            for (var i = 0; i < eligible.Count; i++)
            {
                if (eligible[i].Id != lastId) withoutLast.Add(eligible[i]);
            }
            winner = withoutLast.Count > 0 ? withoutLast[random.Next(withoutLast.Count)] : eligible[random.Next(eligible.Count)];
        }
        else
        {
            winner = eligible[random.Next(eligible.Count)];
        }

        var explanation = BuildExplanation(winner, eligible.Count, excludedMissingHltb, criteria, hltbIndex);
        return new SurpriseSelectionResult(winner, eligible, eligible.Count, excludedMissingHltb, explanation);
    }

    public static SurprisePoolKind FromLegacyConsolePool(SurprisePool pool) => pool switch
    {
        SurprisePool.Installed => SurprisePoolKind.Installed,
        SurprisePool.NotPlayed => SurprisePoolKind.NotPlayed,
        _ => SurprisePoolKind.All
    };

    public static SurprisePoolKind FromLegacyDesktopScope(SurpriseGameScope scope) => scope switch
    {
        SurpriseGameScope.Installed => SurprisePoolKind.Installed,
        SurpriseGameScope.NoLocalSession => SurprisePoolKind.NotPlayed,
        _ => SurprisePoolKind.All
    };

    private static bool MatchesDurationBucket(int minutes, SurpriseDurationBucket bucket, int? customMax) => bucket switch
    {
        SurpriseDurationBucket.Short => minutes <= 300,
        SurpriseDurationBucket.Medium => minutes is > 300 and <= 900,
        SurpriseDurationBucket.Long => minutes is > 900 and <= 2400,
        SurpriseDurationBucket.Epic => minutes > 2400,
        SurpriseDurationBucket.CustomMaxMinutes => customMax is > 0 && minutes <= customMax.Value,
        _ => true
    };

    private static string BuildExplanation(
        Game? winner,
        int eligibleCount,
        int excludedMissingHltb,
        SurpriseSelectionCriteria criteria,
        HowLongToBeatLibraryIndex? hltbIndex)
    {
        var parts = new List<string>(5);
        parts.Add(winner is null
            ? LocalizationService.TranslateKey("SurpriseExplainNoCandidates")
            : LocalizationService.FormatKey("SurpriseExplainPoolCount", eligibleCount));

        parts.Add(PoolLabel(criteria.Pool));

        if (criteria.DurationBucket != SurpriseDurationBucket.Any)
        {
            var metricLabel = criteria.DurationMetric == SurpriseDurationMetric.MainPlusExtra
                ? LocalizationService.TranslateKey("SurpriseMetricMainExtra")
                : LocalizationService.TranslateKey("SurpriseMetricMain");
            var bucketLabel = DurationBucketLabel(criteria.DurationBucket, criteria.CustomMaxMinutes);
            var winnerMinutes = winner is not null ? GetMetricMinutes(winner, hltbIndex, criteria.DurationMetric) : null;
            parts.Add(winnerMinutes is > 0
                ? $"{metricLabel} {bucketLabel} (HLTB: ~{GameHowLongToBeat.FormatMinutes(winnerMinutes)})"
                : $"{metricLabel} {bucketLabel}");
        }
        else if (winner is not null && GetMetricMinutes(winner, hltbIndex, criteria.DurationMetric) is > 0 and var mins)
        {
            parts.Add($"HLTB: ~{GameHowLongToBeat.FormatMinutes(mins)}");
        }

        if (excludedMissingHltb > 0)
            parts.Add(LocalizationService.FormatKey("SurpriseExplainExcludedNoHltb", excludedMissingHltb));

        return string.Join(" · ", parts);
    }

    public static string PoolLabel(SurprisePoolKind pool) => LocalizationService.TranslateKey(pool switch
    {
        SurprisePoolKind.Installed => "SurprisePoolKindInstalled",
        SurprisePoolKind.NotPlayed => "SurprisePoolKindNotPlayed",
        SurprisePoolKind.PlanToPlay => "SurprisePoolKindPlanToPlay",
        SurprisePoolKind.CurrentFilter => "SurprisePoolKindCurrentFilter",
        _ => "SurprisePoolKindAll"
    });

    public static string DurationBucketLabel(SurpriseDurationBucket bucket, int? customMaxMinutes = null) => bucket switch
    {
        SurpriseDurationBucket.Short => LocalizationService.TranslateKey("SurpriseDurationShort"),
        SurpriseDurationBucket.Medium => LocalizationService.TranslateKey("SurpriseDurationMedium"),
        SurpriseDurationBucket.Long => LocalizationService.TranslateKey("SurpriseDurationLong"),
        SurpriseDurationBucket.Epic => LocalizationService.TranslateKey("SurpriseDurationEpic"),
        SurpriseDurationBucket.CustomMaxMinutes when customMaxMinutes is > 0 =>
            LocalizationService.FormatKey("SurpriseDurationCustomMax", Math.Round(customMaxMinutes.Value / 60d, 1)),
        _ => LocalizationService.TranslateKey("SurpriseDurationAny")
    };
}
