using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.IO;

internal static partial class Program
{
    private static EpicSession TestSession(string account = "account-test") => new()
    {
        AccountId = account, DisplayName = "Cuenta de prueba", AccessToken = "access-test", RefreshToken = "refresh-test",
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1), RefreshExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1)
    };

    private static async Task RunPersistenceChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.SqlAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2.sql")));
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,IsFavorite,IsHidden,Tags,AddedAtUtc) VALUES
              (1,'Legacy Epic','Epic','com.epicgames.launcher://apps/legacy',1,1,'conservar','2026-01-01T00:00:00Z'),
              (2,'Shared Game','Steam','steam://rungameid/100',0,0,'','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES
              (1,1,'Epic','legacy','com.epicgames.launcher://apps/legacy',0),
              (2,2,'Steam','100','steam://rungameid/100',300);
            INSERT INTO Collections(Id,Name) VALUES(1,'Mi colección');
            INSERT INTO GameCollections(GameId,CollectionId) VALUES(1,1);
            """);
        await library.Store.InitializeAsync();
        Check(await library.ScalarAsync("PRAGMA user_version;") == LauncherLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion, "Migración v2 al esquema actual");
        await library.SqlAsync("INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES(1,'Logo','synthetic.png','Manual',1,'2026-01-01T00:00:00Z');");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE GameId=1 AND Role='Logo';") == 1,
            "El esquema migrado admite un logo sin alterar los roles existentes");
        Check((await library.Store.GetGamesAsync("Legacy Epic", "includingHidden", LibraryStore.AllCollectionsId)).Single().LogoSource == "synthetic.png",
            "La lectura de biblioteca resuelve el logo guardado");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('MediaAssets','GameMediaLinks','MediaSourceBindings');") == 3,
            "La migración crea las tablas de medios y asociaciones");
        await library.Store.SetMediaSourceAsync(2, "Steam", "100");
        var previousSource = await library.Store.CaptureMediaQueryAsync(2, 2, "Steam");
        var pausedProvider = new PausedMediaProvider();
        var pendingQuery = new MediaCatalogService(library.Store).FindCandidatesAsync(previousSource, pausedProvider);
        await pausedProvider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await library.Store.SetMediaSourceAsync(2, "Steam", "100");
        var candidate = new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", "100", "shot-1", null, 0);
        pausedProvider.Result.SetResult([candidate]);
        try { await pendingQuery; throw new Exception("Se aceptó un resultado de una asociación anterior"); }
        catch (InvalidOperationException) { Check(true, "Una consulta en curso descarta resultados de una asociación anterior"); }
        var asset = new MediaAsset("asset-test", GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed,
            null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, MediaAvailability.RemoteOnly);
        try
        {
            await library.Store.SaveMediaAsync(previousSource, asset, candidate, false);
            throw new Exception("Se aceptó una asociación obsoleta");
        }
        catch (InvalidOperationException) { Check(true, "Un cambio de asociación invalida resultados anteriores"); }
        var currentSource = await library.Store.CaptureMediaQueryAsync(2, 2, "Steam");
        await library.Store.SaveMediaAsync(currentSource, asset, candidate, true);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=2 AND GameCopyId=2 AND IsPinned=1;") == 1,
            "El catálogo conserva la copia y la selección fijada");
        await library.Store.SetMediaSourceAsync(1, "Manual", "personal");
        var otherSource = await library.Store.CaptureMediaQueryAsync(1, null, "Manual");
        await library.Store.LinkExistingMediaAsync(otherSource, asset.Id,
            new MediaCandidate(asset.Kind, "Manual", "personal", "shared-1", null, 0), false);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='asset-test';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE AssetId='asset-test';") == 2,
            "Un medio compartido conserva un único activo y varios enlaces");
        Check(Directory.GetFiles(Path.Combine(library.Root, "Backups"), "*.db").Length == 1, "Copia consistente antes de migrar");
        await library.Store.InitializeAsync();
        Check(Directory.GetFiles(Path.Combine(library.Root, "Backups"), "*.db").Length == 1, "Migración no se repite");
        var vault = new EpicSessionStore(library.Store);
        await vault.SaveAsync(TestSession());
        Check((await vault.LoadAsync())?.AccessToken == "", "Access token solo en memoria");
        var items = new[] { new EpicLibraryItem("ns", "cat-legacy", "legacy", "PUBLIC", null), new EpicLibraryItem("ns", "cat-shared", "shared", "PUBLIC", null), new EpicLibraryItem("ns", "cat-new", "new", "PUBLIC", null) };
        var games = new[] { new EpicOwnedGame(items[0], "Nombre actualizado del proveedor", null), new EpicOwnedGame(items[1], "Shared Game", null), new EpicOwnedGame(items[2], "Epic Only", null) };
        var snapshot = new EpicLibrarySnapshot("account-test", items, games, new([], true), 0, 0);
        var first = await library.Store.ApplyEpicSnapshotAsync(snapshot);
        Check(first.Added == 2 && first.Linked == 0 && first.Updated == 1, "Añade copias sin fusionar títulos y reconcilia el legado");
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 4 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 4, "Importación repetible sin duplicados ni fusiones por título");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Id=1 AND ProviderNamespace='ns' AND ArtifactId='legacy';") == 1, "Conserva ID de copia heredada");
        var hidden = await library.Store.GetGamesAsync("", "hidden", "Todas las colecciones");
        Check(hidden.Single().Title == "Legacy Epic" && hidden[0].IsFavorite && hidden[0].Collections == "Mi colección" && hidden[0].Tags == "conservar", "Organización y título personalizado conservados");
        Check((await library.Store.GetProfileAsync()).GamesTotal == 4, "Perfil compatible tras migrar");
        for (var scopePass = 0; scopePass < 3; scopePass++)
        {
            var scopedProfile = await library.Store.GetProfileForGamesAsync([2]);
            Check(scopedProfile.GamesTotal == 1 && scopedProfile.MostPlayed.All(game => game.Id == 2), "El perfil limita los juegos y la actividad al alcance actual");
            Check((await library.Store.GetProfileForGamesAsync([])).GamesTotal == 0, "Un alcance vacío no conserva los juegos de la consulta anterior");
            Check((await library.Store.GetProfileAsync()).GamesTotal == 4, "Volver a biblioteca completa restaura los totales sin error SQLite");
        }
        var only = (await library.Store.GetGamesAsync("Epic Only", "all", "Todas las colecciones")).Single().Copies.Single();
        Check(!only.IsInstalled && only.OwnershipStatus == "CurrentAccount", "Adquirido no instalado");
        await RejectAsync(() => library.Store.ApplyEpicSnapshotAsync(snapshot with { AllItems = [], Games = [] }), EpicFailure.Protocol);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership WHERE IsPresent=1;") == 3, "Vacío sospechoso conserva propiedad");
        await library.Store.ApplyEpicSnapshotAsync(snapshot with { Games = [], Pending = 3 });
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership WHERE IsPresent=1;") == 3, "Catálogo parcial no pierde propiedad conocida");
        await vault.SaveAsync(TestSession("second-account"));
        var other = (await library.Store.GetGamesAsync("Epic Only", "all", "Todas las colecciones")).Single().Copies.Single();
        Check(other.OwnershipStatus == "OtherAccount", "Cambio de cuenta no atribuye adquisiciones ajenas");
        await library.Store.ApplyEpicSnapshotAsync(snapshot with { AccountId = "second-account", AllItems = [items[1]], Games = [games[1]] });
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM ProviderAccounts WHERE IsActive=1;") == 1, "Una cuenta activa por proveedor");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 4, "Cuenta nueva reutiliza identidad estable");
        await vault.DisconnectAsync();
        Check(await library.Store.GetEpicSessionAsync() is null && await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 4, "Desconexión conserva biblioteca");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM pragma_foreign_key_check;") == 0, "Integridad referencial");
        var scanRoot = Path.Combine(library.Root, "manifests"); Directory.CreateDirectory(scanRoot);
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "valid.item"), System.Text.Json.JsonSerializer.Serialize(new { AppName = "new", DisplayName = "Epic Only", InstallLocation = library.Root, CatalogNamespace = "ns", CatalogItemId = "cat-new" }));
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "broken.item"), "{");
        var scan = new EpicInstalledGameScanner().Scan([scanRoot]);
        Check(scan.Games.Count == 1 && !scan.IsComplete && scan.PendingManifests == 1, "Escaneo parcial distingue manifiestos dañados");
        Check(!EpicApiClient.IsPlayableCatalogItem(new("DLC", ["applications"], true, null, [])), "DLC no ejecutable excluido");
        Check(EpicApiClient.IsPlayableCatalogItem(new("Addon", ["applications", "addons/launchable"], true, null, [])), "Complemento ejecutable admitido");
        using var fresh = new TemporaryLibrary();
        await fresh.Store.InitializeAsync();
        Check(await fresh.ScalarAsync("PRAGMA user_version;") == LauncherLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion && (await fresh.Store.GetProfileAsync()).GamesTotal == 0, "Instalación nueva utilizable");
        await fresh.SqlAsync("DROP TABLE GameMediaLinks; DROP TABLE MediaAssets; DROP TABLE MediaSourceBindings; DROP INDEX IX_PlaySessions_Copy_State_Duration; DROP TABLE DownloadJobs; DROP TABLE DownloadEngineProfiles; DROP TABLE ManagedInstallReceipts; DROP TABLE RetiredCopies; ALTER TABLE GameCopies DROP COLUMN InstallBackend; ALTER TABLE GameCopies DROP COLUMN IsRetired; ALTER TABLE GameCopies DROP COLUMN RetiredAtUtc; ALTER TABLE GameCopyOwnership DROP COLUMN LastPlayedAtUtc; ALTER TABLE PlaySessions DROP COLUMN ProviderAccountExternalId; ALTER TABLE PlaySessions DROP COLUMN Provider; ALTER TABLE PlaySessions DROP COLUMN LibraryIdentity; PRAGMA user_version=10;");
        await fresh.Store.InitializeAsync();
        Check(await fresh.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_PlaySessions_Copy_State_Duration';") == 1
            && Directory.GetFiles(Path.Combine(fresh.Root, "Backups"), "*.db").Length == 1,
            "La migración desde v10 crea el índice de sesiones y conserva una copia previa");
        var combined = await library.Store.GetGamesAsync("", "includingHidden", "Todas las colecciones");
        Check(combined.Count == 4 && combined.Count(game => game.IsHidden) == 1,
            "La lectura única para refrescar incluye juegos visibles y ocultos sin duplicarlos");
    }

    private sealed class PausedMediaProvider : IGameMediaProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<MediaCandidate>> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return await Result.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class TemporaryLibrary : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "LauncherLessChecks-" + Guid.NewGuid().ToString("N"));
        public string DatabasePath => Path.Combine(Root, "library.db");
        public LibraryStore Store { get; }
        public TemporaryLibrary() { Directory.CreateDirectory(Root); Store = new LibraryStore(DatabasePath); }
        public async Task SqlAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"); await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = sql; await command.ExecuteNonQueryAsync();
        }
        public async Task<long> ScalarAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"); await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
        public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(Root, true); } catch (IOException) { } }
    }
}
