using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<string> GetMetadataLibraryIdentityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        string? identity;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity';";
            identity = await read.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (!Guid.TryParseExact(identity, "N", out _))
        {
            identity = Guid.NewGuid().ToString("N");
            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = "INSERT INTO Preferences(Key,Value) VALUES('metadata.libraryIdentity',$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
            save.Parameters.AddWithValue("$value", identity);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return identity;
    }

    public async Task<GameMetadataSnapshot> GetMetadataSnapshotAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var snapshots = await GetMetadataSnapshotsAsync([gameId], cancellationToken);
        return snapshots.TryGetValue(gameId, out var snapshot) ? snapshot : GameMetadataSnapshot.Empty(gameId);
    }

    public async Task<IReadOnlySet<string>> GetManagedMetadataImageReferencesAsync(CancellationToken cancellationToken = default)
    {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var connection = await OpenAsync(cancellationToken))
            await ReadMetadataImageReferencesAsync(connection, references, cancellationToken);

        var backupRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!, "Backups");
        if (!Directory.Exists(backupRoot)) return references;
        foreach (var backupPath in Directory.EnumerateFiles(backupRoot, "*.db", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await backup.OpenAsync(cancellationToken);
            await ReadMetadataImageReferencesAsync(backup, references, cancellationToken);
        }
        return references;
    }

    private static async Task ReadMetadataImageReferencesAsync(SqliteConnection connection, HashSet<string> references, CancellationToken ct)
    {
        var hasMedia = await TableExistsAsync(connection, "GameMetadataMedia", ct);
        var hasGames = await TableExistsAsync(connection, "Games", ct);
        if (hasMedia)
        {
            await using var media = connection.CreateCommand();
            media.CommandText = "SELECT LocalPath FROM GameMetadataMedia WHERE LocalPath IS NOT NULL AND LocalPath<>'';";
            await using var reader = await media.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) references.Add(reader.GetString(0));
        }
        if (await TableExistsAsync(connection, "GameMetadataBatchUndo", ct))
        {
            await using var saved = connection.CreateCommand();
            saved.CommandText = """
                SELECT json_extract(image.value,'$.path') FROM GameMetadataBatchUndo undo,json_each(undo.ImagesJson) image
                    WHERE undo.CreatedAtUtc >= $cutoff;
                """;
            saved.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
            await using var reader = await saved.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) references.Add(reader.GetString(0));
        }
        if (hasGames)
        {
            await using var covers = connection.CreateCommand();
            covers.CommandText = "SELECT CoverPath FROM Games WHERE CoverPath IS NOT NULL AND CoverPath<>'';";
            await using var reader = await covers.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) references.Add(reader.GetString(0));
        }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table);";
        command.Parameters.AddWithValue("$table", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
    }

    public async Task<IReadOnlyDictionary<long, GameMetadataSnapshot>> GetMetadataSnapshotsAsync(IEnumerable<long> gameIds, CancellationToken cancellationToken = default)
    {
        var ids = gameIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<long, GameMetadataSnapshot>();
        var placeholders = string.Join(',', ids.Select((_, index) => "$id" + index));
        var result = ids.ToDictionary(id => id, GameMetadataSnapshot.Empty);
        await using var connection = await OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        var revisions = new Dictionary<long, (long Revision, string? Provider, string? ExternalId, DateTimeOffset? Approved)>(ids.Length);
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = $"SELECT GameId,Revision,AssociatedProvider,AssociatedExternalId,AssociationApprovedAtUtc FROM GameMetadata WHERE GameId IN ({placeholders});";
            AddGameIdParameters(query, ids);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                revisions[reader.GetInt64(0)] = (reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), ReadDate(reader, 4));
        }
        var fields = ids.ToDictionary(id => id, _ => new Dictionary<GameMetadataField, GameMetadataFieldValue>());
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = $"SELECT GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider FROM GameMetadataFields WHERE GameId IN ({placeholders});";
            AddGameIdParameters(query, ids);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Enum.TryParse<GameMetadataField>(reader.GetString(1), ignoreCase: false, out var field)) continue;
                if (!Enum.TryParse<MetadataFieldSource>(reader.GetString(3), ignoreCase: true, out var source)) source = MetadataFieldSource.Manual;
                fields[reader.GetInt64(0)][field] = new GameMetadataFieldValue(
                    reader.IsDBNull(2) ? null : reader.GetString(2), source,
                    reader.IsDBNull(4) ? null : reader.GetString(4), ReadDate(reader, 5), reader.GetInt64(6) != 0)
                {
                    ProviderKey = reader.IsDBNull(7) ? null : reader.GetString(7),
                    PinnedProvider = reader.IsDBNull(8) ? null : reader.GetString(8)
                };
            }
        }
        var images = ids.ToDictionary(id => id, _ => new Dictionary<MetadataImageRole, GameMetadataMedia>());
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = $"SELECT GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider FROM GameMetadataMedia WHERE GameId IN ({placeholders});";
            AddGameIdParameters(query, ids);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Enum.TryParse<MetadataImageRole>(reader.GetString(1), ignoreCase: false, out var role)) continue;
                if (!Enum.TryParse<MetadataFieldSource>(reader.GetString(3), ignoreCase: true, out var source)) source = MetadataFieldSource.Manual;
                images[reader.GetInt64(0)][role] = new GameMetadataMedia(role, reader.GetString(2), source,
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5) != 0,
                    DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updated) ? updated : DateTimeOffset.MinValue,
                    new MetadataImagePresentation(reader.GetDouble(7), reader.GetDouble(8), reader.GetDouble(9), reader.GetDouble(10)))
                {
                    ProviderKey = reader.IsDBNull(11) ? null : reader.GetString(11),
                    ProviderId = reader.IsDBNull(12) ? null : reader.GetString(12),
                    PinnedProvider = reader.IsDBNull(13) ? null : reader.GetString(13)
                };
            }
        }
        var associations = ids.ToDictionary(id => id, _ => new Dictionary<string, MetadataAssociation>(StringComparer.OrdinalIgnoreCase));
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = $"SELECT GameId,Provider,ExternalId,ApprovedAtUtc,GameCopyId FROM GameMetadataAssociations WHERE GameId IN ({placeholders});";
            AddGameIdParameters(query, ids);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(1);
                associations[reader.GetInt64(0)][name] = new MetadataAssociation(name, reader.GetString(2),
                    ReadDate(reader, 3) ?? DateTimeOffset.MinValue, reader.IsDBNull(4) ? null : reader.GetInt64(4));
            }
        }
        foreach (var id in ids)
        {
            var revision = revisions.TryGetValue(id, out var header) ? header : default;
            if (revision.Provider is { } provider && revision.ExternalId is { } externalId && revision.Approved is { } approved)
                associations[id].TryAdd(provider, new MetadataAssociation(provider, externalId, approved, null));
            result[id] = new GameMetadataSnapshot(id, revision.Revision, fields[id], images[id], revision.Provider, revision.ExternalId, revision.Approved)
                { Associations = associations[id] };
        }
        return result;
    }

    public async Task<MetadataBatchPreview> CreateMetadataPreviewAsync(IEnumerable<GameMetadataEdit> edits, CancellationToken cancellationToken = default)
    {
        var requested = edits.ToArray();
        if (requested.Length == 0) throw new InvalidOperationException("Selecciona al menos un juego para revisar.");
        if (requested.Select(edit => edit.GameId).Distinct().Count() != requested.Length) throw new InvalidOperationException("Hay juegos repetidos en la selección.");
        var identity = await GetMetadataLibraryIdentityAsync(cancellationToken);
        var ids = requested.Select(edit => edit.GameId).ToArray();
        var snapshots = await GetMetadataSnapshotsAsync(ids, cancellationToken);
        var games = new Dictionary<long, (string Title, string? CoverPath)>();
        await using (var connection = await OpenAsync(cancellationToken))
        {
            var placeholders = string.Join(',', ids.Select((_, index) => "$id" + index));
            await using var query = connection.CreateCommand();
            query.CommandText = $"SELECT Id,Title,CoverPath FROM Games WHERE Id IN ({placeholders});";
            AddGameIdParameters(query, ids);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) games[reader.GetInt64(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        var items = new List<MetadataPreviewItem>(requested.Length);
        foreach (var requestedEdit in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!games.TryGetValue(requestedEdit.GameId, out var game)) continue;
            var snapshot = snapshots[requestedEdit.GameId];
            var projected = new List<MetadataPreviewField>();
            var normalizedFields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
            foreach (var (field, edit) in requestedEdit.Fields)
            {
                var current = snapshot.GetValue(field);
                var action = edit.Action;
                if (edit.Source != MetadataFieldSource.Manual && action == MetadataChangeAction.Clear)
                    action = MetadataChangeAction.Keep;
                var currentField = snapshot.Fields.GetValueOrDefault(field);
                if (action == MetadataChangeAction.Set && edit.Source != MetadataFieldSource.Manual && !edit.ResetManualOverride
                    && (currentField?.IsManualOverride == true || !string.IsNullOrWhiteSpace(current)
                        && currentField?.PinnedProvider is { } pin
                        && !string.Equals(pin, edit.ProviderKey ?? edit.Source.ToString(), StringComparison.OrdinalIgnoreCase)))
                    action = MetadataChangeAction.Keep;
                string? proposed = action switch
                {
                    MetadataChangeAction.Keep => current,
                    MetadataChangeAction.Clear => null,
                    MetadataChangeAction.Set => string.IsNullOrWhiteSpace(edit.Value)
                        ? throw new ArgumentException($"Escribe un valor para {field} o selecciona Vaciar.")
                        : MetadataValueCodec.Normalize(field, edit.Value),
                    _ => throw new ArgumentOutOfRangeException(nameof(edit.Action))
                };
                normalizedFields[field] = edit with { Action = action, Value = edit.Value };
                projected.Add(new MetadataPreviewField(field, MetadataValueCodec.ToDisplay(field, current), MetadataValueCodec.ToDisplay(field, proposed), action)
                {
                    CurrentSource = currentField?.SourceLabel,
                    ProposedSource = edit.UseAutomaticSource
                        ? "Automático"
                        : action switch
                        {
                            MetadataChangeAction.Keep => currentField?.SourceLabel,
                            MetadataChangeAction.Clear => null,
                            _ => edit.ProviderKey ?? edit.Source.ToString()
                        }
                });
            }
            var normalizedImages = new Dictionary<MetadataImageRole, MetadataImageEdit>();
            var projectedImages = new List<MetadataPreviewImage>();
            foreach (var (role, requestedImage) in requestedEdit.Images)
            {
                requestedImage.Presentation?.Validate();
                var previous = snapshot.Images.GetValueOrDefault(role);
                var image = requestedImage;
                if (image.Action == MetadataChangeAction.Set && image.Source != MetadataFieldSource.Manual)
                {
                    if (!image.ReplaceProtectedImage && (previous?.IsManual == true
                        || role == MetadataImageRole.Cover && !string.IsNullOrWhiteSpace(game.CoverPath)
                        || previous?.PinnedProvider is { } imagePin && File.Exists(previous.LocalPath)
                            && !string.Equals(imagePin, image.ProviderKey ?? image.Source.ToString(), StringComparison.OrdinalIgnoreCase)))
                        image = new MetadataImageEdit(MetadataChangeAction.Keep);
                    else
                        image = image with { Presentation = image.Presentation ?? previous?.Presentation };
                }
                normalizedImages[role] = image;
                if (image.Action != MetadataChangeAction.Keep || image.Presentation is not null || image.UseAutomaticSource)
                {
                    var currentSource = previous?.SourceLabel ?? (role == MetadataImageRole.Cover && !string.IsNullOrEmpty(game.CoverPath)
                        ? MetadataFieldSource.Manual.ToString() : null);
                    var proposedSource = image.UseAutomaticSource
                        ? "Automático"
                        : image.Action switch
                        {
                            MetadataChangeAction.Set => image.ProviderKey ?? image.Source.ToString(),
                            MetadataChangeAction.Keep => currentSource,
                            _ => null
                        };
                    projectedImages.Add(new(role, currentSource, proposedSource, image.Action));
                }
            }
            var normalizedEdit = requestedEdit with { Fields = normalizedFields, Images = normalizedImages };
            items.Add(new MetadataPreviewItem(requestedEdit.GameId, game.Title, requestedEdit.ExpectedRevision ?? snapshot.Revision, normalizedEdit, projected,
                projectedImages.Count, game.CoverPath) { Images = projectedImages });
        }
        return new MetadataBatchPreview(identity, DateTimeOffset.UtcNow, items);
    }

    public async Task<MetadataApplyItemResult> SaveMetadataPreviewItemAsync(
        MetadataPreviewItem item,
        string expectedLibraryIdentity,
        IReadOnlyDictionary<MetadataImageRole, PreparedMetadataImage> preparedImages,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var identity = await ReadMetadataLibraryIdentityAsync(connection, transaction, cancellationToken);
        if (!string.Equals(identity, expectedLibraryIdentity, StringComparison.Ordinal))
            return new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Conflict, "La biblioteca se ha restaurado o sustituido desde la vista previa.");
        if (item.SourcePolicy is { } policy && policy != await ReadMetadataPolicyStampAsync(connection, transaction, cancellationToken))
            return new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Conflict, "El perfil o sus prioridades de metadatos cambiaron. Vuelve a preparar la revisión.");

        string? title;
        long revision;
        string? legacyCoverPath;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT g.Title,COALESCE(m.Revision,0),g.CoverPath FROM Games g LEFT JOIN GameMetadata m ON m.GameId=g.Id WHERE g.Id=$id;";
            read.Parameters.AddWithValue("$id", item.GameId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Missing, "El juego ya no está en la biblioteca.");
            title = reader.GetString(0); revision = reader.GetInt64(1); legacyCoverPath = reader.IsDBNull(2) ? null : reader.GetString(2);
        }
        if (revision != item.ExpectedRevision)
            return new MetadataApplyItemResult(item.GameId, title ?? item.GameTitle, MetadataApplyState.Conflict, "El juego cambió después de preparar la vista previa. Vuelve a revisarlo.");
        if (item.Edit.Images.TryGetValue(MetadataImageRole.Cover, out var coverEdit)
            && coverEdit.Action != MetadataChangeAction.Keep
            && !string.Equals(legacyCoverPath, item.ExpectedLegacyCoverPath, StringComparison.Ordinal))
            return new MetadataApplyItemResult(item.GameId, title ?? item.GameTitle, MetadataApplyState.Conflict, "La portada cambió después de preparar la vista previa. Vuelve a revisarla.");

        if (item.UndoBatchId is { } batch && !item.Edit.ApproveAssociation)
            await SaveMetadataBatchUndoAsync(connection, transaction, item, batch, legacyCoverPath, cancellationToken);

        await using (var ensure = connection.CreateCommand())
        {
            ensure.Transaction = transaction;
            ensure.CommandText = "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($game,0,$updated);";
            ensure.Parameters.AddWithValue("$game", item.GameId); ensure.Parameters.AddWithValue("$updated", UtcNow());
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        var hasChanges = false;
        foreach (var field in item.Edit.Fields)
        {
            if (field.Value.UseAutomaticSource)
            {
                await using var reset = DatabaseMigrations.Command(connection, transaction);
                reset.CommandText = """
                    UPDATE GameMetadataFields SET IsManualOverride=0,PinnedProvider=NULL WHERE GameId=$game AND Field=$field
                        AND (IsManualOverride<>0 OR PinnedProvider IS NOT NULL);
                    """;
                reset.Parameters.AddWithValue("$game", item.GameId);
                reset.Parameters.AddWithValue("$field", field.Key.ToString());
                hasChanges |= await reset.ExecuteNonQueryAsync(cancellationToken) > 0;
                continue;
            }
            if (field.Value.Action == MetadataChangeAction.Keep) continue;
            if (field.Value.Source != MetadataFieldSource.Manual)
            {
                if (field.Value.Action == MetadataChangeAction.Clear || field.Key == GameMetadataField.UserRating) continue;
                var manual = await ScalarAsync(connection, transaction,
                    "SELECT IsManualOverride FROM GameMetadataFields WHERE GameId=$game AND Field=$field;", cancellationToken,
                    ("$game", item.GameId), ("$field", field.Key.ToString()));
                if (!field.Value.ResetManualOverride && Convert.ToInt64(manual ?? 0, CultureInfo.InvariantCulture) != 0) continue;
            }
            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider)
                VALUES($game,$field,$value,$source,$provider,$observed,$manual,$key,$pin)
                ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,
                    ProviderId=excluded.ProviderId,ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=excluded.IsManualOverride,
                    ProviderKey=excluded.ProviderKey,PinnedProvider=COALESCE(excluded.PinnedProvider,GameMetadataFields.PinnedProvider)
                WHERE GameMetadataFields.Value IS NOT excluded.Value OR GameMetadataFields.Source<>excluded.Source
                    OR GameMetadataFields.ProviderId IS NOT excluded.ProviderId OR GameMetadataFields.IsManualOverride<>excluded.IsManualOverride
                    OR GameMetadataFields.ProviderKey IS NOT excluded.ProviderKey
                    OR excluded.PinnedProvider IS NOT NULL AND GameMetadataFields.PinnedProvider IS NOT excluded.PinnedProvider;
                """;
            save.Parameters.AddWithValue("$game", item.GameId);
            save.Parameters.AddWithValue("$field", field.Key.ToString());
            save.Parameters.AddWithValue("$value", field.Value.Action == MetadataChangeAction.Clear ? DBNull.Value : (object?)MetadataValueCodec.Normalize(field.Key, field.Value.Value) ?? DBNull.Value);
            save.Parameters.AddWithValue("$source", field.Value.Source.ToString());
            save.Parameters.AddWithValue("$provider", (object?)field.Value.ProviderId ?? DBNull.Value);
            save.Parameters.AddWithValue("$observed", field.Value.Source != MetadataFieldSource.Manual ? UtcNow() : DBNull.Value);
            save.Parameters.AddWithValue("$manual", field.Value.Source == MetadataFieldSource.Manual ? 1 : 0);
            save.Parameters.AddWithValue("$key", (object?)field.Value.ProviderKey ?? DBNull.Value);
            save.Parameters.AddWithValue("$pin", field.Value.PinProvider ? field.Value.ProviderKey ?? field.Value.Source.ToString() : DBNull.Value);
            hasChanges |= await save.ExecuteNonQueryAsync(cancellationToken) > 0;
        }

        foreach (var (role, edit) in item.Edit.Images)
        {
            if (edit.UseAutomaticSource)
            {
                await using var reset = DatabaseMigrations.Command(connection, transaction);
                reset.CommandText = """
                    UPDATE GameMetadataMedia SET IsManual=0,PinnedProvider=NULL WHERE GameId=$game AND Role=$role
                        AND (IsManual<>0 OR PinnedProvider IS NOT NULL);
                    """;
                reset.Parameters.AddWithValue("$game", item.GameId);
                reset.Parameters.AddWithValue("$role", role.ToString());
                hasChanges |= await reset.ExecuteNonQueryAsync(cancellationToken) > 0;
                continue;
            }
            if (edit.Action == MetadataChangeAction.Keep && edit.Presentation is null) continue;
            var presentation = (edit.Presentation ?? MetadataImagePresentation.Standard).Validate();
            await using var save = connection.CreateCommand(); save.Transaction = transaction;
            if (edit.Action == MetadataChangeAction.Keep)
            {
                save.CommandText = """
                    UPDATE GameMetadataMedia SET FocusX=$focusX,FocusY=$focusY,Zoom=$zoom,Scrim=$scrim
                    WHERE GameId=$game AND Role=$role
                        AND (FocusX<>$focusX OR FocusY<>$focusY OR Zoom<>$zoom OR Scrim<>$scrim);
                    """;
                save.Parameters.AddWithValue("$game", item.GameId); save.Parameters.AddWithValue("$role", role.ToString());
                save.Parameters.AddWithValue("$focusX", presentation.FocusX); save.Parameters.AddWithValue("$focusY", presentation.FocusY);
                save.Parameters.AddWithValue("$zoom", presentation.Zoom); save.Parameters.AddWithValue("$scrim", presentation.Scrim);
                hasChanges |= await save.ExecuteNonQueryAsync(cancellationToken) > 0;
                continue;
            }
            hasChanges = true;
            if (edit.Action == MetadataChangeAction.Clear)
            {
                save.CommandText = "DELETE FROM GameMetadataMedia WHERE GameId=$game AND Role=$role;";
                save.Parameters.AddWithValue("$game", item.GameId); save.Parameters.AddWithValue("$role", role.ToString());
            }
            else
            {
                if (!preparedImages.TryGetValue(role, out var prepared)) throw new InvalidOperationException("Falta una imagen revisada para el cambio seleccionado.");
                save.CommandText = """
                    INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider)
                    VALUES($game,$role,$path,$source,$url,$manual,$updated,$focusX,$focusY,$zoom,$scrim,$key,$providerId,$pin)
                    ON CONFLICT(GameId,Role) DO UPDATE SET LocalPath=excluded.LocalPath,Source=excluded.Source,
                        ProviderUrl=excluded.ProviderUrl,IsManual=excluded.IsManual,UpdatedAtUtc=excluded.UpdatedAtUtc,
                        FocusX=excluded.FocusX,FocusY=excluded.FocusY,Zoom=excluded.Zoom,Scrim=excluded.Scrim,
                        ProviderKey=excluded.ProviderKey,ProviderId=excluded.ProviderId,
                        PinnedProvider=COALESCE(excluded.PinnedProvider,GameMetadataMedia.PinnedProvider);
                    """;
                save.Parameters.AddWithValue("$game", item.GameId); save.Parameters.AddWithValue("$role", role.ToString());
                save.Parameters.AddWithValue("$path", prepared.LocalPath); save.Parameters.AddWithValue("$source", prepared.Source.ToString());
                save.Parameters.AddWithValue("$url", (object?)prepared.ProviderUrl ?? DBNull.Value); save.Parameters.AddWithValue("$manual", prepared.IsManual ? 1 : 0);
                save.Parameters.AddWithValue("$updated", UtcNow());
                save.Parameters.AddWithValue("$focusX", presentation.FocusX); save.Parameters.AddWithValue("$focusY", presentation.FocusY);
                save.Parameters.AddWithValue("$zoom", presentation.Zoom); save.Parameters.AddWithValue("$scrim", presentation.Scrim);
                save.Parameters.AddWithValue("$key", (object?)edit.ProviderKey ?? DBNull.Value);
                save.Parameters.AddWithValue("$providerId", (object?)edit.ProviderId ?? DBNull.Value);
                save.Parameters.AddWithValue("$pin", edit.PinProvider ? edit.ProviderKey ?? edit.Source.ToString() : DBNull.Value);
            }
            await save.ExecuteNonQueryAsync(cancellationToken);
            if (role == MetadataImageRole.Cover && legacyCoverPath is not null)
            {
                await using var clearLegacyCover = connection.CreateCommand();
                clearLegacyCover.Transaction = transaction;
                clearLegacyCover.CommandText = "UPDATE Games SET CoverPath=NULL WHERE Id=$game AND CoverPath=$path;";
                clearLegacyCover.Parameters.AddWithValue("$game", item.GameId);
                clearLegacyCover.Parameters.AddWithValue("$path", legacyCoverPath);
                await clearLegacyCover.ExecuteNonQueryAsync(cancellationToken);
                legacyCoverPath = null;
            }
        }

        if (item.Edit.ApproveAssociation)
        {
            if (string.IsNullOrWhiteSpace(item.Edit.AssociatedProvider) || string.IsNullOrWhiteSpace(item.Edit.AssociatedExternalId))
                throw new InvalidOperationException("Selecciona una coincidencia antes de aprobar la asociación.");
            await using (var association = DatabaseMigrations.Command(connection, transaction))
            {
                association.CommandText = """
                    INSERT INTO GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc,GameCopyId)
                    VALUES($game,$provider,$external,$approved,
                        (SELECT Id FROM GameCopies WHERE Id=$copy AND GameId=$game))
                    ON CONFLICT(GameId,Provider) DO UPDATE SET ExternalId=excluded.ExternalId,ApprovedAtUtc=excluded.ApprovedAtUtc,
                        GameCopyId=COALESCE(excluded.GameCopyId,GameMetadataAssociations.GameCopyId)
                    WHERE GameMetadataAssociations.ExternalId<>excluded.ExternalId
                        OR excluded.GameCopyId IS NOT NULL AND GameMetadataAssociations.GameCopyId IS NOT excluded.GameCopyId;
                    """;
                association.Parameters.AddWithValue("$game", item.GameId);
                association.Parameters.AddWithValue("$provider", item.Edit.AssociatedProvider);
                association.Parameters.AddWithValue("$external", item.Edit.AssociatedExternalId);
                association.Parameters.AddWithValue("$approved", UtcNow());
                association.Parameters.AddWithValue("$copy", (object?)item.Edit.AssociatedGameCopyId ?? DBNull.Value);
                hasChanges |= await association.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
            var existing = await ScalarAsync(connection, transaction,
                "SELECT AssociatedProvider||':'||AssociatedExternalId FROM GameMetadata WHERE GameId=$game;", cancellationToken, ("$game", item.GameId)) as string;
            var desired = item.Edit.AssociatedProvider + ":" + item.Edit.AssociatedExternalId;
            if (item.Edit.AssociatedProvider == "IGDB" && (existing is null || existing.StartsWith("IGDB:", StringComparison.Ordinal))
                && !string.Equals(existing, desired, StringComparison.Ordinal))
            {
                hasChanges = true;
                await using var association = connection.CreateCommand(); association.Transaction = transaction;
                association.CommandText = "UPDATE GameMetadata SET AssociatedProvider=$provider,AssociatedExternalId=$external,AssociationApprovedAtUtc=$approved WHERE GameId=$game;";
                association.Parameters.AddWithValue("$provider", item.Edit.AssociatedProvider);
                association.Parameters.AddWithValue("$external", item.Edit.AssociatedExternalId);
                association.Parameters.AddWithValue("$approved", UtcNow()); association.Parameters.AddWithValue("$game", item.GameId);
                await association.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        if (!hasChanges) return new MetadataApplyItemResult(item.GameId, title ?? item.GameTitle, MetadataApplyState.Unchanged);

        await using (var revisionUpdate = connection.CreateCommand())
        {
            revisionUpdate.Transaction = transaction;
            revisionUpdate.CommandText = "UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$updated WHERE GameId=$game;";
            revisionUpdate.Parameters.AddWithValue("$updated", UtcNow()); revisionUpdate.Parameters.AddWithValue("$game", item.GameId);
            await revisionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return new MetadataApplyItemResult(item.GameId, title ?? item.GameTitle, MetadataApplyState.Applied);
    }

    private static async Task<string?> ReadMetadataLibraryIdentityAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var query = connection.CreateCommand(); query.Transaction = transaction;
        query.CommandText = "SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity';";
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static void AddGameIdParameters(SqliteCommand command, IReadOnlyList<long> ids)
    {
        for (var i = 0; i < ids.Count; i++) command.Parameters.AddWithValue("$id" + i, ids[i]);
    }

    private static DateTimeOffset? ReadDate(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null
            : DateTimeOffset.TryParse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value) ? value : null;
    }
}
