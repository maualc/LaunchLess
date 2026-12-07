using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

public sealed record LinuxManagedInstallation(long CopyId, string InstallRoot, string InstallPath, string Executable,
    DownloadTargetPlatform TargetPlatform);

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyDictionary<long, LinuxManagedInstallation>> GetLinuxInstallationsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.Id,i.InstallRoot,i.InstallPath,i.Executable,i.TargetPlatform
            FROM GameCopyLinuxInstallations i
            JOIN GameCopies c ON c.StableId=i.CopyStableId
            JOIN ProviderAccounts a ON a.Provider=c.Store AND a.IsActive=1 AND a.ExternalAccountId=i.AccountExternalId
            JOIN GameCopyOwnership o ON o.AccountId=a.Id AND o.GameCopyId=c.Id AND o.IsPresent=1
            WHERE c.IsRetired=0 AND i.LibraryIdentity=(SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity');
            """;
        var result = new Dictionary<long, LinuxManagedInstallation>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            result[id] = new(id, reader.GetString(1), reader.GetString(2), reader.GetString(3),
                Enum.Parse<DownloadTargetPlatform>(reader.GetString(4)));
        }
        return result;
    }

    internal async Task CompleteLinuxDownloadAsync(DownloadJob job, string executable, CancellationToken ct)
    {
        if (job.TargetPlatform == DownloadTargetPlatform.Windows || !IsLinuxChildPath(job.InstallPath, executable))
            throw new InvalidDataException("The executable is outside the Linux installation.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var tx = (SqliteTransaction)transaction;
        var validation = await ValidateDownloadJobAsync(connection, tx, job, ct);
        if (!validation.IsReady) throw new DownloadJobValidationException(validation.Readiness.ToString(), validation.Message!);

        await using (var receipt = connection.CreateCommand())
        {
            receipt.Transaction = tx;
            receipt.CommandText = """
                INSERT INTO GameCopyLinuxInstallations(CopyStableId,AccountExternalId,LibraryIdentity,InstallRoot,InstallPath,Executable,TargetPlatform)
                VALUES ($stable,$account,$library,$root,$path,$exe,$platform)
                ON CONFLICT(CopyStableId) DO UPDATE SET Executable=excluded.Executable;
                """;
            receipt.Parameters.AddWithValue("$stable", job.CopyStableId!);
            receipt.Parameters.AddWithValue("$account", job.AccountExternalId!);
            receipt.Parameters.AddWithValue("$library", job.LibraryIdentity!);
            receipt.Parameters.AddWithValue("$root", job.InstallRoot);
            receipt.Parameters.AddWithValue("$path", job.InstallPath);
            receipt.Parameters.AddWithValue("$exe", executable);
            receipt.Parameters.AddWithValue("$platform", job.TargetPlatform.ToString());
            await receipt.ExecuteNonQueryAsync(ct);
        }

        await using var complete = connection.CreateCommand();
        complete.Transaction = tx;
        complete.CommandText = """
            UPDATE DownloadJobs SET State='Completed',ProgressPercent=100,PhaseProgressPercent=100,SpeedBytesPerSecond=0,
                ErrorMessage=NULL,FailureCode=NULL,FailureDiagnostic=NULL,PauseReason=NULL,UpdatedAtUtc=$now
            WHERE Id=$id AND TargetPlatform=$platform AND State='Downloading';
            """;
        complete.Parameters.AddWithValue("$id", job.Id);
        complete.Parameters.AddWithValue("$platform", job.TargetPlatform.ToString());
        complete.Parameters.AddWithValue("$now", UtcNow());
        if (await complete.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("The download job is no longer active.");
        await transaction.CommitAsync(ct);
    }

    private static async Task<DownloadJobValidation> ValidateLinuxDownloadInstallationAsync(SqliteConnection connection,
        SqliteTransaction transaction, DownloadJob job, CancellationToken ct)
    {
        if (job.TargetPlatform == DownloadTargetPlatform.LinuxNative && job.Store != "GOG")
            return new(DownloadJobReadiness.NeedsReview, "This store requires a Windows build with Proton.");

        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT AccountExternalId,LibraryIdentity,InstallRoot,InstallPath,TargetPlatform
            FROM GameCopyLinuxInstallations WHERE CopyStableId=$stable;
            """;
        read.Parameters.AddWithValue("$stable", job.CopyStableId!);
        await using var reader = await read.ExecuteReaderAsync(ct);
        var exists = await reader.ReadAsync(ct);
        if (job.Operation == "Install" && !exists) return new(DownloadJobReadiness.Ready);
        if (job.Operation is "Update" or "Repair" && exists
            && reader.GetString(0) == job.AccountExternalId && reader.GetString(1) == job.LibraryIdentity
            && reader.GetString(2) == job.InstallRoot && reader.GetString(3) == job.InstallPath
            && reader.GetString(4) == job.TargetPlatform.ToString()) return new(DownloadJobReadiness.Ready);

        return new(DownloadJobReadiness.NeedsReview, "The Linux installation changed. Review the game and retry.");
    }

    public async Task DeleteLinuxInstallationAsync(long gameCopyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM GameCopyLinuxInstallations WHERE CopyStableId IN (SELECT StableId FROM GameCopies WHERE Id=$id);";
        delete.Parameters.AddWithValue("$id", gameCopyId);
        await delete.ExecuteNonQueryAsync(ct);
    }

    private static bool IsLinuxChildPath(string root, string child)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(child)) return false;
        try
        {
            return SavePathSafety.IsWithin(child, root)
                && !string.Equals(Path.GetFullPath(child), Path.GetFullPath(root), StringComparison.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}
