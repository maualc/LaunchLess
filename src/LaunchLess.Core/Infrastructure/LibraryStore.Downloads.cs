using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public Task<IReadOnlyList<DownloadJob>> GetDownloadJobsAsync(CancellationToken ct = default) =>
        GetDownloadJobsForPlatformAsync(linux: false, ct);

    internal async Task<IReadOnlyList<DownloadJob>> GetDownloadJobsForPlatformAsync(bool linux, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,State,
                   ProgressPercent,BytesDownloaded,TotalBytes,SpeedBytesPerSecond,ErrorMessage,CreatedAtUtc,UpdatedAtUtc,
                   AccountExternalId,CopyStableId,LibraryIdentity,ProviderNamespace,CatalogItemId,ArtifactId,
                   Priority,QueueOrder,FailureCode,FailureDiagnostic,PauseReason,EstimatedDownloadBytes,EstimatedInstalledBytes,
                   RequiredFreeBytes,EstimateSource,EstimateUpdatedAtUtc,ProgressPhase,PhaseProgressPercent,ScheduledForUtc,
                   DlcSelectionMode,SelectedDlcIdsJson,TargetPlatform
            FROM DownloadJobs WHERE (TargetPlatform <> 'Windows')=$linux
            ORDER BY CASE State WHEN 'Downloading' THEN 0 WHEN 'Queued' THEN 1 WHEN 'Paused' THEN 2 ELSE 3 END,
                Priority DESC,QueueOrder,CreatedAtUtc,Id;
            """;
        var result = new List<DownloadJob>();
        command.Parameters.AddWithValue("$linux", linux ? 1 : 0);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var dlcModeText = reader.IsDBNull(37) ? null : reader.GetString(37);
            var dlcMode = Enum.TryParse<DownloadDlcSelectionMode>(dlcModeText, ignoreCase: true, out var parsedMode)
                ? parsedMode : DownloadDlcSelectionMode.SkipAll;
            var dlcIds = ParseStringArrayJson(reader.IsDBNull(38) ? null : reader.GetString(38));
            result.Add(new DownloadJob(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                reader.GetString(9), reader.GetString(10), reader.GetDouble(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14),
                reader.IsDBNull(15) ? null : reader.GetString(15), DateTimeOffset.Parse(reader.GetString(16), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture),
                reader.IsDBNull(18) ? null : reader.GetString(18), reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.IsDBNull(20) ? null : reader.GetString(20), reader.IsDBNull(21) ? null : reader.GetString(21),
                reader.IsDBNull(22) ? null : reader.GetString(22), reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.GetInt32(24), reader.GetInt64(25), reader.IsDBNull(26) ? null : reader.GetString(26),
                reader.IsDBNull(27) ? null : reader.GetString(27), reader.IsDBNull(28) ? null : reader.GetString(28),
                reader.IsDBNull(29) ? null : reader.GetInt64(29), reader.IsDBNull(30) ? null : reader.GetInt64(30),
                reader.IsDBNull(31) ? null : reader.GetInt64(31), reader.IsDBNull(32) ? null : reader.GetString(32),
                reader.IsDBNull(33) ? null : DateTimeOffset.Parse(reader.GetString(33), CultureInfo.InvariantCulture),
                reader.GetString(34), reader.GetDouble(35),
                reader.IsDBNull(36) ? null : DateTimeOffset.Parse(reader.GetString(36), CultureInfo.InvariantCulture),
                dlcMode, dlcIds)
            {
                TargetPlatform = Enum.Parse<DownloadTargetPlatform>(reader.GetString(39))
            });
        }
        return result;
    }

    public async Task CreateDownloadJobAsync(DownloadJob job, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var identity = await ReadDownloadCopyIdentityAsync(connection, (SqliteTransaction)transaction, job.GameCopyId, ct)
            ?? throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        if (!CopyMatchesJob(job, identity))
            throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        if (string.IsNullOrWhiteSpace(identity.AccountExternalId) || !identity.IsPresent)
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        if (job.Store == "Epic" && (string.IsNullOrWhiteSpace(identity.ProviderNamespace)
            || string.IsNullOrWhiteSpace(identity.CatalogItemId) || string.IsNullOrWhiteSpace(identity.ArtifactId)))
            throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");

        job.AccountExternalId = identity.AccountExternalId;
        job.CopyStableId = identity.CopyStableId;
        job.LibraryIdentity = identity.LibraryIdentity;
        job.ProviderNamespace = identity.ProviderNamespace;
        job.CatalogItemId = identity.CatalogItemId;
        job.ArtifactId = identity.ArtifactId;
        if (job.TargetPlatform != DownloadTargetPlatform.Windows)
        {
            var validation = await ValidateLinuxDownloadInstallationAsync(connection, (SqliteTransaction)transaction, job, ct);
            if (!validation.IsReady) throw new DownloadJobValidationException(validation.Readiness.ToString(), validation.Message!);
        }
        else if (job.Operation is "Update" or "Repair")
        {
            if (!await HasMatchingReceiptAsync(connection, (SqliteTransaction)transaction, job, identity, ct))
                throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        }
        else if (!string.IsNullOrWhiteSpace(identity.InstallBackend)
                 || await HasReceiptAsync(connection, (SqliteTransaction)transaction, identity.CopyStableId, ct))
        {
            throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        }

        await InsertOrUpdateDownloadJobAsync(connection, (SqliteTransaction)transaction, job, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<DownloadJobValidation> ValidateDownloadJobAsync(DownloadJob job, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var validation = await ValidateDownloadJobAsync(connection, (SqliteTransaction)transaction, job, ct);
        await transaction.CommitAsync(ct);
        return validation;
    }

    private static async Task<DownloadJobValidation> ValidateDownloadJobAsync(SqliteConnection connection,
        SqliteTransaction transaction, DownloadJob job, CancellationToken ct)
    {
        var identity = await ReadDownloadCopyIdentityAsync(connection, transaction, job.GameCopyId, ct);
        if (identity is null || !CopyMatchesJob(job, identity)
            || string.IsNullOrWhiteSpace(job.AccountExternalId) || string.IsNullOrWhiteSpace(job.CopyStableId)
            || string.IsNullOrWhiteSpace(job.LibraryIdentity)
            || !string.Equals(job.CopyStableId, identity.CopyStableId, StringComparison.Ordinal)
            || !string.Equals(job.LibraryIdentity, identity.LibraryIdentity, StringComparison.Ordinal))
            return new(DownloadJobReadiness.NeedsReview, "The game copy or library changed. Review this job before continuing.");
        if (string.IsNullOrWhiteSpace(identity.AccountExternalId)
            || !string.Equals(identity.AccountExternalId, job.AccountExternalId, StringComparison.Ordinal))
            return new(DownloadJobReadiness.NeedsAccount, "The job belongs to a different store account. Reconnect the original account to resume it.");
        if (!identity.IsPresent)
            return new(DownloadJobReadiness.NeedsReview, "The game copy or library changed. Review this job before continuing.");

        if (job.TargetPlatform != DownloadTargetPlatform.Windows)
            return await ValidateLinuxDownloadInstallationAsync(connection, transaction, job, ct);

        if (job.Operation is "Update" or "Repair")
        {
            if (!await HasMatchingReceiptAsync(connection, transaction, job, identity, ct))
                return new(DownloadJobReadiness.NeedsReview, "The game copy or library changed. Review this job before continuing.");
        }
        else if (!string.IsNullOrWhiteSpace(identity.InstallBackend)
                 || await HasReceiptAsync(connection, transaction, identity.CopyStableId, ct))
        {
            return new(DownloadJobReadiness.NeedsReview, "The game copy or library changed. Review this job before continuing.");
        }
        return new(DownloadJobReadiness.Ready);
    }

    public async Task SaveDownloadJobAsync(DownloadJob job, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await InsertOrUpdateDownloadJobAsync(connection, null, job, ct);
    }

    private static async Task InsertOrUpdateDownloadJobAsync(SqliteConnection connection, SqliteTransaction? transaction, DownloadJob job, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO DownloadJobs(Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,State,
                ProgressPercent,BytesDownloaded,TotalBytes,SpeedBytesPerSecond,ErrorMessage,CreatedAtUtc,UpdatedAtUtc,
                AccountExternalId,CopyStableId,LibraryIdentity,ProviderNamespace,CatalogItemId,ArtifactId,
                Priority,QueueOrder,FailureCode,FailureDiagnostic,PauseReason,EstimatedDownloadBytes,EstimatedInstalledBytes,
                RequiredFreeBytes,EstimateSource,EstimateUpdatedAtUtc,ProgressPhase,PhaseProgressPercent,ScheduledForUtc,
                DlcSelectionMode,SelectedDlcIdsJson,TargetPlatform)
            VALUES($id,$game,$copy,$store,$external,$title,$root,$path,$language,$operation,$state,$progress,$bytes,$total,$speed,$error,$created,$updated,
                $account,$stable,$library,$namespace,$catalog,$artifact,$priority,$queueOrder,$failureCode,$failureDiagnostic,$pauseReason,
                $estimatedDownload,$estimatedInstalled,$requiredFree,$estimateSource,$estimateUpdated,$progressPhase,$phasePercent,$scheduledFor,
                $dlcMode,$selectedDlcs,$targetPlatform)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State,ProgressPercent=excluded.ProgressPercent,
                BytesDownloaded=excluded.BytesDownloaded,TotalBytes=excluded.TotalBytes,SpeedBytesPerSecond=excluded.SpeedBytesPerSecond,
                ErrorMessage=excluded.ErrorMessage,UpdatedAtUtc=excluded.UpdatedAtUtc,Priority=excluded.Priority,
                QueueOrder=excluded.QueueOrder,FailureCode=excluded.FailureCode,FailureDiagnostic=excluded.FailureDiagnostic,
                PauseReason=excluded.PauseReason,EstimatedDownloadBytes=excluded.EstimatedDownloadBytes,
                EstimatedInstalledBytes=excluded.EstimatedInstalledBytes,RequiredFreeBytes=excluded.RequiredFreeBytes,
                EstimateSource=excluded.EstimateSource,EstimateUpdatedAtUtc=excluded.EstimateUpdatedAtUtc,
                ProgressPhase=excluded.ProgressPhase,PhaseProgressPercent=excluded.PhaseProgressPercent,
                ScheduledForUtc=excluded.ScheduledForUtc,DlcSelectionMode=excluded.DlcSelectionMode,
                SelectedDlcIdsJson=excluded.SelectedDlcIdsJson
            WHERE DownloadJobs.TargetPlatform=excluded.TargetPlatform;
            """;
        command.Parameters.AddWithValue("$id", job.Id); command.Parameters.AddWithValue("$game", job.GameId);
        command.Parameters.AddWithValue("$copy", job.GameCopyId); command.Parameters.AddWithValue("$store", job.Store);
        command.Parameters.AddWithValue("$external", job.ExternalId); command.Parameters.AddWithValue("$title", job.Title);
        command.Parameters.AddWithValue("$root", job.InstallRoot); command.Parameters.AddWithValue("$path", job.InstallPath);
        command.Parameters.AddWithValue("$language", job.Language); command.Parameters.AddWithValue("$operation", job.Operation); command.Parameters.AddWithValue("$state", job.State);
        command.Parameters.AddWithValue("$progress", job.ProgressPercent); command.Parameters.AddWithValue("$bytes", job.BytesDownloaded);
        command.Parameters.AddWithValue("$total", job.TotalBytes); command.Parameters.AddWithValue("$speed", job.SpeedBytesPerSecond);
        command.Parameters.AddWithValue("$error", (object?)job.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", job.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", job.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$account", (object?)job.AccountExternalId ?? DBNull.Value);
        command.Parameters.AddWithValue("$stable", (object?)job.CopyStableId ?? DBNull.Value);
        command.Parameters.AddWithValue("$library", (object?)job.LibraryIdentity ?? DBNull.Value);
        command.Parameters.AddWithValue("$namespace", (object?)job.ProviderNamespace ?? DBNull.Value);
        command.Parameters.AddWithValue("$catalog", (object?)job.CatalogItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$artifact", (object?)job.ArtifactId ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", (int)job.Priority); command.Parameters.AddWithValue("$queueOrder", job.QueueOrder);
        command.Parameters.AddWithValue("$failureCode", (object?)job.FailureCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$failureDiagnostic", (object?)job.FailureDiagnostic ?? DBNull.Value);
        command.Parameters.AddWithValue("$pauseReason", (object?)job.PauseReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimatedDownload", (object?)job.EstimatedDownloadBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimatedInstalled", (object?)job.EstimatedInstalledBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$requiredFree", (object?)job.RequiredFreeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimateSource", (object?)job.EstimateSource ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimateUpdated", job.EstimateUpdatedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) is { } estimateDate
            ? estimateDate : DBNull.Value);
        command.Parameters.AddWithValue("$progressPhase", job.ProgressPhase);
        command.Parameters.AddWithValue("$phasePercent", job.PhaseProgressPercent);
        command.Parameters.AddWithValue("$scheduledFor", job.ScheduledForUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) is { } scheduled
            ? scheduled : DBNull.Value);
        command.Parameters.AddWithValue("$dlcMode", job.DlcSelectionMode.ToString());
        command.Parameters.AddWithValue("$selectedDlcs", JsonSerializer.Serialize(job.SelectedDlcIds));
        command.Parameters.AddWithValue("$targetPlatform", job.TargetPlatform.ToString());
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("The download job belongs to another platform.");
    }

    private static async Task<DownloadCopyIdentity?> ReadDownloadCopyIdentityAsync(SqliteConnection connection, SqliteTransaction? transaction, long copyId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT c.StableId,c.GameId,c.Store,c.ExternalId,c.ProviderNamespace,c.CatalogItemId,c.ArtifactId,
                   c.InstallBackend,c.WorkingDirectory,a.ExternalAccountId,COALESCE(o.IsPresent,0),
                   COALESCE((SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity'),''),c.IsRetired
            FROM GameCopies c
            LEFT JOIN ProviderAccounts a ON a.Provider=c.Store AND a.IsActive=1
            LEFT JOIN GameCopyOwnership o ON o.AccountId=a.Id AND o.GameCopyId=c.Id
            WHERE c.Id=$copy;
            """;
        command.Parameters.AddWithValue("$copy", copyId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new DownloadCopyIdentity(
            reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetInt64(10) != 0,
            reader.GetString(11), reader.GetInt64(12) != 0);
    }

    private static bool CopyMatchesJob(DownloadJob job, DownloadCopyIdentity identity) =>
        identity.GameId == job.GameId
        && string.Equals(identity.Store, job.Store, StringComparison.Ordinal)
        && string.Equals(identity.ExternalId, job.ExternalId, StringComparison.Ordinal)
        && string.Equals(identity.ProviderNamespace, job.ProviderNamespace, StringComparison.Ordinal)
        && string.Equals(identity.CatalogItemId, job.CatalogItemId, StringComparison.Ordinal)
        && string.Equals(identity.ArtifactId, job.ArtifactId, StringComparison.Ordinal)
        && !identity.IsRetired
        && (job.TargetPlatform == DownloadTargetPlatform.Windows
            ? IsChildPath(job.InstallRoot, job.InstallPath)
            : IsLinuxChildPath(job.InstallRoot, job.InstallPath));

    private static bool IsChildPath(string rootPath, string targetPath)
    {
        try
        {
            var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return !string.Equals(root, target, StringComparison.OrdinalIgnoreCase)
                && target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static async Task<bool> HasReceiptAsync(SqliteConnection connection, SqliteTransaction? transaction, string copyStableId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM ManagedInstallReceipts WHERE CopyStableId=$stable);";
        command.Parameters.AddWithValue("$stable", copyStableId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<bool> HasMatchingReceiptAsync(SqliteConnection connection, SqliteTransaction? transaction,
        DownloadJob job, DownloadCopyIdentity identity, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,Backend,AccountExternalId,LibraryIdentity,InstallRoot,InstallPath
            FROM ManagedInstallReceipts WHERE CopyStableId=$stable;
            """;
        command.Parameters.AddWithValue("$stable", identity.CopyStableId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return false;
        var receiptInstallRoot = reader.GetString(8); var receiptInstallPath = reader.GetString(9);
        return string.Equals(reader.GetString(0), job.Store, StringComparison.Ordinal)
            && string.Equals(reader.GetString(1), job.ExternalId, StringComparison.Ordinal)
            && string.Equals(reader.IsDBNull(2) ? null : reader.GetString(2), identity.ProviderNamespace, StringComparison.Ordinal)
            && string.Equals(reader.IsDBNull(3) ? null : reader.GetString(3), identity.CatalogItemId, StringComparison.Ordinal)
            && string.Equals(reader.IsDBNull(4) ? null : reader.GetString(4), identity.ArtifactId, StringComparison.Ordinal)
            && string.Equals(reader.GetString(5), BackendForStore(job.Store), StringComparison.Ordinal)
            && string.Equals(reader.GetString(6), job.AccountExternalId, StringComparison.Ordinal)
            && string.Equals(reader.GetString(7), job.LibraryIdentity, StringComparison.Ordinal)
            && string.Equals(reader.GetString(8), job.InstallRoot, StringComparison.OrdinalIgnoreCase)
            && string.Equals(reader.GetString(9), job.InstallPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(identity.InstallBackend, BackendForStore(job.Store), StringComparison.Ordinal)
            && string.Equals(identity.WorkingDirectory, receiptInstallPath, StringComparison.OrdinalIgnoreCase)
            && IsChildPath(receiptInstallRoot, receiptInstallPath);
    }

    private static string BackendForStore(string store) => store switch
    {
        "Epic" => "Legendary", "GOG" => "Gogdl", "Amazon" => "Nile", _ => ""
    };

    private sealed record DownloadCopyIdentity(string CopyStableId, long GameId, string Store, string ExternalId,
        string? ProviderNamespace, string? CatalogItemId, string? ArtifactId, string? InstallBackend,
        string WorkingDirectory, string? AccountExternalId, bool IsPresent, string LibraryIdentity, bool IsRetired);

    public async Task RemoveDownloadJobAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM DownloadJobs WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", id); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<byte[]?> GetDownloadEngineProfileAsync(string engine, CancellationToken ct = default)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = $"SELECT ProtectedPayload FROM {CredentialSchema}.DownloadEngineProfiles WHERE Engine=$engine;";
        command.Parameters.AddWithValue("$engine", engine); var value = await command.ExecuteScalarAsync(ct);
        return value is byte[] bytes ? bytes : null;
    }

    public async Task<string?> GetDownloadEngineProfileAccountIdAsync(string engine, CancellationToken ct = default)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = $"SELECT AccountExternalId FROM {CredentialSchema}.DownloadEngineProfiles WHERE Engine=$engine;";
        command.Parameters.AddWithValue("$engine", engine); return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task SaveDownloadEngineProfileAsync(string engine, byte[] protectedPayload, CancellationToken ct = default)
        => await SaveDownloadEngineProfileAsync(engine, protectedPayload, null, ct);

    public async Task SaveDownloadEngineProfileAsync(string engine, byte[] protectedPayload, string? accountExternalId, CancellationToken ct = default)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {CredentialSchema}.DownloadEngineProfiles(Engine,ProtectedPayload,UpdatedAtUtc,AccountExternalId) VALUES($engine,$payload,$now,$account)
            ON CONFLICT(Engine) DO UPDATE SET ProtectedPayload=excluded.ProtectedPayload,UpdatedAtUtc=excluded.UpdatedAtUtc,
                AccountExternalId=excluded.AccountExternalId;
            """;
        command.Parameters.AddWithValue("$engine", engine); command.Parameters.AddWithValue("$payload", protectedPayload);
        command.Parameters.AddWithValue("$now", UtcNow()); command.Parameters.AddWithValue("$account", (object?)accountExternalId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RemoveDownloadEngineProfileAsync(string engine, CancellationToken ct = default)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = $"DELETE FROM {CredentialSchema}.DownloadEngineProfiles WHERE Engine=$engine;";
        command.Parameters.AddWithValue("$engine", engine); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetManagedInstallationAsync(DownloadJob job, string launchTarget, CancellationToken ct = default)
    {
        if (job.TargetPlatform != DownloadTargetPlatform.Windows)
            throw new ArgumentException("This installation uses a Linux receipt.", nameof(job));
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var tx = (SqliteTransaction)transaction;
        var validation = await ValidateDownloadJobAsync(connection, tx, job, ct);
        if (!validation.IsReady) throw new DownloadJobValidationException(validation.Readiness.ToString(), validation.Message ?? "The game copy or library changed. Review this job before continuing.");
        var identity = await ReadDownloadCopyIdentityAsync(connection, tx, job.GameCopyId, ct)
            ?? throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        var backend = BackendForStore(job.Store);
        var now = UtcNow();
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = """
                UPDATE GameCopies SET InstallBackend=$backend,InstallState='Installed',WorkingDirectory=$path,
                    LaunchTarget=CASE WHEN $launch='' THEN LaunchTarget ELSE $launch END,
                    InstallationObservedAtUtc=$now
                WHERE Id=$copy AND StableId=$stable AND Store=$store AND ExternalId=$external;
                """;
            update.Parameters.AddWithValue("$backend", backend); update.Parameters.AddWithValue("$path", job.InstallPath);
            update.Parameters.AddWithValue("$launch", launchTarget); update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$copy", job.GameCopyId); update.Parameters.AddWithValue("$stable", identity.CopyStableId);
            update.Parameters.AddWithValue("$store", job.Store); update.Parameters.AddWithValue("$external", job.ExternalId);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        }

        var existingReceipt = await ReadReceiptAsync(connection, tx, identity.CopyStableId, ct);
        var receiptId = existingReceipt?.ReceiptId ?? Guid.NewGuid().ToString("N");
        var created = existingReceipt?.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? now;
        string[] mergedDlcs;
        if (string.Equals(job.Store, "GOG", StringComparison.OrdinalIgnoreCase) && string.Equals(job.Operation, "Repair", StringComparison.Ordinal))
        {
            // gogdl repair verifies the existing manifest and does not install/remove DLCs.
            mergedDlcs = (existingReceipt?.InstalledDlcIds ?? Array.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        else if (string.Equals(job.Store, "GOG", StringComparison.OrdinalIgnoreCase))
        {
            // gogdl install/update replaces the active DLC set with the requested selection (removing unchecked DLCs).
            mergedDlcs = job.DlcSelectionMode == DownloadDlcSelectionMode.SkipAll
                ? Array.Empty<string>()
                : job.SelectedDlcIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
        }
        else
        {
            // Legendary never removes unchecked DLCs during Update/Repair, so union newly installed DLCs.
            mergedDlcs = (existingReceipt?.InstalledDlcIds ?? Array.Empty<string>())
                .Concat(job.SelectedDlcIds)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        await using (var receipt = connection.CreateCommand())
        {
            receipt.Transaction = tx;
            receipt.CommandText = """
                INSERT INTO ManagedInstallReceipts(CopyStableId,ReceiptId,Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,
                    Backend,AccountExternalId,LibraryIdentity,InstallRoot,InstallPath,EvidenceVersion,CreatedAtUtc,UpdatedAtUtc,InstalledDlcIdsJson)
                VALUES($stable,$receipt,$store,$external,$namespace,$catalog,$artifact,$backend,$account,$library,$root,$path,1,$created,$updated,$installedDlcs)
                ON CONFLICT(CopyStableId) DO UPDATE SET UpdatedAtUtc=excluded.UpdatedAtUtc,InstalledDlcIdsJson=excluded.InstalledDlcIdsJson
                WHERE ManagedInstallReceipts.ReceiptId=excluded.ReceiptId
                  AND ManagedInstallReceipts.Store=excluded.Store AND ManagedInstallReceipts.ExternalId=excluded.ExternalId
                  AND ManagedInstallReceipts.AccountExternalId=excluded.AccountExternalId
                  AND ManagedInstallReceipts.LibraryIdentity=excluded.LibraryIdentity
                  AND ManagedInstallReceipts.InstallPath=excluded.InstallPath;
                """;
            receipt.Parameters.AddWithValue("$stable", identity.CopyStableId); receipt.Parameters.AddWithValue("$receipt", receiptId);
            receipt.Parameters.AddWithValue("$store", job.Store); receipt.Parameters.AddWithValue("$external", job.ExternalId);
            receipt.Parameters.AddWithValue("$namespace", (object?)identity.ProviderNamespace ?? DBNull.Value);
            receipt.Parameters.AddWithValue("$catalog", (object?)identity.CatalogItemId ?? DBNull.Value);
            receipt.Parameters.AddWithValue("$artifact", (object?)identity.ArtifactId ?? DBNull.Value);
            receipt.Parameters.AddWithValue("$backend", backend); receipt.Parameters.AddWithValue("$account", job.AccountExternalId!);
            receipt.Parameters.AddWithValue("$library", job.LibraryIdentity!); receipt.Parameters.AddWithValue("$root", job.InstallRoot);
            receipt.Parameters.AddWithValue("$path", job.InstallPath); receipt.Parameters.AddWithValue("$created", created);
            receipt.Parameters.AddWithValue("$updated", now);
            receipt.Parameters.AddWithValue("$installedDlcs", JsonSerializer.Serialize(mergedDlcs));
            if (await receipt.ExecuteNonQueryAsync(ct) != 1)
                throw new DownloadJobValidationException("NeedsReview", "The installation receipt no longer matches this game copy.");
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<ManagedInstallReceipt?> GetManagedInstallReceiptAsync(long copyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadReceiptForCopyAsync(connection, null, copyId, ct);
    }

    public async Task<bool> ValidateManagedInstallReceiptAsync(long copyId, string receiptId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var tx = (SqliteTransaction)transaction;
        var identity = await ReadDownloadCopyIdentityAsync(connection, tx, copyId, ct);
        if (identity is null) return false;
        var receipt = await ReadReceiptAsync(connection, tx, identity.CopyStableId, ct);
        var valid = receipt is not null && receipt.ReceiptId == receiptId
            && receipt.CopyStableId == identity.CopyStableId
            && receipt.Store == identity.Store && receipt.ExternalId == identity.ExternalId
            && receipt.ProviderNamespace == identity.ProviderNamespace && receipt.CatalogItemId == identity.CatalogItemId
            && receipt.ArtifactId == identity.ArtifactId && receipt.Backend == identity.InstallBackend
            && receipt.LibraryIdentity == identity.LibraryIdentity
            && string.Equals(receipt.InstallPath, identity.WorkingDirectory, StringComparison.OrdinalIgnoreCase)
            && IsChildPath(receipt.InstallRoot, receipt.InstallPath);
        await transaction.CommitAsync(ct);
        return valid;
    }

    public async Task<string?> GetActiveProviderAccountExternalIdAsync(string provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ExternalAccountId FROM ProviderAccounts WHERE Provider=$provider AND IsActive=1 LIMIT 1;";
        command.Parameters.AddWithValue("$provider", provider);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task ClearManagedInstallationAsync(long copyId, string receiptId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var tx = (SqliteTransaction)transaction;
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = """
                UPDATE GameCopies SET InstallBackend=NULL,InstallState='NotInstalled',WorkingDirectory='',InstallationObservedAtUtc=$now
                WHERE Id=$copy AND InstallBackend IS NOT NULL AND EXISTS(
                    SELECT 1 FROM ManagedInstallReceipts r WHERE r.CopyStableId=GameCopies.StableId AND r.ReceiptId=$receipt
                      AND r.Backend=GameCopies.InstallBackend AND r.InstallPath=GameCopies.WorkingDirectory);
                """;
            clear.Parameters.AddWithValue("$now", UtcNow()); clear.Parameters.AddWithValue("$copy", copyId);
            clear.Parameters.AddWithValue("$receipt", receiptId);
            if (await clear.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("El recibo de instalación ya no coincide; se conservaron los archivos.");
        }
        await using (var remove = connection.CreateCommand())
        {
            remove.Transaction = tx;
            remove.CommandText = "DELETE FROM ManagedInstallReceipts WHERE CopyStableId=(SELECT StableId FROM GameCopies WHERE Id=$copy) AND ReceiptId=$receipt;";
            remove.Parameters.AddWithValue("$copy", copyId); remove.Parameters.AddWithValue("$receipt", receiptId);
            if (await remove.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("No se pudo retirar el recibo de instalación.");
        }
        await transaction.CommitAsync(ct);
    }

    private static async Task<ManagedInstallReceipt?> ReadReceiptForCopyAsync(SqliteConnection connection, SqliteTransaction? tx, long copyId, CancellationToken ct)
    {
        await using var identity = connection.CreateCommand(); identity.Transaction = tx;
        identity.CommandText = "SELECT StableId FROM GameCopies WHERE Id=$copy;"; identity.Parameters.AddWithValue("$copy", copyId);
        var stable = await identity.ExecuteScalarAsync(ct) as string;
        return string.IsNullOrWhiteSpace(stable) ? null : await ReadReceiptAsync(connection, tx, stable, ct);
    }

    private static async Task<ManagedInstallReceipt?> ReadReceiptAsync(SqliteConnection connection, SqliteTransaction? tx, string stableId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            SELECT CopyStableId,ReceiptId,Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,Backend,AccountExternalId,
                   LibraryIdentity,InstallRoot,InstallPath,EvidenceVersion,CreatedAtUtc,UpdatedAtUtc,InstalledDlcIdsJson
            FROM ManagedInstallReceipts WHERE CopyStableId=$stable;
            """;
        command.Parameters.AddWithValue("$stable", stableId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var installedDlcs = ParseStringArrayJson(reader.IsDBNull(15) ? null : reader.GetString(15));
        return new ManagedInstallReceipt(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9),
            reader.GetString(10), reader.GetString(11), reader.GetInt32(12),
            DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(14), CultureInfo.InvariantCulture),
            installedDlcs);
    }

    private static IReadOnlyList<string> ParseStringArrayJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            var items = JsonSerializer.Deserialize<string[]>(json);
            return items is { Length: > 0 }
                ? items.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>();
        }
        catch (JsonException) { return Array.Empty<string>(); }
    }
}
