using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public sealed record LibraryFilterEvaluationResult(
    IReadOnlyList<Game> FilteredGames,
    IReadOnlyDictionary<string, int> CountsByPresetId,
    int AllVisibleCount);

/// <summary>
/// Single-pass O(N) filter evaluator and pinned-preset counter shared by Desktop and Console.
/// Avoids regex and per-game allocations so 8+ presets over 5,000 games evaluate in a few milliseconds.
/// </summary>
public static class LibraryFilterEngine
{
    public sealed class CompiledFilter
    {
        public LibraryFilterPreset Preset { get; }
        public string SearchNeedle { get; }
        public HashSet<string>? Providers { get; }
        public HashSet<long>? CollectionIds { get; }
        public string[]? Tags { get; }
        public bool TagsMatchAll { get; }
        public HashSet<string>? CompletionStatuses { get; }

        public CompiledFilter(LibraryFilterPreset preset)
        {
            Preset = preset;
            SearchNeedle = string.IsNullOrWhiteSpace(preset.Search) ? "" : preset.Search.Trim().ToLowerInvariant();
            var providers = preset.EffectiveProviders;
            if (providers.Count > 0)
                Providers = new HashSet<string>(providers, StringComparer.OrdinalIgnoreCase);
            var colIds = preset.EffectiveCollectionIds;
            if (colIds.Count > 0)
                CollectionIds = new HashSet<long>(colIds);
            if (preset.Tags is { Count: > 0 })
                Tags = preset.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
            TagsMatchAll = preset.TagsMatchAll;
            if (preset.CompletionStatuses is { Count: > 0 })
                CompletionStatuses = new HashSet<string>(preset.CompletionStatuses.Select(GameCompletionStatus.Normalize), StringComparer.OrdinalIgnoreCase);
        }
    }

    public static CompiledFilter Compile(LibraryFilterPreset preset) => new(preset);

    public static LibraryFilterEvaluationResult EvaluateAll(
        IReadOnlyList<Game> allGames,
        IReadOnlyList<LibraryFilterPreset> presetsToCount,
        LibraryFilterPreset? activePreset,
        IReadOnlyDictionary<long, HashSet<long>>? collectionMembershipsById = null,
        IReadOnlyDictionary<string, string>? controllerPreferences = null,
        bool includePartialControllerSupport = true,
        bool isConsole = false,
        bool consoleCompatibleOnly = false,
        IReadOnlyDictionary<long, int>? hltbMainMinutesByGame = null,
        Func<Game, GameCopy?, bool>? installedOnPlatform = null,
        Func<Game, LinuxPlayabilityFilterMode, bool>? matchesLinuxPlayability = null)
    {
        var compiledCounts = new CompiledFilter[presetsToCount.Count];
        var counts = new int[presetsToCount.Count];
        for (var i = 0; i < presetsToCount.Count; i++)
            compiledCounts[i] = new CompiledFilter(presetsToCount[i]);

        var compiledActive = activePreset is not null ? new CompiledFilter(activePreset) : null;
        var matched = new List<Game>(Math.Min(allGames.Count, 256));
        var allVisibleCount = 0;

        // Precompute whether any filter needs controller evaluation so we skip work when unused.
        var anyNeedsController = (compiledActive is not null && NeedsControllerCheck(compiledActive.Preset, isConsole, consoleCompatibleOnly))
            || compiledCounts.Any(c => NeedsControllerCheck(c.Preset, isConsole, consoleCompatibleOnly));
        var anyNeedsSearch = (compiledActive is not null && compiledActive.SearchNeedle.Length > 0)
            || compiledCounts.Any(c => c.SearchNeedle.Length > 0);

        for (var gIdx = 0; gIdx < allGames.Count; gIdx++)
        {
            var game = allGames[gIdx];
            var isInstalled = installedOnPlatform?.Invoke(game, null) ?? game.IsInstalled;
            var bestSupport = anyNeedsController
                ? ResolveBestSupport(game, controllerPreferences, isConsole)
                : ControllerSupport.Unknown;
            var searchBlob = anyNeedsSearch
                ? BuildSearchBlob(game)
                : null;
            int? hltbMinutes = game.HltbMainMinutes;
            if (hltbMinutes is null && hltbMainMinutesByGame is not null && hltbMainMinutesByGame.TryGetValue(game.Id, out var fromMap))
                hltbMinutes = fromMap;

            if (!game.IsHidden && (!isConsole || !consoleCompatibleOnly || IsControllerEligible(bestSupport, includePartialControllerSupport, verifiedOnly: false)))
                allVisibleCount++;

            if (compiledActive is null)
            {
                if (!game.IsHidden && (!isConsole || !consoleCompatibleOnly || IsControllerEligible(bestSupport, includePartialControllerSupport, verifiedOnly: false)))
                    matched.Add(game);
            }
            else if (Matches(game, compiledActive, isInstalled, bestSupport, searchBlob, hltbMinutes, collectionMembershipsById, includePartialControllerSupport, isConsole, consoleCompatibleOnly, installedOnPlatform, matchesLinuxPlayability))
            {
                matched.Add(game);
            }

            for (var pIdx = 0; pIdx < compiledCounts.Length; pIdx++)
            {
                if (Matches(game, compiledCounts[pIdx], isInstalled, bestSupport, searchBlob, hltbMinutes, collectionMembershipsById, includePartialControllerSupport, isConsole, consoleCompatibleOnly, installedOnPlatform, matchesLinuxPlayability))
                    counts[pIdx]++;
            }
        }

        IReadOnlyList<Game> sorted = activePreset is not null
            ? SortGames(matched, activePreset.Sort, activePreset.SortDescending)
            : matched;

        var countMap = new Dictionary<string, int>(presetsToCount.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < presetsToCount.Count; i++)
            countMap[presetsToCount[i].Id] = counts[i];

        return new LibraryFilterEvaluationResult(sorted, countMap, allVisibleCount);
    }

    public static IReadOnlyList<Game> SortGames(IReadOnlyList<Game> games, string? sort, bool descending)
    {
        if (games.Count <= 1) return games;
        var key = sort?.Trim() ?? "Title";
        // Natural direction: Title ascending; Recent & Playtime descending unless SortDescending overrides.
        return key switch
        {
            "Recent" or "recent" => descending
                ? games.OrderBy(g => g.LastPlayedAtUtc ?? DateTimeOffset.MaxValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray()
                : games.OrderByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            "Playtime" or "playtime" => descending
                ? games.OrderBy(g => g.PlaytimeSeconds).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray()
                : games.OrderByDescending(g => g.PlaytimeSeconds).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            "Hltb" or "hltb" => descending
                ? games.OrderByDescending(g => g.HltbMainMinutes ?? -1).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray()
                : games.OrderBy(g => g.HltbMainMinutes ?? int.MaxValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            _ => SortByTitle(games, descending)
        };
    }

    private static Game[] SortByTitle(IReadOnlyList<Game> games, bool descending)
    {
        // Filtering a library already ordered by title preserves that order, including ties.
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        for (var i = 1; i < games.Count; i++)
        {
            var order = comparer.Compare(games[i - 1].Title, games[i].Title);
            if (descending ? order < 0 : order > 0)
                return descending
                    ? games.OrderByDescending(g => g.Title, comparer).ToArray()
                    : games.OrderBy(g => g.Title, comparer).ToArray();
        }
        return games.ToArray();
    }

    private static bool NeedsControllerCheck(LibraryFilterPreset preset, bool isConsole, bool consoleCompatibleOnly) =>
        preset.ControllerMode != ControllerFilterMode.Any || (isConsole && consoleCompatibleOnly);

    private static bool Matches(
        Game game,
        CompiledFilter compiled,
        bool isInstalled,
        ControllerSupport bestSupport,
        string? searchBlob,
        int? hltbMinutes,
        IReadOnlyDictionary<long, HashSet<long>>? collectionMembershipsById,
        bool includePartialControllerSupport,
        bool isConsole,
        bool consoleCompatibleOnly,
        Func<Game, GameCopy?, bool>? installedOnPlatform,
        Func<Game, LinuxPlayabilityFilterMode, bool>? matchesLinuxPlayability)
    {
        var preset = compiled.Preset;

        // Hidden visibility
        if (preset.Hidden)
        {
            if (!game.IsHidden) return false;
        }
        else if (game.IsHidden)
        {
            return false;
        }

        if (preset.Favorites && !game.IsFavorite) return false;
        if (preset.Installed && !isInstalled) return false;
        if (preset.LinuxPlayability != LinuxPlayabilityFilterMode.Any
            && matchesLinuxPlayability is not null
            && !matchesLinuxPlayability(game, preset.LinuxPlayability))
            return false;

        // Playtime mode
        if (preset.PlaytimeMode == PlaytimeFilterMode.NeverPlayed && (game.PlaytimeSeconds > 0 || game.LastPlayedAtUtc is not null))
            return false;
        if (preset.PlaytimeMode == PlaytimeFilterMode.Played && game.PlaytimeSeconds <= 0 && game.LastPlayedAtUtc is null)
            return false;

        // Completion status
        if (compiled.CompletionStatuses is not null && !compiled.CompletionStatuses.Contains(GameCompletionStatus.Normalize(game.CompletionStatus)))
            return false;

        // Providers
        if (compiled.Providers is not null)
        {
            var matchedProvider = false;
            var copies = game.SourceCopies;
            for (var i = 0; i < copies.Count; i++)
            {
                var copy = copies[i];
                if (copy.IsRetired) continue;
                if (preset.Installed && !(installedOnPlatform?.Invoke(game, copy) ?? copy.IsInstalled)) continue;
                if (compiled.Providers.Contains(copy.Store)) { matchedProvider = true; break; }
            }
            if (!matchedProvider) return false;
        }

        // Collections
        if (compiled.CollectionIds is not null)
        {
            if (collectionMembershipsById is null) return false;
            var inAny = false;
            foreach (var colId in compiled.CollectionIds)
            {
                if (collectionMembershipsById.TryGetValue(colId, out var members) && members.Contains(game.Id))
                {
                    inAny = true;
                    break;
                }
            }
            if (!inAny) return false;
        }

        // Controller mode: on Desktop, ControllerFilterMode.Any NEVER filters out games without controller support!
        var effectiveControllerMode = preset.ControllerMode;
        if (effectiveControllerMode == ControllerFilterMode.Any && isConsole && consoleCompatibleOnly)
            effectiveControllerMode = ControllerFilterMode.CompatibleOnly;
        if (effectiveControllerMode == ControllerFilterMode.CompatibleOnly
            && !IsControllerEligible(bestSupport, includePartialControllerSupport, verifiedOnly: false))
            return false;
        if (effectiveControllerMode == ControllerFilterMode.VerifiedOnly
            && !IsControllerEligible(bestSupport, includePartial: false, verifiedOnly: true))
            return false;

        // Tags
        if (compiled.Tags is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(game.Tags)) return false;
            if (compiled.TagsMatchAll)
            {
                foreach (var tag in compiled.Tags)
                {
                    if (!ContainsTagToken(game.Tags, tag)) return false;
                }
            }
            else
            {
                var matchedTag = false;
                foreach (var tag in compiled.Tags)
                {
                    if (ContainsTagToken(game.Tags, tag)) { matchedTag = true; break; }
                }
                if (!matchedTag) return false;
            }
        }

        // HLTB duration bounds
        if (preset.HltbMinMinutes.HasValue || preset.HltbMaxMinutes.HasValue)
        {
            if (hltbMinutes is null or <= 0)
            {
                if (!preset.IncludeWithoutHltb) return false;
            }
            else
            {
                if (preset.HltbMinMinutes.HasValue && hltbMinutes.Value < preset.HltbMinMinutes.Value) return false;
                if (preset.HltbMaxMinutes.HasValue && hltbMinutes.Value > preset.HltbMaxMinutes.Value) return false;
            }
        }

        // Search
        if (compiled.SearchNeedle.Length > 0 && (searchBlob is null || !searchBlob.Contains(compiled.SearchNeedle, StringComparison.Ordinal)))
            return false;

        return true;
    }

    private static bool ContainsTagToken(string csvTags, string needle)
    {
        var span = csvTags.AsSpan();
        while (!span.IsEmpty)
        {
            var comma = span.IndexOf(',');
            var token = (comma < 0 ? span : span[..comma]).Trim();
            if (token.Equals(needle.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
            if (comma < 0) break;
            span = span[(comma + 1)..];
        }
        return false;
    }

    private static string BuildSearchBlob(Game game) =>
        string.Concat(game.Title, "\n", game.Platform, "\n", game.Tags, "\n", game.Collections).ToLowerInvariant();

    private static ControllerSupport ResolveBestSupport(Game game, IReadOnlyDictionary<string, string>? preferences, bool isConsole)
    {
        if (preferences is null) return ControllerSupport.Unknown;
        var best = ControllerSupport.Unsupported;
        var sawUnknown = false;
        foreach (var copy in game.SourceCopies)
        {
            if (copy.IsRetired) continue;
            var support = VerifiedControllerCatalog.Resolve(copy, preferences);
            if (support == ControllerSupport.Full) return ControllerSupport.Full;
            if (support == ControllerSupport.Partial) best = ControllerSupport.Partial;
            else if (support == ControllerSupport.Unknown) sawUnknown = true;
        }
        if (best == ControllerSupport.Partial) return ControllerSupport.Partial;
        if (sawUnknown && isConsole && game.IsUserAdded) return ControllerSupport.Partial;
        return sawUnknown ? ControllerSupport.Unknown : best;
    }

    private static bool IsControllerEligible(ControllerSupport support, bool includePartial, bool verifiedOnly) =>
        verifiedOnly
            ? support == ControllerSupport.Full
            : (support == ControllerSupport.Full || (includePartial && support == ControllerSupport.Partial));
}
