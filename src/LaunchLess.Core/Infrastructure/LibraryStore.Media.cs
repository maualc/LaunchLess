using LaunchLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

internal sealed record ManagedMediaLocation(string AssetId, GameMediaKind Kind, string? LocalPath, string? ContentHash, MediaAvailability Availability);
internal sealed record MediaLocationUpdate(string AssetId, string OldPath, string Hash, string NewPath);
internal sealed record MediaStorageEntry(string AssetId, GameMediaKind Kind, MediaStorageKind StorageKind, string? LocalPath, string? ContentHash, long? SizeBytes, bool IsLinked, bool IsPinned);
internal sealed record MediaCacheCleanupPreview(int AssetCount, long OriginalBytes, int ProtectedAssetCount);
internal sealed record MediaCacheCleanupPlan(int AssetCount, IReadOnlySet<string> ThumbnailHashes);

public sealed partial class LibraryStore
{
    internal async Task<(string Identity, IReadOnlyList<ManagedMediaLocation> Assets)> GetManagedMediaForRelocationAsync(CancellationToken ct)
    {
        var identity = await GetMetadataLibraryIdentityAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (!string.Equals(identity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la preparación de los medios.");
        var assets = new List<ManagedMediaLocation>();
        await using var query = connection.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT Id,Kind,LocalPath,ContentHash,Availability FROM MediaAssets a WHERE StorageKind='Managed' AND Availability IN ('LocalReady','Missing') AND EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id) ORDER BY Id;";
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                assets.Add(new ManagedMediaLocation(reader.GetString(0), Enum.Parse<GameMediaKind>(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), Enum.Parse<MediaAvailability>(reader.GetString(4))));
        await tx.CommitAsync(ct);
        return (identity, assets);
    }

    internal async Task CommitMediaRelocationAsync(string identity, string destinationRoot, IReadOnlyList<MediaLocationUpdate> updates, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        if (!string.Equals(identity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la copia de medios.");
        var savedRoot = await ScalarAsync(connection, tx, "SELECT Value FROM Preferences WHERE Key=$key;", ct,
            ("$key", MediaStorageLocation.RootPreference)) as string;
        var currentRoot = string.IsNullOrWhiteSpace(savedRoot) ? MediaStorageLocation.DefaultRoot(DatabasePath) : savedRoot;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentRoot)), destinationRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La carpeta de medios cambió durante la copia.");
        foreach (var item in updates)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(item.NewPath)) throw new IOException("Falta un archivo multimedia copiado.");
            await using var update = connection.CreateCommand(); update.Transaction = tx;
            update.CommandText = "UPDATE MediaAssets SET LocalPath=$new WHERE Id=$id AND LocalPath=$old AND ContentHash=$hash AND StorageKind='Managed' AND Availability='LocalReady' AND EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=MediaAssets.Id);";
            update.Parameters.AddWithValue("$new", item.NewPath); update.Parameters.AddWithValue("$id", item.AssetId);
            update.Parameters.AddWithValue("$old", item.OldPath); update.Parameters.AddWithValue("$hash", item.Hash);
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Un medio cambió durante la copia; vuelve a intentarlo.");
        }
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
    }
    public async Task<IReadOnlyList<MediaSourceBinding>> GetMediaSourcesAsync(long gameId, CancellationToken ct = default)
    {
        var result = new List<MediaSourceBinding>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Provider,ExternalProductId,Revision,ConfirmedAtUtc FROM MediaSourceBindings WHERE GameId=$game ORDER BY Provider;";
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MediaSourceBinding(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return result;
    }

    public async Task<IReadOnlyList<GameMediaEntry>> GetGameMediaPageAsync(long gameId, int offset, int limit, CancellationToken ct = default)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 101) throw new ArgumentOutOfRangeException(nameof(limit));
        var result = new List<GameMediaEntry>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.Id,l.GameId,l.GameCopyId,l.AssetId,l.Provider,l.ExternalProductId,l.ProviderMediaId,l.SortOrder,l.IsPinned,l.AssociationRevision,
                   a.Kind,a.StorageKind,a.LocalPath,a.SourceUri,a.ContentHash,a.MimeType,a.SizeBytes,a.Width,a.Height,a.DurationMilliseconds,a.CreatedAtUtc,a.Availability,
                   a.FileCreatedAtUtc,a.FileModifiedAtUtc
            FROM GameMediaLinks l JOIN MediaAssets a ON a.Id=l.AssetId WHERE l.GameId=$game ORDER BY l.SortOrder,l.Id LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$limit", limit); command.Parameters.AddWithValue("$offset", offset);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var link = new GameMediaLink(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7), reader.GetInt64(8) != 0, reader.GetInt64(9));
            Uri? uri = null;
            if (!reader.IsDBNull(13)) Uri.TryCreate(reader.GetString(13), UriKind.Absolute, out uri);
            var localPath = reader.IsDBNull(12) ? null : reader.GetString(12);
            var storageKind = Enum.Parse<MediaStorageKind>(reader.GetString(11));
            var availability = Enum.Parse<MediaAvailability>(reader.GetString(21));
            if (availability == MediaAvailability.LocalReady && (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)))
                availability = MediaAvailability.Missing;
            else if (storageKind == MediaStorageKind.ExternalReference && availability == MediaAvailability.Missing
                && !string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath)) availability = MediaAvailability.LocalReady;
            var asset = new MediaAsset(link.AssetId, Enum.Parse<GameMediaKind>(reader.GetString(10)), storageKind,
                localPath, uri, reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetInt64(16), reader.IsDBNull(17) ? null : reader.GetInt32(17), reader.IsDBNull(18) ? null : reader.GetInt32(18),
                reader.IsDBNull(19) ? null : reader.GetInt64(19), DateTimeOffset.Parse(reader.GetString(20), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                availability,
                reader.IsDBNull(22) ? null : DateTimeOffset.Parse(reader.GetString(22), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(23) ? null : DateTimeOffset.Parse(reader.GetString(23), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            result.Add(new GameMediaEntry(link, asset));
        }
        return result;
    }

    internal async Task<IReadOnlyList<MediaStorageEntry>> GetMediaStorageEntriesAsync(CancellationToken ct = default)
    {
        var result = new List<MediaStorageEntry>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.Id,a.Kind,a.StorageKind,a.LocalPath,a.ContentHash,a.SizeBytes,
                   EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id),
                   EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id AND l.IsPinned=1)
            FROM MediaAssets a WHERE a.LocalPath IS NOT NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MediaStorageEntry(reader.GetString(0), Enum.Parse<GameMediaKind>(reader.GetString(1)),
                Enum.Parse<MediaStorageKind>(reader.GetString(2)), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetInt64(6) != 0, reader.GetInt64(7) != 0));
        return result;
    }

    internal async Task<MediaCacheCleanupPreview> GetMediaCacheCleanupPreviewAsync(GameMediaKind kind,
        IReadOnlyList<string> managedRoots, CancellationToken ct = default)
    {
        ValidateClearableMediaKind(kind);
        var candidates = await GetMediaCleanupCandidatesAsync(kind, managedRoots, ct);
        var active = candidates.Where(candidate => !candidate.IsProtected).ToArray();
        var bytes = 0L;
        foreach (var path in active.Select(candidate => candidate.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { if (File.Exists(path)) bytes = checked(bytes + new FileInfo(path).Length); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return new MediaCacheCleanupPreview(active.Length, bytes, candidates.Count(candidate => candidate.IsProtected));
    }

    internal async Task<MediaCacheCleanupPlan> ClearManagedMediaCacheAsync(GameMediaKind kind,
        IReadOnlyList<string> managedRoots, Func<string, bool> tryDeleteOriginal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tryDeleteOriginal);
        ValidateClearableMediaKind(kind);
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        var candidates = await GetMediaCleanupCandidatesAsync(connection, tx, kind, managedRoots, ct);
        var removable = candidates.Where(candidate => !candidate.IsProtected).ToArray();
        var removableIds = removable.Select(candidate => candidate.AssetId).ToHashSet(StringComparer.Ordinal);
        var retainedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retainedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var retained = connection.CreateCommand())
        {
            retained.Transaction = tx;
            retained.CommandText = "SELECT Id,LocalPath,ContentHash FROM MediaAssets WHERE LocalPath IS NOT NULL;";
            await using var reader = await retained.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (removableIds.Contains(reader.GetString(0))) continue;
                var path = reader.GetString(1);
                if (Path.IsPathFullyQualified(path)) retainedPaths.Add(Path.GetFullPath(path));
                if (!reader.IsDBNull(2)) retainedHashes.Add(reader.GetString(2));
            }
        }

        var deletedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in removable.GroupBy(candidate => Path.GetFullPath(candidate.LocalPath), StringComparer.OrdinalIgnoreCase)
                     .Select(group => group.First()))
        {
            var path = Path.GetFullPath(candidate.LocalPath);
            if (retainedPaths.Contains(path)) deletedPaths.Add(path); // Clear only this asset's reference; another asset still owns the file.
            else if (IsManagedOriginalPath(path, candidate.ContentHash, managedRoots) && tryDeleteOriginal(path)) deletedPaths.Add(path);
        }

        var removed = 0;
        foreach (var candidate in removable.Where(candidate => deletedPaths.Contains(Path.GetFullPath(candidate.LocalPath))))
        {
            await using var update = connection.CreateCommand(); update.Transaction = tx;
            update.CommandText = """
                UPDATE MediaAssets SET LocalPath=NULL,Availability=CASE
                    WHEN SourceUri IS NOT NULL OR EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=MediaAssets.Id AND l.ProviderMediaId IS NOT NULL)
                    THEN 'RemoteOnly' ELSE 'Unavailable' END
                WHERE Id=$id AND Kind=$kind AND StorageKind='Managed' AND LocalPath=$path
                  AND NOT EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=MediaAssets.Id AND (l.IsPinned=1 OR l.Provider='Manual'));
                """;
            update.Parameters.AddWithValue("$id", candidate.AssetId); update.Parameters.AddWithValue("$kind", kind.ToString());
            update.Parameters.AddWithValue("$path", candidate.LocalPath);
            removed += await update.ExecuteNonQueryAsync(ct);
        }
        var currentHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var retained = connection.CreateCommand())
        {
            retained.Transaction = tx;
            retained.CommandText = "SELECT ContentHash FROM MediaAssets WHERE ContentHash IS NOT NULL AND LocalPath IS NOT NULL;";
            await using var reader = await retained.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) currentHashes.Add(reader.GetString(0));
        }
        var hashes = removable.Where(candidate => deletedPaths.Contains(Path.GetFullPath(candidate.LocalPath)))
            .Select(candidate => candidate.ContentHash).Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Select(hash => hash!).Distinct(StringComparer.OrdinalIgnoreCase).Where(hash => !currentHashes.Contains(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await tx.CommitAsync(CancellationToken.None);
        return new MediaCacheCleanupPlan(removed, hashes);
    }

    private async Task<List<MediaCleanupCandidate>> GetMediaCleanupCandidatesAsync(GameMediaKind kind,
        IReadOnlyList<string> managedRoots, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        await FillMediaCleanupQueryAsync(command, null, kind, managedRoots, ct);
        var result = new List<MediaCleanupCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var path = reader.GetString(1);
            var hash = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!IsManagedOriginalPath(path, hash, managedRoots)) continue;
            result.Add(new MediaCleanupCandidate(reader.GetString(0), path, hash, reader.GetInt64(3) != 0));
        }
        return result;
    }

    private async Task<List<MediaCleanupCandidate>> GetMediaCleanupCandidatesAsync(SqliteConnection connection,
        SqliteTransaction tx, GameMediaKind kind, IReadOnlyList<string> managedRoots, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        await FillMediaCleanupQueryAsync(command, tx, kind, managedRoots, ct);
        var result = new List<MediaCleanupCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var path = reader.GetString(1);
            var hash = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!IsManagedOriginalPath(path, hash, managedRoots)) continue;
            result.Add(new MediaCleanupCandidate(reader.GetString(0), path, hash, reader.GetInt64(3) != 0));
        }
        return result;
    }

    private static Task FillMediaCleanupQueryAsync(SqliteCommand command, SqliteTransaction? tx, GameMediaKind kind,
        IReadOnlyList<string> managedRoots, CancellationToken ct)
    {
        command.Transaction = tx;
        command.CommandText = """
            SELECT a.Id,a.LocalPath,a.ContentHash,EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id AND (l.IsPinned=1 OR l.Provider='Manual'))
            FROM MediaAssets a WHERE a.Kind=$kind AND a.StorageKind='Managed' AND a.LocalPath IS NOT NULL
              AND EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id);
            """;
        command.Parameters.AddWithValue("$kind", kind.ToString());
        return Task.CompletedTask;
    }

    private static void ValidateClearableMediaKind(GameMediaKind kind)
    {
        if (kind is not (GameMediaKind.PromotionalScreenshot or GameMediaKind.Trailer or GameMediaKind.Music))
            throw new InvalidOperationException("La limpieza no elimina capturas personales ni clips personales.");
    }

    private static bool IsManagedOriginalPath(string path, string? contentHash, IReadOnlyList<string> managedRoots)
    {
        if (!Path.IsPathFullyQualified(path) || string.IsNullOrWhiteSpace(contentHash)) return false;
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return false;
        var name = Path.GetFileName(full);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        if (stem.Length != 64 || !stem.All(Uri.IsHexDigit) || !string.Equals(stem, contentHash, StringComparison.OrdinalIgnoreCase)
            || extension is not (".png" or ".jpg" or ".bmp" or ".gif" or ".mp4" or ".webm" or ".lltrailer")) return false;
        return managedRoots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, "Originals"))),
            Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase));
    }

    private sealed record MediaCleanupCandidate(string AssetId, string LocalPath, string? ContentHash, bool IsProtected);

    public async Task<long> SetMediaSourceAsync(long gameId, string provider, string productId, CancellationToken ct = default, bool exactSteamTitleMatch = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        if (string.Equals(provider, "IGDB", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La asociación IGDB se administra en metadatos.");
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase))
        {
            var matches = await ScalarAsync(connection, tx, "SELECT COUNT(*) FROM GameCopies WHERE GameId=$game AND Store='Steam' AND ExternalId=$product AND IsRetired=0;", ct, ("$game", gameId), ("$product", productId));
            if (Convert.ToInt64(matches, CultureInfo.InvariantCulture) == 0 && !exactSteamTitleMatch)
                throw new InvalidOperationException("El producto no corresponde a una copia Steam del juego.");
            provider = "Steam";
            if (exactSteamTitleMatch && await ScalarAsync(connection, tx,
                    "SELECT Revision FROM MediaSourceBindings WHERE GameId=$game AND Provider='Steam';",
                    ct, ("$game", gameId)) is long existingRevision)
            {
                await tx.CommitAsync(ct);
                return existingRevision;
            }
        }
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO MediaSourceBindings(GameId,Provider,ExternalProductId,Revision,ConfirmedAtUtc)
            VALUES($game,$provider,$product,1,$now)
            ON CONFLICT(GameId,Provider) DO UPDATE SET ExternalProductId=excluded.ExternalProductId,
                Revision=MediaSourceBindings.Revision+1,ConfirmedAtUtc=excluded.ConfirmedAtUtc
            RETURNING Revision;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$product", productId);
        command.Parameters.AddWithValue("$now", UtcNow());
        var revision = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await tx.CommitAsync(ct);
        return revision;
    }

    public async Task<MediaQueryContext> CaptureMediaQueryAsync(long gameId, long? copyId, string provider, CancellationToken ct = default)
    {
        var identity = await GetMetadataLibraryIdentityAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (!string.Equals(identity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la consulta.");
        var (product, revision) = await ReadMediaSourceAsync(connection, tx, gameId, copyId, provider, ct);
        await tx.CommitAsync(ct);
        return new MediaQueryContext(identity, gameId, copyId, provider, product, revision);
    }

    internal async Task<(string? CoverUrl, string? BackgroundUrl)?> FillXboxStoreArtworkAsync(
        MediaQueryContext context, string? cover, string? background, CancellationToken ct)
    {
        if (context.Provider != XboxStoreMediaProvider.ProviderName || context.GameCopyId is not { } copyId
            || cover is null && background is null) return null;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, transaction, ct);
        if (!string.Equals(context.LibraryIdentity, await ReadMetadataLibraryIdentityAsync(connection, transaction, ct), StringComparison.Ordinal))
            return null;
        var (product, _) = await ReadMediaSourceAsync(connection, transaction, context.GameId, copyId, context.Provider, ct);
        if (product != context.ExternalProductId) return null;
        await using var command = EpicCommand(connection, transaction, """
            UPDATE GameCopies
            SET CoverUrl=COALESCE(NULLIF(trim(CoverUrl),''),$cover),
                BackgroundUrl=COALESCE(NULLIF(trim(BackgroundUrl),''),$background)
            WHERE Id=$copy AND GameId=$game AND Store='Xbox' AND IsRetired=0
            RETURNING CoverUrl,BackgroundUrl;
            """, ("$copy", copyId), ("$game", context.GameId), ("$cover", cover), ("$background", background));
        (string?, string?)? artwork = null;
        await using (var row = await command.ExecuteReaderAsync(ct))
            if (await row.ReadAsync(ct))
                artwork = (row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1));
        await transaction.CommitAsync(ct);
        return artwork;
    }

    public async Task<long> SaveMediaAsync(MediaQueryContext context, MediaAsset asset, MediaCandidate candidate, bool pinned, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Kind != asset.Kind || candidate.Provider != context.Provider || candidate.ExternalProductId != context.ExternalProductId)
            throw new ArgumentException("El medio no corresponde a la asociación seleccionada.");
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        if (asset.Availability == MediaAvailability.LocalReady && (string.IsNullOrWhiteSpace(asset.LocalPath) || !Path.IsPathFullyQualified(asset.LocalPath) || !File.Exists(asset.LocalPath)))
            throw new ArgumentException("El medio local no está disponible.");
        if (!string.Equals(context.LibraryIdentity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la preparación del medio.");
        var (product, revision) = await ReadMediaSourceAsync(connection, tx, context.GameId, context.GameCopyId, context.Provider, ct);
        if (product != context.ExternalProductId || revision != context.AssociationRevision)
            throw new InvalidOperationException("La asociación cambió durante la preparación del medio.");
        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,SourceUri,ContentHash,MimeType,SizeBytes,Width,Height,DurationMilliseconds,CreatedAtUtc,Availability)
            VALUES($id,$kind,$storage,$path,$uri,$hash,$mime,$size,$width,$height,$duration,$created,$availability);
            INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision)
            VALUES($game,$copy,$id,$provider,$product,$media,$sort,$pinned,$revision);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$id", asset.Id);
        insert.Parameters.AddWithValue("$kind", asset.Kind.ToString());
        insert.Parameters.AddWithValue("$storage", asset.StorageKind.ToString());
        insert.Parameters.AddWithValue("$path", (object?)asset.LocalPath ?? DBNull.Value);
        insert.Parameters.AddWithValue("$uri", (object?)asset.SourceUri?.ToString() ?? DBNull.Value);
        insert.Parameters.AddWithValue("$hash", (object?)asset.ContentHash ?? DBNull.Value);
        insert.Parameters.AddWithValue("$mime", (object?)asset.MimeType ?? DBNull.Value);
        insert.Parameters.AddWithValue("$size", (object?)asset.SizeBytes ?? DBNull.Value);
        insert.Parameters.AddWithValue("$width", (object?)asset.Width ?? DBNull.Value);
        insert.Parameters.AddWithValue("$height", (object?)asset.Height ?? DBNull.Value);
        insert.Parameters.AddWithValue("$duration", (object?)asset.DurationMilliseconds ?? DBNull.Value);
        insert.Parameters.AddWithValue("$created", asset.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        insert.Parameters.AddWithValue("$availability", asset.Availability.ToString());
        insert.Parameters.AddWithValue("$game", context.GameId);
        insert.Parameters.AddWithValue("$copy", (object?)context.GameCopyId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$provider", context.Provider);
        insert.Parameters.AddWithValue("$product", context.ExternalProductId);
        insert.Parameters.AddWithValue("$media", (object?)candidate.ProviderMediaId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$sort", candidate.SortOrder);
        insert.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
        insert.Parameters.AddWithValue("$revision", revision);
        var linkId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await tx.CommitAsync(ct);
        return linkId;
    }

    public async Task<long> LinkExistingMediaAsync(MediaQueryContext context, string assetId, MediaCandidate candidate, bool pinned, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Provider != context.Provider || candidate.ExternalProductId != context.ExternalProductId)
            throw new ArgumentException("El medio no corresponde a la asociación seleccionada.");
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        if (!string.Equals(context.LibraryIdentity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la preparación del medio.");
        var (product, revision) = await ReadMediaSourceAsync(connection, tx, context.GameId, context.GameCopyId, context.Provider, ct);
        if (product != context.ExternalProductId || revision != context.AssociationRevision)
            throw new InvalidOperationException("La asociación cambió durante la preparación del medio.");
        await using (var readAsset = connection.CreateCommand())
        {
            readAsset.Transaction = tx;
            readAsset.CommandText = "SELECT LocalPath,Availability FROM MediaAssets WHERE Id=$id AND Kind=$kind;";
            readAsset.Parameters.AddWithValue("$id", assetId); readAsset.Parameters.AddWithValue("$kind", candidate.Kind.ToString());
            await using var reader = await readAsset.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No existe un medio compatible para vincular.");
            if (reader.GetString(1) == "LocalReady" && (reader.IsDBNull(0) || !File.Exists(reader.GetString(0))))
                throw new InvalidOperationException("El archivo del medio ya no está disponible.");
        }
        await using var insert = connection.CreateCommand(); insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision)
            SELECT $game,$copy,Id,$provider,$product,$media,$sort,$pinned,$revision FROM MediaAssets WHERE Id=$id AND Kind=$kind;
            SELECT CASE WHEN changes()=1 THEN last_insert_rowid() ELSE NULL END;
            """;
        insert.Parameters.AddWithValue("$game", context.GameId);
        insert.Parameters.AddWithValue("$copy", (object?)context.GameCopyId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$id", assetId);
        insert.Parameters.AddWithValue("$kind", candidate.Kind.ToString());
        insert.Parameters.AddWithValue("$provider", context.Provider);
        insert.Parameters.AddWithValue("$product", context.ExternalProductId);
        insert.Parameters.AddWithValue("$media", (object?)candidate.ProviderMediaId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$sort", candidate.SortOrder);
        insert.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
        insert.Parameters.AddWithValue("$revision", revision);
        var value = await insert.ExecuteScalarAsync(ct);
        if (value is null or DBNull) throw new InvalidOperationException("No existe un medio compatible para vincular.");
        await tx.CommitAsync(ct);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    internal async Task<int> WithManagedMediaReferencesLockedAsync(Func<IReadOnlySet<string>, CancellationToken, IReadOnlyList<string>> collect, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await LockMediaWriterAsync(connection, tx, ct);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = "SELECT LocalPath FROM MediaAssets a WHERE StorageKind='Managed' AND LocalPath IS NOT NULL AND EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=a.Id);";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var path = reader.GetString(0);
                if (Path.IsPathFullyQualified(path)) paths.Add(Path.GetFullPath(path));
            }
        }
        var removed = collect(paths, ct);
        foreach (var path in removed)
        {
            await using var update = connection.CreateCommand(); update.Transaction = tx;
            update.CommandText = "UPDATE MediaAssets SET LocalPath=NULL,Availability=CASE WHEN SourceUri IS NULL THEN 'Unavailable' ELSE 'RemoteOnly' END WHERE StorageKind='Managed' AND LocalPath=$path AND NOT EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=MediaAssets.Id);";
            update.Parameters.AddWithValue("$path", path);
            await update.ExecuteNonQueryAsync(CancellationToken.None);
        }
        await tx.CommitAsync(CancellationToken.None);
        return removed.Count;
    }

    private static async Task LockMediaWriterAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = "UPDATE Preferences SET Value=Value WHERE Key='metadata.libraryIdentity';";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(string Product, long Revision)> ReadMediaSourceAsync(SqliteConnection connection, SqliteTransaction tx,
        long gameId, long? copyId, string provider, CancellationToken ct)
    {
        if (provider == XboxStoreMediaProvider.ProviderName)
        {
            await using var xbox = EpicCommand(connection, tx, """
                SELECT CatalogItemId,ExternalId FROM GameCopies
                WHERE GameId=$game AND Id=$copy AND Store='Xbox' AND IsRetired=0;
                """, ("$game", gameId), ("$copy", copyId));
            await using var copy = await xbox.ExecuteReaderAsync(ct);
            if (await copy.ReadAsync(ct) && XboxStoreMediaProvider.CatalogIdentity(
                copy.IsDBNull(0) ? null : copy.GetString(0), copy.GetString(1)) is { } xboxIdentity)
                return (xboxIdentity, 0);
            throw new InvalidOperationException("No existe una copia de Xbox confirmada para este juego.");
        }

        if (provider == BattleNetScreenshotProvider.ProviderName)
        {
            var battleNetProduct = await ScalarAsync(connection, tx, """
                SELECT ExternalId FROM GameCopies
                WHERE GameId=$game AND Id=$copy AND Store='BattleNet' AND IsRetired=0;
                """, ct, ("$game", gameId), ("$copy", (object?)copyId ?? DBNull.Value)) as string;
            if (battleNetProduct is null)
                throw new InvalidOperationException("No existe una copia de Battle.net confirmada para este juego.");
            return (battleNetProduct, 0);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = provider == "IGDB"
            ? """
                SELECT COALESCE(a.ExternalId,CASE WHEN m.AssociatedProvider='IGDB' THEN m.AssociatedExternalId END),m.Revision
                FROM GameMetadata m LEFT JOIN GameMetadataAssociations a ON a.GameId=m.GameId AND a.Provider='IGDB'
                WHERE m.GameId=$game AND (a.ExternalId IS NOT NULL OR m.AssociatedProvider='IGDB' AND m.AssociatedExternalId IS NOT NULL);
                """
            : "SELECT ExternalProductId,Revision FROM MediaSourceBindings b WHERE GameId=$game AND Provider=$provider ;";
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        string product; long revision;
        if (await reader.ReadAsync(ct)) { product = reader.GetString(0); revision = reader.GetInt64(1); }
        else if (provider == "Epic")
        {
            await reader.DisposeAsync();
            (product, revision) = await ReadEpicCopyNamespaceAsync(connection, tx, gameId, copyId, ct);
        }
        else
        {
            await reader.DisposeAsync();
            if (provider != "Steam") throw new InvalidOperationException("No existe una fuente confirmada para este juego.");
            await using var fallback = connection.CreateCommand(); fallback.Transaction = tx;
            fallback.CommandText = "SELECT ExternalId FROM GameCopies WHERE GameId=$game AND Store='Steam' AND IsRetired=0 AND ExternalId<>'' AND ($copy IS NULL OR Id=$copy) ORDER BY Id LIMIT 2;";
            fallback.Parameters.AddWithValue("$game", gameId); fallback.Parameters.AddWithValue("$copy", (object?)copyId ?? DBNull.Value);
            await using var copies = await fallback.ExecuteReaderAsync(ct);
            if (!await copies.ReadAsync(ct)) throw new InvalidOperationException("No existe una copia Steam confirmada para este juego.");
            product = copies.GetString(0);
            if (await copies.ReadAsync(ct)) throw new InvalidOperationException("Elige una copia Steam para consultar sus medios.");
            revision = 0;
        }
        await reader.DisposeAsync();
        if (copyId is not null)
        {
            var valid = await ScalarAsync(connection, tx,
                "SELECT COUNT(*) FROM GameCopies WHERE Id=$copy AND GameId=$game AND IsRetired=0 AND ($provider<>'Steam' OR (Store='Steam' AND ExternalId=$product)) AND ($provider<>'Epic' OR (Store='Epic' AND ProviderNamespace=$product));",
                ct, ("$copy", copyId.Value), ("$game", gameId), ("$provider", provider), ("$product", product));
            if (Convert.ToInt64(valid, CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("La copia ya no pertenece al juego o a la fuente seleccionada.");
        }
        return (product, revision);
    }

    // The store page of an Epic game is identified by the namespace its library copy already carries.
    private static async Task<(string Product, long Revision)> ReadEpicCopyNamespaceAsync(SqliteConnection connection, SqliteTransaction tx,
        long gameId, long? copyId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            SELECT DISTINCT ProviderNamespace FROM GameCopies
            WHERE GameId=$game AND Store='Epic' AND IsRetired=0 AND ProviderNamespace IS NOT NULL AND ProviderNamespace<>''
              AND ($copy IS NULL OR Id=$copy)
            ORDER BY ProviderNamespace LIMIT 2;
            """;
        command.Parameters.AddWithValue("$game", gameId); command.Parameters.AddWithValue("$copy", (object?)copyId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No existe una copia de Epic confirmada para este juego.");
        var product = reader.GetString(0);
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Elige una copia de Epic para consultar sus medios.");
        return (product, EpicStoreScreenshotProvider.RankingVersion);
    }

    // The first official promotional picture of each game, in the order of its Console Home row (pinned first, then the
    // provider's own order), for the games whose file is still on disk. Console uses it as the game's background.
    internal async Task<IReadOnlyDictionary<long, string>> GetPromotionalBackgroundPathsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<long, string>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.GameId,l.Provider,a.LocalPath
            FROM GameMediaLinks l JOIN MediaAssets a ON a.Id=l.AssetId
            WHERE a.Kind='PromotionalScreenshot' AND a.Availability='LocalReady' AND a.LocalPath IS NOT NULL
            ORDER BY l.GameId,l.IsPinned DESC,l.SortOrder,l.Id;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var gameId = reader.GetInt64(0);
            if (result.ContainsKey(gameId) || !PromotionalMediaProviders.Contains(reader.GetString(1))) continue;
            var path = reader.GetString(2);
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) result[gameId] = path;
        }
        return result;
    }

    // Epic's images stored under an older ranking (see EpicStoreScreenshotProvider.RankingVersion) are forgotten once, so each
    // game chooses its images again the next time it is selected. The files stay until the usual cleanup collects them.
    internal async Task ForgetOutdatedEpicMediaAsync(CancellationToken ct = default)
    {
        const string marker = "media.epicRankingVersion";
        var version = EpicStoreScreenshotProvider.RankingVersion.ToString(CultureInfo.InvariantCulture);
        if (await GetPreferenceAsync(marker, ct) == version) return;
        await using (var connection = await OpenAsync(ct))
        await using (var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct))
        {
            await LockMediaWriterAsync(connection, tx, ct);
            await using var delete = connection.CreateCommand(); delete.Transaction = tx;
            delete.CommandText = "DELETE FROM GameMediaLinks WHERE Provider='Epic' AND IsPinned=0 AND AssociationRevision<$version;";
            delete.Parameters.AddWithValue("$version", EpicStoreScreenshotProvider.RankingVersion);
            await delete.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        await SetPreferenceAsync(marker, version, ct);
    }
}
