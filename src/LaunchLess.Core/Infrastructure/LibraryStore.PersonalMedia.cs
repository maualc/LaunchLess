using LaunchLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private static string MediaPathCollation => OperatingSystem.IsWindows() ? "NOCASE" : "BINARY";
    public async Task<IReadOnlyList<MediaWatchedFolder>> GetMediaWatchedFoldersAsync(CancellationToken ct = default)
    {
        var result = new List<MediaWatchedFolder>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Path,IsEnabled,AddedAtUtc,LastScannedAtUtc,LastScanStatus FROM MediaWatchedFolders ORDER BY Path COLLATE NOCASE;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MediaWatchedFolder(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0,
                ParsePersonalUtc(reader.GetString(3)), reader.IsDBNull(4) ? null : ParsePersonalUtc(reader.GetString(4)), reader.GetString(5)));
        return result;
    }

    public async Task<long> AddMediaWatchedFolderAsync(string path, CancellationToken ct = default)
    {
        var normalized = NormalizeCatalogPath(path);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE MediaWatchedFolders SET IsEnabled=1 WHERE Path=$path COLLATE {MediaPathCollation};
            INSERT INTO MediaWatchedFolders(Path,IsEnabled,AddedAtUtc)
            SELECT $path,1,$added WHERE changes()=0 ON CONFLICT(Path) DO NOTHING;
            SELECT Id FROM MediaWatchedFolders WHERE Path=$path COLLATE {MediaPathCollation} ORDER BY Id LIMIT 1;
            """;
        command.Parameters.AddWithValue("$path", normalized);
        command.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await transaction.CommitAsync(ct);
        return id;
    }

    public async Task RemoveMediaWatchedFolderAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM MediaWatchedFolders WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<MediaCatalogExclusion>> GetMediaCatalogExclusionsAsync(CancellationToken ct = default)
    {
        var result = new List<MediaCatalogExclusion>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Path,IsDirectory,AddedAtUtc FROM MediaCatalogExclusions ORDER BY Path COLLATE NOCASE;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MediaCatalogExclusion(reader.GetString(0), reader.GetInt64(1) != 0, ParsePersonalUtc(reader.GetString(2))));
        return result;
    }

    public async Task SetMediaCatalogExclusionAsync(string path, bool isDirectory, bool excluded, CancellationToken ct = default)
    {
        var normalized = NormalizeCatalogPath(path);
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        if (excluded)
        {
            await using (var add = connection.CreateCommand())
            {
                add.Transaction = tx;
                add.CommandText = $"""
                    UPDATE MediaCatalogExclusions SET IsDirectory=$directory WHERE Path=$path COLLATE {MediaPathCollation};
                    INSERT INTO MediaCatalogExclusions(Path,IsDirectory,AddedAtUtc)
                    SELECT $path,$directory,$added WHERE changes()=0 ON CONFLICT(Path) DO NOTHING;
                    """;
                add.Parameters.AddWithValue("$path", normalized);
                add.Parameters.AddWithValue("$directory", isDirectory ? 1 : 0);
                add.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await add.ExecuteNonQueryAsync(ct);
            }
            var excludedWhere = isDirectory
                ? $"(LocalPath=$path COLLATE {MediaPathCollation} OR substr(LocalPath,1,length($prefix))=$prefix COLLATE {MediaPathCollation})"
                : $"LocalPath=$path COLLATE {MediaPathCollation}";
            var prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
            await using (var removeLinks = connection.CreateCommand())
            {
                removeLinks.Transaction = tx;
                removeLinks.CommandText = $"DELETE FROM GameMediaLinks WHERE AssetId IN (SELECT Id FROM MediaAssets WHERE Kind IN ('PersonalScreenshot','PersonalClip') AND {excludedWhere});";
                removeLinks.Parameters.AddWithValue("$path", normalized);
                if (isDirectory) removeLinks.Parameters.AddWithValue("$prefix", prefix);
                await removeLinks.ExecuteNonQueryAsync(ct);
            }
            await using var removeAssets = connection.CreateCommand();
            removeAssets.Transaction = tx;
            removeAssets.CommandText = $"DELETE FROM MediaAssets WHERE Kind IN ('PersonalScreenshot','PersonalClip') AND {excludedWhere};";
            removeAssets.Parameters.AddWithValue("$path", normalized);
            if (isDirectory) removeAssets.Parameters.AddWithValue("$prefix", prefix);
            await removeAssets.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var remove = connection.CreateCommand(); remove.Transaction = tx;
            remove.CommandText = $"DELETE FROM MediaCatalogExclusions WHERE Path=$path COLLATE {MediaPathCollation};";
            remove.Parameters.AddWithValue("$path", normalized);
            await remove.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PersonalMediaGameOption>> GetPersonalMediaGameOptionsAsync(CancellationToken ct = default)
    {
        var result = new List<PersonalMediaGameOption>();
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.Id,g.Title,
                   (SELECT c.ExternalId FROM GameCopies c WHERE c.GameId=g.Id AND c.Store='Steam' AND c.IsRetired=0 ORDER BY c.Id LIMIT 1),
                   (SELECT c.Id FROM GameCopies c WHERE c.GameId=g.Id AND c.Store='Steam' AND c.IsRetired=0 ORDER BY c.Id LIMIT 1),g.Platform
            FROM Games g LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
            WHERE COALESCE(personal.IsHidden,g.IsHidden)=0 ORDER BY g.Title COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new PersonalMediaGameOption(reader.GetInt64(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetString(4)));
        return result;
    }

    // The games that have at least one capture, linked or suggested: the ones worth offering as a filter.
    public async Task<IReadOnlyList<long>> GetPersonalMediaCaptureGameIdsAsync(CancellationToken ct = default)
    {
        var result = new List<long>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT COALESCE(link.GameId,a.SuggestedGameId)
            FROM MediaAssets a LEFT JOIN GameMediaLinks link ON link.AssetId=a.Id AND link.Provider='Personal'
            WHERE a.Kind IN ('PersonalScreenshot','PersonalClip') AND a.StorageKind='ExternalReference' AND a.LocalPath IS NOT NULL
              AND COALESCE(link.GameId,a.SuggestedGameId) IS NOT NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetInt64(0));
        return result;
    }

    public async Task<PersonalMediaPage> GetPersonalMediaPageAsync(PersonalMediaQuery query, int offset, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(offset < 0 ? nameof(offset) : nameof(limit));
        var kindClause = query.Type switch
        {
            "images" => "a.Kind='PersonalScreenshot'",
            "videos" => "a.Kind='PersonalClip'",
            "all" => "a.Kind IN ('PersonalScreenshot','PersonalClip')",
            _ => throw new ArgumentOutOfRangeException(nameof(query), "El filtro de tipo no es válido.")
        };
        var separators = OperatingSystem.IsWindows() ? @"('\','/')" : "('/')";
        var baseWhere = $"""
            {kindClause} AND a.StorageKind='ExternalReference' AND a.LocalPath IS NOT NULL
            AND NOT EXISTS(
                SELECT 1 FROM MediaCatalogExclusions e
                WHERE a.LocalPath=e.Path COLLATE {MediaPathCollation}
                    OR (e.IsDirectory=1 AND substr(a.LocalPath,1,length(e.Path))=e.Path COLLATE {MediaPathCollation}
                        AND substr(a.LocalPath,length(e.Path)+1,1) IN {separators})
            )
            """;
        var where = baseWhere + (query.GameId.HasValue ? " AND COALESCE(link.GameId,a.SuggestedGameId)=$game" : "")
            + (query.FromUtc.HasValue ? " AND COALESCE(a.FileCreatedAtUtc,a.FileModifiedAtUtc,a.CreatedAtUtc)>=$from" : "")
            + (query.ToUtc.HasValue ? " AND COALESCE(a.FileCreatedAtUtc,a.FileModifiedAtUtc,a.CreatedAtUtc)<=$to" : "");
        await using var connection = await OpenAsync(ct);
        int total;
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = $"SELECT COUNT(*) FROM MediaAssets a LEFT JOIN GameMediaLinks link ON link.AssetId=a.Id AND link.Provider='Personal' WHERE {where};";
            BindPersonalQuery(count, query);
            total = Convert.ToInt32(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        var items = new List<PersonalMediaCatalogEntry>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT a.Id,a.Kind,a.StorageKind,a.LocalPath,a.SourceUri,a.ContentHash,a.MimeType,a.SizeBytes,a.Width,a.Height,a.DurationMilliseconds,a.CreatedAtUtc,a.Availability,
                       a.FileCreatedAtUtc,a.FileModifiedAtUtc,link.GameId,link.GameCopyId,linked.Title,a.SuggestedGameId,suggested.Title
                FROM MediaAssets a
                LEFT JOIN GameMediaLinks link ON link.AssetId=a.Id AND link.Provider='Personal'
                LEFT JOIN Games linked ON linked.Id=link.GameId
                LEFT JOIN Games suggested ON suggested.Id=a.SuggestedGameId
                WHERE {where}
                ORDER BY COALESCE(a.FileCreatedAtUtc,a.FileModifiedAtUtc,a.CreatedAtUtc) DESC,a.LocalPath COLLATE NOCASE
                LIMIT $limit OFFSET $offset;
                """;
            BindPersonalQuery(command, query);
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                Uri? source = null;
                if (!reader.IsDBNull(4)) Uri.TryCreate(reader.GetString(4), UriKind.Absolute, out source);
                var path = reader.IsDBNull(3) ? null : reader.GetString(3);
                var availability = Enum.Parse<MediaAvailability>(reader.GetString(12));
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) availability = MediaAvailability.Missing;
                var asset = new MediaAsset(reader.GetString(0), Enum.Parse<GameMediaKind>(reader.GetString(1)), Enum.Parse<MediaStorageKind>(reader.GetString(2)),
                    path, source, ReadNullableString(reader, 5), ReadNullableString(reader, 6), ReadNullableInt64(reader, 7), ReadNullableInt32(reader, 8),
                    ReadNullableInt32(reader, 9), ReadNullableInt64(reader, 10), ParsePersonalUtc(reader.GetString(11)), availability,
                    ReadNullableUtc(reader, 13), ReadNullableUtc(reader, 14));
                var hasLink = !reader.IsDBNull(15);
                items.Add(new PersonalMediaCatalogEntry(asset, hasLink ? reader.GetInt64(15) : null,
                    hasLink ? ReadNullableString(reader, 17) : ReadNullableString(reader, 19), !hasLink && !reader.IsDBNull(18),
                    !hasLink ? ReadNullableInt64(reader, 18) : null));
            }
        }
        return new PersonalMediaPage(items, total);
    }

    public async Task SavePersonalMediaBatchAsync(IReadOnlyList<PersonalMediaObservation> observations, DateTimeOffset scanSeenAtUtc, CancellationToken ct = default)
    {
        if (observations.Count == 0) return;
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        foreach (var item in observations)
        {
            ct.ThrowIfCancellationRequested();
            var asset = item.Asset;
            if (asset.Kind is not (GameMediaKind.PersonalScreenshot or GameMediaKind.PersonalClip)
                || asset.StorageKind != MediaStorageKind.ExternalReference || asset.Availability != MediaAvailability.LocalReady
                || string.IsNullOrWhiteSpace(asset.LocalPath) || !Path.IsPathFullyQualified(asset.LocalPath))
                throw new ArgumentException("El catálogo personal solo puede referenciar archivos locales originales.", nameof(observations));
            await using var save = connection.CreateCommand(); save.Transaction = tx;
            save.CommandText = """
                INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,SourceUri,ContentHash,MimeType,SizeBytes,Width,Height,DurationMilliseconds,CreatedAtUtc,Availability,FileCreatedAtUtc,FileModifiedAtUtc,LastSeenAtUtc,SuggestedGameId)
                VALUES($id,$kind,'ExternalReference',$path,NULL,NULL,$mime,$size,$width,$height,NULL,$created,'LocalReady',$fileCreated,$fileModified,$seen,$suggested)
                ON CONFLICT(Id) DO UPDATE SET LocalPath=excluded.LocalPath,MimeType=excluded.MimeType,SizeBytes=excluded.SizeBytes,
                    Width=excluded.Width,Height=excluded.Height,Availability='LocalReady',FileCreatedAtUtc=excluded.FileCreatedAtUtc,
                    FileModifiedAtUtc=excluded.FileModifiedAtUtc,LastSeenAtUtc=excluded.LastSeenAtUtc,
                    SuggestedGameId=excluded.SuggestedGameId;
                """;
            save.Parameters.AddWithValue("$id", asset.Id); save.Parameters.AddWithValue("$kind", asset.Kind.ToString());
            save.Parameters.AddWithValue("$path", NormalizeCatalogPath(asset.LocalPath)); save.Parameters.AddWithValue("$mime", (object?)asset.MimeType ?? DBNull.Value);
            save.Parameters.AddWithValue("$size", (object?)asset.SizeBytes ?? DBNull.Value); save.Parameters.AddWithValue("$width", (object?)asset.Width ?? DBNull.Value);
            save.Parameters.AddWithValue("$height", (object?)asset.Height ?? DBNull.Value); save.Parameters.AddWithValue("$created", asset.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            save.Parameters.AddWithValue("$fileCreated", FormatUtc(asset.FileCreatedAtUtc)); save.Parameters.AddWithValue("$fileModified", FormatUtc(asset.FileModifiedAtUtc));
            save.Parameters.AddWithValue("$seen", scanSeenAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            save.Parameters.AddWithValue("$suggested", (object?)item.SuggestedGameId ?? DBNull.Value);
            await save.ExecuteNonQueryAsync(ct);
            if (item.AssociatedGameId is { } gameId)
            {
                await using var link = connection.CreateCommand(); link.Transaction = tx;
                link.CommandText = """
                    INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision)
                    SELECT $game,$copy,$asset,'Personal','local',$asset,0,0,0
                    WHERE NOT EXISTS(SELECT 1 FROM GameMediaLinks WHERE AssetId=$asset AND Provider='Personal');
                    """;
                link.Parameters.AddWithValue("$game", gameId); link.Parameters.AddWithValue("$copy", (object?)item.GameCopyId ?? DBNull.Value);
                link.Parameters.AddWithValue("$asset", asset.Id);
                await link.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
    }

    public async Task CompletePersonalMediaScanAsync(long folderId, string rootPath, DateTimeOffset scanStartedAtUtc,
        bool complete, bool rootMissing, CancellationToken ct = default, bool removeDeletedClips = false)
    {
        var root = NormalizeCatalogPath(rootPath);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var stamp = scanStartedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var status = rootMissing ? "Missing" : complete ? "Ready" : "Partial";
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        // Catalogs built before the scan skipped Steam's screenshots\thumbnails folders still hold those copies: they go from the index
        // (the files stay where they are).
        await using (var thumbnails = connection.CreateCommand())
        {
            thumbnails.Transaction = tx;
            thumbnails.CommandText = """
                DELETE FROM GameMediaLinks WHERE Provider='Personal' AND AssetId IN
                  (SELECT Id FROM MediaAssets WHERE Kind='PersonalScreenshot' AND StorageKind='ExternalReference' AND LocalPath LIKE '%\screenshots\thumbnails\%');
                DELETE FROM MediaAssets WHERE Kind='PersonalScreenshot' AND StorageKind='ExternalReference' AND LocalPath LIKE '%\screenshots\thumbnails\%';
                """;
            await thumbnails.ExecuteNonQueryAsync(ct);
        }
        if (rootMissing || complete)
        {
            await using var missing = connection.CreateCommand(); missing.Transaction = tx;
            missing.CommandText = $"""
                UPDATE MediaAssets SET Availability='Missing'
                WHERE Kind IN ('PersonalScreenshot','PersonalClip') AND LocalPath IS NOT NULL
                  AND substr(LocalPath,1,length($prefix))=$prefix COLLATE {MediaPathCollation}
                  AND ($missing=1 OR LastSeenAtUtc IS NULL OR LastSeenAtUtc<$scanStarted);
                """;
            missing.Parameters.AddWithValue("$prefix", prefix); missing.Parameters.AddWithValue("$missing", rootMissing ? 1 : 0); missing.Parameters.AddWithValue("$scanStarted", stamp);
            await missing.ExecuteNonQueryAsync(ct);
        }
        if (complete && !rootMissing && removeDeletedClips && Directory.Exists(root))
            await RemoveDeletedPersonalClipsAsync(connection, tx, root, prefix, ct);
        await using var folder = connection.CreateCommand(); folder.Transaction = tx;
        folder.CommandText = "UPDATE MediaWatchedFolders SET LastScannedAtUtc=$at,LastScanStatus=$status WHERE Id=$id;";
        folder.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        folder.Parameters.AddWithValue("$status", status); folder.Parameters.AddWithValue("$id", folderId);
        await folder.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static async Task RemoveDeletedPersonalClipsAsync(SqliteConnection connection, SqliteTransaction tx,
        string root, string prefix, CancellationToken ct)
    {
        // An unseen file may be excluded or inaccessible. Only prune clips confirmed absent.
        var deletedIds = new List<string>();
        await using (var candidates = connection.CreateCommand())
        {
            candidates.Transaction = tx;
            candidates.CommandText = $"""
                SELECT Id, LocalPath FROM MediaAssets
                WHERE Kind='PersonalClip' AND StorageKind='ExternalReference' AND Availability='Missing'
                  AND substr(LocalPath,1,length($prefix))=$prefix COLLATE {MediaPathCollation};
                """;
            candidates.Parameters.AddWithValue("$prefix", prefix);
            await using var reader = await candidates.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                try { _ = File.GetAttributes(reader.GetString(1)); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    deletedIds.Add(reader.GetString(0));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        if (deletedIds.Count == 0 || !Directory.Exists(root)) return;

        await using var remove = connection.CreateCommand();
        remove.Transaction = tx;
        remove.CommandText = """
            DELETE FROM GameMediaLinks WHERE AssetId=$id;
            DELETE FROM MediaAssets WHERE Id=$id;
            """;
        var id = remove.Parameters.AddWithValue("$id", "");
        foreach (var deletedId in deletedIds)
        {
            id.Value = deletedId;
            await remove.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task AssociatePersonalMediaAsync(string assetId, long? gameId, long? gameCopyId = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        await using (var verify = connection.CreateCommand())
        {
            verify.Transaction = tx; verify.CommandText = "SELECT COUNT(*) FROM MediaAssets WHERE Id=$asset AND Kind IN ('PersonalScreenshot','PersonalClip');";
            verify.Parameters.AddWithValue("$asset", assetId);
            if (Convert.ToInt32(await verify.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 1) throw new InvalidOperationException("La captura ya no está en el catálogo.");
        }
        await using (var remove = connection.CreateCommand())
        {
            remove.Transaction = tx; remove.CommandText = "DELETE FROM GameMediaLinks WHERE AssetId=$asset AND Provider='Personal';";
            remove.Parameters.AddWithValue("$asset", assetId); await remove.ExecuteNonQueryAsync(ct);
        }
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = tx; update.CommandText = "UPDATE MediaAssets SET SuggestedGameId=$game WHERE Id=$asset;";
            update.Parameters.AddWithValue("$game", (object?)gameId ?? DBNull.Value); update.Parameters.AddWithValue("$asset", assetId);
            await update.ExecuteNonQueryAsync(ct);
        }
        if (gameId.HasValue)
        {
            await using var link = connection.CreateCommand(); link.Transaction = tx;
            link.CommandText = """
                INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision)
                VALUES($game,$copy,$asset,'Personal','local',$asset,0,0,0);
                """;
            link.Parameters.AddWithValue("$game", gameId.Value); link.Parameters.AddWithValue("$copy", (object?)gameCopyId ?? DBNull.Value); link.Parameters.AddWithValue("$asset", assetId);
            await link.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task RemovePersonalMediaFromCatalogAsync(string assetId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        await using (var links = connection.CreateCommand())
        {
            links.Transaction = tx; links.CommandText = "DELETE FROM GameMediaLinks WHERE AssetId=$asset AND EXISTS(SELECT 1 FROM MediaAssets a WHERE a.Id=$asset AND a.Kind IN ('PersonalScreenshot','PersonalClip'));";
            links.Parameters.AddWithValue("$asset", assetId); await links.ExecuteNonQueryAsync(ct);
        }
        await using var asset = connection.CreateCommand(); asset.Transaction = tx;
        asset.CommandText = "DELETE FROM MediaAssets WHERE Id=$asset AND Kind IN ('PersonalScreenshot','PersonalClip');";
        asset.Parameters.AddWithValue("$asset", assetId); await asset.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void BindPersonalQuery(SqliteCommand command, PersonalMediaQuery query)
    {
        if (query.GameId.HasValue) command.Parameters.AddWithValue("$game", query.GameId.Value);
        if (query.FromUtc.HasValue) command.Parameters.AddWithValue("$from", query.FromUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (query.ToUtc.HasValue) command.Parameters.AddWithValue("$to", query.ToUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    private static string NormalizeCatalogPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Se requiere una ruta absoluta.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string? FormatUtc(DateTimeOffset? date) => date?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParsePersonalUtc(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static DateTimeOffset? ReadNullableUtc(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : ParsePersonalUtc(reader.GetString(index));
    private static string? ReadNullableString(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long? ReadNullableInt64(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
    private static int? ReadNullableInt32(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
}
