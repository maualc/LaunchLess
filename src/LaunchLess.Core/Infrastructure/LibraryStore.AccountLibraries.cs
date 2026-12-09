using LaunchLess.Desktop.Models;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<int> RetireImportedProviderCopiesAsync(string provider, CancellationToken ct = default, IProgress<int>? progress = null)
    {
        if (provider is not ("Steam" or "Epic" or "GOG" or "Amazon" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch")) throw new ArgumentException("Proveedor no compatible.", nameof(provider));
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        const string targets = "c.Store=$provider AND c.IsRetired=0 AND EXISTS(SELECT 1 FROM GameCopyOwnership o WHERE o.GameCopyId=c.Id)";
        await using (var check = EpicCommand(connection, transaction, $"SELECT EXISTS(SELECT 1 FROM GameCopies c WHERE {targets} AND (EXISTS(SELECT 1 FROM PlaySessions s WHERE s.GameCopyId=c.Id AND s.State='Running') OR EXISTS(SELECT 1 FROM DownloadJobs d WHERE d.GameCopyId=c.Id AND d.State NOT IN ('Completed','Failed','Canceled','Cancelled'))));", ("$provider", provider)))
            if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException("Close running games and finish or cancel downloads before removing imported games.");
        var ids = new List<long>();
        await using (var select = EpicCommand(connection, transaction, $"SELECT c.Id FROM GameCopies c WHERE {targets} ORDER BY c.Id;", ("$provider", provider)))
        await using (var reader = await select.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        await using (var markers = EpicCommand(connection, transaction, "CREATE TABLE IF NOT EXISTS RemovedImportCopies(CopyStableId TEXT PRIMARY KEY, RetiredAtUtc TEXT NOT NULL);"))
            await markers.ExecuteNonQueryAsync(ct);
        var now = UtcNow();
        var count = 0;
        foreach (var batch in ids.Chunk(50))
        {
            var range = "c.Id >= $first AND c.Id <= $last";
            await using (var identities = EpicCommand(connection, transaction, $"""
                INSERT OR IGNORE INTO RetiredCopies(CopyStableId,Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,AccountExternalId,RetiredAtUtc)
                SELECT c.StableId,c.Store,c.ExternalId,COALESCE(c.ProviderNamespace,''),COALESCE(c.CatalogItemId,''),COALESCE(c.ArtifactId,''),
                    (SELECT a.ExternalAccountId FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId WHERE o.GameCopyId=c.Id ORDER BY a.IsActive DESC LIMIT 1),$now
                FROM GameCopies c WHERE {targets} AND {range};
                """, ("$provider", provider), ("$now", now), ("$first", batch[0]), ("$last", batch[^1]))) await identities.ExecuteNonQueryAsync(ct);
            await using (var mark = EpicCommand(connection, transaction, $"INSERT OR REPLACE INTO RemovedImportCopies(CopyStableId,RetiredAtUtc) SELECT c.StableId,$now FROM GameCopies c WHERE {targets} AND {range};", ("$provider", provider), ("$now", now), ("$first", batch[0]), ("$last", batch[^1])))
                await mark.ExecuteNonQueryAsync(ct);
            await using var update = EpicCommand(connection, transaction, $"UPDATE GameCopies AS c SET IsRetired=1,RetiredAtUtc=$now WHERE {targets} AND {range};", ("$provider", provider), ("$now", now), ("$first", batch[0]), ("$last", batch[^1]));
            count += await update.ExecuteNonQueryAsync(ct);
            progress?.Report(count * 99 / ids.Count);
        }
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
        progress?.Report(100);
        return count;
    }

    public async Task<int> RestoreRemovedImportsAsync(string provider, string accountId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        var count = await RestoreRemovedImportsCoreAsync(connection, transaction, provider, accountId, ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
        return count;
    }

    private static async Task<int> RestoreRemovedImportsCoreAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string provider, string accountId, CancellationToken ct)
    {
        await using (var create = EpicCommand(connection, transaction, "CREATE TABLE IF NOT EXISTS RemovedImportCopies(CopyStableId TEXT PRIMARY KEY, RetiredAtUtc TEXT NOT NULL);"))
            await create.ExecuteNonQueryAsync(ct);
        // Older versions did not mark bulk removals. Their copies share one exact retirement timestamp.
        await using (var legacy = EpicCommand(connection, transaction, """
            INSERT OR IGNORE INTO RemovedImportCopies(CopyStableId,RetiredAtUtc)
            SELECT c.StableId,c.RetiredAtUtc FROM GameCopies c
            WHERE c.Store=$provider AND c.IsRetired=1 AND c.RetiredAtUtc IS NOT NULL
              AND c.RetiredAtUtc IN (SELECT RetiredAtUtc FROM GameCopies WHERE Store=$provider AND IsRetired=1
                                     GROUP BY RetiredAtUtc HAVING COUNT(*) > 1);
            """, ("$provider", provider))) await legacy.ExecuteNonQueryAsync(ct);
        const string eligible = "Store=$provider AND IsRetired=1 AND EXISTS(SELECT 1 FROM RemovedImportCopies r WHERE r.CopyStableId=GameCopies.StableId AND r.RetiredAtUtc=GameCopies.RetiredAtUtc) AND EXISTS(SELECT 1 FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId WHERE o.GameCopyId=GameCopies.Id AND a.Provider=$provider AND a.ExternalAccountId=$account AND o.IsPresent=1)";
        await using (var delete = EpicCommand(connection, transaction, $"DELETE FROM RetiredCopies WHERE CopyStableId IN (SELECT StableId FROM GameCopies WHERE {eligible});", ("$provider", provider), ("$account", accountId))) await delete.ExecuteNonQueryAsync(ct);
        await using var restore = EpicCommand(connection, transaction, $"UPDATE GameCopies SET IsRetired=0,RetiredAtUtc=NULL WHERE {eligible};", ("$provider", provider), ("$account", accountId));
        var count = await restore.ExecuteNonQueryAsync(ct);
        await using (var cleanup = EpicCommand(connection, transaction, "DELETE FROM RemovedImportCopies WHERE CopyStableId IN (SELECT StableId FROM GameCopies WHERE IsRetired=0);")) await cleanup.ExecuteNonQueryAsync(ct);
        return count;
    }

    public async Task<AccountLibrarySummary> GetAccountLibrarySummaryAsync(string provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.IsActive,a.DisplayName,a.LastSuccessfulSyncUtc,
                (SELECT COUNT(*) FROM GameCopyOwnership o JOIN GameCopies c ON c.Id=o.GameCopyId
                 WHERE o.AccountId=a.Id AND o.IsPresent=1 AND c.IsRetired=0),
                a.ExternalAccountId
            FROM ProviderAccounts a WHERE a.Provider=$provider ORDER BY a.IsActive DESC,a.LastSuccessfulSyncUtc DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(false, false, null, 0, null);
        DateTimeOffset? syncedAt = reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        return new(syncedAt is not null, reader.GetInt64(0) != 0, reader.GetString(1), checked((int)reader.GetInt64(3)), syncedAt)
        {
            ExternalAccountId = reader.GetString(4)
        };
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

    public Task<AccountLibraryReport> ApplyAccountLibraryAsync(AccountLibrarySnapshot snapshot, CancellationToken ct = default)
        => ApplyAccountLibraryCoreAsync(snapshot, null, null, false, ct);

    public Task<AccountLibraryReport> ApplyAmazonAccountLibraryAsync(AccountLibrarySnapshot snapshot, byte[] protectedProfile, CancellationToken ct = default)
    {
        if (snapshot.Provider != "Amazon" || protectedProfile is not { Length: > 0 })
            throw new ArgumentException("Falta el perfil protegido de Amazon.");
        return ApplyAccountLibraryCoreAsync(snapshot, protectedProfile, null, false, ct);
    }

    public Task<AccountLibraryReport> ApplyAmazonAccountLibraryIfUnchangedAsync(AccountLibrarySnapshot snapshot, byte[] protectedProfile,
        byte[]? expectedProfile, CancellationToken ct = default, bool restoreRemoved = true)
    {
        if (snapshot.Provider != "Amazon" || protectedProfile is not { Length: > 0 })
            throw new ArgumentException("Falta el perfil protegido de Amazon.");
        return ApplyAccountLibraryCoreAsync(snapshot, protectedProfile, expectedProfile, true, ct, restoreRemoved);
    }

    internal Task<AccountLibraryReport> ApplyDownloadEngineLibraryAsync(AccountLibrarySnapshot snapshot, byte[] protectedProfile,
        byte[]? expectedProfile, CancellationToken ct)
    {
        if (snapshot.Provider is not ("GOG" or "Amazon") || protectedProfile.Length == 0)
            throw new ArgumentException("The account library requires a protected download engine profile.");
        return ApplyAccountLibraryCoreAsync(snapshot, protectedProfile, expectedProfile, true, ct);
    }

    private async Task<AccountLibraryReport> ApplyAccountLibraryCoreAsync(AccountLibrarySnapshot snapshot, byte[]? protectedProfile,
        byte[]? expectedProfile, bool requireUnchangedProfile, CancellationToken ct, bool restoreRemoved = true)
    {
        if (LaunchScheme(snapshot.Provider) is not { } scheme || string.IsNullOrWhiteSpace(snapshot.AccountId) || string.IsNullOrWhiteSpace(snapshot.DisplayName)
            || snapshot.Games.Any(game => string.IsNullOrWhiteSpace(game.Id) || string.IsNullOrWhiteSpace(game.Title) || game.PlaytimeSeconds < 0)
            || snapshot.Games.Select(game => game.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Games.Count)
            throw new InvalidOperationException("La biblioteca de cuenta no tiene una identidad o contenido válido.");
        if (snapshot.Games.Any(game => !Uri.TryCreate(game.LaunchUri, UriKind.Absolute, out var uri) || uri.Scheme != scheme))
            throw new InvalidOperationException("La biblioteca contiene una dirección de inicio no válida.");
        if (snapshot.Games.Any(game => game.CoverUrl is not null && (!Uri.TryCreate(game.CoverUrl, UriKind.Absolute, out var image) || image.Scheme != "https")))
            throw new InvalidOperationException("La biblioteca contiene una portada no válida.");
        if (snapshot.Games.Any(game => game.BackgroundUrl is not null && (!Uri.TryCreate(game.BackgroundUrl, UriKind.Absolute, out var bg) || bg.Scheme != "https")))
            throw new InvalidOperationException("La biblioteca contiene un fondo no válido.");
        await using var connection = protectedProfile is not null || requireUnchangedProfile
            ? await OpenCredentialsAsync(ct) : await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        var engine = snapshot.Provider == "GOG" ? "Gogdl" : "Nile";
        if (requireUnchangedProfile)
        {
            await using var current = EpicCommand(connection, transaction,
                $"SELECT ProtectedPayload FROM {CredentialSchema}.DownloadEngineProfiles WHERE Engine=$engine;", ("$engine", engine));
            var existing = await current.ExecuteScalarAsync(ct) as byte[];
            var matches = existing is null ? expectedProfile is null
                : expectedProfile is not null && existing.AsSpan().SequenceEqual(expectedProfile);
            if (!matches) throw new InvalidOperationException("The download engine profile changed during synchronization. Try again.");
        }
        await using (var deactivate = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider;", ("$provider", snapshot.Provider))) await deactivate.ExecuteNonQueryAsync(ct);
        await using (var account = EpicCommand(connection, transaction, """
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES($provider,$external,$name,1)
            ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;
            """, ("$provider", snapshot.Provider), ("$external", snapshot.AccountId), ("$name", snapshot.DisplayName))) await account.ExecuteNonQueryAsync(ct);
        await using var find = EpicCommand(connection, transaction, "SELECT Id FROM ProviderAccounts WHERE Provider=$provider AND ExternalAccountId=$external;", ("$provider", snapshot.Provider), ("$external", snapshot.AccountId));
        var accountId = Convert.ToInt64(await find.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var absent = EpicCommand(connection, transaction, "UPDATE GameCopyOwnership SET IsPresent=0 WHERE AccountId=$account;", ("$account", accountId))) await absent.ExecuteNonQueryAsync(ct);
        var added = 0; var linked = 0; var updated = 0; var run = Guid.NewGuid().ToString("N"); var now = UtcNow();
        // EA, Ubisoft, Battle.net, Rockstar, Xbox and itch.io reconcile account entries with local installations.
        var reconciles = snapshot.Provider is "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch";
        var localByTitle = snapshot.Provider is "EA" or "Ubisoft" or "Rockstar" or "Xbox" or "Itch"
            ? await LocalInstallationsByTitleAsync(connection, transaction, snapshot, ct)
            : new Dictionary<string, long>();
        foreach (var game in snapshot.Games)
        {
            long copyId = 0; long gameId = 0; string? localTarget = null; string working = ""; var external = game.Id;
            var lookup = snapshot.Provider == "Xbox"
                ? "SELECT Id,GameId,LaunchTarget,WorkingDirectory,ExternalId FROM GameCopies WHERE Store='Xbox' AND (ExternalId=$external OR CatalogItemId=$external OR ($catalog IS NOT NULL AND CatalogItemId=$catalog) OR ($namespace IS NOT NULL AND ProviderNamespace=$namespace)) ORDER BY ExternalId=$external DESC,Id LIMIT 2;"
                : reconciles
                ? "SELECT Id,GameId,LaunchTarget,WorkingDirectory,ExternalId FROM GameCopies WHERE Store=$provider AND (ExternalId=$external OR CatalogItemId=$external) ORDER BY ExternalId=$external DESC,Id LIMIT 2;"
                : "SELECT Id,GameId,LaunchTarget,WorkingDirectory,ExternalId FROM GameCopies WHERE Store=$provider AND ExternalId=$external ORDER BY Id LIMIT 2;";
            await using (var existing = snapshot.Provider == "Xbox"
                ? EpicCommand(connection, transaction, lookup, ("$provider", snapshot.Provider), ("$external", game.Id), ("$catalog", game.CatalogItemId), ("$namespace", game.ProviderNamespace))
                : EpicCommand(connection, transaction, lookup, ("$provider", snapshot.Provider), ("$external", game.Id)))
            await using (var reader = await existing.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct)) { copyId = reader.GetInt64(0); gameId = reader.GetInt64(1); localTarget = reader.GetString(2); working = reader.GetString(3); external = reader.GetString(4); }
                if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Hay dos copias con la misma identidad de tienda. No se ha aplicado la biblioteca.");
            }
            if (copyId == 0 && localByTitle.TryGetValue(AccountTitleKey(game.Title), out var localCopy))
            {
                await using var adopt = EpicCommand(connection, transaction,
                    "UPDATE GameCopies SET CatalogItemId=COALESCE($catalog,CatalogItemId,$external),ProviderNamespace=COALESCE($namespace,ProviderNamespace) WHERE Id=$copy; SELECT GameId,LaunchTarget,WorkingDirectory,ExternalId FROM GameCopies WHERE Id=$copy;",
                    ("$external", game.Id), ("$catalog", game.CatalogItemId), ("$namespace", game.ProviderNamespace), ("$copy", localCopy));
                await using var adopted = await adopt.ExecuteReaderAsync(ct);
                if (await adopted.ReadAsync(ct))
                {
                    copyId = localCopy; gameId = adopted.GetInt64(0); localTarget = adopted.GetString(1); working = adopted.GetString(2); external = adopted.GetString(3);
                    linked++;
                }
            }
            var defaultEvidence = game.EvidenceKind?.ToString()
                ?? (snapshot.Provider == "Xbox"
                    ? (string.Equals(game.ManagedBy, "PC Game Pass", StringComparison.OrdinalIgnoreCase)
                        ? nameof(CopyEvidenceKind.SubscriptionCatalog)
                        : nameof(CopyEvidenceKind.AccountHistoryOnly))
                    : nameof(CopyEvidenceKind.OwnedInAccount));
            if (copyId == 0)
            {
                await using var insert = EpicCommand(connection, transaction, """
                    INSERT INTO Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,AddedAtUtc) VALUES($title,$provider,$launch,'','',$now);
                    SELECT last_insert_rowid();
                    """, ("$title", game.Title), ("$provider", snapshot.Provider), ("$launch", game.LaunchUri), ("$now", now));
                gameId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                added++;
                await using var insertCopy = EpicCommand(connection, transaction, """
                    INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory,SourceTitle,ProviderNamespace,CatalogItemId,ManagedBy,EvidenceKind) VALUES($game,$provider,$external,$launch,'',$title,$namespace,$catalog,$managedBy,$evidence);
                    SELECT last_insert_rowid();
                    """, ("$game", gameId), ("$provider", snapshot.Provider), ("$external", game.Id), ("$launch", game.LaunchUri), ("$title", game.Title),
                    ("$namespace", game.ProviderNamespace), ("$catalog", game.CatalogItemId), ("$managedBy", game.ManagedBy), ("$evidence", defaultEvidence));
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
            // A local installation keeps its own launch (Battle.net and itch-setup also need their folder; packaged Xbox uses xbox-app://).
            var isXboxAppTarget = snapshot.Provider == "Xbox" && localTarget is not null && localTarget.StartsWith("xbox-app://", StringComparison.OrdinalIgnoreCase);
            var keepLocal = isXboxAppTarget && (string.IsNullOrWhiteSpace(working) || Directory.Exists(working))
                || snapshot.Provider is "GOG" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" && File.Exists(localTarget)
                && (snapshot.Provider is not ("BattleNet" or "Itch") || Directory.Exists(working));
            var installed = snapshot.Provider is "BattleNet" or "Xbox" or "Itch" ? keepLocal : File.Exists(localTarget) || Directory.Exists(working);
            var effectiveEvidence = installed && !string.Equals(defaultEvidence, nameof(CopyEvidenceKind.SubscriptionCatalog), StringComparison.Ordinal)
                ? nameof(CopyEvidenceKind.InstalledManifest)
                : defaultEvidence;
            var launch = keepLocal ? localTarget! : game.LaunchUri;
            if (reconciles && !keepLocal) working = "";
            await using (var save = EpicCommand(connection, transaction, """
                UPDATE GameCopies SET ExternalId=$external,LaunchTarget=$launch,WorkingDirectory=$working,PlaytimeSeconds=$seconds,PlaytimeState=$state,
                    Arguments=CASE WHEN $clearArguments=1 THEN '' ELSE Arguments END,
                    SourceTitle=CASE WHEN SourceTitle='' OR ($provider='GOG' AND SourceTitle='GOG ' || $external) THEN $title ELSE SourceTitle END,
                    ProviderNamespace=COALESCE($namespace,ProviderNamespace),
                    CatalogItemId=COALESCE($catalog,CatalogItemId),
                    ManagedBy=CASE WHEN $provider='Xbox' THEN $managedBy ELSE COALESCE($managedBy,ManagedBy) END,
                    EvidenceKind=$evidence,
                    LastPlayedAtUtc=COALESCE($last,LastPlayedAtUtc),LastSyncedAtUtc=$now,CoverUrl=COALESCE($cover,CoverUrl),BackgroundUrl=COALESCE($background,BackgroundUrl),
                    LaunchTarget=CASE WHEN InstallBackend IN ('Gogdl','Nile') THEN LaunchTarget ELSE $launch END,
                    WorkingDirectory=CASE WHEN InstallBackend IN ('Gogdl','Nile') THEN WorkingDirectory ELSE $working END,
                    InstallState=CASE WHEN InstallBackend IN ('Gogdl','Nile') THEN InstallState ELSE $install END WHERE Id=$copy;
                UPDATE Games SET Title=$title WHERE Id=$gameId AND $provider='GOG' AND Title='GOG ' || $external;
                INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc)
                VALUES($account,$copy,1,$now,$run,$known,$observed,$lastPlayed)
                ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET IsPresent=1,LastSeenAtUtc=excluded.LastSeenAtUtc,
                    LastCompleteSyncId=excluded.LastCompleteSyncId,PlaytimeSeconds=COALESCE(excluded.PlaytimeSeconds,GameCopyOwnership.PlaytimeSeconds),
                    PlaytimeObservedAtUtc=COALESCE(excluded.PlaytimeObservedAtUtc,GameCopyOwnership.PlaytimeObservedAtUtc),
                    LastPlayedAtUtc=COALESCE(excluded.LastPlayedAtUtc,GameCopyOwnership.LastPlayedAtUtc);
                """, ("$external", external), ("$provider", snapshot.Provider), ("$clearArguments", reconciles && !keepLocal ? 1 : 0), ("$launch", launch), ("$working", working), ("$seconds", seconds ?? 0), ("$state", game.PlaytimeSeconds is not null ? "Available" : seconds is not null ? "Stale" : "Unknown"),
                ("$namespace", game.ProviderNamespace), ("$catalog", game.CatalogItemId), ("$managedBy", game.ManagedBy), ("$evidence", effectiveEvidence),
                ("$last", game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), ("$now", now), ("$cover", game.CoverUrl), ("$background", game.BackgroundUrl),
                ("$install", installed ? "Installed" : "NotInstalled"), ("$copy", copyId), ("$gameId", gameId), ("$account", accountId), ("$run", run), ("$title", game.Title),
                ("$lastPlayed", game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                ("$known", game.PlaytimeSeconds), ("$observed", game.PlaytimeSeconds is not null ? now : null))) await save.ExecuteNonQueryAsync(ct);
        }
        await using (var finished = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET LastSuccessfulSyncUtc=$now WHERE Id=$account;", ("$now", now), ("$account", accountId))) await finished.ExecuteNonQueryAsync(ct);
        if (protectedProfile is not null)
        {
            await using var profile = EpicCommand(connection, transaction, $"""
                INSERT INTO {CredentialSchema}.DownloadEngineProfiles(Engine,ProtectedPayload,UpdatedAtUtc,AccountExternalId) VALUES($engine,$payload,$now,$account)
                ON CONFLICT(Engine) DO UPDATE SET ProtectedPayload=excluded.ProtectedPayload,UpdatedAtUtc=excluded.UpdatedAtUtc,AccountExternalId=excluded.AccountExternalId;
                """, ("$engine", engine), ("$payload", protectedProfile), ("$now", now), ("$account", snapshot.AccountId));
            await profile.ExecuteNonQueryAsync(ct);
            if (restoreRemoved) await RestoreRemovedImportsCoreAsync(connection, transaction, snapshot.Provider, snapshot.AccountId, ct);
        }
        await AutoMergeCrossStoreDuplicatesWithinTransactionAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
        return new(added, linked, updated, snapshot.Games.Count);
    }

    /// <summary>The URL scheme the client of a store opens its account games with.</summary>
    public static string? LaunchScheme(string provider) => provider switch
    {
        "GOG" => "goggalaxy",
        "Amazon" => "nile",
        "EA" => "origin2",
        "Ubisoft" => "uplay",
        "BattleNet" => "battlenet",
        "Rockstar" => "rockstar",
        "Xbox" => "xbox",
        "Itch" => "itch",
        _ => null
    };

    internal async Task<bool> SaveStoreArtworkUrlsAsync(long gameCopyId, string store, string externalId,
        string? coverUrl, string? backgroundUrl, CancellationToken ct = default)
    {
        if (coverUrl is not null && (!Uri.TryCreate(coverUrl, UriKind.Absolute, out var cover) || cover.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("La portada de la tienda no es una dirección HTTPS válida.");
        if (backgroundUrl is not null && (!Uri.TryCreate(backgroundUrl, UriKind.Absolute, out var background) || background.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("El fondo de la tienda no es una dirección HTTPS válida.");
        if (coverUrl is null && backgroundUrl is null) return false;
        await using var connection = await OpenAsync(ct);
        await using var command = EpicCommand(connection, null, """
            UPDATE GameCopies
            SET CoverUrl = CASE WHEN $cover IS NOT NULL THEN $cover ELSE CoverUrl END,
                BackgroundUrl = CASE WHEN $background IS NOT NULL THEN $background ELSE BackgroundUrl END
            WHERE Id = $copy AND Store = $store AND ExternalId = $external;
            """,
            ("$cover", coverUrl), ("$background", backgroundUrl),
            ("$copy", gameCopyId), ("$store", store), ("$external", externalId));
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    private static readonly System.Text.RegularExpressions.Regex BracketedTrademarkRegex =
        new(@"\s*[\(\[]\s*(?:tm|r|c)\s*[\)\]]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Trademark signs are dropped first: compatibility normalization would turn "™" into the letters "TM".
    internal static string AccountTitleKey(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var cleaned = StripMarks(title)
            .Normalize(System.Text.NormalizationForm.FormKC)
            .Normalize(System.Text.NormalizationForm.FormD);
        var chars = new List<char>(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) chars.Add(char.ToLowerInvariant(ch));
        }
        return new string(chars.ToArray());
    }

    internal static string StripMarks(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var withoutSymbols = string.Concat(value.Where(character => character is not ('™' or '®' or '©' or '℠')));
        return BracketedTrademarkRegex.Replace(withoutSymbols, "");
    }

    internal static bool HasTrademarkMarks(string value) =>
        !string.IsNullOrEmpty(value) && (value.Any(ch => ch is '™' or '®' or '©' or '℠') || BracketedTrademarkRegex.IsMatch(value));

    private static async Task<Dictionary<(string Store, string ExternalId), (long GameId, string ExternalId)>> FindAccountCopiesForInstallationsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        IReadOnlyList<InstalledGameImport> installations, CancellationToken ct)
    {
        var matches = new Dictionary<(string Store, string ExternalId), (long GameId, string ExternalId)>();
        foreach (var store in installations.Where(install => install.Store is "EA" or "Ubisoft" or "Xbox" or "Itch").GroupBy(install => install.Store))
        {
            var localByTitle = store.Where(install => !string.IsNullOrWhiteSpace(install.ExternalId)
                    && !string.IsNullOrWhiteSpace(install.Name) && !string.IsNullOrWhiteSpace(install.LaunchTarget))
                .GroupBy(install => AccountTitleKey(install.Name))
                .Where(group => group.Key.Length > 0 && group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().ExternalId, StringComparer.Ordinal);
            var copies = new List<(string Key, long GameId, string ExternalId, bool CanLink)>();
            await using var command = EpicCommand(connection, transaction, """
                SELECT COALESCE(NULLIF(c.SourceTitle,''),g.Title),c.GameId,c.ExternalId,
                    c.CatalogItemId IS NULL AND EXISTS(
                        SELECT 1 FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId
                        WHERE o.GameCopyId=c.Id AND o.IsPresent=1 AND a.IsActive=1)
                FROM GameCopies c JOIN Games g ON g.Id=c.GameId
                WHERE c.Store=$store AND c.IsRetired=0;
                """, ("$store", store.Key));
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    copies.Add((AccountTitleKey(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2), reader.GetBoolean(3)));
            foreach (var group in copies.GroupBy(copy => copy.Key).Where(group => group.Count() == 1))
            {
                var copy = group.Single();
                if (copy.CanLink && localByTitle.TryGetValue(group.Key, out var localId))
                    matches.TryAdd((store.Key, localId), (copy.GameId, copy.ExternalId));
            }
        }
        return matches;
    }

    // Local-only copies (found on this computer, never seen in an account) whose title matches exactly one account game
    // and exactly one installation. Anything ambiguous stays separate.
    private static async Task<Dictionary<string, long>> LocalInstallationsByTitleAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, AccountLibrarySnapshot snapshot, CancellationToken ct)
    {
        var accountTitles = snapshot.Games.GroupBy(game => AccountTitleKey(game.Title)).Where(group => group.Key.Length > 0 && group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var local = new List<(string Key, long Id)>();
        await using (var command = EpicCommand(connection, transaction, """
            SELECT c.Id,COALESCE(NULLIF(c.SourceTitle,''),g.Title) FROM GameCopies c JOIN Games g ON g.Id=c.GameId
            WHERE c.Store=$provider AND c.IsRetired=0 AND c.CatalogItemId IS NULL
              AND NOT EXISTS(SELECT 1 FROM GameCopyOwnership o WHERE o.GameCopyId=c.Id);
            """, ("$provider", snapshot.Provider)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) local.Add((AccountTitleKey(reader.GetString(1)), reader.GetInt64(0)));
        return local.GroupBy(item => item.Key).Where(group => group.Count() == 1 && accountTitles.Contains(group.Key))
            .ToDictionary(group => group.Key, group => group.Single().Id, StringComparer.Ordinal);
    }
}
