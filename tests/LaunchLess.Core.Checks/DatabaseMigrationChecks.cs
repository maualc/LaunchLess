using LaunchLess.Desktop.Infrastructure;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task CheckDatabaseMigrationsAsync()
    {
        var root = Directory.CreateTempSubdirectory("launchless-core-checks-");
        try
        {
            var fresh = Path.Combine(root.FullName, "fresh.db");
            var existing = Path.Combine(root.FullName, "existing.db");
            var freshConnection = CreateConnectionString(fresh);
            var existingConnection = CreateConnectionString(existing);

            var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2.sql"));
            await using (var connection = new SqliteConnection(existingConnection))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = fixture + """

                    INSERT INTO Games (Id, Title, ExecutablePath, AddedAtUtc)
                    VALUES (1, 'Existing game', 'C:\Games\game.exe', '2020-01-01T00:00:00Z');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await DatabaseMigrations.ApplyAsync(fresh, freshConnection);
            await Task.WhenAll(DatabaseMigrations.ApplyAsync(existing, existingConnection),
                DatabaseMigrations.ApplyAsync(existing, existingConnection));

            Check(await ReadVersionAsync(freshConnection) == DatabaseMigrations.CurrentVersion,
                "A fresh library reaches the current schema.");
            Check(await ReadVersionAsync(existingConnection) == DatabaseMigrations.CurrentVersion,
                "Concurrent migrations reach the current schema.");
            Check(Equals(await ReadAsync(existingConnection, "SELECT ExecutablePath FROM Games WHERE Id=1;"),
                @"C:\Games\game.exe"), "Migration preserves the Windows launch path.");

            var backup = Directory.GetFiles(Path.Combine(root.FullName, "Backups"), "library-v2-before-*.db").Single();
            Check(await ReadVersionAsync(CreateConnectionString(backup)) == 2,
                "The version 2 backup remains readable after migration.");

            await using (var connection = new SqliteConnection(existingConnection))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    DROP TABLE GameCopyLinuxRuntime;
                    DROP TABLE GameCopyLinuxInstallations;
                    ALTER TABLE DownloadJobs DROP COLUMN TargetPlatform;
                    INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget)
                    VALUES (1, 'Equipo', 'fixture-v44', 'C:\Games\game.exe');
                    PRAGMA user_version=44;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            await DatabaseMigrations.ApplyAsync(existing, existingConnection);
            Check(await ReadVersionAsync(existingConnection) == DatabaseMigrations.CurrentVersion && Equals(await ReadAsync(existingConnection,
                "SELECT count(*) FROM GameCopyLinuxRuntime;"), 0L), "A version 44 library gains the Linux runtime table.");
            Check(Equals(await ReadAsync(existingConnection, "SELECT count(*) FROM GameCopyLinuxInstallations;"), 0L)
                && Equals(await ReadAsync(existingConnection, "SELECT dflt_value FROM pragma_table_info('DownloadJobs') WHERE name='TargetPlatform';"),
                    "'Windows'"), "Existing download jobs default to Windows and Linux has separate installation receipts.");
            Check(Equals(await ReadAsync(existingConnection, "SELECT LaunchTarget FROM GameCopies WHERE ExternalId='fixture-v44';"),
                @"C:\Games\game.exe"), "The version 45 migration preserves the Windows copy launch path.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string CreateConnectionString(string path) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        ForeignKeys = true,
        Pooling = false
    }.ToString();

    private static async Task<int> ReadVersionAsync(string connectionString) =>
        Convert.ToInt32(await ReadAsync(connectionString, "PRAGMA user_version;"));

    private static async Task<object?> ReadAsync(string connectionString, string query)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return await command.ExecuteScalarAsync();
    }
}
