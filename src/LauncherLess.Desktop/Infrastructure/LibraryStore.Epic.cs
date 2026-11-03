using LauncherLess.Desktop.Models.Epic;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private static SqliteCommand EpicCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    public async Task SaveEpicSessionAsync(EpicSession session, byte[] protectedSession, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using (var inactive = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='Epic';")) await inactive.ExecuteNonQueryAsync(ct);
        await using (var account = EpicCommand(connection, transaction, """
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Epic',$external,$name,1)
            ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;
            """, ("$external", session.AccountId), ("$name", session.DisplayName))) await account.ExecuteNonQueryAsync(ct);
        await using var find = EpicCommand(connection, transaction, "SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND ExternalAccountId=$external;", ("$external", session.AccountId));
        var id = Convert.ToInt64(await find.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var projectAccountRecent = EpicCommand(connection, transaction, """
            UPDATE GameCopies SET LastPlayedAtUtc=(
                SELECT ownership.LastPlayedAtUtc FROM GameCopyOwnership ownership
                WHERE ownership.AccountId=$account AND ownership.GameCopyId=GameCopies.Id)
            WHERE Store='Epic';
            """, ("$account", id))) await projectAccountRecent.ExecuteNonQueryAsync(ct);
        await using (var save = EpicCommand(connection, transaction, """
            INSERT INTO ProviderSessions(AccountId,ProtectedSession,UpdatedAtUtc) VALUES($id,$protected,$now)
            ON CONFLICT(AccountId) DO UPDATE SET ProtectedSession=excluded.ProtectedSession,UpdatedAtUtc=excluded.UpdatedAtUtc;
            """, ("$id", id), ("$protected", protectedSession), ("$now", UtcNow()))) await save.ExecuteNonQueryAsync(ct);
        await using (var selected = EpicCommand(connection, transaction, """
            INSERT INTO Preferences(Key,Value) VALUES('achievement.profile.Epic',$external)
            ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;
            """, ("$external", session.AccountId))) await selected.ExecuteNonQueryAsync(ct);
        transaction.Commit();
    }

    public async Task<(EpicAccount Account, byte[] Session)?> GetEpicSessionAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = EpicCommand(connection, null, """
            SELECT a.Id,a.ExternalAccountId,a.DisplayName,a.LastSuccessfulSyncUtc,s.ProtectedSession
            FROM ProviderAccounts a JOIN ProviderSessions s ON s.AccountId=a.Id WHERE a.Provider='Epic' AND a.IsActive=1;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var account = new EpicAccount(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture));
        return (account, (byte[])reader[4]);
    }

    public async Task DisconnectEpicAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var command = EpicCommand(connection, transaction, """
            DELETE FROM ProviderSessions WHERE AccountId IN(SELECT Id FROM ProviderAccounts WHERE Provider='Epic');
            UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='Epic';
            """);
        await command.ExecuteNonQueryAsync(ct); transaction.Commit();
    }

    public async Task<EpicSyncReport> ApplyEpicSnapshotAsync(EpicLibrarySnapshot snapshot, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var findAccount = EpicCommand(connection, transaction, "SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND ExternalAccountId=$external AND IsActive=1;", ("$external", snapshot.AccountId));
        var accountValue = await findAccount.ExecuteScalarAsync(ct);
        if (accountValue is null) throw new EpicApiException(EpicFailure.Authentication, "La cuenta cambió durante la sincronización. Vuelve a sincronizar la cuenta actual.");
        var accountId = Convert.ToInt64(accountValue, CultureInfo.InvariantCulture);
        await using (var previous = EpicCommand(connection, transaction, "SELECT COUNT(*) FROM GameCopyOwnership WHERE AccountId=$account AND IsPresent=1;", ("$account", accountId)))
        {
            if (snapshot.AllItems.Count == 0 && Convert.ToInt32(await previous.ExecuteScalarAsync(ct)) > 0)
                throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una biblioteca vacía que antes tenía juegos. Se conservan las adquisiciones anteriores; vuelve a intentarlo.");
        }
        var runId = Guid.NewGuid().ToString("N");
        var now = UtcNow();
        await using (var clearPreviousAccountRecent = EpicCommand(connection, transaction,
            "UPDATE GameCopies SET LastPlayedAtUtc=NULL WHERE Store='Epic';")) await clearPreviousAccountRecent.ExecuteNonQueryAsync(ct);
        await using (var missing = EpicCommand(connection, transaction, "UPDATE GameCopyOwnership SET IsPresent=0 WHERE AccountId=$account;", ("$account", accountId))) await missing.ExecuteNonQueryAsync(ct);
        if (snapshot.Installed.IsComplete)
        {
            await using var reset = EpicCommand(connection, transaction, "UPDATE GameCopies SET InstallState='NotInstalled',InstallationObservedAtUtc=$now WHERE Store='Epic' AND COALESCE(InstallBackend,'')<>'Legendary';", ("$now", now));
            await reset.ExecuteNonQueryAsync(ct);
        }
        foreach (var installed in snapshot.Installed.Games)
        {
            await using var mark = EpicCommand(connection, transaction, "UPDATE GameCopies SET InstallState='Installed',WorkingDirectory=$directory,LaunchTarget=$launch,InstallationObservedAtUtc=$now WHERE Store='Epic' AND ExternalId=$app AND COALESCE(InstallBackend,'')<>'Legendary';",
                ("$directory", installed.WorkingDirectory), ("$launch", installed.LaunchTarget), ("$now", now), ("$app", installed.ExternalId));
            await mark.ExecuteNonQueryAsync(ct);
        }
        var prepared = snapshot.Games.ToDictionary(g => g.Item.Identity, StringComparer.Ordinal);
        var installedByApp = snapshot.Installed.Games.ToDictionary(g => g.ExternalId, StringComparer.Ordinal);
        var added = 0; var updated = 0; var linked = 0; var excluded = snapshot.Excluded;
        foreach (var item in snapshot.AllItems)
        {
            ct.ThrowIfCancellationRequested();
            prepared.TryGetValue(item.Identity, out var owned);
            var candidates = new List<(long Copy, long Game)>();
            await using (var findCopy = EpicCommand(connection, transaction, """
                SELECT Id,GameId FROM GameCopies WHERE Store='Epic' AND
                ((ProviderNamespace=$namespace AND CatalogItemId=$catalog AND ArtifactId=$app)
                 OR (ProviderNamespace IS NULL AND ExternalId=$app)) ORDER BY ProviderNamespace IS NULL LIMIT 2;
                """, ("$namespace", item.Namespace), ("$catalog", item.CatalogItemId), ("$app", item.AppName)))
            {
                await using var reader = await findCopy.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) candidates.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
            if (candidates.Count > 1) throw new EpicApiException(EpicFailure.Protocol, "Hay varias copias locales de un identificador Epic. Se conservan sin fusionar; revisa las entradas antes de sincronizar.");
            if (owned is null && candidates.Count == 0) continue;
            long copyId;
            if (candidates.Count == 1)
            {
                copyId = candidates[0].Copy;
                if (owned is not null)
                {
                    await using var enrich = EpicCommand(connection, transaction, "UPDATE GameCopies SET ProviderNamespace=$namespace,CatalogItemId=$catalog,ArtifactId=$app,ProviderTitle=$title,ManagedBy=$managed,LastSyncedAtUtc=$now WHERE Id=$id;",
                        ("$namespace", item.Namespace), ("$catalog", item.CatalogItemId), ("$app", item.AppName), ("$title", owned.Title), ("$managed", owned.ManagedBy), ("$now", now), ("$id", copyId));
                    await enrich.ExecuteNonQueryAsync(ct); updated++;
                }
            }
            else
            {
                if (owned is null) continue;
                installedByApp.TryGetValue(item.AppName, out var installed);
                if (snapshot.OnlyInstalled && installed is null) { excluded++; continue; }
                long gameId;
                await using (var insert = EpicCommand(connection, transaction, "INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES($title,'Windows',$launch,$now); SELECT last_insert_rowid();",
                    ("$title", owned.Title), ("$launch", EpicLaunchUri(item)), ("$now", now)))
                    gameId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                added++;
                await using var copy = EpicCommand(connection, transaction, """
                    INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory,ProviderNamespace,CatalogItemId,ArtifactId,ProviderTitle,ManagedBy,InstallState,LastSyncedAtUtc,SourceTitle)
                    VALUES($game,'Epic',$app,$launch,$working,$namespace,$catalog,$app,$title,$managed,$state,$now,$title); SELECT last_insert_rowid();
                    """, ("$game", gameId), ("$app", item.AppName), ("$launch", installed?.LaunchTarget ?? EpicLaunchUri(item)), ("$working", installed?.WorkingDirectory ?? ""),
                    ("$namespace", item.Namespace), ("$catalog", item.CatalogItemId), ("$title", owned.Title), ("$managed", owned.ManagedBy), ("$state", installed is not null ? "Installed" : snapshot.Installed.IsComplete ? "NotInstalled" : "Unknown"), ("$now", now));
                copyId = Convert.ToInt64(await copy.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            await using var ownership = EpicCommand(connection, transaction, """
                INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId) VALUES($account,$copy,1,$now,$run)
                ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET IsPresent=1,LastSeenAtUtc=excluded.LastSeenAtUtc,LastCompleteSyncId=excluded.LastCompleteSyncId;
                """, ("$account", accountId), ("$copy", copyId), ("$now", now), ("$run", runId));
            await ownership.ExecuteNonQueryAsync(ct);
            await using var accountTime = EpicCommand(connection, transaction, """
                UPDATE GameCopies SET
                  PlaytimeSeconds=COALESCE((SELECT PlaytimeSeconds FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy),0),
                  PlaytimeObservedAtUtc=(SELECT PlaytimeObservedAtUtc FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy),
                  LastPlayedAtUtc=(SELECT LastPlayedAtUtc FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy),
                  PlaytimeState=CASE WHEN (SELECT PlaytimeSeconds FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy) IS NULL THEN 'Unknown' ELSE 'Stale' END
                WHERE Id=$copy;
                """, ("$account", accountId), ("$copy", copyId));
            await accountTime.ExecuteNonQueryAsync(ct);
        }
        await using (var complete = EpicCommand(connection, transaction, """
            INSERT INTO ProviderSyncRuns(Id,AccountId,CompletedAtUtc,ItemsCount) VALUES($run,$account,$now,$count);
            UPDATE ProviderAccounts SET LastSuccessfulSyncUtc=$now WHERE Id=$account;
            """, ("$run", runId), ("$account", accountId), ("$now", now), ("$count", snapshot.AllItems.Count))) await complete.ExecuteNonQueryAsync(ct);
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return new EpicSyncReport(snapshot.AllItems.Count, added, updated, linked, snapshot.Games.Count(g => installedByApp.ContainsKey(g.Item.AppName)), excluded, snapshot.Pending, snapshot.Installed.IsComplete);
    }

    public static string EpicLaunchUri(EpicLibraryItem item) => $"com.epicgames.launcher://apps/{Uri.EscapeDataString(item.Namespace)}%3A{Uri.EscapeDataString(item.CatalogItemId)}%3A{Uri.EscapeDataString(item.AppName)}?action=launch&silent=true";

    public async Task ReconcileEpicInstallationsAsync(EpicInstalledScan scan,CancellationToken ct=default)
    {
        await using var connection=await OpenAsync(ct); using var transaction=connection.BeginTransaction();
        var now=UtcNow();
        if(scan.IsComplete)
        {
            await using var reset=EpicCommand(connection,transaction,"UPDATE GameCopies SET InstallState='NotInstalled',InstallationObservedAtUtc=$now WHERE Store='Epic' AND COALESCE(InstallBackend,'')<>'Legendary';",("$now",now));
            await reset.ExecuteNonQueryAsync(ct);
        }
        foreach(var game in scan.Games)
        {
            await using var update=EpicCommand(connection,transaction,"""
                UPDATE GameCopies SET InstallState='Installed',InstallationObservedAtUtc=$now,WorkingDirectory=$working,LaunchTarget=$launch
                WHERE Store='Epic' AND ExternalId=$app AND COALESCE(InstallBackend,'')<>'Legendary' AND ($namespace IS NULL OR ProviderNamespace IS NULL OR (ProviderNamespace=$namespace AND CatalogItemId=$catalog));
                """,("$now",now),("$working",game.WorkingDirectory),("$launch",game.LaunchTarget),("$app",game.ExternalId),("$namespace",game.ProviderNamespace),("$catalog",game.CatalogItemId));
            await update.ExecuteNonQueryAsync(ct);
        }
        ct.ThrowIfCancellationRequested(); transaction.Commit();
    }
}
