using LauncherLess.Desktop.Models;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<AccountLibrarySummary> GetAccountLibrarySummaryAsync(string provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.IsActive,a.DisplayName,a.LastSuccessfulSyncUtc,
                (SELECT COUNT(*) FROM GameCopyOwnership o JOIN GameCopies c ON c.Id=o.GameCopyId
                 WHERE o.AccountId=a.Id AND o.IsPresent=1 AND c.IsRetired=0)
            FROM ProviderAccounts a WHERE a.Provider=$provider ORDER BY a.IsActive DESC,a.LastSuccessfulSyncUtc DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(false, false, null, 0, null);
        DateTimeOffset? syncedAt = reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        return new(syncedAt is not null, reader.GetInt64(0) != 0, reader.GetString(1), checked((int)reader.GetInt64(3)), syncedAt);
    }

    public async Task<string> GetAccountLibraryStatusAsync(string provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DisplayName,LastSuccessfulSyncUtc,(SELECT COUNT(*) FROM GameCopyOwnership o JOIN GameCopies c ON c.Id=o.GameCopyId WHERE o.AccountId=a.Id AND o.IsPresent=1 AND c.IsRetired=0) FROM ProviderAccounts a WHERE Provider=$provider AND IsActive=1 LIMIT 1;";
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return "Ninguna biblioteca de cuenta importada";
        var date = reader.IsDBNull(1) ? "" : DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        return $"{reader.GetString(0)} · {reader.GetInt64(2)} juegos · Última importación: {date}";
    }

    public async Task<AccountLibraryReport> ApplyAccountLibraryAsync(AccountLibrarySnapshot snapshot, CancellationToken ct = default)
    {
        if (snapshot.Provider != "GOG" || string.IsNullOrWhiteSpace(snapshot.AccountId) || string.IsNullOrWhiteSpace(snapshot.DisplayName)
            || snapshot.Games.Any(game => string.IsNullOrWhiteSpace(game.Id) || string.IsNullOrWhiteSpace(game.Title) || game.PlaytimeSeconds < 0)
            || snapshot.Games.Select(game => game.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Games.Count)
            throw new InvalidOperationException("La biblioteca de cuenta no tiene una identidad o contenido válido.");
        var scheme = "goggalaxy";
        if (snapshot.Games.Any(game => !Uri.TryCreate(game.LaunchUri, UriKind.Absolute, out var uri) || uri.Scheme != scheme))
            throw new InvalidOperationException("La biblioteca contiene una dirección de inicio no válida.");
        if (snapshot.Games.Any(game => game.CoverUrl is not null && (!Uri.TryCreate(game.CoverUrl, UriKind.Absolute, out var image) || image.Scheme != "https")))
            throw new InvalidOperationException("La biblioteca contiene una portada no válida.");
        await using var connection = await OpenAsync(ct); using var transaction = connection.BeginTransaction();
        await using (var deactivate = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider;", ("$provider", snapshot.Provider))) await deactivate.ExecuteNonQueryAsync(ct);
        await using (var account = EpicCommand(connection, transaction, """
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES($provider,$external,$name,1)
            ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;
            """, ("$provider", snapshot.Provider), ("$external", snapshot.AccountId), ("$name", snapshot.DisplayName))) await account.ExecuteNonQueryAsync(ct);
        await using var find = EpicCommand(connection, transaction, "SELECT Id FROM ProviderAccounts WHERE Provider=$provider AND ExternalAccountId=$external;", ("$provider", snapshot.Provider), ("$external", snapshot.AccountId));
        var accountId = Convert.ToInt64(await find.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var absent = EpicCommand(connection, transaction, "UPDATE GameCopyOwnership SET IsPresent=0 WHERE AccountId=$account;", ("$account", accountId))) await absent.ExecuteNonQueryAsync(ct);
        var added = 0; var linked = 0; var updated = 0; var run = Guid.NewGuid().ToString("N"); var now = UtcNow();
        foreach (var game in snapshot.Games)
        {
            long copyId = 0; long gameId = 0; string? localTarget = null; string working = "";
            await using (var existing = EpicCommand(connection, transaction, "SELECT Id,GameId,LaunchTarget,WorkingDirectory FROM GameCopies WHERE Store=$provider AND ExternalId=$external ORDER BY Id LIMIT 2;", ("$provider", snapshot.Provider), ("$external", game.Id)))
            await using (var reader = await existing.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct)) { copyId = reader.GetInt64(0); gameId = reader.GetInt64(1); localTarget = reader.GetString(2); working = reader.GetString(3); }
                if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Hay dos copias con la misma identidad de tienda. No se ha aplicado la biblioteca.");
            }
            if (copyId == 0)
            {
                await using var insert = EpicCommand(connection, transaction, """
                    INSERT INTO Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,AddedAtUtc) VALUES($title,$provider,$launch,'','',$now);
                    SELECT last_insert_rowid();
                    """, ("$title", game.Title), ("$provider", snapshot.Provider), ("$launch", game.LaunchUri), ("$now", now));
                gameId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                added++;
                await using var insertCopy = EpicCommand(connection, transaction, """
                    INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory,SourceTitle) VALUES($game,$provider,$external,$launch,'',$title);
                    SELECT last_insert_rowid();
                    """, ("$game", gameId), ("$provider", snapshot.Provider), ("$external", game.Id), ("$launch", game.LaunchUri), ("$title", game.Title));
                copyId = Convert.ToInt64(await insertCopy.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            else updated++;
            long? seconds = game.PlaytimeSeconds;
            if (seconds is null)
            {
                await using var previous = EpicCommand(connection, transaction, "SELECT PlaytimeSeconds FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy;", ("$account", accountId), ("$copy", copyId));
                var value = await previous.ExecuteScalarAsync(ct); if (value is not (null or DBNull)) seconds = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            working = Directory.Exists(game.InstallDirectory) ? game.InstallDirectory! : working;
            var installed = File.Exists(localTarget) || Directory.Exists(working);
            var launch = File.Exists(localTarget) && snapshot.Provider == "GOG" ? localTarget! : game.LaunchUri;
            await using (var save = EpicCommand(connection, transaction, """
                UPDATE GameCopies SET ExternalId=$external,LaunchTarget=$launch,WorkingDirectory=$working,PlaytimeSeconds=$seconds,PlaytimeState=$state,
                    SourceTitle=CASE WHEN SourceTitle='' THEN $title ELSE SourceTitle END,
                    LastPlayedAtUtc=$last,LastSyncedAtUtc=$now,CoverUrl=COALESCE($cover,CoverUrl),
                    LaunchTarget=CASE WHEN InstallBackend='Gogdl' THEN LaunchTarget ELSE $launch END,
                    WorkingDirectory=CASE WHEN InstallBackend='Gogdl' THEN WorkingDirectory ELSE $working END,
                    InstallState=CASE WHEN InstallBackend='Gogdl' THEN InstallState ELSE $install END WHERE Id=$copy;
                INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc)
                VALUES($account,$copy,1,$now,$run,$known,$observed,$lastPlayed)
                ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET IsPresent=1,LastSeenAtUtc=excluded.LastSeenAtUtc,
                    LastCompleteSyncId=excluded.LastCompleteSyncId,PlaytimeSeconds=COALESCE(excluded.PlaytimeSeconds,GameCopyOwnership.PlaytimeSeconds),
                    PlaytimeObservedAtUtc=COALESCE(excluded.PlaytimeObservedAtUtc,GameCopyOwnership.PlaytimeObservedAtUtc),
                    LastPlayedAtUtc=COALESCE(excluded.LastPlayedAtUtc,GameCopyOwnership.LastPlayedAtUtc);
                """, ("$external", game.Id), ("$launch", launch), ("$working", working), ("$seconds", seconds ?? 0), ("$state", game.PlaytimeSeconds is not null ? "Available" : seconds is not null ? "Stale" : "Unknown"),
                ("$last", game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), ("$now", now), ("$cover", game.CoverUrl),
                ("$install", installed ? "Installed" : "NotInstalled"), ("$copy", copyId), ("$account", accountId), ("$run", run), ("$title", game.Title),
                ("$lastPlayed", game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                ("$known", game.PlaytimeSeconds), ("$observed", game.PlaytimeSeconds is not null ? now : null))) await save.ExecuteNonQueryAsync(ct);
        }
        await using (var finished = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET LastSuccessfulSyncUtc=$now WHERE Id=$account;", ("$now", now), ("$account", accountId))) await finished.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return new(added, linked, updated, snapshot.Games.Count);
    }
}
