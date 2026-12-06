using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private readonly object _duplicateSuggestionsCacheGate = new();
    private string? _duplicateSuggestionsCacheKey;
    private IReadOnlyList<DuplicateSuggestionPair> _duplicateSuggestionsCache = [];
    private sealed record DuplicateSuggestionPair(long FirstGameId, long SecondGameId, double Similarity);

    private static readonly HashSet<string> EditionMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "goty", "game", "year", "deluxe", "ultimate", "collector", "collectors", "complete",
        "definitive", "remastered", "remake", "vr", "classic", "anniversary", "edition", "enhanced"
    };

    public async Task<IReadOnlyList<DuplicateSuggestion>> GetDuplicateSuggestionsAsync(CancellationToken ct = default)
    {
        var games = (await GetGamesAsync("", "all", AllCollectionsId, ct))
            .Concat(await GetGamesAsync("", "hidden", AllCollectionsId, ct))
            .GroupBy(game => game.Id).Select(group => group.First()).ToArray();
        var signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', games
            .OrderBy(game => game.Id).Select(game => $"{game.Id}\0{game.Platform}\0{game.Title}")))));
        IReadOnlyList<DuplicateSuggestionPair>? cached;
        lock (_duplicateSuggestionsCacheGate)
            cached = string.Equals(signature, _duplicateSuggestionsCacheKey, StringComparison.Ordinal) ? _duplicateSuggestionsCache : null;
        if (cached is null)
        {
            cached = await Task.Run<IReadOnlyList<DuplicateSuggestionPair>>(() => FindDuplicateSuggestions(games, ct), ct);
            lock (_duplicateSuggestionsCacheGate)
            {
                _duplicateSuggestionsCacheKey = signature;
                _duplicateSuggestionsCache = cached;
            }
        }
        var current = games.ToDictionary(game => game.Id);
        return cached.Where(pair => current.ContainsKey(pair.FirstGameId) && current.ContainsKey(pair.SecondGameId))
            .Select(pair => new DuplicateSuggestion(current[pair.FirstGameId], current[pair.SecondGameId], pair.Similarity)).ToArray();
    }

    private static IReadOnlyList<DuplicateSuggestionPair> FindDuplicateSuggestions(IReadOnlyList<Game> games, CancellationToken ct)
    {
        var normalized = games.Select(game =>
        {
            var title = NormalizeTitle(game.Title);
            var markers = EditionMarkersIn(title);
            var baseTitle = string.Join(' ', title.Split(' ').Where(token => !EditionMarkers.Contains(token)));
            return new DuplicateCandidate(game.Id, NormalizeTitle(game.Platform),
                string.Join('|', markers.Order(StringComparer.Ordinal)), baseTitle, CreateTrigrams(baseTitle));
        }).Where(candidate => candidate.BaseTitle.Length is >= 4 and <= 512).ToArray();

        var groups = normalized.GroupBy(candidate => (candidate.Platform, candidate.EditionKey));
        var results = new List<DuplicateSuggestionPair>();
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = group.OrderBy(candidate => candidate.GameId).ToArray();
            var postings = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var index = 0; index < candidates.Length; index++)
            {
                if (!exact.TryGetValue(candidates[index].BaseTitle, out var equal)) exact[candidates[index].BaseTitle] = equal = [];
                equal.Add(index);
                foreach (var gram in candidates[index].Trigrams)
                {
                    if (!postings.TryGetValue(gram, out var members)) postings[gram] = members = [];
                    members.Add(index);
                }
            }

            var exactPairBudget = 200;
            foreach (var duplicates in exact.Values)
            {
                for (var left = 0; left < duplicates.Count; left++)
                {
                    ct.ThrowIfCancellationRequested();
                    for (var right = left + 1; right < duplicates.Count && exactPairBudget > 0; right++)
                    {
                        ct.ThrowIfCancellationRequested();
                        results.Add(new DuplicateSuggestionPair(candidates[duplicates[left]].GameId, candidates[duplicates[right]].GameId, 1d));
                        exactPairBudget--;
                    }
                    if (exactPairBudget == 0) break;
                }
            }

            var distanceLeft = new int[513];
            var distanceRight = new int[513];
            for (var i = 0; i < candidates.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var neighboring = new HashSet<int>();
                foreach (var gram in candidates[i].Trigrams)
                {
                    if (!postings.TryGetValue(gram, out var members) || members.Count > 96) continue;
                    foreach (var j in members)
                        if (j > i) neighboring.Add(j);
                }
                foreach (var j in neighboring)
                {
                    ct.ThrowIfCancellationRequested();
                    var left = candidates[i]; var right = candidates[j];
                    if (left.BaseTitle == right.BaseTitle) continue;
                    var maximumLength = Math.Max(left.BaseTitle.Length, right.BaseTitle.Length);
                    var maximumEdits = (int)Math.Floor(maximumLength * 0.16d);
                    if (Math.Abs(left.BaseTitle.Length - right.BaseTitle.Length) > maximumEdits) continue;
                    var distance = BoundedLevenshtein(left.BaseTitle, right.BaseTitle, maximumEdits, distanceLeft, distanceRight);
                    if (distance > maximumEdits) continue;
                    var similarity = 1d - (double)distance / maximumLength;
                    results.Add(new DuplicateSuggestionPair(left.GameId, right.GameId, similarity));
                }
                if (results.Count >= 400)
                    results = results.OrderByDescending(item => item.Similarity).ThenBy(item => item.FirstGameId).ThenBy(item => item.SecondGameId).Take(200).ToList();
            }
        }
        return results.OrderByDescending(item => item.Similarity).ThenBy(item => item.FirstGameId).ThenBy(item => item.SecondGameId).Take(200).ToArray();
    }

    private sealed record DuplicateCandidate(long GameId, string Platform, string EditionKey,
        string BaseTitle, string[] Trigrams);

    private static string[] CreateTrigrams(string value)
    {
        var grams = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index <= value.Length - 3; index++) grams.Add(value.Substring(index, 3));
        return grams.ToArray();
    }

    private static int BoundedLevenshtein(string left, string right, int maximumEdits, int[] previous, int[] current)
    {
        if (left == right) return 0;
        var m = right.Length;
        var infinity = maximumEdits + 1;
        Array.Fill(previous, infinity, 0, m + 1);
        for (var column = 0; column <= Math.Min(m, maximumEdits); column++) previous[column] = column;
        for (var row = 1; row <= left.Length; row++)
        {
            Array.Fill(current, infinity, 0, m + 1);
            if (row <= maximumEdits) current[0] = row;
            var start = Math.Max(1, row - maximumEdits);
            var end = Math.Min(m, row + maximumEdits);
            var rowMinimum = infinity;
            for (var column = start; column <= end; column++)
            {
                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1));
                rowMinimum = Math.Min(rowMinimum, current[column]);
            }
            if (rowMinimum > maximumEdits) return infinity;
            (previous, current) = (current, previous);
        }
        return previous[m];
    }

    private static readonly HashSet<string> AutoMergeStores = new(StringComparer.Ordinal)
    {
        "Steam", "Epic", "GOG", "Amazon", "EA", "Ubisoft", "BattleNet", "Rockstar", "Xbox", "Itch"
    };

    private static int AutoMergeStorePriority(string store) => store switch
    {
        "Steam" => 0,
        "Epic" => 1,
        "GOG" => 2,
        "Xbox" => 3,
        "Ubisoft" => 4,
        "EA" => 5,
        "BattleNet" => 6,
        "Rockstar" => 7,
        "Amazon" => 8,
        "Itch" => 9,
        _ => 100
    };

    private static async Task EnsureAutoMergeExclusionsTableAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        await using var create = connection.CreateCommand();
        create.Transaction = transaction;
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS AutoMergeExclusions (
                LeftCopyStableId TEXT NOT NULL,
                RightCopyStableId TEXT NOT NULL,
                PRIMARY KEY(LeftCopyStableId, RightCopyStableId)
            );
            """;
        await create.ExecuteNonQueryAsync(ct);
    }

    private static (string Left, string Right) OrderedStablePair(string first, string second) =>
        string.Compare(first, second, StringComparison.Ordinal) <= 0 ? (first, second) : (second, first);

    internal static async Task<int> AutoMergeCrossStoreDuplicatesWithinTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        await EnsureAutoMergeExclusionsTableAsync(connection, transaction, ct);

        var exclusions = new HashSet<(string Left, string Right)>();
        await using (var readExclusions = connection.CreateCommand())
        {
            readExclusions.Transaction = transaction;
            readExclusions.CommandText = "SELECT LeftCopyStableId, RightCopyStableId FROM AutoMergeExclusions;";
            await using var reader = await readExclusions.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                exclusions.Add((reader.GetString(0), reader.GetString(1)));
        }

        var busyGames = new HashSet<long>();
        await using (var readBusy = connection.CreateCommand())
        {
            readBusy.Transaction = transaction;
            readBusy.CommandText = """
                SELECT GameId FROM PlaySessions WHERE State='Running'
                UNION
                SELECT GameId FROM DownloadJobs WHERE State IN ('Queued','Downloading');
                """;
            await using var reader = await readBusy.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) busyGames.Add(reader.GetInt64(0));
        }

        var games = new Dictionary<long, AutoMergeGameEntry>();
        await using (var readGames = connection.CreateCommand())
        {
            readGames.Transaction = transaction;
            readGames.CommandText = """
                SELECT g.Id, g.Title, c.Store, c.StableId, c.InstallState, c.PlaytimeSeconds
                FROM Games g
                JOIN GameCopies c ON c.GameId = g.Id
                WHERE c.IsRetired = 0;
                """;
            await using var reader = await readGames.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var gameId = reader.GetInt64(0);
                var title = reader.GetString(1);
                var store = reader.GetString(2);
                var stableId = reader.IsDBNull(3) ? "" : reader.GetString(3);
                var installed = string.Equals(reader.GetString(4), "Installed", StringComparison.Ordinal);
                var playtime = reader.GetInt64(5);
                if (!games.TryGetValue(gameId, out var entry))
                {
                    entry = new AutoMergeGameEntry(gameId, title, AccountTitleKey(title));
                    games[gameId] = entry;
                }
                entry.Stores.Add(store);
                if (!string.IsNullOrWhiteSpace(stableId)) entry.CopyStableIds.Add(stableId);
                if (installed) entry.HasInstalled = true;
                entry.TotalPlaytime += Math.Max(0, playtime);
                if (!AutoMergeStores.Contains(store)) entry.HasNonStoreCopy = true;
            }
        }

        var mergedCount = 0;
        var groups = games.Values
            .Where(entry => entry.TitleKey.Length > 0 && !entry.HasNonStoreCopy && !busyGames.Contains(entry.GameId))
            .GroupBy(entry => entry.TitleKey, StringComparer.Ordinal)
            .Where(group => group.Count() >= 2);

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            // Rank primary candidates: Steam > Epic > GOG > other stores, installed first, higher playtime, clean title, lowest Id.
            var ordered = group
                .OrderBy(entry => entry.Stores.Min(AutoMergeStorePriority))
                .ThenByDescending(entry => entry.HasInstalled)
                .ThenByDescending(entry => entry.TotalPlaytime)
                .ThenBy(entry => HasTrademarkMarks(entry.Title))
                .ThenBy(entry => entry.GameId)
                .ToList();

            // Skip if the exact same store appears in multiple distinct games within this title group (ambiguous same-store editions).
            var storeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in ordered)
                foreach (var store in entry.Stores)
                    storeCounts[store] = storeCounts.GetValueOrDefault(store) + 1;

            var keep = ordered[0];
            if (keep.Stores.Any(store => storeCounts[store] > 1)) continue;

            for (var index = 1; index < ordered.Count; index++)
            {
                var candidate = ordered[index];
                if (candidate.Stores.Any(store => storeCounts[store] > 1 || keep.Stores.Contains(store))) continue;
                var excluded = keep.CopyStableIds.Any(left =>
                    candidate.CopyStableIds.Any(right => exclusions.Contains(OrderedStablePair(left, right))));
                if (excluded) continue;

                await MergeGamesWithinTransactionAsync(connection, transaction, keep.GameId, candidate.GameId, ct);
                foreach (var store in candidate.Stores) keep.Stores.Add(store);
                foreach (var stableId in candidate.CopyStableIds) keep.CopyStableIds.Add(stableId);

                if (HasTrademarkMarks(keep.Title) && !HasTrademarkMarks(candidate.Title))
                {
                    await using var cleanTitle = connection.CreateCommand();
                    cleanTitle.Transaction = transaction;
                    cleanTitle.CommandText = "UPDATE Games SET Title=$title WHERE Id=$keep;";
                    cleanTitle.Parameters.AddWithValue("$title", candidate.Title);
                    cleanTitle.Parameters.AddWithValue("$keep", keep.GameId);
                    await cleanTitle.ExecuteNonQueryAsync(ct);
                    keep.Title = candidate.Title;
                }
                mergedCount++;
            }
        }
        return mergedCount;
    }

    private sealed class AutoMergeGameEntry(long gameId, string title, string titleKey)
    {
        public long GameId { get; } = gameId;
        public string Title { get; set; } = title;
        public string TitleKey { get; } = titleKey;
        public HashSet<string> Stores { get; } = new(StringComparer.Ordinal);
        public HashSet<string> CopyStableIds { get; } = new(StringComparer.Ordinal);
        public bool HasInstalled { get; set; }
        public long TotalPlaytime { get; set; }
        public bool HasNonStoreCopy { get; set; }
    }

    public async Task MergeGamesAsync(long keepGameId, long mergeGameId, CancellationToken ct = default)
    {
        if (keepGameId == mergeGameId) throw new InvalidOperationException("Selecciona dos juegos diferentes.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var games = new Dictionary<long, (string Tags, bool Favorite, bool Hidden)>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT Id,Tags,IsFavorite,IsHidden FROM Games WHERE Id IN ($keep,$merge);";
            read.Parameters.AddWithValue("$keep", keepGameId); read.Parameters.AddWithValue("$merge", mergeGameId);
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) games.Add(reader.GetInt64(0), (reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0));
        }
        if (games.Count != 2) throw new InvalidOperationException("Uno de los juegos seleccionados ya no está en la biblioteca.");
        await EnsureNoActiveSessionsAsync(connection, (SqliteTransaction)transaction, [keepGameId, mergeGameId], ct);
        await EnsureNoActiveDownloadJobsAsync(connection, (SqliteTransaction)transaction, [keepGameId, mergeGameId], ct);
        await ClearAutoMergeExclusionsBetweenGamesAsync(connection, (SqliteTransaction)transaction, keepGameId, mergeGameId, ct);
        await MergeGamesWithinTransactionAsync(connection, (SqliteTransaction)transaction, keepGameId, mergeGameId, ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    private static async Task ClearAutoMergeExclusionsBetweenGamesAsync(SqliteConnection connection, SqliteTransaction transaction, long keepGameId, long mergeGameId, CancellationToken ct)
    {
        await EnsureAutoMergeExclusionsTableAsync(connection, transaction, ct);
        await using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = """
            DELETE FROM AutoMergeExclusions
            WHERE (LeftCopyStableId IN (SELECT StableId FROM GameCopies WHERE GameId=$keep)
                   AND RightCopyStableId IN (SELECT StableId FROM GameCopies WHERE GameId=$merge))
               OR (LeftCopyStableId IN (SELECT StableId FROM GameCopies WHERE GameId=$merge)
                   AND RightCopyStableId IN (SELECT StableId FROM GameCopies WHERE GameId=$keep));
            """;
        clear.Parameters.AddWithValue("$keep", keepGameId);
        clear.Parameters.AddWithValue("$merge", mergeGameId);
        await clear.ExecuteNonQueryAsync(ct);
    }

    internal static string MergeCompletionStatuses(string? keepStatus, string? mergeStatus)
    {
        var keep = GameCompletionStatus.Normalize(keepStatus);
        return keep != GameCompletionStatus.None ? keep : GameCompletionStatus.Normalize(mergeStatus);
    }

    internal static (string Notes, string? NotesUpdatedAtUtc) MergeNotesContent(
        string? keepNotes,
        string? keepUpdatedAtUtc,
        string? mergeNotes,
        string? mergeUpdatedAtUtc)
    {
        var keep = keepNotes ?? string.Empty;
        var merge = mergeNotes ?? string.Empty;
        var keepHas = !string.IsNullOrWhiteSpace(keep);
        var mergeHas = !string.IsNullOrWhiteSpace(merge);
        if (!keepHas && !mergeHas) return (string.Empty, null);
        if (!keepHas) return (merge, mergeUpdatedAtUtc);
        if (!mergeHas) return (keep, keepUpdatedAtUtc);

        DateTimeOffset? keepAt = DateTimeOffset.TryParse(keepUpdatedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var kParsed) ? kParsed : null;
        DateTimeOffset? mergeAt = DateTimeOffset.TryParse(mergeUpdatedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var mParsed) ? mParsed : null;
        var newestTimestamp = (keepAt, mergeAt) switch
        {
            (not null, not null) => keepAt >= mergeAt ? keepUpdatedAtUtc : mergeUpdatedAtUtc,
            (not null, null) => keepUpdatedAtUtc,
            (null, not null) => mergeUpdatedAtUtc,
            _ => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        if (string.Equals(keep.Trim(), merge.Trim(), StringComparison.Ordinal))
            return (keep, newestTimestamp);

        var mergeIsNewer = mergeAt is not null && (keepAt is null || mergeAt > keepAt);
        var combined = mergeIsNewer ? $"{merge}\n\n---\n\n{keep}" : $"{keep}\n\n---\n\n{merge}";
        if (combined.Length > GameNote.MaximumLength)
            combined = combined[..GameNote.MaximumLength];
        return (combined, newestTimestamp);
    }

    private sealed record MergedProfileGameState(string Tags, bool Favorite, bool Hidden, string CompletionStatus, string Notes, string? NotesUpdatedAtUtc);

    private static async Task MergeGamesWithinTransactionAsync(SqliteConnection connection, SqliteTransaction transaction, long keepGameId, long mergeGameId, CancellationToken ct)
    {
        var profileStates = new Dictionary<(string ProfileId, long GameId), MergedProfileGameState>();
        await using (var readStates = connection.CreateCommand())
        {
            readStates.Transaction = transaction;
            readStates.CommandText = "SELECT ProfileId,GameId,Tags,IsFavorite,IsHidden,COALESCE(CompletionStatus,'None'),COALESCE(Notes,''),NotesUpdatedAtUtc FROM ProfileGameState WHERE GameId IN ($keep,$merge);";
            readStates.Parameters.AddWithValue("$keep", keepGameId); readStates.Parameters.AddWithValue("$merge", mergeGameId);
            await using var reader = await readStates.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                profileStates[(reader.GetString(0), reader.GetInt64(1))] = new(
                    reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    reader.GetInt64(4) != 0,
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7));
        }
        foreach (var profileId in profileStates.Keys.Select(state => state.ProfileId).Distinct(StringComparer.Ordinal))
        {
            profileStates.TryGetValue((profileId, keepGameId), out var keep);
            profileStates.TryGetValue((profileId, mergeGameId), out var merge);
            var tags = string.Join(", ", ParseTags(keep?.Tags ?? string.Empty).Concat(ParseTags(merge?.Tags ?? string.Empty)).Distinct(StringComparer.OrdinalIgnoreCase));
            var completionStatus = MergeCompletionStatuses(keep?.CompletionStatus, merge?.CompletionStatus);
            var (notes, notesUpdatedAt) = MergeNotesContent(keep?.Notes, keep?.NotesUpdatedAtUtc, merge?.Notes, merge?.NotesUpdatedAtUtc);
            await using var upsertState = connection.CreateCommand();
            upsertState.Transaction = transaction;
            upsertState.CommandText = """
                INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,CompletionStatus,Notes,NotesUpdatedAtUtc)
                VALUES($profile,$game,$tags,$favorite,$hidden,$completion,$notes,$notesUpdated)
                ON CONFLICT(ProfileId,GameId) DO UPDATE SET
                    Tags=excluded.Tags,
                    IsFavorite=excluded.IsFavorite,
                    IsHidden=excluded.IsHidden,
                    CompletionStatus=excluded.CompletionStatus,
                    Notes=excluded.Notes,
                    NotesUpdatedAtUtc=excluded.NotesUpdatedAtUtc;
                """;
            upsertState.Parameters.AddWithValue("$profile", profileId); upsertState.Parameters.AddWithValue("$game", keepGameId);
            upsertState.Parameters.AddWithValue("$tags", tags); upsertState.Parameters.AddWithValue("$favorite", (keep?.Favorite == true || merge?.Favorite == true) ? 1 : 0);
            upsertState.Parameters.AddWithValue("$hidden", (keep?.Hidden == true && merge?.Hidden == true) ? 1 : 0);
            upsertState.Parameters.AddWithValue("$completion", completionStatus);
            upsertState.Parameters.AddWithValue("$notes", notes);
            upsertState.Parameters.AddWithValue("$notesUpdated", (object?)notesUpdatedAt ?? DBNull.Value);
            await upsertState.ExecuteNonQueryAsync(ct);
        }
        await using (var hltb = connection.CreateCommand())
        {
            hltb.Transaction = transaction;
            hltb.CommandText = """
                INSERT INTO GameHowLongToBeat(GameId,HltbGameId,MatchedTitle,MainStoryMinutes,MainExtraMinutes,CompletionistMinutes,ObservedAtUtc)
                SELECT $keep,HltbGameId,MatchedTitle,MainStoryMinutes,MainExtraMinutes,CompletionistMinutes,ObservedAtUtc
                FROM GameHowLongToBeat WHERE GameId=$merge
                ON CONFLICT(GameId) DO UPDATE SET
                    HltbGameId=excluded.HltbGameId,
                    MatchedTitle=excluded.MatchedTitle,
                    MainStoryMinutes=excluded.MainStoryMinutes,
                    MainExtraMinutes=excluded.MainExtraMinutes,
                    CompletionistMinutes=excluded.CompletionistMinutes,
                    ObservedAtUtc=excluded.ObservedAtUtc
                WHERE excluded.ObservedAtUtc > GameHowLongToBeat.ObservedAtUtc;
                """;
            hltb.Parameters.AddWithValue("$keep", keepGameId);
            hltb.Parameters.AddWithValue("$merge", mergeGameId);
            await hltb.ExecuteNonQueryAsync(ct);
        }
        await using (var collections = connection.CreateCommand())
        {
            collections.Transaction = transaction;
            collections.CommandText = "INSERT OR IGNORE INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT ProfileId,$keep,CollectionId FROM ProfileGameCollections WHERE GameId=$merge;";
            collections.Parameters.AddWithValue("$keep", keepGameId); collections.Parameters.AddWithValue("$merge", mergeGameId);
            await collections.ExecuteNonQueryAsync(ct);
        }
        await MergeMetadataWithinTransactionAsync(connection, transaction, keepGameId, mergeGameId, ct);
        await using (var move = connection.CreateCommand())
        {
            move.Transaction = transaction;
            move.CommandText = """
                UPDATE GameMediaLinks AS kept SET IsPinned=MAX(IsPinned,COALESCE((
                    SELECT MAX(incoming.IsPinned) FROM GameMediaLinks incoming
                    WHERE incoming.GameId=$merge AND incoming.Provider=kept.Provider
                      AND incoming.ExternalProductId=kept.ExternalProductId AND incoming.ProviderMediaId=kept.ProviderMediaId),0)),
                    SortOrder=MIN(SortOrder,COALESCE((SELECT MIN(incoming.SortOrder) FROM GameMediaLinks incoming
                      WHERE incoming.GameId=$merge AND incoming.Provider=kept.Provider AND incoming.ExternalProductId=kept.ExternalProductId
                        AND incoming.ProviderMediaId=kept.ProviderMediaId),SortOrder)),
                    GameCopyId=COALESCE(GameCopyId,(SELECT incoming.GameCopyId FROM GameMediaLinks incoming
                      WHERE incoming.GameId=$merge AND incoming.Provider=kept.Provider AND incoming.ExternalProductId=kept.ExternalProductId
                        AND incoming.ProviderMediaId=kept.ProviderMediaId AND incoming.GameCopyId IS NOT NULL ORDER BY incoming.Id LIMIT 1))
                WHERE kept.GameId=$keep AND kept.ProviderMediaId IS NOT NULL;
                DELETE FROM GameMediaLinks AS incoming WHERE incoming.GameId=$merge AND incoming.ProviderMediaId IS NOT NULL
                  AND EXISTS(SELECT 1 FROM GameMediaLinks kept WHERE kept.GameId=$keep AND kept.Provider=incoming.Provider
                    AND kept.ExternalProductId=incoming.ExternalProductId AND kept.ProviderMediaId=incoming.ProviderMediaId);
                UPDATE GameMediaLinks AS kept SET
                    IsPinned=MAX(IsPinned,COALESCE((SELECT MAX(incoming.IsPinned) FROM GameMediaLinks incoming
                      WHERE incoming.GameId=$merge AND incoming.ProviderMediaId IS NULL AND incoming.AssetId=kept.AssetId
                        AND incoming.Provider=kept.Provider AND incoming.ExternalProductId=kept.ExternalProductId
                        AND (incoming.GameCopyId IS kept.GameCopyId OR incoming.GameCopyId IS NULL OR kept.GameCopyId IS NULL)),0)),
                    SortOrder=MIN(SortOrder,COALESCE((SELECT MIN(incoming.SortOrder) FROM GameMediaLinks incoming
                      WHERE incoming.GameId=$merge AND incoming.ProviderMediaId IS NULL AND incoming.AssetId=kept.AssetId
                        AND incoming.Provider=kept.Provider AND incoming.ExternalProductId=kept.ExternalProductId
                        AND (incoming.GameCopyId IS kept.GameCopyId OR incoming.GameCopyId IS NULL OR kept.GameCopyId IS NULL)),SortOrder)),
                    GameCopyId=COALESCE(GameCopyId,(SELECT incoming.GameCopyId FROM GameMediaLinks incoming
                      WHERE incoming.GameId=$merge AND incoming.ProviderMediaId IS NULL AND incoming.AssetId=kept.AssetId
                        AND incoming.Provider=kept.Provider AND incoming.ExternalProductId=kept.ExternalProductId
                        AND incoming.GameCopyId IS NOT NULL ORDER BY incoming.Id LIMIT 1))
                WHERE kept.GameId=$keep AND kept.ProviderMediaId IS NULL;
                DELETE FROM GameMediaLinks AS incoming WHERE incoming.GameId=$merge AND incoming.ProviderMediaId IS NULL
                  AND EXISTS(SELECT 1 FROM GameMediaLinks kept WHERE kept.GameId=$keep AND kept.ProviderMediaId IS NULL
                    AND kept.AssetId=incoming.AssetId AND kept.Provider=incoming.Provider AND kept.ExternalProductId=incoming.ExternalProductId
                    AND (incoming.GameCopyId IS kept.GameCopyId OR incoming.GameCopyId IS NULL OR kept.GameCopyId IS NULL));
                UPDATE GameCopies SET GameId=$keep WHERE GameId=$merge;
                UPDATE GameMediaLinks SET GameId=$keep WHERE GameId=$merge;
                INSERT OR IGNORE INTO MediaSourceBindings(GameId,Provider,ExternalProductId,Revision,ConfirmedAtUtc)
                    SELECT $keep,Provider,ExternalProductId,Revision,ConfirmedAtUtc FROM MediaSourceBindings WHERE GameId=$merge;
                UPDATE PlaySessions SET GameId=$keep WHERE GameId=$merge;
                UPDATE DownloadJobs SET GameId=$keep WHERE GameId=$merge;
                UPDATE AchievementTitleBindings SET GameId=$keep WHERE GameId=$merge;
                UPDATE MediaAssets SET SuggestedGameId=$keep WHERE SuggestedGameId=$merge;
                UPDATE GameSaveTargets SET GameId=$keep WHERE GameId=$merge;
                UPDATE GameLaunchTools SET GameId=$keep WHERE GameId=$merge;
                INSERT OR IGNORE INTO GameLaunchOverrides(GameId,ExtraArguments,EnvironmentJson,UpdatedAtUtc)
                    SELECT $keep,ExtraArguments,EnvironmentJson,UpdatedAtUtc FROM GameLaunchOverrides WHERE GameId=$merge;
                INSERT OR IGNORE INTO GameCloudSaveConfigs(GameId,Provider,RemoteSlotName,LocalPathOverride,TargetFolderRoot,AutoSyncBeforeLaunch,AutoSyncAfterExit,LastSyncedAtUtc,LastRemoteTimestampUnix,LastBaseManifestHash,LastSyncState,LastSyncSummary)
                    SELECT $keep,Provider,RemoteSlotName,LocalPathOverride,TargetFolderRoot,AutoSyncBeforeLaunch,AutoSyncAfterExit,LastSyncedAtUtc,LastRemoteTimestampUnix,LastBaseManifestHash,LastSyncState,LastSyncSummary FROM GameCloudSaveConfigs WHERE GameId=$merge;
                UPDATE GameCloudSaveHistory SET GameId=$keep WHERE GameId=$merge;
                DELETE FROM Games WHERE Id=$merge;
                """;
            move.Parameters.AddWithValue("$keep", keepGameId); move.Parameters.AddWithValue("$merge", mergeGameId);
            await move.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<long> SplitGameCopiesAsync(long gameId, IReadOnlyCollection<long> copyIds, string? newTitle = null, CancellationToken ct = default)
    {
        var selected = copyIds.Distinct().ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("Selecciona al menos una copia para separar.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        string title; string platform; string executable; string arguments; string working; string? cover;
        await using (var readGame = connection.CreateCommand())
        {
            readGame.Transaction = (SqliteTransaction)transaction;
            readGame.CommandText = "SELECT Title,Platform,ExecutablePath,Arguments,WorkingDirectory,CoverPath FROM Games WHERE Id=$id;";
            readGame.Parameters.AddWithValue("$id", gameId);
            await using var reader = await readGame.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("El juego ya no está en la biblioteca.");
            title = reader.GetString(0); platform = reader.GetString(1); executable = reader.GetString(2); arguments = reader.GetString(3);
            working = reader.GetString(4); cover = reader.IsDBNull(5) ? null : reader.GetString(5);
        }
        var copyCount = Convert.ToInt32(await ScalarAsync(connection, (SqliteTransaction)transaction,
            "SELECT COUNT(*) FROM GameCopies WHERE GameId=$game;", ct, ("$game", gameId)), CultureInfo.InvariantCulture);
        if (selected.Length >= copyCount) throw new InvalidOperationException("Deja al menos una copia en el juego original.");
        await EnsureNoActiveDownloadJobsAsync(connection, (SqliteTransaction)transaction, [gameId], ct, selected);
        foreach (var copyId in selected)
        {
            var belongs = Convert.ToInt32(await ScalarAsync(connection, (SqliteTransaction)transaction,
                "SELECT COUNT(*) FROM GameCopies WHERE Id=$copy AND GameId=$game;", ct, ("$copy", copyId), ("$game", gameId)), CultureInfo.InvariantCulture);
            if (belongs == 0) throw new InvalidOperationException("Una de las copias seleccionadas ya no pertenece a este juego.");
        }
        await using (var active = connection.CreateCommand())
        {
            active.Transaction = (SqliteTransaction)transaction;
            active.CommandText = $"SELECT COUNT(*) FROM PlaySessions WHERE State='Running' AND GameCopyId IN ({string.Join(',', selected.Select((_, i) => "$copy" + i))});";
            for (var i = 0; i < selected.Length; i++) active.Parameters.AddWithValue("$copy" + i, selected[i]);
            if (Convert.ToInt32(await active.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
                throw new InvalidOperationException("Cierra el juego antes de separar su copia activa.");
        }
        var sourceTitles = new List<string>();
        await using (var copies = connection.CreateCommand())
        {
            copies.Transaction = (SqliteTransaction)transaction;
            copies.CommandText = $"SELECT SourceTitle FROM GameCopies WHERE Id IN ({string.Join(',', selected.Select((_, i) => "$copy" + i))}) ORDER BY Id LIMIT 1;";
            for (var i = 0; i < selected.Length; i++) copies.Parameters.AddWithValue("$copy" + i, selected[i]);
            var source = await copies.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(source)) sourceTitles.Add(source);
        }
        var splitTitle = string.IsNullOrWhiteSpace(newTitle) ? sourceTitles.FirstOrDefault() ?? title : newTitle.Trim();
        if (splitTitle.Length == 0) throw new InvalidOperationException("Escribe el nombre del nuevo juego.");
        long newGameId;
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = (SqliteTransaction)transaction;
            create.CommandText = "INSERT INTO Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,CoverPath,Tags,IsFavorite,IsHidden,AddedAtUtc,StableId) VALUES($title,$platform,$exe,$args,$working,$cover,'',0,0,$added,lower(hex(randomblob(16)))); SELECT last_insert_rowid();";
            create.Parameters.AddWithValue("$title", splitTitle); create.Parameters.AddWithValue("$platform", platform); create.Parameters.AddWithValue("$exe", executable);
            create.Parameters.AddWithValue("$args", arguments); create.Parameters.AddWithValue("$working", working); create.Parameters.AddWithValue("$cover", (object?)cover ?? DBNull.Value);
            create.Parameters.AddWithValue("$added", UtcNow());
            newGameId = Convert.ToInt64(await create.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        await CopyMetadataWithinTransactionAsync(connection, (SqliteTransaction)transaction, gameId, newGameId, ct);
        await using (var collections = connection.CreateCommand())
        {
            collections.Transaction = (SqliteTransaction)transaction;
            collections.CommandText = """
                INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,CompletionStatus,Notes,NotesUpdatedAtUtc)
                SELECT ProfileId,$new,Tags,IsFavorite,IsHidden,CompletionStatus,Notes,NotesUpdatedAtUtc FROM ProfileGameState WHERE GameId=$old
                ON CONFLICT(ProfileId,GameId) DO UPDATE SET
                    Tags=excluded.Tags,
                    IsFavorite=excluded.IsFavorite,
                    IsHidden=excluded.IsHidden,
                    CompletionStatus=excluded.CompletionStatus,
                    Notes=excluded.Notes,
                    NotesUpdatedAtUtc=excluded.NotesUpdatedAtUtc;
                INSERT OR IGNORE INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT ProfileId,$new,CollectionId FROM ProfileGameCollections WHERE GameId=$old;
                INSERT OR IGNORE INTO GameHowLongToBeat(GameId,HltbGameId,MatchedTitle,MainStoryMinutes,MainExtraMinutes,CompletionistMinutes,ObservedAtUtc)
                SELECT $new,HltbGameId,MatchedTitle,MainStoryMinutes,MainExtraMinutes,CompletionistMinutes,ObservedAtUtc FROM GameHowLongToBeat WHERE GameId=$old;
                INSERT OR IGNORE INTO GameLaunchOverrides(GameId,ExtraArguments,EnvironmentJson,UpdatedAtUtc)
                SELECT $new,ExtraArguments,EnvironmentJson,UpdatedAtUtc FROM GameLaunchOverrides WHERE GameId=$old;
                INSERT INTO GameLaunchTools(Id,GameId,GameCopyId,Name,ExecutablePath,Arguments,WorkingDirectory,Phase,WaitForExit,TimeoutSeconds,FailurePolicy,AutoCloseOnGameExit,IsEnabled,SortOrder)
                SELECT lower(hex(randomblob(16))),$new,NULL,Name,ExecutablePath,Arguments,WorkingDirectory,Phase,WaitForExit,TimeoutSeconds,FailurePolicy,AutoCloseOnGameExit,IsEnabled,SortOrder
                FROM GameLaunchTools WHERE GameId=$old AND GameCopyId IS NULL;
                """;
            collections.Parameters.AddWithValue("$new", newGameId); collections.Parameters.AddWithValue("$old", gameId); await collections.ExecuteNonQueryAsync(ct);
        }
        await using (var move = connection.CreateCommand())
        {
            move.Transaction = (SqliteTransaction)transaction;
            move.CommandText = $"UPDATE GameCopies SET GameId=$new WHERE GameId=$old AND Id IN ({string.Join(',', selected.Select((_, i) => "$copy" + i))}); UPDATE GameMediaLinks SET GameId=$new WHERE GameId=$old AND GameCopyId IN ({string.Join(',', selected.Select((_, i) => "$media" + i))}); INSERT INTO MediaSourceBindings(GameId,Provider,ExternalProductId,Revision,ConfirmedAtUtc) SELECT $new,Provider,ExternalProductId,Revision,ConfirmedAtUtc FROM MediaSourceBindings WHERE GameId=$old; UPDATE PlaySessions SET GameId=$new WHERE GameCopyId IN ({string.Join(',', selected.Select((_, i) => "$session" + i))}); UPDATE DownloadJobs SET GameId=$new WHERE GameCopyId IN ({string.Join(',', selected.Select((_, i) => "$job" + i))}); UPDATE GameLaunchTools SET GameId=$new WHERE GameCopyId IN ({string.Join(',', selected.Select((_, i) => "$tool" + i))});";
            move.Parameters.AddWithValue("$new", newGameId); move.Parameters.AddWithValue("$old", gameId);
            for (var i = 0; i < selected.Length; i++) { move.Parameters.AddWithValue("$copy" + i, selected[i]); move.Parameters.AddWithValue("$media" + i, selected[i]); move.Parameters.AddWithValue("$session" + i, selected[i]); move.Parameters.AddWithValue("$job" + i, selected[i]); move.Parameters.AddWithValue("$tool" + i, selected[i]); }
            await move.ExecuteNonQueryAsync(ct);
        }
        await EnsureAutoMergeExclusionsTableAsync(connection, (SqliteTransaction)transaction, ct);
        await using (var recordSplit = connection.CreateCommand())
        {
            recordSplit.Transaction = (SqliteTransaction)transaction;
            recordSplit.CommandText = """
                INSERT OR IGNORE INTO AutoMergeExclusions(LeftCopyStableId, RightCopyStableId)
                SELECT CASE WHEN a.StableId <= b.StableId THEN a.StableId ELSE b.StableId END,
                       CASE WHEN a.StableId <= b.StableId THEN b.StableId ELSE a.StableId END
                FROM GameCopies a
                JOIN GameCopies b ON a.GameId = $old AND b.GameId = $new
                WHERE COALESCE(a.StableId,'') <> '' AND COALESCE(b.StableId,'') <> '';
                """;
            recordSplit.Parameters.AddWithValue("$old", gameId);
            recordSplit.Parameters.AddWithValue("$new", newGameId);
            await recordSplit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
        return newGameId;
    }

    private static async Task MergeMetadataWithinTransactionAsync(SqliteConnection connection, SqliteTransaction transaction, long keepGameId, long mergeGameId, CancellationToken ct)
    {
        var sourceExists = Convert.ToInt64(await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM GameMetadata WHERE GameId=$game;", ct, ("$game", mergeGameId)), CultureInfo.InvariantCulture) != 0;
        if (!sourceExists) return;

        await using (var ensure = connection.CreateCommand())
        {
            ensure.Transaction = transaction;
            ensure.CommandText = "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($keep,0,$now);";
            ensure.Parameters.AddWithValue("$keep", keepGameId); ensure.Parameters.AddWithValue("$now", UtcNow());
            await ensure.ExecuteNonQueryAsync(ct);
        }
        await using (var fields = connection.CreateCommand())
        {
            fields.Transaction = transaction;
            fields.CommandText = """
                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider)
                SELECT $keep,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider FROM GameMetadataFields WHERE GameId=$merge
                ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,ProviderId=excluded.ProviderId,
                    ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=excluded.IsManualOverride,ProviderKey=excluded.ProviderKey,
                    PinnedProvider=excluded.PinnedProvider
                WHERE GameMetadataFields.IsManualOverride=0
                    AND (excluded.IsManualOverride=1 OR (GameMetadataFields.PinnedProvider IS NULL
                        AND (excluded.PinnedProvider IS NOT NULL OR GameMetadataFields.Value IS NULL AND excluded.Value IS NOT NULL)));
                """;
            fields.Parameters.AddWithValue("$keep", keepGameId); fields.Parameters.AddWithValue("$merge", mergeGameId);
            await fields.ExecuteNonQueryAsync(ct);
        }
        await using (var images = connection.CreateCommand())
        {
            images.Transaction = transaction;
            images.CommandText = """
                INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider)
                SELECT $keep,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider
                    FROM GameMetadataMedia WHERE GameId=$merge
                ON CONFLICT(GameId,Role) DO UPDATE SET LocalPath=excluded.LocalPath,Source=excluded.Source,ProviderUrl=excluded.ProviderUrl,
                    IsManual=excluded.IsManual,UpdatedAtUtc=excluded.UpdatedAtUtc,FocusX=excluded.FocusX,FocusY=excluded.FocusY,
                    Zoom=excluded.Zoom,Scrim=excluded.Scrim,ProviderKey=excluded.ProviderKey,ProviderId=excluded.ProviderId,
                    PinnedProvider=excluded.PinnedProvider
                WHERE GameMetadataMedia.IsManual=0 AND (excluded.IsManual=1 OR GameMetadataMedia.PinnedProvider IS NULL AND excluded.PinnedProvider IS NOT NULL);
                INSERT OR IGNORE INTO GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc,GameCopyId)
                    SELECT $keep,Provider,ExternalId,ApprovedAtUtc,GameCopyId FROM GameMetadataAssociations WHERE GameId=$merge;
                UPDATE GameMetadata SET
                    AssociatedProvider=CASE WHEN AssociatedProvider IS NULL THEN (SELECT AssociatedProvider FROM GameMetadata WHERE GameId=$merge) ELSE AssociatedProvider END,
                    AssociatedExternalId=CASE WHEN AssociatedProvider IS NULL THEN (SELECT AssociatedExternalId FROM GameMetadata WHERE GameId=$merge) ELSE AssociatedExternalId END,
                    AssociationApprovedAtUtc=CASE WHEN AssociatedProvider IS NULL THEN (SELECT AssociationApprovedAtUtc FROM GameMetadata WHERE GameId=$merge) ELSE AssociationApprovedAtUtc END,
                    Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$keep;
                """;
            images.Parameters.AddWithValue("$keep", keepGameId); images.Parameters.AddWithValue("$merge", mergeGameId); images.Parameters.AddWithValue("$now", UtcNow());
            await images.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task CopyMetadataWithinTransactionAsync(SqliteConnection connection, SqliteTransaction transaction, long sourceGameId, long targetGameId, CancellationToken ct)
    {
        await using var copy = connection.CreateCommand(); copy.Transaction = transaction;
        copy.CommandText = """
            INSERT OR IGNORE INTO GameMetadata(GameId,Revision,AssociatedProvider,AssociatedExternalId,AssociationApprovedAtUtc,UpdatedAtUtc)
                SELECT $target,Revision,AssociatedProvider,AssociatedExternalId,AssociationApprovedAtUtc,UpdatedAtUtc FROM GameMetadata WHERE GameId=$source;
            INSERT OR IGNORE INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider)
                SELECT $target,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider FROM GameMetadataFields WHERE GameId=$source;
            INSERT OR IGNORE INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider)
                SELECT $target,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider
                    FROM GameMetadataMedia WHERE GameId=$source;
            INSERT OR IGNORE INTO GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc,GameCopyId)
                SELECT $target,Provider,ExternalId,ApprovedAtUtc,GameCopyId FROM GameMetadataAssociations
                WHERE GameId=$source AND (GameCopyId IS NULL OR GameCopyId IN (SELECT Id FROM GameCopies WHERE GameId=$target));
            DELETE FROM GameMetadataAssociations WHERE GameId=$source AND GameCopyId IN (SELECT Id FROM GameCopies WHERE GameId=$target);
            """;
        copy.Parameters.AddWithValue("$source", sourceGameId); copy.Parameters.AddWithValue("$target", targetGameId);
        await copy.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnsureNoActiveSessionsAsync(SqliteConnection connection, SqliteTransaction transaction, long[] gameIds, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM PlaySessions WHERE State='Running' AND GameId IN ({string.Join(',', gameIds.Select((_, i) => "$game" + i))});";
        for (var i = 0; i < gameIds.Length; i++) command.Parameters.AddWithValue("$game" + i, gameIds[i]);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException("Cierra el juego antes de cambiar su agrupación.");
    }

    private static async Task EnsureNoActiveDownloadJobsAsync(SqliteConnection connection, SqliteTransaction transaction,
        long[] gameIds, CancellationToken ct, long[]? selectedCopyIds = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var gameParameters = string.Join(',', gameIds.Select((_, index) => "$game" + index));
        var copyClause = "";
        if (selectedCopyIds is { Length: > 0 })
        {
            var copyParameters = string.Join(',', selectedCopyIds.Select((_, index) => "$copy" + index));
            copyClause = $" OR GameCopyId IN ({copyParameters})";
            for (var index = 0; index < selectedCopyIds.Length; index++) command.Parameters.AddWithValue("$copy" + index, selectedCopyIds[index]);
        }
        command.CommandText = $"SELECT COUNT(*) FROM DownloadJobs WHERE State IN ('Queued','Downloading') AND (GameId IN ({gameParameters}){copyClause});";
        for (var index = 0; index < gameIds.Length; index++) command.Parameters.AddWithValue("$game" + index, gameIds[index]);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException("Pausa o cancela las descargas activas antes de cambiar las copias de grupo.");
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return await command.ExecuteScalarAsync(ct);
    }

    private static IEnumerable<string> ParseTags(string value) => value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(tag => tag.Length > 0);
    private static string NormalizeTitle(string value) => Regex.Replace(StripMarks(value).Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "[^\\p{L}\\p{N}]+", " ").Trim();
    private static HashSet<string> EditionMarkersIn(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(EditionMarkers.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
