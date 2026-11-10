using LauncherLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<long> SetMediaSourceAsync(long gameId, string provider, string productId, CancellationToken ct = default)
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
            if (Convert.ToInt64(matches, CultureInfo.InvariantCulture) == 0)
                throw new InvalidOperationException("El producto no corresponde a una copia Steam del juego.");
            provider = "Steam";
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

    public async Task<long> SaveMediaAsync(MediaQueryContext context, MediaAsset asset, MediaCandidate candidate, bool pinned, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Kind != asset.Kind || candidate.Provider != context.Provider || candidate.ExternalProductId != context.ExternalProductId)
            throw new ArgumentException("El medio no corresponde a la asociación seleccionada.");
        if (asset.Availability == MediaAvailability.LocalReady && (string.IsNullOrWhiteSpace(asset.LocalPath) || !Path.IsPathFullyQualified(asset.LocalPath) || !File.Exists(asset.LocalPath)))
            throw new ArgumentException("El medio local no está disponible.");
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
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
        if (!string.Equals(context.LibraryIdentity, await ReadMetadataLibraryIdentityAsync(connection, tx, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió durante la preparación del medio.");
        var (product, revision) = await ReadMediaSourceAsync(connection, tx, context.GameId, context.GameCopyId, context.Provider, ct);
        if (product != context.ExternalProductId || revision != context.AssociationRevision)
            throw new InvalidOperationException("La asociación cambió durante la preparación del medio.");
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

    private static async Task<(string Product, long Revision)> ReadMediaSourceAsync(SqliteConnection connection, SqliteTransaction tx,
        long gameId, long? copyId, string provider, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = provider == "IGDB"
            ? "SELECT AssociatedExternalId,Revision FROM GameMetadata WHERE GameId=$game AND AssociatedProvider='IGDB' AND AssociatedExternalId IS NOT NULL;"
            : "SELECT ExternalProductId,Revision FROM MediaSourceBindings WHERE GameId=$game AND Provider=$provider;";
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No existe una fuente confirmada para este juego.");
        var product = reader.GetString(0); var revision = reader.GetInt64(1);
        await reader.DisposeAsync();
        if (copyId is not null)
        {
            var valid = await ScalarAsync(connection, tx,
                "SELECT COUNT(*) FROM GameCopies WHERE Id=$copy AND GameId=$game AND IsRetired=0 AND ($provider<>'Steam' OR (Store='Steam' AND ExternalId=$product));",
                ct, ("$copy", copyId.Value), ("$game", gameId), ("$provider", provider), ("$product", product));
            if (Convert.ToInt64(valid, CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("La copia ya no pertenece al juego o a la fuente seleccionada.");
        }
        return (product, revision);
    }
}
