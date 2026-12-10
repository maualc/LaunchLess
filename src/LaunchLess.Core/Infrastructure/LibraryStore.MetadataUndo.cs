using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private static async Task SaveMetadataBatchUndoAsync(SqliteConnection connection, SqliteTransaction transaction,
        MetadataPreviewItem item, string batchId, string? cover, CancellationToken ct)
    {
        await using var command = DatabaseMigrations.Command(connection, transaction);
        command.CommandText = """
            DELETE FROM GameMetadataBatchUndo WHERE CreatedAtUtc < $cutoff;
            INSERT INTO GameMetadataBatchUndo(BatchId,GameId,AppliedRevision,FieldsJson,ImagesJson,CoverBefore,CoverAfter,CreatedAtUtc)
            VALUES($batch,$game,$revision,
                (SELECT json_group_array(json_object('slot',Field,'value',Value,'source',Source,
                    'external',ProviderId,'observed',ObservedAtUtc,'manual',IsManualOverride,'key',ProviderKey,'pin',PinnedProvider))
                 FROM GameMetadataFields WHERE GameId=$game),
                (SELECT json_group_array(json_object('slot',Role,'path',LocalPath,'source',Source,
                    'url',ProviderUrl,'manual',IsManual,'updated',UpdatedAtUtc,
                    'x',FocusX,'y',FocusY,'zoom',Zoom,'scrim',Scrim,'key',ProviderKey,'external',ProviderId,'pin',PinnedProvider))
                 FROM GameMetadataMedia WHERE GameId=$game),$before,$after,$now);
            """;
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$batch", batchId);
        command.Parameters.AddWithValue("$game", item.GameId);
        command.Parameters.AddWithValue("$revision", item.ExpectedRevision + 1);
        command.Parameters.AddWithValue("$before", (object?)cover ?? DBNull.Value);
        var clearsCover = item.Edit.Images.TryGetValue(MetadataImageRole.Cover, out var edit)
            && !edit.UseAutomaticSource && edit.Action != MetadataChangeAction.Keep;
        command.Parameters.AddWithValue("$after", clearsCover ? DBNull.Value : (object?)cover ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", UtcNow());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<MetadataApplyReport> UndoMetadataBatchAsync(string batchId, string identity, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (!string.Equals(identity, await ReadMetadataLibraryIdentityAsync(connection, transaction, ct), StringComparison.Ordinal))
            throw new InvalidOperationException("La biblioteca cambió. El lote pertenece a otra revisión.");

        var items = new List<(long GameId, string Title, bool IsCurrent)>();
        await using (var read = DatabaseMigrations.Command(connection, transaction))
        {
            read.CommandText = """
                SELECT g.Id,g.Title,m.Revision=u.AppliedRevision AND g.CoverPath IS u.CoverAfter
                FROM GameMetadataBatchUndo u JOIN Games g ON g.Id=u.GameId JOIN GameMetadata m ON m.GameId=g.Id
                WHERE u.BatchId=$batch AND u.CreatedAtUtc >= $cutoff;
                """;
            read.Parameters.AddWithValue("$batch", batchId);
            read.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) items.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0));
        }
        var results = new List<MetadataApplyItemResult>(items.Count);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (!item.IsCurrent)
            {
                results.Add(new(item.GameId, item.Title, MetadataApplyState.Conflict, "Esta ficha cambió después del lote."));
                continue;
            }
            await using var restore = DatabaseMigrations.Command(connection, transaction);
            restore.CommandText = """
                DELETE FROM GameMetadataFields WHERE GameId=$game;
                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider)
                SELECT $game,json_extract(j.value,'$.slot'),json_extract(j.value,'$.value'),json_extract(j.value,'$.source'),
                    json_extract(j.value,'$.external'),json_extract(j.value,'$.observed'),json_extract(j.value,'$.manual'),
                    json_extract(j.value,'$.key'),json_extract(j.value,'$.pin')
                FROM GameMetadataBatchUndo u,json_each(u.FieldsJson) j WHERE u.BatchId=$batch AND u.GameId=$game;
                DELETE FROM GameMetadataMedia WHERE GameId=$game;
                INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,
                    ProviderKey,ProviderId,PinnedProvider)
                SELECT $game,json_extract(j.value,'$.slot'),json_extract(j.value,'$.path'),json_extract(j.value,'$.source'),
                    json_extract(j.value,'$.url'),json_extract(j.value,'$.manual'),json_extract(j.value,'$.updated'),
                    json_extract(j.value,'$.x'),json_extract(j.value,'$.y'),json_extract(j.value,'$.zoom'),json_extract(j.value,'$.scrim'),
                    json_extract(j.value,'$.key'),json_extract(j.value,'$.external'),json_extract(j.value,'$.pin')
                FROM GameMetadataBatchUndo u,json_each(u.ImagesJson) j WHERE u.BatchId=$batch AND u.GameId=$game;
                UPDATE Games SET CoverPath=(SELECT CoverBefore FROM GameMetadataBatchUndo WHERE BatchId=$batch AND GameId=$game)
                    WHERE Id=$game;
                UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;
                DELETE FROM GameMetadataBatchUndo WHERE BatchId=$batch AND GameId=$game;
                """;
            restore.Parameters.AddWithValue("$game", item.GameId);
            restore.Parameters.AddWithValue("$batch", batchId);
            restore.Parameters.AddWithValue("$now", UtcNow());
            await restore.ExecuteNonQueryAsync(ct);
            results.Add(new(item.GameId, item.Title, MetadataApplyState.Applied));
        }
        await transaction.CommitAsync(ct);
        if (results.Any(item => item.State == MetadataApplyState.Applied)) MarkLibraryChanged();
        return new(results);
    }
}
