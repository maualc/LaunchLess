using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Net.Http;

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
        await library.SqlAsync("INSERT INTO Preferences(Key,Value) VALUES('profile.displayName','Legacy player'),('appearance.palette','legacy-night'),('controller.monitor','3');");
        await library.Store.InitializeAsync();
        await new MediaPolicyService(library.Store).SetCategoryAsync(MediaContentCategory.Images,
            new MediaContentPolicy(MediaNetworkMode.Manual, true, true));
        Check(await library.ScalarAsync("PRAGMA user_version;") == LaunchLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion, "Migración v2 al esquema actual");
        var migratedProfile = await library.Store.GetActiveLocalProfileAsync();
        var migratedLegacyGame = (await library.Store.GetGamesAsync("Legacy Epic", "includingHidden", LibraryStore.AllCollectionsId)).Single();
        Check(migratedProfile.Name == "Legacy player" && migratedLegacyGame.IsFavorite && migratedLegacyGame.IsHidden
            && migratedLegacyGame.Tags == "conservar" && migratedLegacyGame.Collections.Contains("Mi colección"),
            "La migración crea el perfil inicial y conserva su organización existente");
        Check(await library.Store.GetPreferenceAsync("appearance.palette") == "legacy-night"
            && await library.Store.GetPreferenceAsync("controller.monitor") == "3"
            && await library.ScalarAsync("SELECT COUNT(*) FROM Preferences WHERE Key IN ('profile.displayName','appearance.palette');") == 0,
            "La migración mueve apariencia al perfil y conserva controles compartidos en preferencias globales");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('MediaAssets') WHERE name IN ('FileCreatedAtUtc','FileModifiedAtUtc','LastSeenAtUtc','SuggestedGameId');") == 4
            && await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('MediaWatchedFolders','MediaCatalogExclusions');") == 2,
            "La migración añade metadatos y configuración del catálogo personal");
        var logoPath = Path.Combine(library.Root, "synthetic.png");
        await File.WriteAllBytesAsync(logoPath, [137, 80, 78, 71]);
        var safeLogoPath = logoPath.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES(1,'Logo','{safeLogoPath}','Manual',1,'2026-01-01T00:00:00Z');");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE GameId=1 AND Role='Logo';") == 1,
            "El esquema migrado admite un logo sin alterar los roles existentes");
        Check((await library.Store.GetGamesAsync("Legacy Epic", "includingHidden", LibraryStore.AllCollectionsId)).Single().LogoSource == logoPath,
            "La lectura de biblioteca resuelve el logo guardado");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('MediaAssets','GameMediaLinks','MediaSourceBindings');") == 3,
            "La migración crea las tablas de medios y asociaciones");
        var confirmedCopy = await library.Store.CaptureMediaQueryAsync(2, 2, "Steam");
        Check(confirmedCopy.ExternalProductId == "100" && confirmedCopy.AssociationRevision == 0,
            "La consulta usa la copia Steam confirmada antes de fijar otra fuente");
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
        var visibleMedia = await library.Store.GetGameMediaPageAsync(2, 0, 100);
        Check(visibleMedia.Count == 1 && visibleMedia[0].Link.Provider == "Steam" && visibleMedia[0].Link.ExternalProductId == "100"
            && visibleMedia[0].Asset.Availability == MediaAvailability.RemoteOnly,
            "La lectura del catálogo conserva procedencia, producto y estado");
        await library.Store.SetMediaSourceAsync(1, "Manual", "personal");
        var otherSource = await library.Store.CaptureMediaQueryAsync(1, null, "Manual");
        await library.Store.LinkExistingMediaAsync(otherSource, asset.Id,
            new MediaCandidate(asset.Kind, "Manual", "personal", "shared-1", null, 0), false);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='asset-test';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE AssetId='asset-test';") == 2,
            "Un medio compartido conserva un único activo y varios enlaces");
        await library.Store.LinkExistingMediaAsync(currentSource, asset.Id, candidate with { ProviderMediaId = "shot-2", SortOrder = 2 }, false);
        var secondPage = await library.Store.GetGameMediaPageAsync(2, 1, 1);
        Check(secondPage.Count == 1 && secondPage[0].Link.ProviderMediaId == "shot-2", "El catálogo pagina los medios conservando su orden");
        await library.Store.SetMediaSourceAsync(1, "EmptyFixture", "empty-product");
        var emptyContext = await library.Store.CaptureMediaQueryAsync(1, null, "EmptyFixture");
        var emptyProvider = new CountingEmptyMediaProvider();
        var catalog = new MediaCatalogService(library.Store);
        await catalog.FindCandidatesAsync(emptyContext, emptyProvider);
        await catalog.FindCandidatesAsync(emptyContext, emptyProvider);
        Check(emptyProvider.Calls == 1, "La ausencia de medios se recuerda para la asociación vigente");
        await library.Store.SetMediaSourceAsync(1, "EmptyFixture", "empty-product");
        var revisedEmptyContext = await library.Store.CaptureMediaQueryAsync(1, null, "EmptyFixture");
        await catalog.FindCandidatesAsync(revisedEmptyContext, emptyProvider);
        Check(emptyProvider.Calls == 2, "Un cambio de revisión invalida la caché negativa");
        var sharedPolicy = new MediaPolicyService(library.Store);
        await sharedPolicy.SetCategoryAsync(MediaContentCategory.Images,
            new MediaContentPolicy(MediaNetworkMode.OnSelection, false, false));
        await sharedPolicy.SetCategoryAsync(MediaContentCategory.Trailers,
            new MediaContentPolicy(MediaNetworkMode.OnSelection, false, false));
        var screenshotAbsence = await catalog.FindCandidatesAsync(revisedEmptyContext,
            new CountingEmptyMediaProvider(), GameMediaKind.PromotionalScreenshot, MediaRequestTrigger.Manual);
        var trailerProvider = new SingleCandidateMediaProvider(new MediaCandidate(GameMediaKind.Trailer,
            "EmptyFixture", "empty-product", "trailer-1", null, 0));
        var trailerAfterEmptyScreenshots = await catalog.FindCandidatesAsync(revisedEmptyContext, trailerProvider,
            GameMediaKind.Trailer, MediaRequestTrigger.Manual);
        Check(screenshotAbsence.Count == 0 && trailerAfterEmptyScreenshots.Count == 1 && trailerProvider.Calls == 1,
            "Una ausencia de capturas no oculta trailers del mismo juego y asociación");

        await library.Store.SetMediaSourceAsync(1, "FlakyFixture", "flaky-product");
        var flakyContext = await library.Store.CaptureMediaQueryAsync(1, null, "FlakyFixture");
        var flakyProvider = new FailOnceMediaProvider();
        try { await catalog.FindCandidatesAsync(flakyContext, flakyProvider); throw new Exception("Se ocultó el primer error del proveedor"); }
        catch (HttpRequestException) { Check(true, "Un fallo del proveedor no se convierte en ausencia de medios"); }
        await catalog.FindCandidatesAsync(flakyContext, flakyProvider);
        Check(flakyProvider.Calls == 2, "Un fallo no se almacena en la caché negativa");

        var concurrentContexts = new[]
        {
            await library.Store.CaptureMediaQueryAsync(1, null, "Manual"),
            await library.Store.CaptureMediaQueryAsync(2, 2, "Steam"),
            await library.Store.CaptureMediaQueryAsync(2, null, "Steam")
        };
        var concurrentProvider = new ConcurrentMediaProvider();
        var concurrentQueries = concurrentContexts.Select(context => catalog.FindCandidatesAsync(context, concurrentProvider)).ToArray();
        await concurrentProvider.TwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(concurrentProvider.Active == 2 && concurrentProvider.MaximumActive == 2,
            "El catálogo limita a dos las consultas simultáneas por biblioteca");
        concurrentProvider.Release.TrySetResult();
        await Task.WhenAll(concurrentQueries);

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
        Check(first.Added == 2 && first.Linked == 0 && first.Updated == 1, "Añade copias y reconcilia el legado");
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 3 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 4, "Importación repetible sin duplicados y con fusión automática entre tiendas");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Id=1 AND ProviderNamespace='ns' AND ArtifactId='legacy';") == 1, "Conserva ID de copia heredada");
        var hidden = await library.Store.GetGamesAsync("", "hidden", "Todas las colecciones");
        Check(hidden.Single().Title == "Legacy Epic" && hidden[0].IsFavorite && hidden[0].Collections == "Mi colección" && hidden[0].Tags == "conservar", "Organización y título personalizado conservados");
        Check((await library.Store.GetProfileAsync()).GamesTotal == 3, "Perfil compatible tras migrar");
        for (var scopePass = 0; scopePass < 3; scopePass++)
        {
            var scopedProfile = await library.Store.GetProfileForGamesAsync([2]);
            Check(scopedProfile.GamesTotal == 1 && scopedProfile.MostPlayed.All(game => game.Id == 2), "El perfil limita los juegos y la actividad al alcance actual");
            Check((await library.Store.GetProfileForGamesAsync([])).GamesTotal == 0, "Un alcance vacío no conserva los juegos de la consulta anterior");
            Check((await library.Store.GetProfileAsync()).GamesTotal == 3, "Volver a biblioteca completa restaura los totales sin error SQLite");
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
        Check(await library.Store.GetEpicSessionAsync() is null && await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 3, "Desconexión conserva biblioteca");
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
        Check(await fresh.ScalarAsync("PRAGMA user_version;") == LaunchLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion && (await fresh.Store.GetProfileAsync()).GamesTotal == 0, "Instalación nueva utilizable");
        await DowngradeAchievementsToV26Async(fresh);
        await fresh.SqlAsync("DROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; DROP TRIGGER TR_Games_ProfileState; DROP TABLE ProfileGameCollections; DROP TABLE ProfileCollections; DROP TABLE ProfileGameState; DROP TABLE ProfilePreferences; DROP INDEX IF EXISTS IX_PlaySessions_Profile_Game_Copy; DROP INDEX IX_PlaySessions_Profile_Game_Started; ALTER TABLE PlaySessions DROP COLUMN ProfileId; DROP TABLE LocalProfiles; DELETE FROM Preferences WHERE Key IN ('profiles.active','profiles.chooseAtStartup'); DROP TABLE MediaWatchedFolders; DROP TABLE MediaCatalogExclusions; DROP TABLE GameMediaLinks; DROP TABLE MediaAssets; DROP TABLE MediaSourceBindings; DROP INDEX IX_PlaySessions_Copy_State_Duration; DROP TABLE DownloadJobs; DROP TABLE DownloadEngineProfiles; DROP TABLE ManagedInstallReceipts; DROP TABLE RetiredCopies; DROP INDEX IF EXISTS IX_GameCopies_Store_State_Retired; ALTER TABLE GameCopies DROP COLUMN InstallBackend; ALTER TABLE GameCopies DROP COLUMN IsRetired; ALTER TABLE GameCopies DROP COLUMN RetiredAtUtc; ALTER TABLE GameCopyOwnership DROP COLUMN LastPlayedAtUtc; ALTER TABLE PlaySessions DROP COLUMN ProviderAccountExternalId; ALTER TABLE PlaySessions DROP COLUMN Provider; ALTER TABLE PlaySessions DROP COLUMN LibraryIdentity; PRAGMA user_version=10;");
        await fresh.Store.InitializeAsync();
        Check(await fresh.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_PlaySessions_Copy_State_Duration';") == 1
            && Directory.GetFiles(Path.Combine(fresh.Root, "Backups"), "*.db").Length == 1,
            "La migración desde v10 crea el índice de sesiones y conserva una copia previa");
        var combined = await library.Store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        Check(combined.Count == 3 && combined.Count(game => game.IsHidden) == 1 && combined.Select(game => game.Id).Distinct().Count() == 3,
            "La lectura única para refrescar incluye juegos visibles y ocultos sin duplicarlos");
        using var interrupted = new TemporaryLibrary(); await interrupted.Store.InitializeAsync();
        await DowngradeAchievementsToV26Async(interrupted);
        await interrupted.SqlAsync("DROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; INSERT INTO Games(Id,Title,ExecutablePath,AddedAtUtc) VALUES(1,'Migration fixture','','2026-01-01'); INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES(1,'Cover','keep.png','Manual',1,'2026-01-01'); DROP TRIGGER TR_Games_ProfileState; DROP TABLE ProfileGameCollections; DROP TABLE ProfileCollections; DROP TABLE ProfileGameState; DROP TABLE ProfilePreferences; DROP INDEX IF EXISTS IX_PlaySessions_Profile_Game_Copy; DROP INDEX IX_PlaySessions_Profile_Game_Started; ALTER TABLE PlaySessions DROP COLUMN ProfileId; DROP TABLE LocalProfiles; DELETE FROM Preferences WHERE Key IN ('profiles.active','profiles.chooseAtStartup'); ALTER TABLE GameMetadataMedia DROP COLUMN FocusX; ALTER TABLE GameMetadataMedia DROP COLUMN FocusY; ALTER TABLE GameMetadataMedia DROP COLUMN Zoom; ALTER TABLE GameMetadataMedia DROP COLUMN Scrim; DROP TABLE MediaWatchedFolders; DROP TABLE MediaCatalogExclusions; DROP TABLE GameMediaLinks; DROP TABLE MediaSourceBindings; DROP TABLE MediaAssets; CREATE TABLE MediaAssets(Id TEXT); PRAGMA user_version=20;");
        try { await interrupted.Store.InitializeAsync(); throw new Exception("La migración ignoró un fallo sintético"); }
        catch (SqliteException)
        {
            Check(await interrupted.ScalarAsync("PRAGMA user_version;") == 20
                && await interrupted.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE GameId=1 AND Role='Cover' AND LocalPath='keep.png';") == 1,
                "Un fallo intermedio de migración conserva la versión y los metadatos anteriores");
        }
        await interrupted.SqlAsync("DROP TABLE MediaAssets;");
        await interrupted.Store.InitializeAsync();
        Check(await interrupted.ScalarAsync("PRAGMA user_version;") == DatabaseMigrations.CurrentVersion
            && await interrupted.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE GameId=1 AND Role='Cover';") == 1,
            "La migración puede repetirse tras resolver el fallo sin perder la imagen anterior");
        Check(await interrupted.ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('MediaAssets') WHERE name IN ('FileCreatedAtUtc','FileModifiedAtUtc','LastSeenAtUtc','SuggestedGameId');") == 4,
            "La migración reintentada prepara las columnas del catálogo personal");
        Check(await interrupted.ScalarAsync("SELECT FocusX=0.5 AND FocusY=0.5 AND Zoom=1.0 AND Scrim=0.35 FROM GameMetadataMedia WHERE GameId=1 AND Role='Cover';") == 1,
            "La migración de encuadre asigna valores predeterminados a imágenes existentes");

        using var emulationPreview = new TemporaryLibrary();
        await emulationPreview.Store.InitializeAsync();
        await emulationPreview.SqlAsync("""
            INSERT INTO Games(Id,Title,ExecutablePath,AddedAtUtc) VALUES(1,'Preview library game','','2026-01-01');
            INSERT INTO EmulatorProfiles(Id,Name,ExecutablePath,UpdatedAtUtc) VALUES(1,'Preview emulator','emulator.exe','2026-01-01');
            PRAGMA user_version=35;
            """);
        await emulationPreview.Store.InitializeAsync();
        await emulationPreview.Store.InitializeAsync();
        Check(await emulationPreview.ScalarAsync("PRAGMA user_version;") == DatabaseMigrations.CurrentVersion
            && (await emulationPreview.Store.GetGamesAsync("Preview library game", "", LibraryStore.AllCollectionsId)).Count == 1
            && await emulationPreview.ScalarAsync("SELECT COUNT(*) FROM EmulatorProfiles;") == 1
            && Directory.GetFiles(Path.Combine(emulationPreview.Root, "Backups"), "library-v35-before-v*.db").Length == 1,
            "La biblioteca del instalador de prueba v35 vuelve a abrir y conserva los datos y la copia previa");

        using var preEmulation = new TemporaryLibrary();
        await preEmulation.Store.InitializeAsync();
        await preEmulation.SqlAsync("""
            DROP TABLE RomCopyMetadata;
            DROP TABLE RomScanFolders;
            DROP TABLE EmulatorProfiles;
            DROP TABLE RetroAchievementsHashIndex;
            DROP TABLE RetroAchievementsConsoleCache;
            PRAGMA user_version=36;
            """);
        await preEmulation.Store.InitializeAsync();
        Check(await preEmulation.ScalarAsync("PRAGMA user_version;") == DatabaseMigrations.CurrentVersion
            && (await preEmulation.Store.GetEmulatorProfilesAsync()).Count == 0
            && (await preEmulation.Store.GetRomScanFoldersAsync()).Count == 0,
            "La actualización desde v36 instala las tablas de emulación que faltan");
    }

    internal const string DowngradeAchievementsToV26Sql = """
        DROP TABLE AchievementTitleBindings;
        DROP TABLE AchievementAccountTitles;
        DROP TABLE AchievementCatalogTitles;
        DROP TABLE AchievementTitles;
        ALTER TABLE AchievementDefinitions DROP COLUMN ScoreValue;
        ALTER TABLE AchievementDefinitions DROP COLUMN ScoreUnit;
        ALTER TABLE AchievementPlayerStates RENAME TO AchievementPlayerStates_v27;
        DROP INDEX IX_AchievementPlayerStates_Account;
        CREATE TABLE AchievementPlayerStates (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
            DefinitionId INTEGER NOT NULL REFERENCES AchievementDefinitions(Id) ON DELETE CASCADE,
            State TEXT NOT NULL DEFAULT 'Unknown' CHECK(State IN ('Unknown','Locked','Unlocked')),
            Progress INTEGER,
            ProgressTarget INTEGER,
            UnlockedAtUtc TEXT,
            ObservedAtUtc TEXT NOT NULL,
            UNIQUE(ProviderAccountId,DefinitionId));
        INSERT INTO AchievementPlayerStates(Id,ProviderAccountId,DefinitionId,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
            SELECT Id,ProviderAccountId,DefinitionId,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc
            FROM AchievementPlayerStates_v27 WHERE Mode='Default';
        DROP TABLE AchievementPlayerStates_v27;
        CREATE INDEX IX_AchievementPlayerStates_Account ON AchievementPlayerStates(ProviderAccountId,State,UnlockedAtUtc);
        ALTER TABLE AchievementSyncStates RENAME TO AchievementSyncStates_v27;
        CREATE TABLE AchievementSyncStates (
            ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
            CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
            CatalogReadState TEXT NOT NULL DEFAULT 'NeverSynced',
            ProgressReadState TEXT NOT NULL DEFAULT 'NeverSynced',
            LastCatalogSuccessUtc TEXT,
            LastProgressSuccessUtc TEXT,
            LastAttemptUtc TEXT,
            LastErrorCategory TEXT,
            PRIMARY KEY(ProviderAccountId,CatalogId));
        INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,CatalogReadState,ProgressReadState,
            LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
            SELECT ProviderAccountId,CatalogId,CatalogReadState,ProgressReadState,
                LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory
            FROM AchievementSyncStates_v27 WHERE Mode='Default';
        DROP TABLE AchievementSyncStates_v27;
        ALTER TABLE ProviderAccounts DROP COLUMN ConnectionRevision;
        PRAGMA user_version=26;
        """;

    private static Task DowngradeAchievementsToV26Async(TemporaryLibrary library) => library.SqlAsync(DowngradeAchievementsToV26Sql);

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

    private sealed class CountingEmptyMediaProvider : IGameMediaProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult<IReadOnlyList<MediaCandidate>>([]);
        }
    }

    private sealed class SingleCandidateMediaProvider(MediaCandidate candidate) : IGameMediaProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult<IReadOnlyList<MediaCandidate>>([candidate]);
        }
    }

    private sealed class FailOnceMediaProvider : IGameMediaProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _calls) == 1) throw new HttpRequestException("Synthetic provider failure");
            return Task.FromResult<IReadOnlyList<MediaCandidate>>([]);
        }
    }

    private sealed class ConcurrentMediaProvider : IGameMediaProvider
    {
        private int _active;
        private int _maximumActive;
        public TaskCompletionSource TwoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active => Volatile.Read(ref _active);
        public int MaximumActive => Volatile.Read(ref _maximumActive);

        public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            int seen;
            do
            {
                seen = Volatile.Read(ref _maximumActive);
                if (seen >= active) break;
            } while (Interlocked.CompareExchange(ref _maximumActive, active, seen) != seen);
            if (active == 2) TwoStarted.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                return [new MediaCandidate(GameMediaKind.PromotionalScreenshot, context.Provider, context.ExternalProductId, "concurrent", null, 0)];
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class TemporaryLibrary : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "LaunchLessChecks-" + Guid.NewGuid().ToString("N"));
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
