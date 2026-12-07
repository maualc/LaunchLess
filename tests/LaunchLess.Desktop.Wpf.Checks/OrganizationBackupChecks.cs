using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunOrganizationChecksAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Title,Platform,ExecutablePath,Tags,IsFavorite,IsHidden,AddedAtUtc) VALUES
              ('Portal 2','Steam','steam://rungameid/1','historia',1,0,'2026-01-01T00:00:00Z'),
              ('Portal 2','Epic','com.epicgames.launcher://apps/p2','cooperativo',0,1,'2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES
              (1,'Steam','1','steam://rungameid/1','Portal 2'),(2,'Epic','p2','com.epicgames.launcher://apps/p2','Portal 2 Deluxe');
            INSERT INTO Collections(Name) VALUES('A'),('B');
            INSERT INTO GameCollections(GameId,CollectionId) SELECT 1,Id FROM Collections WHERE Name='A';
            INSERT INTO GameCollections(GameId,CollectionId) SELECT 2,Id FROM Collections WHERE Name='B';
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State) VALUES
              (1,1,'2026-01-01T00:00:00Z','2026-01-01T00:10:00Z',600,'Finished'),
              (2,2,'2026-01-02T00:00:00Z','2026-01-02T00:15:00Z',900,'Finished'),
              (2,NULL,'2026-01-03T00:00:00Z','2026-01-03T00:02:00Z',120,'Finished');
            INSERT INTO GameAchievements(GameCopyId,ExternalId,Name,IsUnlocked) VALUES(2,'epic-award','Premio Epic',1);
            INSERT INTO MediaAssets(Id,Kind,StorageKind,CreatedAtUtc,Availability) VALUES
              ('steam-shot','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly'),
              ('epic-shot','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly'),
              ('shared-shot','PersonalScreenshot','ExternalReference','2026-01-01T00:00:00Z','Missing'),
              ('duplicate-shot','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly'),
              ('epic-prior','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly');
            INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES
              (1,1,'steam-shot','Steam','1','shot-1',0,0,1),
              (2,2,'epic-shot','Epic','p2','shot-2',1,0,1),
              (2,NULL,'shared-shot','Manual','',NULL,2,1,1),
              (1,NULL,'shared-shot','Manual','',NULL,7,0,1),
              (2,NULL,'duplicate-shot','Steam','1','shot-1',3,1,1),
              (1,NULL,'epic-prior','Epic','p2','shot-2',5,0,1);
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,State) VALUES(2,2,'2026-01-04T00:00:00Z','Running');
            """);
        var profileId = await library.Store.GetActiveLocalProfileIdAsync();
        await library.SqlAsync($"INSERT INTO ProfileCollections(ProfileId,Name) VALUES('{profileId}','A'),('{profileId}','B'); INSERT INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT '{profileId}',1,Id FROM ProfileCollections WHERE ProfileId='{profileId}' AND Name='A'; INSERT INTO ProfileGameCollections(ProfileId,GameId,CollectionId) SELECT '{profileId}',2,Id FROM ProfileCollections WHERE ProfileId='{profileId}' AND Name='B';");
        await library.SqlAsync($"UPDATE ProfileGameState SET CompletionStatus='None', Notes='Nota A', NotesUpdatedAtUtc='2026-01-01T00:00:00Z' WHERE ProfileId='{profileId}' AND GameId=1; UPDATE ProfileGameState SET CompletionStatus='Beaten', Notes='Nota B', NotesUpdatedAtUtc='2026-01-02T00:00:00Z' WHERE ProfileId='{profileId}' AND GameId=2; INSERT INTO GameHowLongToBeat(GameId,HltbGameId,MatchedTitle,MainStoryMinutes,ObservedAtUtc) VALUES(2,'420','Portal 2',480,'2026-01-01T00:00:00Z');");
        try { await library.Store.MergeGamesAsync(1, 2); throw new Exception("La fusión permitió una sesión activa"); }
        catch (InvalidOperationException) { Check(true, "Fusión bloqueada durante sesión activa"); }
        await library.SqlAsync("UPDATE PlaySessions SET State='Finished',EndedAtUtc='2026-01-04T00:10:00Z',DurationSeconds=600 WHERE State='Running';");
        await library.Store.MergeGamesAsync(1, 2);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1, "Fusión explícita conserva un juego principal");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE GameId=1;") == 2, "Fusión conserva todas las copias");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1;") == 3, "Fusión conserva los medios de las copias y los medios sin copia");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND AssetId='steam-shot' AND IsPinned=1;") == 1,
            "La fusión deduplica el mismo medio y conserva la selección fijada");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND AssetId='epic-prior' AND GameCopyId=2 AND SortOrder=1;") == 1,
            "La fusión conserva la copia de procedencia y el orden al deduplicar");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND AssetId='shared-shot' AND GameCopyId IS NULL AND SortOrder=2 AND IsPinned=1;") == 1,
            "La fusión deduplica medios compartidos sin identificador de proveedor");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE GameId=1;") == 4, "Fusión mueve sesiones ligadas y conserva legado");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM ProfileGameCollections gc JOIN ProfileCollections c ON c.Id=gc.CollectionId AND c.ProfileId=gc.ProfileId WHERE gc.ProfileId='{profileId}' AND gc.GameId=1 AND c.Name IN('A','B');") == 2, "Fusión une colecciones");
        Check(await library.ScalarAsync($"SELECT IsFavorite*10+IsHidden FROM ProfileGameState WHERE ProfileId='{profileId}' AND GameId=1;") == 10, "Fusión conserva favoritos y aclara oculto");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM ProfileGameState WHERE ProfileId='{profileId}' AND GameId=1 AND CompletionStatus='Beaten' AND Notes LIKE '%Nota A%' AND Notes LIKE '%Nota B%' AND NotesUpdatedAtUtc='2026-01-02T00:00:00Z';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameHowLongToBeat WHERE GameId=1 AND HltbGameId='420';") == 1,
            "Fusión conserva estado de backlog, notas y tiempos HLTB");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameAchievements WHERE GameCopyId=2 AND ExternalId='epic-award';") == 1, "Premios continúan en su copia de origen tras la fusión");
        await library.SqlAsync("INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,State) VALUES(1,1,'2026-01-05T00:00:00Z','Running');");
        try { await library.Store.SplitGameCopiesAsync(1, [1], "Steam copy"); throw new Exception("La separación permitió una sesión activa"); }
        catch (InvalidOperationException) { Check(true, "Separación bloqueada durante sesión activa"); }
        await library.SqlAsync("UPDATE PlaySessions SET State='Finished',EndedAtUtc='2026-01-04T00:10:00Z',DurationSeconds=600 WHERE State='Running';");
        var newId = await library.Store.SplitGameCopiesAsync(1, [1], "Portal 2");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={newId};") == 1, "Separación crea juego independiente");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM GameCopies WHERE GameId={newId};") == 1, "Separación mueve la copia elegida");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM GameMediaLinks WHERE GameId={newId} AND GameCopyId=1 AND IsPinned=1;") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND GameCopyId IS NULL;") == 1,
            "Separación traslada el medio de la copia y conserva el medio sin copia");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE GameId={newId} AND GameCopyId=1;") == 2, "Separación mueve sesiones con la copia");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE GameId=1 AND GameCopyId IS NULL;") == 1, "Sesión anterior sin copia sigue en el grupo original");
        Check(await library.ScalarAsync("SELECT COUNT(DISTINCT StableId) FROM Games;") == 2, "Juegos conservan identidades estables distintas");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM ProfileGameState WHERE ProfileId='{profileId}' AND GameId={newId} AND CompletionStatus='Beaten' AND Notes LIKE '%Nota A%';") == 1
            && await library.ScalarAsync($"SELECT COUNT(*) FROM GameHowLongToBeat WHERE GameId={newId} AND HltbGameId='420';") == 1,
            "Separación copia estado de backlog, notas y tiempos HLTB");

        using var suggestionsLibrary = new TemporaryLibrary(); await suggestionsLibrary.Store.InitializeAsync();
        await suggestionsLibrary.SqlAsync("""
            INSERT INTO Games(Title,ExecutablePath,AddedAtUtc) VALUES('Portal 2','one','2026-01-01T00:00:00Z'),('Portals 2','two','2026-01-01T00:00:00Z'),('Portal 2 Deluxe','three','2026-01-01T00:00:00Z');
            """);
        var suggestions = await suggestionsLibrary.Store.GetDuplicateSuggestionsAsync();
        Check(suggestions.Any(item => item.First.Title == "Portal 2" && item.Second.Title == "Portals 2"), "Se sugieren coincidencias aproximadas sin fusionar automáticamente");
        Check(suggestions.All(item => !(item.First.Title == "Portal 2" && item.Second.Title == "Portal 2 Deluxe")), "No se sugieren ediciones distintas como duplicados");
    }

    private static async Task RunBackupChecksAsync()
    {
        await RunFamilyBackupChecksAsync();
        using var source = new TemporaryLibrary(); await source.Store.InitializeAsync();
        var cover = Path.Combine(source.Root, "manual.png"); await File.WriteAllBytesAsync(cover, [137, 80, 78, 71]);
        await source.SqlAsync("""
            INSERT INTO Games(Title,ExecutablePath,CoverPath,AddedAtUtc) VALUES('Backup game','missing.exe',$cover,'2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES(1,'Equipo','missing.exe','missing.exe','Backup game');
            INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,CreatedAtUtc,Availability) VALUES
                ('managed-test','Trailer','Managed',$cover,'2026-01-01T00:00:00Z','LocalReady'),
                ('external-test','PersonalScreenshot','ExternalReference',$cover,'2026-01-01T00:00:00Z','LocalReady');
            INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES
                (1,1,'managed-test','Steam','123','trailer-1',0,1,1),
                (1,NULL,'external-test','Manual','','personal-1',1,1,1);
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,DurationSeconds,State) VALUES(1,1,'2026-01-02T00:00:00Z',123,'Running');
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Steam','76561198000000000','Cuenta backup',1);
            INSERT INTO ProviderSessions(AccountId,ProtectedSession,UpdatedAtUtc) VALUES(1,x'010203','2026-01-02T00:00:00Z');
            INSERT INTO DownloadEngineProfiles(Engine,ProtectedPayload,UpdatedAtUtc) VALUES('Gogdl',x'010203','2026-01-02T00:00:00Z');
            INSERT INTO Preferences(Key,Value) VALUES('steam.apiKey.protected','SECRET_DO_NOT_EXPORT'),('steam.webSession.protected.v1','WEB_SECRET_DO_NOT_EXPORT'),('steam.libraryAuth.method','web'),('steam.id','76561198000000000'),('startup.tray','true'),('ui.language','es-ES'),('media.storageRoots','["source-root"]'),('media.policy.images.networkMode','selection'),('media.policy.images.persistent','true');
            """.Replace("$cover", $"'{cover.Replace("'", "''", StringComparison.Ordinal)}'", StringComparison.Ordinal));
        var backup = Path.Combine(source.Root, "library.llbackup");
        await source.Store.SetPreferenceAsync("media.storageRoot", Path.Combine(source.Root, "custom-media"));
        await new LibraryBackupService(source.Store).ExportAsync(backup);
        var exportedDb = Path.Combine(source.Root, "exported.db");
        using (var archive = ZipFile.OpenRead(backup)) archive.GetEntry("database/library.db")!.ExtractToFile(exportedDb);
        await using (var exported = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={exportedDb};Mode=ReadOnly;Pooling=False"))
        {
            await exported.OpenAsync();
            await using var secrets = exported.CreateCommand();
            secrets.CommandText = "SELECT COUNT(*) FROM DownloadEngineProfiles;";
            Check(Convert.ToInt64(await secrets.ExecuteScalarAsync()) == 0, "El archivo exportado excluye las credenciales de los motores de descarga");
            secrets.CommandText = "SELECT COUNT(*) FROM Preferences WHERE Key='media.storageRoot';";
            Check(Convert.ToInt64(await secrets.ExecuteScalarAsync()) == 0, "El respaldo no exporta la carpeta de medios de este equipo");
            secrets.CommandText = "SELECT COUNT(*) FROM Preferences WHERE Key='media.storageRoots' OR Key LIKE 'media.policy.%';";
            Check(Convert.ToInt64(await secrets.ExecuteScalarAsync()) == 0, "El respaldo no exporta el historial de carpetas ni la política de red local");
        }
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM DownloadEngineProfiles;") == 1, "Exportar conserva las credenciales en la biblioteca original");
        var preview = await new LibraryBackupService(source.Store).InspectAsync(backup);
        Check(preview.Games == 1 && preview.Copies == 1 && preview.Sessions == 1, "Copia cifrada en formato versionado e inspección previa");

        using var destination = new TemporaryLibrary(); await destination.Store.InitializeAsync();
        await destination.Store.SetPreferenceAsync(LocalizationService.PreferenceKey, "es-ES");
        await destination.Store.SetPreferenceAsync("media.storageRoot", Path.Combine(destination.Root, "local-media"));
        await destination.Store.SetPreferenceAsync("media.storageRoots", "[\"destination-root\"]");
        await destination.Store.SetPreferenceAsync("media.policy.images.networkMode", "manual");
        await destination.Store.SetPreferenceAsync("media.policy.images.persistent", "false");
        var targetBackup = new LibraryBackupService(destination.Store);
        await targetBackup.RestoreReplaceAsync(backup);
        Check((await destination.Store.GetProfileAsync()).GamesTotal == 1, "Restauración completa sustituye la biblioteca mediante staging");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='managed-test' AND LocalPath IS NULL AND Availability='RemoteOnly';") == 1
            && await destination.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='external-test' AND LocalPath IS NOT NULL AND Availability='Missing';") == 1,
            "El respaldo conserva referencias y omite archivos multimedia gestionados grandes");
        Check(await destination.Store.GetPreferenceAsync(LocalizationService.PreferenceKey) == "es-ES", "La restauración conserva el idioma local de la aplicación");
        Check(await destination.Store.GetPreferenceAsync("media.storageRoot") == Path.Combine(destination.Root, "local-media"), "La restauración conserva la carpeta local de medios");
        Check(await destination.Store.GetPreferenceAsync("media.storageRoots") == "[\"destination-root\"]"
            && await destination.Store.GetPreferenceAsync("media.policy.images.networkMode") == "manual"
            && await destination.Store.GetPreferenceAsync("media.policy.images.persistent") == "false",
            "La restauración conserva el historial local y las políticas multimedia del equipo de destino");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE State='Interrupted';") == 1, "Sesiones activas del respaldo quedan interrumpidas en la copia restaurada");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM ProviderSessions;") == 0
            && await destination.ScalarAsync("SELECT COUNT(*) FROM Preferences WHERE Key IN ('steam.apiKey.protected','steam.webSession.protected.v1','steam.libraryAuth.method','steam.id');") == 0,
            "La copia restaura sin sesiones, método activo ni identidades/credenciales Steam");
        Check(await destination.ScalarAsync("SELECT IsActive FROM ProviderAccounts WHERE Provider='Steam';") == 0, "Las cuentas restauradas quedan desconectadas");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM Games WHERE CoverPath IS NOT NULL AND CoverPath LIKE '%\\Media\\Covers\\%';") == 1, "Portadas manuales se restauran a la carpeta de medios local");
        Check(Directory.GetFiles(Path.Combine(destination.Root, "Backups"), "before-restore-*.llbackup").Length == 1, "Restauración crea copia automática de recuperación");
        await targetBackup.RestoreMergeAsync(backup);
        await targetBackup.RestoreMergeAsync(backup);
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1 && await destination.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1, "Combinar la misma copia dos veces es idempotente");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM PlaySessions;") == 1, "Combinar no duplica sesiones con ID estable");
        Check(await destination.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks;") == 2, "Combinar repetidamente conserva los enlaces de medios sin duplicarlos");

        using var independentSource = new TemporaryLibrary(); await independentSource.Store.InitializeAsync();
        using var independentTarget = new TemporaryLibrary(); await independentTarget.Store.InitializeAsync();
        await independentSource.SqlAsync("INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES('Steam Portal 2','Steam','','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES(1,'Steam','620','steam://rungameid/620','Steam Portal 2'); INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,DurationSeconds,State) VALUES(1,1,'2026-01-02T00:00:00Z',60,'Finished'); INSERT INTO GameHowLongToBeat(GameId,HltbGameId,MatchedTitle,MainStoryMinutes,ObservedAtUtc) VALUES(1,'620','Portal 2',510,'2026-01-02T00:00:00Z');");
        var independentSourceProfile = await independentSource.Store.GetActiveLocalProfileIdAsync();
        await independentSource.SqlAsync($"UPDATE ProfileGameState SET CompletionStatus='Completed', Notes='Origen', NotesUpdatedAtUtc='2026-01-03T00:00:00Z' WHERE ProfileId='{independentSourceProfile}' AND GameId=1;");
        await independentSource.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,CreatedAtUtc,Availability) VALUES('independent-shot','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES(1,1,'independent-shot','Steam','620','screenshot-1',0,1,1);");
        await independentSource.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,CreatedAtUtc,Availability) VALUES('shared-backup','PersonalScreenshot','ExternalReference','2026-01-01T00:00:00Z','Missing'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES(1,1,'shared-backup','Manual','',NULL,1,1,1);");
        await independentTarget.SqlAsync("INSERT INTO Games(Title,Platform,ExecutablePath,Tags,IsFavorite,AddedAtUtc) VALUES('Portal 2','Steam','','co-op',1,'2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES(1,'Steam','620','steam://rungameid/620','Portal 2'); INSERT INTO Collections(Name) VALUES('Pendientes');");
        var independentTargetProfile = await independentTarget.Store.GetActiveLocalProfileIdAsync();
        await independentTarget.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,CreatedAtUtc,Availability) VALUES('local-shot','PromotionalScreenshot','Managed','2026-01-01T00:00:00Z','RemoteOnly'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES(1,NULL,'local-shot','Steam','620','screenshot-1',5,0,1);");
        await independentTarget.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,CreatedAtUtc,Availability) VALUES('shared-backup','PersonalScreenshot','ExternalReference','2026-01-01T00:00:00Z','Missing'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES(1,NULL,'shared-backup','Manual','',NULL,7,0,1);");
        var independentBackup = Path.Combine(independentSource.Root, "independent.llbackup");
        await new LibraryBackupService(independentSource.Store).ExportAsync(independentBackup);
        var independentService = new LibraryBackupService(independentTarget.Store);
        var mergePreview = await independentService.InspectMergeAsync(independentBackup);
        Check(mergePreview.MatchingGames == 1 && mergePreview.NewGames == 0 && mergePreview.TitleConflicts == 1, "La vista previa reconoce el mismo juego por la identidad de tienda entre bibliotecas independientes");
        await independentService.RestoreMergeAsync(independentBackup);
        await independentService.RestoreMergeAsync(independentBackup);
        Check(await independentTarget.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1 && await independentTarget.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1, "Combinar bibliotecas independientes agrupa copias por identidad de tienda y es idempotente");
        Check(await independentTarget.ScalarAsync("SELECT COUNT(*) FROM PlaySessions;") == 1 && await independentTarget.ScalarAsync("SELECT SUM(DurationSeconds) FROM PlaySessions;") == 60, "La combinación independiente conserva una sesión sin duplicarla");
        Check(await independentTarget.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND GameCopyId=1 AND IsPinned=1 AND SortOrder=0;") == 1
            && await independentTarget.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE Provider='Steam';") == 1,
            "La combinación independiente deduplica y conserva copia, orden y selección fijada");
        Check(await independentTarget.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE AssetId='shared-backup' AND GameCopyId=1 AND IsPinned=1 AND SortOrder=1;") == 1,
            "La combinación deduplica activos compartidos sin identificador de proveedor");
        Check(await independentTarget.ScalarAsync($"SELECT COUNT(*) FROM Games g JOIN ProfileGameState s ON s.GameId=g.Id WHERE g.Title='Portal 2' AND s.ProfileId='{independentTargetProfile}' AND s.Tags='co-op' AND s.IsFavorite=1;") == 1, "La combinación conserva el título local, etiquetas y favoritos");
        Check(await independentTarget.ScalarAsync($"SELECT COUNT(*) FROM ProfileGameState WHERE ProfileId='{independentSourceProfile}' AND GameId=1 AND CompletionStatus='Completed' AND Notes LIKE '%Origen%';") == 1
            && await independentTarget.ScalarAsync("SELECT COUNT(*) FROM GameHowLongToBeat WHERE GameId=1 AND HltbGameId='620';") == 1,
            "La combinación de respaldo conserva estado de backlog, notas y tiempos HLTB");

        var corrupt = Path.Combine(source.Root, "corrupt.llbackup"); await File.WriteAllBytesAsync(corrupt, [1, 2, 3, 4]);
        try { await targetBackup.InspectAsync(corrupt); throw new Exception("Se aceptó una copia corrupta"); }
        catch (InvalidDataException) { Check(true, "Se rechaza una copia corrupta antes de escribir datos"); }

        var malformed = Path.Combine(source.Root, "malformed-manifest.llbackup");
        using (var input = ZipFile.OpenRead(backup))
        await using (var outputStream = new FileStream(malformed, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var output = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            var databaseEntry = input.GetEntry("database/library.db")!;
            var bytes = new byte[checked((int)databaseEntry.Length)];
            await using (var entryStream = databaseEntry.Open()) await entryStream.ReadExactlyAsync(bytes);
            var fileInfo = new BackupFileEntry("database/library.db", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            var badManifest = new BackupManifest(1, 6, "test", DateTimeOffset.UtcNow, [fileInfo, fileInfo]);
            var databaseOutput = output.CreateEntry("database/library.db");
            await using (var entryStream = databaseOutput.Open()) await entryStream.WriteAsync(bytes);
            var undeclaredOutput = output.CreateEntry("covers/undeclared.png");
            await using (var entryStream = undeclaredOutput.Open()) await entryStream.WriteAsync(new byte[] { 1, 2, 3 });
            var manifestOutput = output.CreateEntry("manifest.json");
            await using (var entryStream = manifestOutput.Open()) await JsonSerializer.SerializeAsync(entryStream, badManifest);
        }
        try { await targetBackup.InspectAsync(malformed); throw new Exception("Se aceptó un manifiesto con archivos repetidos"); }
        catch (InvalidDataException) { Check(true, "Se rechazan entradas repetidas en el manifiesto antes de importar"); }

        var traversal = Path.Combine(source.Root, "traversal.llbackup");
        using (var output = ZipFile.Open(traversal, ZipArchiveMode.Create))
        {
            using (var escaped = output.CreateEntry("../outside.txt").Open()) await escaped.WriteAsync(new byte[] { 1 });
            using (var manifestStream = output.CreateEntry("manifest.json").Open()) await JsonSerializer.SerializeAsync(manifestStream, new BackupManifest(1, 6, "test", DateTimeOffset.UtcNow, []));
        }
        try { await targetBackup.InspectAsync(traversal); throw new Exception("Se aceptó una ruta fuera del respaldo"); }
        catch (InvalidDataException) { Check(true, "Se rechazan rutas Zip Slip antes de extraer la copia"); }
    }

    private static async Task RunFamilyBackupChecksAsync()
    {
        using var source = new TemporaryLibrary(); await source.Store.InitializeAsync();
        using var target = new TemporaryLibrary(); await target.Store.InitializeAsync();
        await source.Store.UpsertSteamGamesAsync([new SteamOwnedGame(620, "Shared backup game", 7200, null,
            IsFamilyShared: true, OwnerSteamIds: ["76561198000000002"])], "76561198000000000");
        var backup = Path.Combine(source.Root, "family.llbackup");
        await new LibraryBackupService(source.Store).ExportAsync(backup);
        var service = new LibraryBackupService(target.Store);
        await service.RestoreMergeAsync(backup);
        await service.RestoreMergeAsync(backup);
        Check(await target.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership WHERE IsFamilyShared=1 AND PlaytimeSeconds=7200 AND OwnerSteamIds='[\"76561198000000002\"]';") == 1,
            "Combinar respaldos conserva procedencia, propietarios y horas familiares sin duplicarlos");
    }
}
