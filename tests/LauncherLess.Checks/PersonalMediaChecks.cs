using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using System.IO;

internal static partial class Program
{
    private static async Task RunPersonalMediaChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("media.personal.defaultsInitialized", "true");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Capture Adventure','Windows','steam://rungameid/123','2026-01-01T00:00:00Z');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(2,'Capture Adventure','Windows','manual-game.exe','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,IsRetired) VALUES(1,1,'Steam','123','steam://rungameid/123',0);
            """);

        var root = Path.Combine(library.Root, "capture-root");
        var gameFolder = Path.Combine(root, "remote", "123", "screenshots");
        Directory.CreateDirectory(gameFolder);
        var screenshot = Path.Combine(gameFolder, "first.png");
        await WritePngAsync(screenshot);
        var clip = Path.Combine(Path.GetDirectoryName(gameFolder)!, "session.mp4");
        await File.WriteAllBytesAsync(clip, [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0]);
        var ambiguousFolder = Path.Combine(root, "Capture Adventure");
        Directory.CreateDirectory(ambiguousFolder);
        var ambiguousScreenshot = Path.Combine(ambiguousFolder, "manual.png");
        await WritePngAsync(ambiguousScreenshot);
        var oldWrite = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(screenshot, oldWrite);
        File.SetLastWriteTimeUtc(clip, oldWrite);
        File.SetLastWriteTimeUtc(ambiguousScreenshot, oldWrite);

        await using var catalog = new PersonalMediaCatalogService(library.Store);
        await catalog.InitializeAsync();
        await catalog.AddFolderAsync(root);
        var watched = await catalog.GetFoldersAsync();
        Check(watched.Count == 1 && watched[0].Path == Path.GetFullPath(root),
            "El catálogo registra una raíz local normalizada");
        var sameFolderId = await library.Store.AddMediaWatchedFolderAsync(Path.Combine(root, "."));
        Check(sameFolderId == watched[0].Id && (await catalog.GetFoldersAsync()).Count == 1,
            "Dos rutas equivalentes no crean raíces vigiladas duplicadas");

        var firstPage = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20);
        Check(firstPage.TotalCount == 3 && firstPage.Items.Count == 3
            && firstPage.Items.Count(item => item.GameId == 1) == 2
            && firstPage.Items.All(item => item.Asset.StorageKind == MediaStorageKind.ExternalReference && item.Asset.Availability == MediaAvailability.LocalReady),
            "El escaneo registra imágenes y clips sin copiarlos y asocia únicamente el AppID Steam confirmado");
        var ambiguousEntry = firstPage.Items.Single(item => item.Asset.LocalPath == Path.GetFullPath(ambiguousScreenshot));
        Check(ambiguousEntry.GameId is null && ambiguousEntry.SuggestedGameId is null && !ambiguousEntry.IsSuggestedAssociation,
            "Un título repetido no se asocia automáticamente a un juego ambiguo");
        await catalog.AssociateAsync(ambiguousEntry.Asset.Id, 2);
        Check((await catalog.GetPageAsync(new PersonalMediaQuery(GameId: 2), 0, 10)).Items.Single().Asset.Id == ambiguousEntry.Asset.Id,
            "La asociación manual permite resolver un título ambiguo seleccionando el juego");
        Check(File.Exists(screenshot) && File.Exists(clip)
            && firstPage.Items.All(item => item.Asset.LocalPath is not null && File.Exists(item.Asset.LocalPath)),
            "Los archivos fuente permanecen en sus ubicaciones originales");
        Check(firstPage.Items.Single(item => item.Asset.LocalPath == Path.GetFullPath(screenshot)).Asset.Width == 40
            && firstPage.Items.Single(item => item.Asset.Kind == GameMediaKind.PersonalClip).Asset.MimeType == "video/mp4",
            "La indexación conserva dimensiones de imagen y el tipo MIME de los clips");
        var images = await catalog.GetPageAsync(new PersonalMediaQuery("images"), 0, 10);
        var videos = await catalog.GetPageAsync(new PersonalMediaQuery("videos"), 0, 10);
        Check(images.TotalCount == 2 && videos.TotalCount == 1
            && (await catalog.GetPageAsync(new PersonalMediaQuery(GameId: 1), 0, 10)).TotalCount == 2,
            "Los filtros separan imágenes, vídeos y el juego asociado");

        var screenshotEntry = firstPage.Items.Single(item => item.Asset.LocalPath == Path.GetFullPath(screenshot));
        var clipEntry = firstPage.Items.Single(item => item.Asset.Kind == GameMediaKind.PersonalClip);
        var gameMedia = await library.Store.GetGameMediaPageAsync(1, 0, 10);
        Check(gameMedia.Any(item => item.Asset.Id == screenshotEntry.Asset.Id && item.Asset.Kind == GameMediaKind.PersonalScreenshot)
            && gameMedia.Any(item => item.Asset.Id == clipEntry.Asset.Id && item.Asset.Kind == GameMediaKind.PersonalClip),
            "Las capturas personales aparecen en las fichas de juego y mantienen el vínculo de clip");

        await catalog.AssociateAsync(screenshotEntry.Asset.Id, null);
        var gameFiltered = await catalog.GetPageAsync(new PersonalMediaQuery(GameId: 1), 0, 10);
        Check(gameFiltered.TotalCount == 1 && gameFiltered.Items.Single().Asset.Id == clipEntry.Asset.Id,
            "El usuario puede retirar la asociación automática de una captura");
        await catalog.AssociateAsync(screenshotEntry.Asset.Id, 1);
        var policy = new MediaPolicyService(library.Store);
        await using (var jobs = new MediaWorkQueue(policy))
        using (var gallery = new MediaGalleryService(library.Store, policy, jobs,
            new SteamStoreScreenshotProvider(), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store))))
        {
            var cached = await gallery.GetCachedAsync(1);
            Check(cached.Entries.Any(item => item.Asset.Id == screenshotEntry.Asset.Id),
                "La galería de la ficha incluye las capturas personales asociadas");
        }

        var renamed = Path.Combine(gameFolder, "renamed.png");
        File.Move(screenshot, renamed);
        await catalog.ScanAllAsync();
        await Task.Delay(1_100);
        var afterRename = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 10);
        var renamedEntry = afterRename.Items.Single(item => item.Asset.Id == screenshotEntry.Asset.Id);
        Check(renamedEntry.Asset.LocalPath == Path.GetFullPath(renamed) && File.Exists(renamed),
            "El renombre conserva la identidad de la captura y actualiza la ruta de referencia");

        var missingPath = Path.Combine(root, "missing", "not-created.png");
        var missingAsset = new MediaAsset("synthetic-lost", GameMediaKind.PersonalScreenshot, MediaStorageKind.ExternalReference,
            missingPath, null, null, "image/png", 10, 1, 1, null, DateTimeOffset.UtcNow, MediaAvailability.LocalReady,
            DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-3));
        await library.Store.SavePersonalMediaBatchAsync([new PersonalMediaObservation(missingAsset, null)], DateTimeOffset.UtcNow.AddDays(-3));
        await library.SqlAsync("UPDATE MediaAssets SET LastSeenAtUtc='2000-01-01T00:00:00Z' WHERE Id='synthetic-lost';");
        using (var locked = new FileStream(renamed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await catalog.ScanAllAsync();
            Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='synthetic-lost' AND Availability='LocalReady';") == 1,
                "Un archivo bloqueado deja el escaneo parcial y no marca como Missing otros archivos del catálogo");
        }
        await catalog.ScanAllAsync();
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='synthetic-lost' AND Availability='Missing';") == 1,
            "Un escaneo completo marca como Missing los archivos desaparecidos y conserva la fila asociada");

        await catalog.SetExclusionAsync(clip, directory: false, excluded: true);
        Check(File.Exists(clip) && (await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20)).Items.All(item => item.Asset.Id != clipEntry.Asset.Id),
            "Excluir un archivo lo retira del catálogo sin borrar el original");
        var removable = Path.Combine(gameFolder, "remove-from-index.png");
        await WritePngAsync(removable); File.SetLastWriteTimeUtc(removable, DateTime.UtcNow.AddMinutes(-5));
        await catalog.ScanAllAsync();
        var removableEntry = (await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20)).Items.Single(item => item.Asset.LocalPath == Path.GetFullPath(removable));
        await Task.Delay(1_200);
        await catalog.RemoveFromCatalogAsync(removableEntry.Asset.Id);
        Check(File.Exists(removable) && (await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20)).Items.All(item => item.Asset.Id != removableEntry.Asset.Id),
            "Quitar una entrada del índice no elimina su archivo fuente");

        var duplicateEventFile = Path.Combine(gameFolder, "duplicate-events.png");
        await WritePngAsync(duplicateEventFile); File.SetLastWriteTimeUtc(duplicateEventFile, DateTime.UtcNow.AddMinutes(-5));
        for (var eventIndex = 0; eventIndex < 6; eventIndex++) catalog.NotifyWatcherChanged(watched[0].Id);
        await WaitForCatalogPathAsync(catalog, duplicateEventFile);
        var overflowFile = Path.Combine(gameFolder, "overflow-recovery.png");
        await WritePngAsync(overflowFile); File.SetLastWriteTimeUtc(overflowFile, DateTime.UtcNow.AddMinutes(-5));
        catalog.NotifyWatcherOverflowed(watched[0].Id);
        await WaitForCatalogPathAsync(catalog, overflowFile);
        var watcherPage = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 40);
        Check(watcherPage.Items.Count(item => item.Asset.LocalPath == Path.GetFullPath(duplicateEventFile)) == 1,
            "Los eventos duplicados del watcher se agrupan sin duplicar capturas");
        Check(watcherPage.Items.Any(item => item.Asset.LocalPath == Path.GetFullPath(overflowFile)),
            "El desbordamiento del watcher fuerza un escaneo de recuperación");
        await catalog.SetExclusionAsync(duplicateEventFile, directory: false, excluded: true);
        await catalog.SetExclusionAsync(overflowFile, directory: false, excluded: true);
        Check(File.Exists(duplicateEventFile) && File.Exists(overflowFile),
            "La recuperación del watcher y las exclusiones conservan ambos archivos originales");

        var preSyntheticPage = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 100);
        Check(preSyntheticPage.TotalCount == 4 && preSyntheticPage.Items.Any(item => item.Asset.LocalPath == Path.GetFullPath(removable)),
            "Un escaneo posterior puede redescubrir un archivo retirado del índice, cuyo original permanece intacto");

        var synthetic = Enumerable.Range(0, 10_000).Select(index =>
        {
            var path = Path.Combine(root, "synthetic", $"capture-{index:D5}.png");
            var date = DateTimeOffset.UtcNow.AddMinutes(-index);
            var asset = new MediaAsset($"synthetic-{index:D5}", GameMediaKind.PersonalScreenshot, MediaStorageKind.ExternalReference,
                path, null, null, "image/png", 1024, 1920, 1080, null, date, MediaAvailability.LocalReady, date, date);
            return new PersonalMediaObservation(asset, null);
        }).ToArray();
        for (var offset = 0; offset < synthetic.Length; offset += 128)
            await library.Store.SavePersonalMediaBatchAsync(synthetic.Skip(offset).Take(128).ToArray(), DateTimeOffset.UtcNow);
        var largePage = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 40);
        Check(largePage.TotalCount == 10_004 && largePage.Items.Count == 40,
            $"Una biblioteca sintética de 10.000 entradas solo carga la página solicitada (total {largePage.TotalCount}, página {largePage.Items.Count})");
        Check(largePage.Items[0].Asset.FileCreatedAtUtc!.Value >= largePage.Items[1].Asset.FileCreatedAtUtc!.Value,
            "El catálogo ordena capturas por fecha reciente");

        Directory.Delete(root, recursive: true);
        await catalog.ScanAllAsync();
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='synthetic-lost' AND Availability='Missing';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE AssetId='" + screenshotEntry.Asset.Id.Replace("'", "''", StringComparison.Ordinal) + "';") == 1,
            "Una unidad desconectada conserva el estado Missing y los vínculos existentes");
        await RunPersonalMediaSteamThumbnailChecksAsync();
    }

    // Steam keeps a small copy of each screenshot in screenshots\thumbnails: the catalog lists the screenshot once, drops the copies an older
    // catalog already held, and the previews it draws are pictures the window can use.
    private static async Task RunPersonalMediaSteamThumbnailChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("media.personal.defaultsInitialized", "true");
        var root = Path.Combine(library.Root, "steam-capture-root");
        var shots = Path.Combine(root, "remote", "777", "screenshots");
        var copies = Path.Combine(shots, "thumbnails");
        Directory.CreateDirectory(copies);
        var original = Path.Combine(shots, "20261116201512_1.png");
        var copy = Path.Combine(copies, "20261116201512_1.png");
        await WritePngAsync(original);
        await WritePngAsync(copy);
        foreach (var path in new[] { original, copy }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        // a catalog from before the scan skipped the folder: it already lists the copy, linked to a game
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Steam Capture Game','Windows','','2026-01-01T00:00:00Z');");
        var staleDate = DateTimeOffset.UtcNow.AddDays(-1);
        var stale = new MediaAsset("local-stale-steam-copy", GameMediaKind.PersonalScreenshot, MediaStorageKind.ExternalReference,
            Path.GetFullPath(copy), null, null, "image/png", 10, 40, 40, null, staleDate, MediaAvailability.LocalReady, staleDate, staleDate);
        await library.Store.SavePersonalMediaBatchAsync([new PersonalMediaObservation(stale, null, 1)], DateTimeOffset.UtcNow);

        await using var catalog = new PersonalMediaCatalogService(library.Store);
        await catalog.InitializeAsync();
        await catalog.AddFolderAsync(root);
        var page = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20);
        Check(page.TotalCount == 1 && page.Items.Single().Asset.LocalPath == Path.GetFullPath(original),
            "El catálogo lista una captura de Steam una sola vez y no su copia de screenshots\\thumbnails");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='local-stale-steam-copy';") == 0
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE AssetId='local-stale-steam-copy';") == 0
            && File.Exists(copy) && File.Exists(original),
            "Un escaneo retira del índice las copias de Steam que un catálogo anterior ya tenía, sin tocar los archivos");

        var thumbnails = new PersonalMediaThumbnailService(library.Store);
        var preview = await thumbnails.GetThumbnailAsync(page.Items.Single().Asset, 64);
        Check(preview is { IsFrozen: true, PixelWidth: > 0, PixelHeight: > 0 },
            "La vista previa de una captura es una imagen ya decodificada que la ventana puede usar");
    }

    private static async Task WaitForCatalogPathAsync(PersonalMediaCatalogService catalog, string path)
    {
        var normalized = Path.GetFullPath(path);
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var page = await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 40);
            if (page.Items.Any(item => string.Equals(item.Asset.LocalPath, normalized, StringComparison.OrdinalIgnoreCase))) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("El catálogo no recuperó el archivo del watcher dentro del tiempo previsto.");
    }
}
