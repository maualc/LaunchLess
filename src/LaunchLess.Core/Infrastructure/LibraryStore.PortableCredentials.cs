using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private string? PortableCredentialsPath
    {
        get
        {
            var data = Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!;
            var runtime = AppDataPaths.MachineRuntimeFor(data);
            return string.Equals(runtime, data, LaunchLess.Core.Platform.FileSystemPaths.Comparison) ? null : Path.Combine(runtime, "credentials.db");
        }
    }

    private string CredentialSchema => PortableCredentialsPath is null ? "main" : "device_auth";

    private static bool IsDeviceCredential(string key) =>
        key.EndsWith(".protected", StringComparison.OrdinalIgnoreCase) || key.Contains(".protected.", StringComparison.OrdinalIgnoreCase)
        || key is "steam.id" or "steam.libraryAuth.method" or "metadata.igdb.clientId";

    private string PreferenceTable(string key) => IsDeviceCredential(key) ? $"{CredentialSchema}.Preferences" : "main.Preferences";

    private async Task<SqliteConnection> OpenCredentialsAsync(CancellationToken ct)
    {
        if (PortableCredentialsPath is not { } path) return await OpenAsync(ct);

        LaunchLess.Core.Platform.FileSystemPaths.EnsurePrivateDirectory(Path.GetDirectoryName(path)!);
        // A pooled connection can retain its attached database. Keep these connections independent of library readers.
        var options = new SqliteConnectionStringBuilder(_connectionString) { Pooling = false };
        var connection = new SqliteConnection(options.ToString());
        try
        {
            await connection.OpenAsync(ct);
            await using (var pragmas = connection.CreateCommand())
            {
                pragmas.CommandText = "PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY;";
                await pragmas.ExecuteNonQueryAsync(ct);
            }
            await using var attach = connection.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $file AS device_auth;";
            attach.Parameters.AddWithValue("$file", path);
            await attach.ExecuteNonQueryAsync(ct);
            await using var schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS device_auth.Preferences (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS device_auth.ProviderSessions (
                    AccountId INTEGER PRIMARY KEY, ProtectedSession BLOB NOT NULL, UpdatedAtUtc TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS device_auth.DownloadEngineProfiles (
                    Engine TEXT PRIMARY KEY, ProtectedPayload BLOB NOT NULL, UpdatedAtUtc TEXT NOT NULL, AccountExternalId TEXT);
                """;
            await schema.ExecuteNonQueryAsync(ct);
            LaunchLess.Core.Platform.FileSystemPaths.EnsurePrivateFile(path);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
