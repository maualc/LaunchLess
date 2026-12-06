using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<bool> HasSteamStoreInfoAsync(long gameId, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) return false;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM GameMetadataFields
                WHERE GameId=$game AND Source='Steam' AND Value IS NOT NULL AND Value<>''
            ) OR EXISTS(
                SELECT 1 FROM GameStoreMetadataSync
                WHERE GameId=$game AND Store='Steam' AND LastSuccessAtUtc IS NOT NULL
            );
            """;
        command.Parameters.AddWithValue("$game", gameId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
    }

    public async Task<bool> IsIgdbEnrichmentDueAsync(
        long gameId,
        string? associatedIgdbId,
        string? normalizedTitle,
        CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) return false;
        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(associatedIgdbId))
        {
            await using var byId = connection.CreateCommand();
            byId.CommandText = "SELECT NextAttemptAtUtc FROM GameStoreMetadataSync WHERE GameId=$game AND Store='IGDB' AND ExternalId=$external;";
            byId.Parameters.AddWithValue("$game", gameId);
            byId.Parameters.AddWithValue("$external", associatedIgdbId);
            if (await byId.ExecuteScalarAsync(cancellationToken) is string nextText
                && DateTimeOffset.TryParse(nextText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nextAttempt)
                && nextAttempt > now)
            {
                return false;
            }
            return true;
        }

        await using (var synced = connection.CreateCommand())
        {
            synced.CommandText = "SELECT MAX(NextAttemptAtUtc) FROM GameStoreMetadataSync WHERE GameId=$game AND Store='IGDB';";
            synced.Parameters.AddWithValue("$game", gameId);
            if (await synced.ExecuteScalarAsync(cancellationToken) is string syncedNext
                && DateTimeOffset.TryParse(syncedNext, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nextSync)
                && nextSync > now)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(normalizedTitle))
        {
            await using var match = connection.CreateCommand();
            match.CommandText = "SELECT NextAttemptAtUtc FROM GameStoreMetadataSync WHERE GameId=$game AND Store='IgdbMatch' AND ExternalId=$title;";
            match.Parameters.AddWithValue("$game", gameId);
            match.Parameters.AddWithValue("$title", normalizedTitle);
            if (await match.ExecuteScalarAsync(cancellationToken) is string matchNext
                && DateTimeOffset.TryParse(matchNext, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nextMatch)
                && nextMatch > now)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns library games that Steam has no store information for (either Steam title search returned NoSteamMatch,
    /// Steam store lookup returned NoStoreData, or an explicit IGDB association exists without Steam metadata)
    /// and that are still missing artwork or core metadata fields.
    /// </summary>
    public async Task<IReadOnlyList<IgdbMetadataImportTarget>> GetIgdbEnrichmentTargetsAsync(
        int limit = 12,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH Candidates AS (
                SELECT g.Id AS GameId,
                       g.Title AS Title,
                       g.Platform AS Platform,
                       (SELECT c.SourceTitle FROM GameCopies c
                        WHERE c.GameId=g.Id AND c.IsRetired=0 AND c.SourceTitle IS NOT NULL AND c.SourceTitle<>''
                        ORDER BY c.PlaytimeSeconds DESC, c.Id LIMIT 1) AS SourceTitle,
                       COALESCE((SELECT a.ExternalId FROM GameMetadataAssociations a WHERE a.GameId=g.Id AND a.Provider='IGDB'),
                        (SELECT m.AssociatedExternalId FROM GameMetadata m
                        WHERE m.GameId=g.Id AND m.AssociatedProvider='IGDB' AND m.AssociatedExternalId IS NOT NULL AND m.AssociatedExternalId<>''
                        LIMIT 1)) AS AssociatedIgdbId,
                       CASE
                           WHEN (g.CoverPath IS NULL OR g.CoverPath='')
                                AND NOT EXISTS (SELECT 1 FROM GameMetadataMedia mm WHERE mm.GameId=g.Id AND mm.Role='Cover')
                                AND NOT EXISTS (SELECT 1 FROM GameCopies sc WHERE sc.GameId=g.Id AND sc.Store='Steam' AND sc.IsRetired=0)
                                AND NOT EXISTS (SELECT 1 FROM GameCopies cc WHERE cc.GameId=g.Id AND cc.IsRetired=0
                                    AND ((cc.CoverCachePath IS NOT NULL AND cc.CoverCachePath<>'') OR (cc.CoverUrl IS NOT NULL AND cc.CoverUrl<>'')))
                           THEN 1 ELSE 0
                       END AS NeedsCover,
                       CASE
                           WHEN NOT EXISTS (SELECT 1 FROM GameMetadataMedia mm WHERE mm.GameId=g.Id AND mm.Role='Background')
                                AND NOT EXISTS (SELECT 1 FROM GameCopies sc WHERE sc.GameId=g.Id AND sc.Store='Steam' AND sc.IsRetired=0)
                                AND NOT EXISTS (SELECT 1 FROM GameCopies bc WHERE bc.GameId=g.Id AND bc.IsRetired=0
                                    AND ((bc.BackgroundCachePath IS NOT NULL AND bc.BackgroundCachePath<>'') OR (bc.BackgroundUrl IS NOT NULL AND bc.BackgroundUrl<>'')))
                           THEN 1 ELSE 0
                       END AS NeedsBackground,
                       CASE
                           WHEN (g.CoverPath IS NULL OR g.CoverPath='')
                                AND NOT EXISTS (SELECT 1 FROM GameMetadataMedia mm WHERE mm.GameId=g.Id AND mm.Role='Icon')
                                AND NOT EXISTS (SELECT 1 FROM GameCopies ic WHERE ic.GameId=g.Id AND ic.IsRetired=0
                                    AND ic.IconUrl IS NOT NULL AND ic.IconUrl<>'')
                           THEN 1 ELSE 0
                       END AS NeedsIcon,
                       CASE
                           WHEN (SELECT COUNT(*) FROM GameMetadataFields f
                                 WHERE f.GameId=g.Id
                                   AND f.Field IN ('Description','ReleaseDate','Genres','Developers','Publishers','ProviderRating')
                                   AND f.Value IS NOT NULL AND f.Value<>'') < 6
                           THEN 1 ELSE 0
                       END AS NeedsFields,
                       COALESCE((SELECT MAX(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0), 0) AS MaxPlaytime,
                       COALESCE((SELECT MAX(c.LastPlayedAtUtc) FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0), '') AS LastPlayed
                FROM Games g
                WHERE NOT EXISTS (
                        SELECT 1 FROM GameMetadataFields sf
                        WHERE sf.GameId=g.Id AND sf.Source='Steam' AND sf.Value IS NOT NULL AND sf.Value<>''
                    )
                    AND NOT EXISTS (
                        SELECT 1 FROM GameStoreMetadataSync ss
                        WHERE ss.GameId=g.Id AND ss.Store='Steam' AND ss.LastSuccessAtUtc IS NOT NULL
                    )
                    AND (
                        (
                            NOT EXISTS (SELECT 1 FROM GameCopies sc WHERE sc.GameId=g.Id AND sc.Store='Steam' AND sc.IsRetired=0)
                            AND EXISTS (SELECT 1 FROM GameStoreMetadataSync sm
                                        WHERE sm.GameId=g.Id AND sm.Store='SteamMatch' AND sm.LastErrorCategory='NoSteamMatch')
                        )
                        OR EXISTS (SELECT 1 FROM GameStoreMetadataSync sd
                                   WHERE sd.GameId=g.Id AND sd.Store='Steam' AND sd.LastErrorCategory='NoStoreData' AND sd.LastSuccessAtUtc IS NULL)
                        OR EXISTS (SELECT 1 FROM GameMetadata im
                                   WHERE im.GameId=g.Id AND im.AssociatedProvider='IGDB' AND im.AssociatedExternalId IS NOT NULL AND im.AssociatedExternalId<>'')
                        OR EXISTS (SELECT 1 FROM GameMetadataAssociations a WHERE a.GameId=g.Id AND a.Provider='IGDB')
                    )
            )
            SELECT c.GameId, c.Title, c.Platform, c.SourceTitle, c.AssociatedIgdbId,
                   c.NeedsCover, c.NeedsBackground, c.NeedsIcon, c.NeedsFields
            FROM Candidates c
            WHERE (c.NeedsCover=1 OR c.NeedsBackground=1 OR c.NeedsIcon=1 OR c.NeedsFields=1)
              AND NOT EXISTS (
                  SELECT 1 FROM GameStoreMetadataSync igdbSync
                  WHERE igdbSync.GameId=c.GameId AND igdbSync.Store='IGDB' AND igdbSync.NextAttemptAtUtc > $now
              )
              AND (
                  c.AssociatedIgdbId IS NOT NULL
                  OR NOT EXISTS (
                      SELECT 1 FROM GameStoreMetadataSync igdbMatch
                      WHERE igdbMatch.GameId=c.GameId AND igdbMatch.Store='IgdbMatch' AND igdbMatch.NextAttemptAtUtc > $now
                  )
              )
            ORDER BY c.NeedsCover DESC, c.NeedsFields DESC, c.NeedsBackground DESC,
                     c.MaxPlaytime DESC, c.LastPlayed DESC, c.GameId
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        var result = new List<IgdbMetadataImportTarget>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new IgdbMetadataImportTarget(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5) != 0,
                reader.GetInt64(6) != 0,
                reader.GetInt64(7) != 0,
                reader.GetInt64(8) != 0));
        }
        return result;
    }

    public async Task<IgdbAutoSaveResult> SaveIgdbAutoEnrichmentAsync(
        long gameId,
        MetadataCandidate candidate,
        IReadOnlyDictionary<MetadataImageRole, PreparedMetadataImage> preparedImages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(preparedImages);

        var now = DateTimeOffset.UtcNow;
        var nowText = now.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM Games WHERE Id=$game;";
            exists.Parameters.AddWithValue("$game", gameId);
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                return new IgdbAutoSaveResult(0, 0, false);
        }

        await using (var ensure = connection.CreateCommand())
        {
            ensure.Transaction = transaction;
            ensure.CommandText = "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($game,0,$now);";
            ensure.Parameters.AddWithValue("$game", gameId);
            ensure.Parameters.AddWithValue("$now", nowText);
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        var currentAssociation = await ScalarAsync(connection, transaction, """
            SELECT COALESCE((SELECT ExternalId FROM GameMetadataAssociations WHERE GameId=$game AND Provider='IGDB'),
                (SELECT AssociatedExternalId FROM GameMetadata WHERE GameId=$game AND AssociatedProvider='IGDB'));
            """, cancellationToken, ("$game", gameId)) as string;
        if (!string.IsNullOrEmpty(currentAssociation) && currentAssociation != candidate.ExternalId)
            return new IgdbAutoSaveResult(0, 0, false);

        var (rules, emulated) = await GetAutomaticMetadataRulesAsync(connection, transaction, gameId, "IGDB", cancellationToken);
        var fieldsChanged = 0;
        foreach (var (field, value) in candidate.Fields)
        {
            if (field == GameMetadataField.UserRating || string.IsNullOrWhiteSpace(value)) continue;
            string? normalized;
            try { normalized = MetadataValueCodec.Normalize(field, value); }
            catch (ArgumentException) { continue; }
            if (normalized is null) continue;

            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                VALUES($game,$field,$value,'Igdb',$provider,$observed,0)
                ON CONFLICT(GameId,Field) DO UPDATE SET
                    Value=excluded.Value,
                    Source=excluded.Source,
                    ProviderId=excluded.ProviderId,
                    ObservedAtUtc=excluded.ObservedAtUtc,
                    IsManualOverride=0,
                    ProviderKey=NULL
                WHERE GameMetadataFields.IsManualOverride=0
                    AND metadata_allows($field,COALESCE(GameMetadataFields.ProviderKey,GameMetadataFields.Source),
                        GameMetadataFields.PinnedProvider,COALESCE(GameMetadataFields.Value,'')<>'',
                        GameMetadataFields.Value IS NULL OR GameMetadataFields.Value='' OR GameMetadataFields.Source='Igdb')=1
                    AND (GameMetadataFields.PinnedProvider IS NULL OR GameMetadataFields.ProviderId IS NULL
                        OR GameMetadataFields.ProviderId=excluded.ProviderId)
                    AND (GameMetadataFields.Value IS NOT excluded.Value OR GameMetadataFields.ProviderId IS NOT excluded.ProviderId
                        OR GameMetadataFields.Source<>excluded.Source);
                """;
            save.Parameters.AddWithValue("$game", gameId);
            save.Parameters.AddWithValue("$field", field.ToString());
            save.Parameters.AddWithValue("$value", normalized);
            save.Parameters.AddWithValue("$provider", candidate.ExternalId);
            save.Parameters.AddWithValue("$observed", nowText);
            fieldsChanged += await save.ExecuteNonQueryAsync(cancellationToken);
        }

        var imagesChanged = 0;
        foreach (var (role, prepared) in preparedImages)
        {
            if (!File.Exists(prepared.LocalPath)) continue;
            if (role == MetadataImageRole.Cover && await ScalarAsync(connection, transaction,
                "SELECT CoverPath FROM Games WHERE Id=$game;", cancellationToken, ("$game", gameId)) is string { Length: > 0 }) continue;
            await using var existing = connection.CreateCommand();
            existing.Transaction = transaction;
            existing.CommandText = "SELECT LocalPath,COALESCE(ProviderKey,Source),IsManual,PinnedProvider,ProviderId FROM GameMetadataMedia WHERE GameId=$game AND Role=$role;";
            existing.Parameters.AddWithValue("$game", gameId);
            existing.Parameters.AddWithValue("$role", role.ToString());

            var canWrite = true;
            await using (var reader = await existing.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existingPath = reader.GetString(0);
                    var existingSource = reader.GetString(1);
                    var isManual = reader.GetInt64(2) != 0;
                    var pin = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var matchesPinnedId = pin is null || reader.IsDBNull(4) || reader.GetString(4) == candidate.ExternalId;
                    var existingFile = File.Exists(existingPath);
                    canWrite = !isManual && matchesPinnedId && MetadataSourceRules.AllowsReplacement(
                        rules.GetOrder(emulated, role.ToString()), "IGDB", existingSource, pin, existingFile,
                        !existingFile && string.Equals(existingSource, "Igdb", StringComparison.OrdinalIgnoreCase));
                }
            }

            if (!canWrite) continue;

            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderId)
                VALUES($game,$role,$path,'Igdb',$url,0,$now,0.5,0.5,1.0,0.35,$provider)
                ON CONFLICT(GameId,Role) DO UPDATE SET
                    LocalPath=excluded.LocalPath,
                    Source=excluded.Source,
                    ProviderUrl=excluded.ProviderUrl,
                    IsManual=0,
                    UpdatedAtUtc=excluded.UpdatedAtUtc,ProviderKey=NULL,ProviderId=excluded.ProviderId
                WHERE GameMetadataMedia.LocalPath IS NOT excluded.LocalPath OR GameMetadataMedia.Source<>excluded.Source
                    OR GameMetadataMedia.ProviderId IS NOT excluded.ProviderId;
                """;
            save.Parameters.AddWithValue("$game", gameId);
            save.Parameters.AddWithValue("$role", role.ToString());
            save.Parameters.AddWithValue("$path", prepared.LocalPath);
            save.Parameters.AddWithValue("$url", (object?)prepared.ProviderUrl ?? DBNull.Value);
            save.Parameters.AddWithValue("$now", nowText);
            save.Parameters.AddWithValue("$provider", candidate.ExternalId);
            imagesChanged += await save.ExecuteNonQueryAsync(cancellationToken);
        }

        var associationChanged = false;
        await using (var associate = connection.CreateCommand())
        {
            associate.Transaction = transaction;
            associate.CommandText = """
                INSERT OR IGNORE INTO GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc)
                    VALUES($game,'IGDB',$external,$now);
                UPDATE GameMetadata
                SET AssociatedProvider='IGDB', AssociatedExternalId=$external, AssociationApprovedAtUtc=$now
                WHERE GameId=$game AND (AssociatedExternalId IS NULL OR AssociatedExternalId='');
                """;
            associate.Parameters.AddWithValue("$external", candidate.ExternalId);
            associate.Parameters.AddWithValue("$now", nowText);
            associate.Parameters.AddWithValue("$game", gameId);
            associationChanged = await associate.ExecuteNonQueryAsync(cancellationToken) > 0;
        }

        if (fieldsChanged > 0 || imagesChanged > 0 || associationChanged)
        {
            await using var revision = connection.CreateCommand();
            revision.Transaction = transaction;
            revision.CommandText = "UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;";
            revision.Parameters.AddWithValue("$game", gameId);
            revision.Parameters.AddWithValue("$now", nowText);
            await revision.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var clearMiss = connection.CreateCommand())
        {
            clearMiss.Transaction = transaction;
            clearMiss.CommandText = "DELETE FROM GameStoreMetadataSync WHERE GameId=$game AND Store='IgdbMatch';";
            clearMiss.Parameters.AddWithValue("$game", gameId);
            await clearMiss.ExecuteNonQueryAsync(cancellationToken);
        }

        await SaveStoreMetadataSyncStateAsync(connection, transaction, gameId, "IGDB", candidate.ExternalId,
            succeeded: true, errorCategory: null, TimeSpan.FromDays(30), now, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new IgdbAutoSaveResult(fieldsChanged, imagesChanged, associationChanged);
    }

    public async Task<IReadOnlySet<long>> GetGameIdsWithoutSteamInfoAsync(CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.Id
            FROM Games g
            WHERE NOT EXISTS (
                SELECT 1 FROM GameMetadataFields sf
                WHERE sf.GameId=g.Id AND sf.Source='Steam' AND sf.Value IS NOT NULL AND sf.Value<>''
            )
            AND NOT EXISTS (
                SELECT 1 FROM GameStoreMetadataSync ss
                WHERE ss.GameId=g.Id AND ss.Store='Steam' AND ss.LastSuccessAtUtc IS NOT NULL
            );
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(reader.GetInt64(0));
        return result;
    }
}

public readonly record struct IgdbAutoSaveResult(int FieldsChanged, int ImagesChanged, bool AssociationChanged)
{
    public bool AnyChanged => FieldsChanged > 0 || ImagesChanged > 0 || AssociationChanged;
}
