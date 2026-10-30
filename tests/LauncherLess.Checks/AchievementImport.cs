using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Achievements;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;

internal static partial class Program
{
    private static async Task<int> ReadAchievementImportStatusAsync(bool diagnose = false)
    {
        var database = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var failures = connection.CreateCommand();
        failures.CommandText = """
            SELECT c.Provider,c.ScopeId,i.ErrorCategory FROM AchievementSyncRunItems i
            JOIN AchievementSyncRuns r ON r.Id=i.RunId JOIN AchievementCatalogs c ON c.Id=i.CatalogId
            WHERE i.Status='Failed' AND r.Id=(SELECT latest.Id FROM AchievementSyncRuns latest
                WHERE latest.ProviderAccountId=r.ProviderAccountId ORDER BY latest.StartedAtUtc DESC LIMIT 1);
            """;
        var entries = new List<object>();
        var steamScopes = new List<string>();
        await using (var reader = await failures.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                entries.Add(new { Provider = reader.GetString(0), Scope = reader.GetString(1), Category = reader.IsDBNull(2) ? "" : reader.GetString(2) });
                if (reader.GetString(0) == "Steam") steamScopes.Add(reader.GetString(1));
            }
        if (diagnose)
        {
            var credentials = new SteamCredentialStore(new LibraryStore(database));
            var key = await credentials.GetApiKeyAsync(); var id = await credentials.GetSteamIdAsync();
            if (key is not null && id is not null)
            {
                using var api = new SteamWebApiClient();
                foreach (var scope in steamScopes)
                {
                    try { var snapshot = await api.GetAchievementSnapshotAsync(key, id, uint.Parse(scope)); Console.WriteLine(JsonSerializer.Serialize(new { Scope = scope, snapshot.Progress.Status })); }
                    catch (InvalidOperationException exception) { Console.WriteLine(JsonSerializer.Serialize(new { Scope = scope, exception.Message })); }
                    catch (Exception exception) { Console.WriteLine(JsonSerializer.Serialize(new { Scope = scope, Failure = exception.GetType().Name })); }
                }
            }
        }
        await using var integrity = connection.CreateCommand();
        integrity.CommandText = "SELECT COUNT(*) FROM pragma_foreign_key_check;";
        var foreignKeyErrors = Convert.ToInt64(await integrity.ExecuteScalarAsync());
        var profile = await new LibraryStore(database).GetProfileAsync();
        Console.WriteLine(JsonSerializer.Serialize(new { Failures = entries, ForeignKeyErrors = foreignKeyErrors,
            profile.AchievementsUnlocked, profile.AchievementsTotal, profile.PlatinumGames }));
        return foreignKeyErrors == 0 ? 0 : 2;
    }

    // Explicit maintenance action; this is never part of the default deterministic checks.
    private static async Task<int> ImportLocalAchievementsAsync()
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");
        var database = Path.Combine(data, "library.db");
        if (!File.Exists(database)) throw new InvalidOperationException("Biblioteca no encontrada");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true }.ToString();
        var backupPath = Path.Combine(data, "Backups", $"library-before-achievement-import-{DateTime.UtcNow:yyyyMMddHHmmss}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        await using (var source = new SqliteConnection(connectionString))
        await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString()))
        {
            await source.OpenAsync(); await destination.OpenAsync(); source.BackupDatabase(destination);
        }
        // Do not call InitializeAsync while the desktop app is open: it recovers running sessions/runs.
        await DatabaseMigrations.ApplyAsync(database, connectionString);
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var running = connection.CreateCommand();
            running.CommandText = "SELECT COUNT(*) FROM AchievementSyncRuns WHERE Status='Running';";
            if (Convert.ToInt64(await running.ExecuteScalarAsync()) > 0)
            {
                Console.WriteLine("Hay una sincronización de logros en curso. Espera a que termine antes de importar de nuevo.");
                return 2;
            }
        }
        var store = new LibraryStore(database);
        var credentials = new SteamCredentialStore(store);
        using var steamApi = new SteamWebApiClient();
        using var epicApi = new EpicApiClient();
        var sessions = new EpicSessionManager(epicApi, new EpicSessionStore(store));
        var providers = new List<IAchievementProvider>();
        var steamId = await credentials.GetSteamIdAsync();
        if (!string.IsNullOrWhiteSpace(steamId) && !string.IsNullOrWhiteSpace(await credentials.GetApiKeyAsync()))
        {
            await store.EnsureAchievementAccountAsync(new("Steam", steamId, steamId));
            providers.Add(new SteamAchievementProvider(new SteamIntegrationService(store, steamApi), credentials,
                new SteamWebSessionStore(store), new SteamCommunityAchievementClient(), () => steamId));
        }
        if (await store.GetEpicSessionAsync() is not null)
        {
            await sessions.GetValidAsync();
            providers.Add(new EpicAchievementProvider(epicApi, sessions));
        }
        var candidates = await store.GetAchievementSyncCandidatesAsync();
        var sync = new AchievementSyncService(store, providers);
        Console.WriteLine("Importando logros; copia de seguridad creada.");
        var result = await sync.SyncAllAsync(candidates, new ImportProgress());
        var profile = await store.GetProfileAsync();
        var report = new
        {
            AtUtc = DateTimeOffset.UtcNow, BackupCreated = File.Exists(backupPath), Queue = result,
            profile.AchievementsUnlocked, profile.AchievementsTotal, profile.AchievementsHundredPercentGames, profile.PlatinumGames,
            profile.EpicAchievementXp, IconDownloads = false
        };
        Directory.CreateDirectory("artifacts");
        await File.WriteAllTextAsync("artifacts/achievement-import-result.json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report));
        return result.Failed == 0 ? 0 : 2;
    }

    private sealed class ImportProgress : IProgress<AchievementSyncQueueProgress>
    {
        public void Report(AchievementSyncQueueProgress value)
        {
            if (value.Finished % 10 == 0 || value.Finished == value.Total)
                Console.WriteLine($"Importación: {value.Finished}/{value.Total} · {value.Outcome}");
        }
    }
}
