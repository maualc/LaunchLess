using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

public sealed record LocalCopyUpdate(long CopyId, string Executable, string Arguments, string Directory, string Rom);

public sealed record GameDetailsUpdate(long GameId, string Title, string Platform, string Tags, bool Favorite, bool Hidden,
    IReadOnlyList<long> CollectionIds, IReadOnlyList<string> NewCollections, IReadOnlyList<LocalCopyUpdate>? LocalCopies = null,
    string? CompletionStatus = null, string? NoteContent = null);

public sealed partial class LibraryStore
{
    public async Task SetGameCopyRetiredAsync(long copyId, bool retired, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var now = UtcNow();
        string stableId;
        string store;
        string externalId;
        string? providerNamespace;
        string? catalogItemId;
        string? artifactId;
        string? accountExternalId;
        bool wasRetired;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = """
                SELECT c.StableId,c.Store,c.ExternalId,c.ProviderNamespace,c.CatalogItemId,c.ArtifactId,c.IsRetired,
                    (SELECT a.ExternalAccountId FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId
                     WHERE o.GameCopyId=c.Id AND a.IsActive=1 AND o.IsPresent=1 ORDER BY a.Id LIMIT 1)
                FROM GameCopies c WHERE c.Id=$copy;
                """;
            read.Parameters.AddWithValue("$copy", copyId);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("La copia ya no existe.");
            stableId = reader.GetString(0); store = reader.GetString(1); externalId = reader.GetString(2);
            providerNamespace = reader.IsDBNull(3) ? null : reader.GetString(3);
            catalogItemId = reader.IsDBNull(4) ? null : reader.GetString(4);
            artifactId = reader.IsDBNull(5) ? null : reader.GetString(5);
            wasRetired = reader.GetInt64(6) != 0;
            accountExternalId = reader.IsDBNull(7) ? null : reader.GetString(7);
        }
        if (wasRetired == retired) return;
        if (retired)
        {
            await using var activeSession = connection.CreateCommand();
            activeSession.Transaction = (SqliteTransaction)transaction;
            activeSession.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE GameCopyId=$copy AND State='Running');";
            activeSession.Parameters.AddWithValue("$copy", copyId);
            if (Convert.ToInt64(await activeSession.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException("Cierra el juego antes de retirar esta copia.");

            await using var activeJob = connection.CreateCommand();
            activeJob.Transaction = (SqliteTransaction)transaction;
            activeJob.CommandText = "SELECT State FROM DownloadJobs WHERE GameCopyId=$copy AND State NOT IN ('Completed','Failed','Cancelled') LIMIT 1;";
            activeJob.Parameters.AddWithValue("$copy", copyId);
            var jobState = await activeJob.ExecuteScalarAsync(ct) as string;
            if (jobState is not null)
                throw new InvalidOperationException("Resuelve o cancela el trabajo de descarga antes de retirar esta copia. Sus archivos parciales se conservarán.");

            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE GameCopies SET IsRetired=1,RetiredAtUtc=$now WHERE Id=$copy;";
            update.Parameters.AddWithValue("$now", now); update.Parameters.AddWithValue("$copy", copyId);
            await update.ExecuteNonQueryAsync(ct);
            await using var saveIdentity = connection.CreateCommand();
            saveIdentity.Transaction = (SqliteTransaction)transaction;
            saveIdentity.CommandText = """
                INSERT INTO RetiredCopies(CopyStableId,Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,AccountExternalId,RetiredAtUtc)
                VALUES($stable,$store,$external,$namespace,$catalog,$artifact,$account,$now)
                ON CONFLICT(CopyStableId) DO UPDATE SET Store=excluded.Store,ExternalId=excluded.ExternalId,
                    ProviderNamespace=excluded.ProviderNamespace,CatalogItemId=excluded.CatalogItemId,
                    ArtifactId=excluded.ArtifactId,AccountExternalId=excluded.AccountExternalId,RetiredAtUtc=excluded.RetiredAtUtc;
                """;
            saveIdentity.Parameters.AddWithValue("$stable", stableId); saveIdentity.Parameters.AddWithValue("$store", store);
            saveIdentity.Parameters.AddWithValue("$external", externalId); saveIdentity.Parameters.AddWithValue("$namespace", providerNamespace ?? "");
            saveIdentity.Parameters.AddWithValue("$catalog", catalogItemId ?? ""); saveIdentity.Parameters.AddWithValue("$artifact", artifactId ?? "");
            saveIdentity.Parameters.AddWithValue("$account", (object?)accountExternalId ?? DBNull.Value); saveIdentity.Parameters.AddWithValue("$now", now);
            await saveIdentity.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var restore = connection.CreateCommand();
            restore.Transaction = (SqliteTransaction)transaction;
            restore.CommandText = "UPDATE GameCopies SET IsRetired=0,RetiredAtUtc=NULL WHERE Id=$copy; DELETE FROM RetiredCopies WHERE CopyStableId=$stable;";
            restore.Parameters.AddWithValue("$copy", copyId); restore.Parameters.AddWithValue("$stable", stableId);
            await restore.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    public async Task SetGameCollectionMembershipAsync(long gameId, long collectionId, bool included, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$collection", collectionId);
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM Games WHERE Id=$game) AND EXISTS(SELECT 1 FROM ProfileCollections WHERE Id=$collection AND ProfileId=$profile);";
        command.Parameters.AddWithValue("$profile", profileId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 1)
            throw new InvalidOperationException("The game or category is no longer available.");
        command.CommandText = included
            ? "INSERT OR IGNORE INTO ProfileGameCollections(ProfileId,GameId,CollectionId) VALUES($profile,$game,$collection);"
            : "DELETE FROM ProfileGameCollections WHERE ProfileId=$profile AND GameId=$game AND CollectionId=$collection;";
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    public async Task CreateCollectionAsync(string name, CancellationToken ct = default)
    {
        var normalized = name.Trim();
        if (normalized.Length is < 1 or > 80 || normalized is AllCollectionsId or "__hidden__")
            throw new ArgumentException("Enter a category name between 1 and 80 characters.");
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO ProfileCollections(ProfileId,Name) SELECT $profile,$name WHERE NOT EXISTS(SELECT 1 FROM ProfileCollections WHERE ProfileId=$profile AND Name=$name COLLATE NOCASE);";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$name", normalized);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("A category with that name already exists.");
        MarkLibraryChanged();
    }

    public async Task RenameCollectionAsync(long collectionId, string name, CancellationToken ct = default)
    {
        var normalized = name.Trim();
        if (normalized.Length is < 1 or > 80 || normalized is AllCollectionsId or "__hidden__")
            throw new ArgumentException("El nombre debe tener entre 1 y 80 caracteres.", nameof(name));
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ProfileCollections SET Name=$name WHERE Id=$id AND ProfileId=$profile AND NOT EXISTS(SELECT 1 FROM ProfileCollections WHERE Name=$name COLLATE NOCASE AND Id<>$id AND ProfileId=$profile);";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$name", normalized); command.Parameters.AddWithValue("$id", collectionId);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("La colección no existe o ya hay otra con ese nombre.");
        MarkLibraryChanged();
    }

    public async Task DeleteCollectionAsync(long collectionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var delete = connection.CreateCommand(); delete.Transaction = (SqliteTransaction)transaction;
        delete.CommandText = "DELETE FROM ProfileCollections WHERE Id=$id AND ProfileId=$profile;";
        delete.Parameters.AddWithValue("$id", collectionId); delete.Parameters.AddWithValue("$profile", profileId);
        if (await delete.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("La colección ya no existe.");
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    public async Task<IReadOnlyList<SidebarCollection>> GetSidebarCollectionsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.Id,c.Name,g.GameId FROM ProfileCollections c LEFT JOIN ProfileGameCollections g ON g.ProfileId=c.ProfileId AND g.CollectionId=c.Id WHERE c.ProfileId=$profile ORDER BY c.Name COLLATE NOCASE;";
        command.Parameters.AddWithValue("$profile", profileId);
        var names = new Dictionary<long, string>(); var memberships = new Dictionary<long, HashSet<long>>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0); names[id] = reader.GetString(1);
            if (!memberships.TryGetValue(id, out var games)) memberships[id] = games = [];
            if (!reader.IsDBNull(2)) games.Add(reader.GetInt64(2));
        }
        return names.Select(pair => new SidebarCollection(pair.Key, pair.Value, memberships[pair.Key])).ToArray();
    }

    public async Task<bool> HasRunningSessionAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE GameId=$game AND State='Running');";
        command.Parameters.AddWithValue("$game", gameId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0;
    }

    public async Task SaveGameDetailsAsync(GameDetailsUpdate edit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(edit.Title)) throw new ArgumentException("Escribe el nombre del juego.");
        if (edit.NoteContent?.Length > GameNote.MaximumLength) throw new ArgumentException("The game note is too long.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        foreach (var route in edit.LocalCopies ?? [])
        {
            await EnsureNoActiveSessionsAsync(connection, transaction, [edit.GameId], ct);
            var windowsExecutable = string.Equals(Path.GetExtension(route.Executable), ".exe", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(route.Executable) || (!windowsExecutable && !FileSystemPaths.HasExecuteBits(route.Executable)))
                throw new ArgumentException(OperatingSystem.IsWindows() ? "Selecciona un ejecutable .exe que exista."
                    : "Choose an existing Windows executable or a Linux file with execute permission.");
            await using var copy = connection.CreateCommand(); copy.Transaction = transaction;
            copy.CommandText = "SELECT Store FROM GameCopies WHERE Id=$copy AND GameId=$game AND Store IN ('Equipo','Emulador');";
            copy.Parameters.AddWithValue("$copy", route.CopyId); copy.Parameters.AddWithValue("$game", edit.GameId);
            var kind = await copy.ExecuteScalarAsync(ct) as string ?? throw new InvalidOperationException("La copia local ya no existe.");
            if (kind == "Emulador" && !File.Exists(route.Rom)) throw new ArgumentException("Selecciona una ROM que exista.");
            copy.CommandText = "UPDATE GameCopies SET LaunchTarget=$path,Arguments=$args,WorkingDirectory=$directory,ExternalId=CASE WHEN Store='Emulador' THEN $rom ELSE ExternalId END WHERE Id=$copy AND GameId=$game;";
            copy.Parameters.AddWithValue("$path", Path.GetFullPath(route.Executable!));
            copy.Parameters.AddWithValue("$args", route.Arguments ?? ""); copy.Parameters.AddWithValue("$directory", route.Directory ?? ""); copy.Parameters.AddWithValue("$rom", route.Rom ?? "");
            await copy.ExecuteNonQueryAsync(ct);
        }
        await using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = "UPDATE Games SET Title=$title,Platform=$platform WHERE Id=$game;";
        update.Parameters.AddWithValue("$title", edit.Title.Trim()); update.Parameters.AddWithValue("$platform", edit.Platform.Trim());
        update.Parameters.AddWithValue("$game", edit.GameId);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("El juego ya no existe.");
        if (edit.CompletionStatus is not null)
        {
            update.CommandText = "INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,CompletionStatus) VALUES($profile,$game,$tags,$favorite,$hidden,$completionStatus) ON CONFLICT(ProfileId,GameId) DO UPDATE SET Tags=excluded.Tags,IsFavorite=excluded.IsFavorite,IsHidden=excluded.IsHidden,CompletionStatus=excluded.CompletionStatus;";
            update.Parameters.AddWithValue("$completionStatus", GameCompletionStatus.Normalize(edit.CompletionStatus));
        }
        else
        {
            update.CommandText = "INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden) VALUES($profile,$game,$tags,$favorite,$hidden) ON CONFLICT(ProfileId,GameId) DO UPDATE SET Tags=excluded.Tags,IsFavorite=excluded.IsFavorite,IsHidden=excluded.IsHidden;";
        }
        update.Parameters.AddWithValue("$profile", profileId);
        update.Parameters.AddWithValue("$tags", edit.Tags.Trim()); update.Parameters.AddWithValue("$favorite", edit.Favorite ? 1 : 0);
        update.Parameters.AddWithValue("$hidden", edit.Hidden ? 1 : 0);
        await update.ExecuteNonQueryAsync(ct);
        if (edit.NoteContent is { } note)
        {
            update.CommandText = "UPDATE ProfileGameState SET Notes=$notes,NotesUpdatedAtUtc=$updated WHERE ProfileId=$profile AND GameId=$game;";
            update.Parameters.AddWithValue("$notes", note);
            update.Parameters.AddWithValue("$updated", string.IsNullOrWhiteSpace(note) ? DBNull.Value : UtcNow());
            await update.ExecuteNonQueryAsync(ct);
        }
        update.CommandText = "DELETE FROM ProfileGameCollections WHERE ProfileId=$profile AND GameId=$game;";
        await update.ExecuteNonQueryAsync(ct);
        foreach (var id in edit.CollectionIds.Distinct())
        {
            await using var link = connection.CreateCommand(); link.Transaction = transaction;
            link.CommandText = "INSERT INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT $profile,$game,Id FROM ProfileCollections WHERE Id=$id AND ProfileId=$profile;";
            link.Parameters.AddWithValue("$profile", profileId); link.Parameters.AddWithValue("$game", edit.GameId); link.Parameters.AddWithValue("$id", id); await link.ExecuteNonQueryAsync(ct);
        }
        foreach (var name in edit.NewCollections.Select(name => name.Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await using var link = connection.CreateCommand(); link.Transaction = transaction;
            link.CommandText = "INSERT OR IGNORE INTO ProfileCollections(ProfileId,Name) VALUES($profile,$name); INSERT OR IGNORE INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT $profile,$game,Id FROM ProfileCollections WHERE ProfileId=$profile AND Name=$name;";
            link.Parameters.AddWithValue("$profile", profileId); link.Parameters.AddWithValue("$name", name); link.Parameters.AddWithValue("$game", edit.GameId); await link.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    public async Task DeleteUserAddedGameAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM Games WHERE Id=$game);";
            exists.Parameters.AddWithValue("$game", gameId);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct)) == 0)
                throw new InvalidOperationException(LocalizationService.TranslateKey("DeleteUserGameMissing"));
        }

        var copies = new List<(string Store, string ExternalId)>();
        await using (var readCopies = connection.CreateCommand())
        {
            readCopies.Transaction = transaction;
            readCopies.CommandText = "SELECT Store,ExternalId FROM GameCopies WHERE GameId=$game;";
            readCopies.Parameters.AddWithValue("$game", gameId);
            await using var reader = await readCopies.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                copies.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (copies.Count == 0 || copies.Any(copy => copy.Store is not ("Equipo" or "Emulador")))
            throw new InvalidOperationException(LocalizationService.TranslateKey("DeleteUserGameNotAllowed"));

        await using (var activeSession = connection.CreateCommand())
        {
            activeSession.Transaction = transaction;
            activeSession.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE GameId=$game AND State='Running');";
            activeSession.Parameters.AddWithValue("$game", gameId);
            if (Convert.ToInt64(await activeSession.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException(LocalizationService.TranslateKey("DeleteUserGameRunning"));
        }

        await using (var activeJob = connection.CreateCommand())
        {
            activeJob.Transaction = transaction;
            activeJob.CommandText = "SELECT EXISTS(SELECT 1 FROM DownloadJobs WHERE GameId=$game AND State NOT IN ('Completed','Failed','Cancelled'));";
            activeJob.Parameters.AddWithValue("$game", gameId);
            if (Convert.ToInt64(await activeJob.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException(LocalizationService.TranslateKey("DeleteUserGameDownloadActive"));
        }

        await using (var cleanRetired = connection.CreateCommand())
        {
            cleanRetired.Transaction = transaction;
            cleanRetired.CommandText = "DELETE FROM RetiredCopies WHERE CopyStableId IN (SELECT StableId FROM GameCopies WHERE GameId=$game);";
            cleanRetired.Parameters.AddWithValue("$game", gameId);
            await cleanRetired.ExecuteNonQueryAsync(ct);
        }

        foreach (var (store, externalId) in copies.Distinct())
        {
            await using var shared = connection.CreateCommand();
            shared.Transaction = transaction;
            shared.CommandText = "SELECT EXISTS(SELECT 1 FROM GameCopies WHERE GameId<>$game AND Store=$store AND ExternalId=$external);";
            shared.Parameters.AddWithValue("$game", gameId);
            shared.Parameters.AddWithValue("$store", store);
            shared.Parameters.AddWithValue("$external", externalId);
            if (Convert.ToInt64(await shared.ExecuteScalarAsync(ct)) == 0)
                await DeletePreferenceWithinTransactionAsync(connection, transaction, "controller.override." + store + "." + externalId, ct);
        }

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM Games WHERE Id=$game;";
            delete.Parameters.AddWithValue("$game", gameId);
            if (await delete.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException(LocalizationService.TranslateKey("DeleteUserGameMissing"));
        }

        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }
}
