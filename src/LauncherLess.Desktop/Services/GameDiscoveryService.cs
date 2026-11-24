using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed class GameDiscoveryService(LibraryStore store)
{
    public async Task<IReadOnlyList<SimilarGameRecommendation>> GetSimilarGamesAsync(
        long selectedGameId,
        IEnumerable<Game> libraryGames,
        CancellationToken cancellationToken = default)
    {
        var games = libraryGames.Where(game => !game.IsHidden).DistinctBy(game => game.Id).ToArray();
        if (!games.Any(game => game.Id == selectedGameId)) return [];
        var selectedMetadata = await Task.Run(() => store.GetMetadataSnapshotAsync(selectedGameId, cancellationToken), cancellationToken);
        if (ReadList(selectedMetadata.GetValue(GameMetadataField.Genres)).Count == 0
            && ReadList(selectedMetadata.GetValue(GameMetadataField.Developers)).Count == 0) return [];
        var metadata = new Dictionary<long, GameMetadataSnapshot>();
        metadata[selectedGameId] = selectedMetadata;
        foreach (var batch in games.Select(game => game.Id).Where(id => id != selectedGameId).Chunk(400))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshots = await Task.Run(() => store.GetMetadataSnapshotsAsync(batch, cancellationToken), cancellationToken);
            foreach (var (id, snapshot) in snapshots) metadata[id] = snapshot;
        }

        var selectedGenres = ReadList(selectedMetadata.GetValue(GameMetadataField.Genres));
        var selectedDevelopers = ReadList(selectedMetadata.GetValue(GameMetadataField.Developers));
        if (selectedGenres.Count == 0 && selectedDevelopers.Count == 0) return [];

        return games.Where(game => game.Id != selectedGameId && metadata.ContainsKey(game.Id))
            .Select(game => CreateRecommendation(game, metadata[game.Id], selectedGenres, selectedDevelopers))
            .Where(recommendation => recommendation is not null)
            .Cast<SimilarGameRecommendation>()
            .OrderByDescending(recommendation => recommendation.Score)
            .ThenBy(recommendation => recommendation.Game.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(8)
            .ToArray();
    }

    public static Game? ChooseSurprise(
        IEnumerable<Game> candidates,
        SurpriseGameScope scope,
        IReadOnlyDictionary<long, LocalGameActivity> localActivity,
        Random? random = null)
    {
        var eligible = candidates.Where(game => !game.IsHidden)
            .DistinctBy(game => game.Id)
            .Where(game => scope switch
            {
                SurpriseGameScope.Installed => game.IsInstalled,
                SurpriseGameScope.NoLocalSession => !localActivity.ContainsKey(game.Id),
                _ => true
            })
            .OrderBy(game => game.Id)
            .ToArray();
        if (eligible.Length == 0) return null;
        random ??= Random.Shared;
        return eligible[random.Next(eligible.Length)];
    }

    public static IReadOnlyList<SimilarGameRecommendation> Recommend(
        Game selected,
        IEnumerable<Game> candidates,
        IReadOnlyDictionary<long, GameMetadataSnapshot> metadata)
    {
        if (!metadata.TryGetValue(selected.Id, out var selectedMetadata)) return [];
        var genres = ReadList(selectedMetadata.GetValue(GameMetadataField.Genres));
        var developers = ReadList(selectedMetadata.GetValue(GameMetadataField.Developers));
        if (genres.Count == 0 && developers.Count == 0) return [];

        return candidates.Where(game => game.Id != selected.Id && !game.IsHidden)
            .DistinctBy(game => game.Id)
            .Where(game => metadata.ContainsKey(game.Id))
            .Select(game => CreateRecommendation(game, metadata[game.Id], genres, developers))
            .Where(item => item is not null)
            .Cast<SimilarGameRecommendation>()
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Game.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static SimilarGameRecommendation? CreateRecommendation(
        Game game,
        GameMetadataSnapshot metadata,
        IReadOnlyDictionary<string, string> selectedGenres,
        IReadOnlyDictionary<string, string> selectedDevelopers)
    {
        var candidateGenres = ReadList(metadata.GetValue(GameMetadataField.Genres));
        var candidateDevelopers = ReadList(metadata.GetValue(GameMetadataField.Developers));
        var genres = selectedGenres.Keys.Intersect(candidateGenres.Keys, StringComparer.Ordinal)
            .Select(key => selectedGenres[key]).ToArray();
        var developers = selectedDevelopers.Keys.Intersect(candidateDevelopers.Keys, StringComparer.Ordinal)
            .Select(key => selectedDevelopers[key]).ToArray();
        if (genres.Length == 0 && developers.Length == 0) return null;

        var reasons = new List<string>();
        if (genres.Length > 0)
            reasons.Add(LocalizationService.FormatKey("SimilarGenres", string.Join(", ", genres.Take(3))));
        if (developers.Length > 0)
            reasons.Add(LocalizationService.FormatKey("SimilarDevelopers", string.Join(", ", developers.Take(2))));
        return new(game, LocalizationService.FormatKey("SimilarExplanation", string.Join(" · ", reasons)),
            genres.Length * 2 + developers.Length * 3, genres.Take(3).ToArray());
    }

    // The names in a stored list of genres or developers (a JSON list, or names separated by commas or semicolons), without repeats.
    public static IReadOnlyList<string> ParseNames(string? raw) => ReadList(raw).Values.ToArray();

    private static Dictionary<string, string> ReadList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(StringComparer.Ordinal);
        string[] values;
        try { values = JsonSerializer.Deserialize<string[]>(raw) ?? []; }
        catch (JsonException) { values = raw.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); }
        return values.Select(value => (Value: value.Trim(), Key: Normalize(value)))
            .Where(value => value.Key.Length > 0)
            .GroupBy(value => value.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal);
    }

    private static string Normalize(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        var needsSpace = false;
        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character))
            {
                if (needsSpace && result.Length > 0) result.Append(' ');
                result.Append(char.ToLowerInvariant(character));
                needsSpace = false;
            }
            else needsSpace = true;
        }
        return result.ToString();
    }
}
