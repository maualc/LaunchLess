using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<DownloadJob>> GetDownloadJobsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,State,
                   ProgressPercent,BytesDownloaded,TotalBytes,SpeedBytesPerSecond,ErrorMessage,CreatedAtUtc,UpdatedAtUtc
            FROM DownloadJobs ORDER BY CASE State WHEN 'Downloading' THEN 0 WHEN 'Queued' THEN 1 WHEN 'Paused' THEN 2 ELSE 3 END,CreatedAtUtc;
            """;
        var result = new List<DownloadJob>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new DownloadJob(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                reader.GetString(9), reader.GetString(10), reader.GetDouble(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14),
                reader.IsDBNull(15) ? null : reader.GetString(15), DateTimeOffset.Parse(reader.GetString(16), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture)));
        }
        return result;
    }

    public async Task SaveDownloadJobAsync(DownloadJob job, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DownloadJobs(Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,State,
                ProgressPercent,BytesDownloaded,TotalBytes,SpeedBytesPerSecond,ErrorMessage,CreatedAtUtc,UpdatedAtUtc)
            VALUES($id,$game,$copy,$store,$external,$title,$root,$path,$language,$operation,$state,$progress,$bytes,$total,$speed,$error,$created,$updated)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State,ProgressPercent=excluded.ProgressPercent,
                BytesDownloaded=excluded.BytesDownloaded,TotalBytes=excluded.TotalBytes,SpeedBytesPerSecond=excluded.SpeedBytesPerSecond,
                ErrorMessage=excluded.ErrorMessage,UpdatedAtUtc=excluded.UpdatedAtUtc;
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
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RemoveDownloadJobAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM DownloadJobs WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", id); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<byte[]?> GetDownloadEngineProfileAsync(string engine, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT ProtectedPayload FROM DownloadEngineProfiles WHERE Engine=$engine;";
        command.Parameters.AddWithValue("$engine", engine); var value = await command.ExecuteScalarAsync(ct);
        return value is byte[] bytes ? bytes : null;
    }

    public async Task SaveDownloadEngineProfileAsync(string engine, byte[] protectedPayload, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DownloadEngineProfiles(Engine,ProtectedPayload,UpdatedAtUtc) VALUES($engine,$payload,$now)
            ON CONFLICT(Engine) DO UPDATE SET ProtectedPayload=excluded.ProtectedPayload,UpdatedAtUtc=excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$engine", engine); command.Parameters.AddWithValue("$payload", protectedPayload);
        command.Parameters.AddWithValue("$now", UtcNow()); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RemoveDownloadEngineProfileAsync(string engine, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM DownloadEngineProfiles WHERE Engine=$engine;";
        command.Parameters.AddWithValue("$engine", engine); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetManagedInstallationAsync(long copyId, string backend, string installPath, string launchTarget, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE GameCopies SET InstallBackend=$backend,InstallState='Installed',WorkingDirectory=$path,
                LaunchTarget=CASE WHEN $launch='' THEN LaunchTarget ELSE $launch END,
                InstallationObservedAtUtc=$now WHERE Id=$copy;
            """;
        command.Parameters.AddWithValue("$backend", backend); command.Parameters.AddWithValue("$path", installPath);
        command.Parameters.AddWithValue("$launch", launchTarget); command.Parameters.AddWithValue("$now", UtcNow());
        command.Parameters.AddWithValue("$copy", copyId); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearManagedInstallationAsync(long copyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE GameCopies SET InstallBackend=NULL,InstallState='NotInstalled',WorkingDirectory='',InstallationObservedAtUtc=$now WHERE Id=$copy AND InstallBackend IS NOT NULL;";
        command.Parameters.AddWithValue("$now", UtcNow()); command.Parameters.AddWithValue("$copy", copyId);
        await command.ExecuteNonQueryAsync(ct);
    }
}
