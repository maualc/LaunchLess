using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task RunMediaChecksAsync()
    {
        await CheckXboxStoreMediaAsync();
        var steamContext = new MediaQueryContext("library-test", 1, 5, "Steam", "570", 0);
        var noScreenshots = SteamStoreScreenshotProvider.ParseCandidates(
            System.Text.Encoding.UTF8.GetBytes("{\"570\":{\"success\":true,\"data\":{\"screenshots\":[],\"artworks\":[{\"id\":99}]}}}"), steamContext);
        var oneScreenshot = SteamStoreScreenshotProvider.ParseCandidates(
            System.Text.Encoding.UTF8.GetBytes("{\"570\":{\"success\":true,\"data\":{\"screenshots\":[{\"id\":11,\"path_full\":\"https://shared.akamai.steamstatic.com/store/one.jpg\"}]}}}"), steamContext);
        var sixCandidatesJson = string.Join(",", Enumerable.Range(1, 8).Select(index =>
            $"{{\"id\":{index},\"path_full\":\"https://shared.akamai.steamstatic.com/store/{index}.jpg\"}}"));
        var sixScreenshots = SteamStoreScreenshotProvider.ParseCandidates(
            System.Text.Encoding.UTF8.GetBytes($"{{\"570\":{{\"success\":true,\"data\":{{\"screenshots\":[{sixCandidatesJson}]}}}}}}"), steamContext);
        Check(noScreenshots.Count == 0 && oneScreenshot.Count == 1 && sixScreenshots.Count == 6
            && sixScreenshots[0].ProviderMediaId == "1" && sixScreenshots[5].ProviderMediaId == "6"
            && noScreenshots.All(candidate => candidate.Kind == GameMediaKind.PromotionalScreenshot),
            "Steam interpreta cero, una y hasta seis capturas promocionales sin confundir otros recursos");
        var cdnScreenshots = SteamStoreScreenshotProvider.ParseCandidates(
            System.Text.Encoding.UTF8.GetBytes("{\"570\":{\"success\":true,\"data\":{\"screenshots\":[{\"id\":1,\"path_full\":\"https://shared.cloudflare.steamstatic.com/store/cf.jpg\"},{\"id\":2,\"path_full\":\"https://shared.steamstatic.com/store/bare.jpg\"}]}}}"), steamContext);
        Check(cdnScreenshots.Count == 2,
            "Steam acepta capturas alojadas en Cloudflare y en los hosts base de steamstatic.com");
        var romanFallbacks = SteamStoreAppSearchService.BuildFallbackCandidates("Assassin's Creed II Deluxe Edition");
        Check(romanFallbacks.Contains("assassin s creed ii") && romanFallbacks.Contains("assassin s creed 2"),
            "La búsqueda de Steam genera candidatos sin sufijo de edición y con numeral arábigo equivalente");
        const string trailerHash = "0123456789abcdef0123456789abcdef01234567";
        var trailerManifest = $"https://video.akamai.steamstatic.com/store_trailers/570/11/{trailerHash}/1720000000/dash_h264.mpd?t=1682715616";
        var wrongTrailerHost = trailerManifest.Replace("video.akamai.steamstatic.com", "evil.test", StringComparison.Ordinal);
        var wrongTrailerApp = trailerManifest.Replace("/store_trailers/570/", "/store_trailers/571/", StringComparison.Ordinal);
        var trailerPayload = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["570"] = new { success = true, data = new { movies = new object[]
            {
                new { id = 21, name = "Trailer one", dash_h264 = trailerManifest, hls_h264 = "https://evil.test/trailer.m3u8" },
                new { id = 22, name = "Wrong host", dash_h264 = wrongTrailerHost },
                new { id = 23, name = "Wrong app", dash_h264 = wrongTrailerApp }
            } } }
        }));
        var trailerCandidates = SteamStoreTrailerProvider.ParseCandidates(trailerPayload, steamContext);
        var trailerPlaylist = VideoPlaybackMediaResolver.CreateTrailerPlaylist(trailerCandidates, out var trailerError);
        Check(trailerCandidates.Count == 1 && trailerCandidates[0].ProviderMediaId == "21"
            && trailerCandidates[0].DisplayName == "Trailer one"
            && trailerPlaylist.Count == 1 && trailerPlaylist[0].LocalPath is null
            && trailerPlaylist[0].StreamUri?.AbsoluteUri == trailerManifest
            && trailerPlaylist[0].FallbackUri?.Host == "store.steampowered.com" && trailerError.Length == 0,
            "Steam solo acepta el manifiesto DASH H.264 del AppID confirmado y crea una sesión remota efímera");
        Check(!SteamStoreTrailerProvider.IsApprovedManifestUri(new Uri(wrongTrailerHost), "570")
            && !SteamStoreTrailerProvider.IsApprovedManifestUri(new Uri(wrongTrailerApp), "570"),
            "La lista de trailers rechaza otro host o AppID antes de reproducirlo");
        var emptyNavigation = new MediaGalleryNavigation(0);
        var singleNavigation = new MediaGalleryNavigation(1);
        var sixNavigation = new MediaGalleryNavigation(6);
        for (var index = 0; index < 5; index++) Check(sixNavigation.MoveNext(), "La galería avanza dentro de sus límites");
        Check(!emptyNavigation.MovePrevious() && !emptyNavigation.MoveNext()
            && !singleNavigation.MovePrevious() && !singleNavigation.MoveNext()
            && !sixNavigation.MoveNext() && sixNavigation.MovePrevious() && sixNavigation.Index == 4,
            "El visor respeta los límites con cero, una y seis capturas");
        using (var selectionGate = new MediaGallerySelectionGate())
        {
            var firstA = selectionGate.Begin(1);
            var selectionB = selectionGate.Begin(2);
            var secondA = selectionGate.Begin(1);
            Check(firstA.IsCancellationRequested && selectionB.IsCancellationRequested
                && selectionGate.IsCurrent(1, secondA) && !selectionGate.IsCurrent(2, secondA),
                "El cambio rápido A→B→A cancela los resultados viejos y conserva la última selección");
            selectionGate.Complete(secondA);
        }

        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string> {
            ["media.policy.images.networkMode"] = "off", ["media.policy.images.streaming"] = "false",
            ["media.policy.images.persistent"] = "false" });
        var policy = new MediaPolicyService(library.Store);
        var migratedImages = (await policy.LoadAsync()).Images;
        Check(migratedImages.NetworkMode == MediaNetworkMode.OnSelection && migratedImages.AllowPersistentDownloads,
            "La configuración anterior activa la descarga de imágenes al seleccionar un juego");
        await policy.SetCategoryAsync(MediaContentCategory.Images, MediaContentPolicy.Disabled);
        Check((await policy.ReloadAsync()).Images == MediaContentPolicy.Disabled,
            "Después de la migración se respeta la opción elegida por el usuario");
        await using (var independentJobs = new MediaWorkQueue(policy))
        {
            var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishStreaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stream = await independentJobs.EnqueueAsync("Store trailer", GameMediaKind.Trailer,
                MediaNetworkOperation.Streaming, MediaRequestTrigger.Selection, MediaWorkClass.HeavyMedia, async (_, token) =>
                {
                    streaming.TrySetResult();
                    await finishStreaming.Task.WaitAsync(token);
                    return true;
                });
            await streaming.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var thumbnailJob = await independentJobs.EnqueueAsync("Gallery thumbnail", GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.LocalProcessing, MediaRequestTrigger.Selection, MediaWorkClass.HeavyMedia,
                (_, _) => Task.FromResult(true));
            Check(await thumbnailJob.Completion.WaitAsync(TimeSpan.FromSeconds(15)) && !stream.Completion.IsCompleted,
                "Trailer playback leaves gallery thumbnail processing available");
            finishStreaming.TrySetResult();
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        }
        var original = Path.Combine(library.Root, "personal.png");
        await WritePngAsync(original);
        await CheckManualSteamArtworkAsync();
        var storageRoot = Path.Combine(library.Root, "managed-media");
        var storage = new MediaFileStore(new MediaStorageOptions(storageRoot, 1024 * 1024, 1024 * 1024));
        var reference = await storage.ImportLocalAsync(original, GameMediaKind.PersonalScreenshot, MediaStorageKind.ExternalReference);
        var managed = await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        var repeated = await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        Check(reference.LocalPath == original && File.Exists(original), "La referencia personal conserva su archivo original");
        Check(managed.LocalPath == repeated.LocalPath && managed.ContentHash == repeated.ContentHash && File.Exists(managed.LocalPath),
            "Las copias gestionadas se publican por hash y reutilizan el archivo");
        var thumbnail = await storage.GetThumbnailAsync(reference, 32);
        using (var thumbnailStream = File.OpenRead(thumbnail))
        {
            var frame = BitmapDecoder.Create(thumbnailStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Check(frame.PixelWidth <= 32 && frame.PixelHeight <= 32 && File.Exists(original),
                "La miniatura se genera al tamaño solicitado sin modificar el original");
        }
        Check(await storage.GetThumbnailAsync(reference, 32) == thumbnail, "La miniatura se reutiliza por contenido y tamaño");
        await File.WriteAllTextAsync(thumbnail, "broken thumbnail");
        Check(await storage.GetThumbnailAsync(reference, 32) == thumbnail && new FileInfo(thumbnail).Length > 16,
            "Una miniatura dañada se regenera desde el original");
        var thumbnailGameRunning = 1;
        await using (var thumbnailJobs = new MediaWorkQueue(policy, () => Volatile.Read(ref thumbnailGameRunning) != 0))
        {
            var queuedStorage = new MediaFileStore(new MediaStorageOptions(storageRoot, 1024 * 1024, 1024 * 1024), thumbnailJobs);
            var thumbnailTask = queuedStorage.GetThumbnailAsync(reference, 48);
            await WaitUntilAsync(() => Task.FromResult(thumbnailJobs.GetJobs().FirstOrDefault()?.State == MediaJobState.Paused), TimeSpan.FromSeconds(10));
            Check(thumbnailJobs.GetJobs().Single().State == MediaJobState.Paused,
                "La generación de miniaturas se registra en la cola y espera durante una partida");
            Volatile.Write(ref thumbnailGameRunning, 0);
            thumbnailJobs.NotifyGameSessionChanged();
            Check(File.Exists(await thumbnailTask.WaitAsync(TimeSpan.FromSeconds(15)))
                && thumbnailJobs.GetJobs().Single().State == MediaJobState.Completed,
                "La cola reanuda la miniatura local cuando termina la sesión");
        }
        var newRoot = Path.Combine(library.Root, "new-media-folder"); Directory.CreateDirectory(newRoot);
        await MediaStorageSettings.SetRootAsync(library.Store, newRoot);
        var nextStorage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        var nextCopy = await nextStorage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        Check(nextCopy.LocalPath!.StartsWith(newRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(managed.LocalPath),
            "Cambiar de carpeta afecta a nuevas copias y conserva los archivos existentes");
        var limited = new MediaFileStore(new MediaStorageOptions(Path.Combine(library.Root, "limited-media"), 1024 * 1024, 1));
        try { await limited.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se ignoró la cuota"); }
        catch (IOException) { Check(true, "La cuota impide publicar archivos sin espacio permitido"); }
        Check(Directory.GetFiles(Path.Combine(library.Root, "limited-media", "Temporary")).Length == 0, "El fallo de cuota limpia el archivo temporal");
        var fullDiskRoot = Path.Combine(library.Root, "full-disk-media");
        var fullDisk = new MediaFileStore(new MediaStorageOptions(fullDiskRoot, 1024 * 1024, 1024 * 1024),
            path => new FailingWriteStream(File.Create(path)));
        try { await fullDisk.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se ignoró el fallo de escritura"); }
        catch (IOException) { Check(true, "Un fallo de disco durante la copia no publica el archivo"); }
        Check(Directory.GetFiles(Path.Combine(fullDiskRoot, "Temporary")).Length == 0
            && Directory.GetFiles(Path.Combine(fullDiskRoot, "Originals")).Length == 0,
            "El fallo de disco retira el temporal y no altera el original personal");
        using (var cancelCopy = new CancellationTokenSource())
        {
            var cancelledRoot = Path.Combine(library.Root, "cancel-copy-media");
            var cancelledStore = new MediaFileStore(new MediaStorageOptions(cancelledRoot, 1024 * 1024, 1024 * 1024),
                path => new CancelOnWriteStream(File.Create(path), cancelCopy));
            try { await cancelledStore.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed, cancelCopy.Token); throw new Exception("Se ignoró la cancelación de copia"); }
            catch (OperationCanceledException) { Check(true, "La cancelación interrumpe una copia en curso"); }
            Check(Directory.GetFiles(Path.Combine(cancelledRoot, "Temporary")).Length == 0 && File.Exists(original),
                "Cancelar una copia limpia el temporal y conserva el original");
        }
        var brokenImage = Path.Combine(library.Root, "broken.png"); await File.WriteAllTextAsync(brokenImage, "not an image");
        try { await storage.ImportLocalAsync(brokenImage, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se aceptó un archivo corrupto"); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or System.IO.FileFormatException)
        { Check(true, "La importación rechaza imágenes corruptas"); }
        var truncatedImage = Path.Combine(library.Root, "truncated.png");
        var imageBytes = await File.ReadAllBytesAsync(original);
        await File.WriteAllBytesAsync(truncatedImage, imageBytes[..(imageBytes.Length / 2)]);
        try { await storage.ImportLocalAsync(truncatedImage, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se aceptó un PNG truncado"); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or System.IO.FileFormatException)
        { Check(true, "La importación rechaza un PNG truncado"); }
        var video = Path.Combine(library.Root, "clip.mp4");
        await File.WriteAllBytesAsync(video, [0,0,0,16,102,116,121,112,105,115,111,109,0,0,0,0, 0,0,0,9,109,111,111,118,1, 0,0,0,9,109,100,97,116,1]);
        var clip = await storage.ImportLocalAsync(video, GameMediaKind.PersonalClip, MediaStorageKind.Managed);
        Check(clip.MimeType == "video/mp4" && File.Exists(clip.LocalPath), "La importación reconoce la estructura básica de un vídeo MP4");
        var truncatedVideo = Path.Combine(library.Root, "truncated.mp4");
        await File.WriteAllBytesAsync(truncatedVideo, [0,0,0,16,102,116,121,112,105,115,111,109]);
        try { await storage.ImportLocalAsync(truncatedVideo, GameMediaKind.PersonalClip, MediaStorageKind.Managed); throw new Exception("Se aceptó un vídeo truncado"); }
        catch (InvalidDataException) { Check(true, "La importación rechaza un contenedor MP4 truncado"); }
        var webm = Path.Combine(library.Root, "clip.webm");
        await File.WriteAllBytesAsync(webm, [0x1a,0x45,0xdf,0xa3,0x87,0x42,0x82,0x84,0x77,0x65,0x62,0x6d,0x18,0x53,0x80,0x67,0x81,0x00]);
        Check((await storage.ImportLocalAsync(webm, GameMediaKind.PersonalClip, MediaStorageKind.Managed)).MimeType == "video/webm",
            "La importación reconoce una cabecera y un segmento WebM acotados");
        var truncatedWebm = Path.Combine(library.Root, "truncated.webm");
        await File.WriteAllBytesAsync(truncatedWebm, [0x1a,0x45,0xdf,0xa3,0x87,0x42,0x82,0x84,0x77,0x65,0x62,0x6d,0x18,0x53,0x80,0x67,0x82,0x00]);
        try { await storage.ImportLocalAsync(truncatedWebm, GameMediaKind.PersonalClip, MediaStorageKind.Managed); throw new Exception("Se aceptó un WebM truncado"); }
        catch (InvalidDataException) { Check(true, "La importación rechaza un segmento WebM truncado"); }
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed, cancelled.Token); throw new Exception("Se ignoró la cancelación"); }
            catch (OperationCanceledException) { Check(true, "La importación admite cancelación"); }
        }
        var candidate = new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Fixture", "product", "image", new Uri("https://cdn.test/image.png"), 0);
        var networkRequests = 0;
        await policy.SetCategoryAsync(MediaContentCategory.Images, MediaContentPolicy.Disabled);
        using (var blocked = new MediaDownloadService(storage, policy, "Fixture", ["cdn.test"], uri => uri.AbsolutePath == "/image.png",
            new FakeHandler((_, _) => { networkRequests++; return new HttpResponseMessage(HttpStatusCode.OK); })))
        {
            try { await blocked.PrepareAsync(candidate, CancellationToken.None); throw new Exception("Se ignoró la política de red desactivada"); }
            catch (MediaPolicyDeniedException) { Check(networkRequests == 0, "La política desactivada bloquea la red antes de abrir una transferencia"); }
        }
        var imagePolicy = new MediaContentPolicy(MediaNetworkMode.Manual, false, true);
        await policy.SetCategoryAsync(MediaContentCategory.Images, imagePolicy);
        try { await policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.Streaming, MediaRequestTrigger.Manual); }
        catch (MediaPolicyDeniedException) { Check(true, "El permiso de streaming se mantiene separado de la descarga local"); }
        try { await policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection); }
        catch (MediaPolicyDeniedException) { Check(true, "El modo manual no autoriza consultas automáticas al seleccionar un juego"); }
        await policy.SetCategoryAsync(MediaContentCategory.Trailers, new MediaContentPolicy(MediaNetworkMode.Manual, false, true));
        var gameRunning = 0;
        await using (var jobs = new MediaWorkQueue(policy, () => Volatile.Read(ref gameRunning) != 0))
        {
            var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseImages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activeImages = 0; var maximumImages = 0;
            async Task<int> BlockImage(IProgress<MediaWorkProgress> progress, CancellationToken token)
            {
                var active = Interlocked.Increment(ref activeImages);
                while (true)
                {
                    var observed = Volatile.Read(ref maximumImages);
                    if (observed >= active || Interlocked.CompareExchange(ref maximumImages, active, observed) == observed) break;
                }
                if (active == 2) twoStarted.TrySetResult();
                progress.Report(new MediaWorkProgress(50, 100, "Descargando"));
                try { await releaseImages.Task.WaitAsync(token); return 1; }
                finally { Interlocked.Decrement(ref activeImages); }
            }
            var firstJob = await jobs.EnqueueAsync("Imagen 1", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, BlockImage);
            var secondJob = await jobs.EnqueueAsync("Imagen 2", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, BlockImage);
            var queuedJob = await jobs.EnqueueAsync("Imagen 3", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, BlockImage);
            await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await WaitUntilAsync(() => Task.FromResult(jobs.GetJobs().Single(job => job.Id == firstJob.Id).BytesCompleted == 50), TimeSpan.FromSeconds(10));
            var progressItem = jobs.GetJobs().Single(job => job.Id == firstJob.Id);
            Check(maximumImages == 2 && progressItem.BytesCompleted == 50 && progressItem.TotalBytes == 100,
                "La cola informa progreso y limita las transferencias de imágenes a dos");
            Check(await jobs.CancelAsync(queuedJob.Id), "La cola permite cancelar una tarea pendiente");
            try { await queuedJob.Completion; throw new Exception("La tarea cancelada terminó con éxito"); }
            catch (OperationCanceledException) { Check(jobs.GetJobs().Single(job => job.Id == queuedJob.Id).State == MediaJobState.Cancelled,
                "La cancelación retira una tarea pendiente sin iniciarla"); }
            releaseImages.TrySetResult();
            await Task.WhenAll(firstJob.Completion, secondJob.Completion);

            var providerActive = 0; var maximumProvider = 0;
            var providersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProviders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> BlockProvider(IProgress<MediaWorkProgress> progress, CancellationToken token)
            {
                var active = Interlocked.Increment(ref providerActive);
                while (true)
                {
                    var observed = Volatile.Read(ref maximumProvider);
                    if (observed >= active || Interlocked.CompareExchange(ref maximumProvider, active, observed) == observed) break;
                }
                if (active == 2) providersStarted.TrySetResult();
                try { await releaseProviders.Task.WaitAsync(token); return true; }
                finally { Interlocked.Decrement(ref providerActive); }
            }
            var providerJobs = new[]
            {
                await jobs.EnqueueAsync("Catálogo 1", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery,
                    MediaRequestTrigger.Manual, MediaWorkClass.ProviderQuery, BlockProvider),
                await jobs.EnqueueAsync("Catálogo 2", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery,
                    MediaRequestTrigger.Manual, MediaWorkClass.ProviderQuery, BlockProvider),
                await jobs.EnqueueAsync("Catálogo 3", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery,
                    MediaRequestTrigger.Manual, MediaWorkClass.ProviderQuery, BlockProvider)
            };
            await providersStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(maximumProvider == 2 && providerActive == 2,
                "Las consultas de proveedores tienen una concurrencia máxima de dos trabajos");
            releaseProviders.TrySetResult();
            await Task.WhenAll(providerJobs.Select(job => job.Completion));

            var heavyActive = 0; var maximumHeavy = 0;
            var heavyStartedOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHeavy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> BlockHeavy(IProgress<MediaWorkProgress> progress, CancellationToken token)
            {
                var active = Interlocked.Increment(ref heavyActive);
                while (true)
                {
                    var observed = Volatile.Read(ref maximumHeavy);
                    if (observed >= active || Interlocked.CompareExchange(ref maximumHeavy, active, observed) == observed) break;
                }
                heavyStartedOnce.TrySetResult();
                try { await releaseHeavy.Task.WaitAsync(token); return true; }
                finally { Interlocked.Decrement(ref heavyActive); }
            }
            var heavyJobs = new[]
            {
                await jobs.EnqueueAsync("Trabajo pesado 1", GameMediaKind.Trailer, MediaNetworkOperation.LocalProcessing,
                    MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, BlockHeavy),
                await jobs.EnqueueAsync("Trabajo pesado 2", GameMediaKind.Trailer, MediaNetworkOperation.LocalProcessing,
                    MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, BlockHeavy)
            };
            await heavyStartedOnce.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Check(maximumHeavy == 1 && heavyActive == 1,
                "El procesamiento pesado se limita a una tarea simultánea");
            releaseHeavy.TrySetResult();
            await Task.WhenAll(heavyJobs.Select(job => job.Completion));

            var attempts = 0;
            var retryJob = await jobs.EnqueueAsync("Reintento", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, (_, _) =>
                {
                    if (Interlocked.Increment(ref attempts) == 1) throw new MediaTransientException("Synthetic transient failure");
                    return Task.FromResult("ok");
                });
            try { await retryJob.Completion; throw new Exception("El trabajo transitorio se completó inesperadamente"); }
            catch (MediaTransientException) { Check(jobs.GetJobs().Single(job => job.Id == retryJob.Id).CanRetry,
                "Los errores transitorios ofrecen reintento limitado"); }
            Check(await jobs.RetryAsync(retryJob.Id) && await jobs.WaitForCurrentAttemptAsync<string>(retryJob.Id).WaitAsync(TimeSpan.FromSeconds(5)) == "ok"
                && attempts == 2, "El reintento vuelve a ejecutar el trabajo con espera acotada");

            var trailerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var trailerJob = await jobs.EnqueueAsync("Tráiler", GameMediaKind.Trailer, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, async (_, token) =>
                {
                    trailerStarted.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return true;
                });
            await trailerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var localProcessingStarted = 0;
            var localProcessingJob = await jobs.EnqueueAsync("Miniatura tras desactivar red", GameMediaKind.Trailer,
                MediaNetworkOperation.LocalProcessing, MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, (_, _) =>
                { Interlocked.Increment(ref localProcessingStarted); return Task.FromResult(true); });
            await policy.SetCategoryAsync(MediaContentCategory.Trailers, MediaContentPolicy.Disabled, jobs);
            try { await trailerJob.Completion; throw new Exception("El trabajo siguió tras desactivar los tráileres"); }
            catch (OperationCanceledException) { Check(jobs.GetJobs().Single(job => job.Id == trailerJob.Id).State == MediaJobState.Cancelled,
                "Desactivar una categoría cierra admisión y cancela su trabajo en curso"); }
            Check(await localProcessingJob.Completion.WaitAsync(TimeSpan.FromSeconds(5)) && localProcessingStarted == 1,
                "Desactivar el acceso de red no cancela el procesamiento local pendiente de esa categoría");
            var networkStarted = 0;
            try
            {
                await jobs.EnqueueAsync("No permitido", GameMediaKind.Trailer, MediaNetworkOperation.PersistentDownload,
                    MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, (_, _) =>
                    { Interlocked.Increment(ref networkStarted); return Task.FromResult(true); });
                throw new Exception("Se admitió una tarea con la categoría desactivada");
            }
            catch (MediaPolicyDeniedException) { Check(networkStarted == 0, "La cola no admite red después de desactivar la categoría"); }

            Volatile.Write(ref gameRunning, 1);
            var heavyStarted = 0;
            var heavyJob = await jobs.EnqueueAsync("Miniatura", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.LocalProcessing,
                MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, (_, _) =>
                { Interlocked.Increment(ref heavyStarted); return Task.FromResult(true); });
            await WaitUntilAsync(() => Task.FromResult(jobs.GetJobs().Single(job => job.Id == heavyJob.Id).State == MediaJobState.Paused), TimeSpan.FromSeconds(10));
            Check(jobs.GetJobs().Single(job => job.Id == heavyJob.Id).State == MediaJobState.Paused && heavyStarted == 0,
                "Los trabajos pesados nuevos esperan mientras hay una sesión de juego registrada");
            Volatile.Write(ref gameRunning, 0);
            jobs.NotifyGameSessionChanged();
            Check(await jobs.WaitForCurrentAttemptAsync<bool>(heavyJob.Id).WaitAsync(TimeSpan.FromSeconds(15)) && heavyStarted == 1,
                "Los trabajos pesados continúan al terminar la sesión");

            var activeHeavyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activeHeavyAttempts = 0;
            var activeHeavyJob = await jobs.EnqueueAsync("Trabajo pesado activo", GameMediaKind.Trailer, MediaNetworkOperation.LocalProcessing,
                MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia, async (_, token) =>
                {
                    if (Interlocked.Increment(ref activeHeavyAttempts) == 1)
                    {
                        activeHeavyStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    return true;
                });
            await activeHeavyStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Volatile.Write(ref gameRunning, 1);
            jobs.NotifyGameSessionChanged();
            await WaitUntilAsync(() => Task.FromResult(jobs.GetJobs().Single(job => job.Id == activeHeavyJob.Id).State == MediaJobState.Paused), TimeSpan.FromSeconds(10));
            Check(jobs.GetJobs().Single(job => job.Id == activeHeavyJob.Id).State == MediaJobState.Paused
                && activeHeavyAttempts == 1,
                "Una sesión nueva pausa y detiene el trabajo pesado cancelable que ya estaba activo");
            Volatile.Write(ref gameRunning, 0);
            jobs.NotifyGameSessionChanged();
            Check(await activeHeavyJob.Completion.WaitAsync(TimeSpan.FromSeconds(15)) && activeHeavyAttempts == 2,
                "Un trabajo pesado pausado reanuda la operación al finalizar la sesión");
        }
        var shutdownStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var shutdownJobs = new MediaWorkQueue(policy))
        {
            var shutdownJob = await shutdownJobs.EnqueueAsync("Descarga cancelable al cerrar", GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.PersistentDownload, MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, async (_, token) =>
                {
                    shutdownStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return true;
                });
            await shutdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await shutdownJobs.DisposeAsync();
            try { await shutdownJob.Completion; throw new Exception("La cola dejó una transferencia activa al cerrarse"); }
            catch (OperationCanceledException)
            {
                Check(shutdownJobs.GetJobs().Single(job => job.Id == shutdownJob.Id).State == MediaJobState.Cancelled,
                    "El cierre espera a que termine la cancelación de los trabajos activos");
            }
            try
            {
                await shutdownJobs.EnqueueAsync("Tras cerrar", GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                    MediaRequestTrigger.Manual, MediaWorkClass.ImageTransfer, (_, _) => Task.FromResult(true));
                throw new Exception("La cola admitió un trabajo tras cerrarse");
            }
            catch (ObjectDisposedException) { Check(true, "La cola cerrada rechaza nuevas tareas"); }
        }
        await using (var downloadJobs = new MediaWorkQueue(policy))
        using (var download = new MediaDownloadService(storage, policy, "Fixture", ["cdn.test"], uri => uri.AbsolutePath == "/image.png", new FakeHandler((request, _) =>
        {
            Check(request.Headers.Authorization is null, "La descarga no envía credenciales de tiendas");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(original)) };
        }), downloadJobs))
        {
            var downloaded = await download.PrepareAsync(candidate, CancellationToken.None);
            var downloadJob = downloadJobs.GetJobs().Single();
            Check(downloaded.LocalPath == managed.LocalPath && downloaded.SourceUri is null
                && downloadJob.Operation == MediaNetworkOperation.PersistentDownload && downloadJob.State == MediaJobState.Completed
                && downloadJob.BytesCompleted == new FileInfo(original).Length,
                "La transferencia se registra con progreso, respeta la política y reutiliza el contenido sin guardar la URL temporal");
        }
        using (var redirect = new MediaDownloadService(storage, policy, "Fixture", ["cdn.test"], uri => uri.AbsolutePath == "/image.png", new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://outside.test/image.png") } })))
        {
            try { await redirect.PrepareAsync(candidate, CancellationToken.None); throw new Exception("Se aceptó una redirección externa"); }
            catch (InvalidDataException) { Check(true, "La descarga rechaza redirecciones fuera de la lista autorizada"); }
        }
        using (var redirect = new MediaDownloadService(storage, policy, "Fixture", ["cdn.test"], uri => uri.AbsolutePath == "/image.png", new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://cdn.test/private") } })))
        {
            try { await redirect.PrepareAsync(candidate, CancellationToken.None); throw new Exception("Se aceptó una ruta no autorizada"); }
            catch (InvalidDataException) { Check(true, "La descarga aplica la política del proveedor también a las redirecciones del mismo servidor"); }
        }
        using (var cancelTransfer = new CancellationTokenSource())
        using (var download = new MediaDownloadService(storage, policy, "Fixture", ["cdn.test"], uri => uri.AbsolutePath == "/image.png", new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancelOnReadStream(cancelTransfer)) })))
        {
            try { await download.PrepareAsync(candidate, cancelTransfer.Token); throw new Exception("Se ignoró la cancelación durante la descarga"); }
            catch (OperationCanceledException) { Check(true, "La cancelación interrumpe una transferencia en curso"); }
        }
        Check(Directory.GetFiles(Path.Combine(storageRoot, "Temporary")).Length == 0, "La transferencia cancelada limpia sus archivos temporales");
        var session = TestSession(); var vault = new EpicSessionStore(library.Store); await vault.SaveAsync(session);
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Shared','Windows','steam://rungameid/1','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(1,'Steam','1','steam://rungameid/1',300);");
        await library.Store.SetMediaSourceAsync(1, "Steam", "1");
        var sourceContext = await library.Store.CaptureMediaQueryAsync(1, 1, "Steam");
        await library.Store.SaveMediaAsync(sourceContext, managed,
            new MediaCandidate(managed.Kind, "Steam", "1", "cover-1", null, 0), true);
        var offlineProviderRequests = 0;
        using var offlineSteamHttp = new HttpClient(new FakeHandler((_, _) =>
        { offlineProviderRequests++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }));
        using var offlineIgdbHttp = new HttpClient(new FakeHandler((_, _) =>
        { offlineProviderRequests++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }));
        await using var galleryJobs = new MediaWorkQueue(policy);
        using var gallery = new MediaGalleryService(library.Store, policy, galleryJobs,
            new SteamStoreScreenshotProvider(offlineSteamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), offlineIgdbHttp));
        var offlineGallery = await gallery.GetCachedAsync(1);
        Check(offlineGallery.Entries.Any(entry => entry.Link.ProviderMediaId == "cover-1" && entry.Asset.Availability == MediaAvailability.LocalReady)
            && offlineProviderRequests == 0,
            "La galería presenta capturas almacenadas sin red ni consultas a proveedores");

        using (var failedLibrary = new TemporaryLibrary())
        {
            await failedLibrary.Store.InitializeAsync();
            await failedLibrary.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'No media','Windows','steam://rungameid/2','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(1,'Steam','2','steam://rungameid/2',0);");
            var failedPolicy = new MediaPolicyService(failedLibrary.Store);
            await failedPolicy.SetCategoryAsync(MediaContentCategory.Images, new MediaContentPolicy(MediaNetworkMode.OnSelection, false, true));
            await using var failedJobs = new MediaWorkQueue(failedPolicy);
            var failedRequests = 0;
            using var failedSteamHttp = new HttpClient(new FakeHandler((_, _) =>
            { failedRequests++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }));
            using var failedIgdbHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            using var failedGallery = new MediaGalleryService(failedLibrary.Store, failedPolicy, failedJobs,
                new SteamStoreScreenshotProvider(failedSteamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(failedLibrary.Store), failedIgdbHttp));
            var noMediaGame = (await failedLibrary.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single();
            await failedPolicy.SetCategoryAsync(MediaContentCategory.Images, new MediaContentPolicy(MediaNetworkMode.Off, false, true));
            var restrictedResult = await failedGallery.LoadAsync(noMediaGame, noMediaGame.Copies.Single(), MediaRequestTrigger.Selection);
            Check(restrictedResult.State == MediaGalleryLoadState.NetworkRestricted && failedRequests == 0,
                "La galería representa la restricción de red sin enviarla como error ni abrir una consulta");
            await failedPolicy.SetCategoryAsync(MediaContentCategory.Images, new MediaContentPolicy(MediaNetworkMode.OnSelection, false, true));
            var failedResult = await failedGallery.LoadAsync(noMediaGame, noMediaGame.Copies.Single(), MediaRequestTrigger.Selection);
            Check(failedResult.State == MediaGalleryLoadState.RecoverableError && failedRequests > 0,
                "Un error del proveedor produce un estado recuperable y no imágenes ajenas");
        }
        var old = DateTime.UtcNow.AddDays(-31);
        File.SetLastWriteTimeUtc(managed.LocalPath!, old);
        File.SetLastWriteTimeUtc(original, old);
        var orphan = Path.Combine(storageRoot, "Originals", new string('a', 64) + ".png");
        File.Copy(original, orphan); File.SetLastWriteTimeUtc(orphan, old);
        File.SetLastWriteTimeUtc(thumbnail, old);
        var abandoned = Path.Combine(storageRoot, "Temporary", new string('b', 32) + ".part");
        await File.WriteAllTextAsync(abandoned, "temporary"); File.SetLastWriteTimeUtc(abandoned, old);
        await library.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,CreatedAtUtc,Availability) VALUES('orphan','PromotionalScreenshot','Managed','$path','2026-01-01T00:00:00Z','LocalReady');".Replace("$path", orphan.Replace("'", "''", StringComparison.Ordinal), StringComparison.Ordinal));
        Check(await storage.CollectUnreferencedAsync(library.Store) == 3 && !File.Exists(orphan) && !File.Exists(thumbnail) && !File.Exists(abandoned)
            && File.Exists(managed.LocalPath) && File.Exists(original), "La limpieza conserva medios vinculados y originales personales");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='orphan' AND LocalPath IS NULL AND Availability='Unavailable';") == 1,
            "La limpieza reconcilia el estado del activo sin enlaces");
        var unavailablePath = Path.Combine(library.Root, "missing-media.png");
        await library.SqlAsync("INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,ContentHash,CreatedAtUtc,Availability) VALUES('missing-test','PromotionalScreenshot','Managed','$path','missing-hash','2026-01-01T00:00:00Z','LocalReady'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision) VALUES(1,1,'missing-test','Steam','1','missing',1,0,1);".Replace("$path", unavailablePath.Replace("'", "''", StringComparison.Ordinal), StringComparison.Ordinal));
        var relocationSnapshot = await library.Store.GetManagedMediaForRelocationAsync(CancellationToken.None);
        try
        {
            await library.Store.CommitMediaRelocationAsync(relocationSnapshot.Identity, newRoot,
                [new MediaLocationUpdate(managed.Id, managed.LocalPath!, managed.ContentHash!, nextCopy.LocalPath!),
                 new MediaLocationUpdate("unknown", managed.LocalPath!, "wrong-hash", nextCopy.LocalPath!)], CancellationToken.None);
            throw new Exception("Se aceptó una referencia multimedia obsoleta");
        }
        catch (InvalidOperationException)
        {
            Check((await library.Store.GetGameMediaPageAsync(1, 0, 10)).Single(item => item.Asset.Id == managed.Id).Asset.LocalPath == managed.LocalPath,
                "Una copia obsoleta revierte todas las referencias de la biblioteca");
        }
        using (var cancelledRelocation = new CancellationTokenSource())
        {
            cancelledRelocation.Cancel();
            try { await new MediaRelocationService(library.Store).CopyExistingAsync(cancelledRelocation.Token); throw new Exception("Se ignoró la cancelación"); }
            catch (OperationCanceledException) { Check(true, "La copia de medios puede cancelarse antes de cambiar referencias"); }
        }
        var relocation = await new MediaRelocationService(library.Store).CopyExistingAsync();
        var relocated = await library.Store.GetGameMediaPageAsync(1, 0, 10);
        Check(relocation.Copied == 1 && relocation.Unavailable == 1 && relocation.PreviousFolders.Contains(Path.Combine(storageRoot, "Originals"))
            && relocated.Single(item => item.Asset.Id == managed.Id).Asset.LocalPath == nextCopy.LocalPath
            && File.Exists(managed.LocalPath) && File.Exists(nextCopy.LocalPath),
            "La copia explícita actualiza referencias y conserva los archivos anteriores para recuperación");
        Check(relocated.Single(item => item.Asset.Id == "missing-test").Asset.Availability == MediaAvailability.Missing,
            "La consulta indica un archivo local que ya no está disponible");

        await MediaStorageSettings.SetRootAsync(library.Store, storageRoot);
        var imageVariant = Path.Combine(library.Root, "removable.png");
        var variantBytes = await File.ReadAllBytesAsync(original);
        await File.WriteAllBytesAsync(imageVariant, [.. variantBytes, 17, 23]);
        var removableAsset = await storage.ImportLocalAsync(imageVariant, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        var removableThumbnail = await storage.GetThumbnailAsync(removableAsset, 32);
        await library.Store.SaveMediaAsync(sourceContext, removableAsset,
            new MediaCandidate(removableAsset.Kind, "Steam", "1", "removable-shot", null, 2), false);
        var manualImage = Path.Combine(library.Root, "manual-managed.png");
        await File.WriteAllBytesAsync(manualImage, [.. variantBytes, 41, 53]);
        var manualAsset = await storage.ImportLocalAsync(manualImage, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        var manualSqlPath = manualAsset.LocalPath!.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,ContentHash,MimeType,SizeBytes,CreatedAtUtc,Availability) VALUES('{manualAsset.Id}','PromotionalScreenshot','Managed','{manualSqlPath}','{manualAsset.ContentHash}','{manualAsset.MimeType}',{manualAsset.SizeBytes},'2026-01-01T00:00:00Z','LocalReady'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,SortOrder,IsPinned,AssociationRevision) VALUES(1,NULL,'{manualAsset.Id}','Manual','',3,0,1);");
        var externalPath = original.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,CreatedAtUtc,Availability) VALUES('external-promo','PromotionalScreenshot','ExternalReference','{externalPath}','2026-01-01T00:00:00Z','LocalReady'); INSERT INTO GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,SortOrder,IsPinned,AssociationRevision) VALUES(1,NULL,'external-promo','Manual','',4,0,1);");
        var inventory = new MediaStorageInventoryService(library.Store);
        var cacheFixture = CreateTrailerCacheFixture(library.Root);
        var cacheHash = Path.GetFileNameWithoutExtension(cacheFixture);
        var trailerOriginals = Path.Combine(storageRoot, "Originals"); Directory.CreateDirectory(trailerOriginals);
        var managedTrailerPath = Path.Combine(trailerOriginals, cacheHash + ".lltrailer");
        File.Copy(cacheFixture, managedTrailerPath);
        var managedTrailer = new MediaAsset("managed-trailer-cache", GameMediaKind.Trailer, MediaStorageKind.Managed,
            managedTrailerPath, null, cacheHash, SteamDashTrailerCacheService.PackageMimeType,
            new FileInfo(managedTrailerPath).Length, 640, 360, 3000, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
        await library.Store.SaveMediaAsync(sourceContext, managedTrailer,
            new MediaCandidate(GameMediaKind.Trailer, "Steam", "1", "21", null, 0), false);
        var usage = await inventory.GetUsageAsync();
        Check(usage.Roots.Any(root => root.RootPath == storageRoot) && usage.AllKnownRootsUsedBytes > 0
            && usage.ActiveRoot == storageRoot
            && usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.PromotionalScreenshot)) > 0
            && usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.Trailer)) == managedTrailer.SizeBytes,
            "El inventario incluye carpetas multimedia conocidas, capturas y paquetes offline de trailers");
        var cleanupPreview = await inventory.PreviewCleanupAsync(GameMediaKind.PromotionalScreenshot);
        Check(cleanupPreview.AssetCount == 1 && cleanupPreview.ProtectedAssetsKept == 2 && cleanupPreview.BytesToFree > 0,
            "La vista previa estima imágenes eliminables y cuenta las fijadas o manuales que conserva");
        var cleanup = await inventory.ClearCachedContentAsync(GameMediaKind.PromotionalScreenshot);
        Check(cleanup.AssetsCleared == 1 && cleanup.FilesDeleted >= 2 && !File.Exists(removableAsset.LocalPath)
            && !File.Exists(removableThumbnail) && File.Exists(manualAsset.LocalPath) && File.Exists(nextCopy.LocalPath)
            && File.Exists(original), "La limpieza por tipo elimina solo medios gestionados no protegidos y conserva originales y elementos manuales");
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM MediaAssets WHERE Id='{manualAsset.Id}' AND LocalPath IS NOT NULL;") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM MediaAssets WHERE Id='external-promo' AND LocalPath IS NOT NULL;") == 1,
            "La limpieza conserva las asociaciones manuales y las referencias externas");
        var trailerCleanupPreview = await inventory.PreviewCleanupAsync(GameMediaKind.Trailer);
        var trailerCleanup = await inventory.ClearCachedContentAsync(GameMediaKind.Trailer);
        Check(trailerCleanupPreview.AssetCount == 1 && trailerCleanupPreview.BytesToFree == managedTrailer.SizeBytes
            && trailerCleanup.AssetsCleared == 1 && trailerCleanup.FilesDeleted == 1 && !File.Exists(managedTrailerPath),
            "Los paquetes offline cuentan en la limpieza de caché y se eliminan como archivos gestionados por hash");
        var manuallyAddedGallery = await gallery.AddLocalFilesAsync(1, [original]);
        var pinnedLocalImage = manuallyAddedGallery.Entries.Where(entry => entry.Link.Provider == "Manual"
            && entry.Asset.StorageKind == MediaStorageKind.ExternalReference && entry.Asset.LocalPath == original)
            .MaxBy(entry => entry.Link.SortOrder)!;
        Check(pinnedLocalImage.Link.IsPinned && pinnedLocalImage.Asset.Availability == MediaAvailability.LocalReady
            && File.Exists(original), "La selección desde archivo fija la referencia local sin copiar ni borrar el original");
        var item = new EpicLibraryItem("ns","cat","app","PUBLIC",null);
        var owned = new EpicOwnedGame(item,"Shared",null);
        var snapshot = new EpicLibrarySnapshot(session.AccountId,[item],[owned],new([],true),0,0);
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        var imported = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        Check(imported.Count == 1 && imported.Single().Copies.Count == 2, "Las copias con el mismo título entre tiendas distintas se agrupan automáticamente");
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,new Dictionary<string,long>{{"app",900}},[]);
        var game = (await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.PlaytimeSeconds == 1200, "Suma contadores Steam y Epic");
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,new Dictionary<string,long>{{"app",900}},[]);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds == 1200, "Sincronización repetida no suma dos veces");
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,null,[]);
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.PlaytimeSeconds==1200 && game.Copies.Single(c=>c.Store=="Epic").PlaytimeState=="Stale", "Fallo de horas conserva contador conocido");
        await vault.SaveAsync(TestSession("account-two"));
        await library.Store.ApplyEpicSnapshotAsync(snapshot with { AccountId="account-two" });
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==300, "Cuenta nueva no hereda contador Epic ajeno");
        await library.Store.ApplyEpicEnrichmentAsync("account-two",new Dictionary<string,long>{{"app",100}},[]);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==400, "Contador de cuenta actual");
        await vault.SaveAsync(session); await library.Store.ApplyEpicSnapshotAsync(snapshot);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==1200, "Volver a cuenta anterior restaura sus horas");
        Check((await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single().LastPlayedLabel==LocalizationService.Translate("Última partida no disponible"), "Sin fecha no afirma que nunca se ha jugado");

        var png=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==");
        var requests=0;
        using var http=new HttpClient(new FakeHandler((request,_)=>
        {
            Check(request.Headers.Authorization is null,"Medios sin credenciales de cuenta"); requests++;
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(png)};
        }));
        using var cache=new EpicCatalogCache(Path.Combine(library.Root,"media"),http);
        var catalog=new EpicCatalogItem("Shared",["applications"],false,null,[new("DieselGameBoxTall","https://images.test/cover.png"),new("OfferImageWide","https://images.test/background.png")]);
        var media=await cache.GetMediaAsync(owned with { Catalog=catalog },CancellationToken.None);
        Check(media.CoverPath is not null && media.BackgroundPath is not null && File.Exists(media.CoverPath),"Medios validados y guardados");
        var before=requests; await cache.GetMediaAsync(owned with { Catalog=catalog },CancellationToken.None);
        Check(requests==before,"Caché evita descargas repetidas");
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,null,[media]);
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.ArtworkSource==media.CoverPath && game.HeroArtworkSource==media.BackgroundPath,"Biblioteca y cabecera usan medios Epic");
        await library.SqlAsync("UPDATE Games SET CoverPath='manual-cover.png' WHERE Id=1;");
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.ArtworkSource=="manual-cover.png" && game.HeroArtworkSource==media.BackgroundPath,"El fondo panorámico no se sustituye por cubierta manual");
        using var badHttp=new HttpClient(new FakeHandler((_,_)=>new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("<html>not an image</html>")}));
        using var badCache=new EpicCatalogCache(Path.Combine(library.Root,"bad-media"),badHttp);
        Check((await badCache.GetMediaAsync(owned with{Catalog=catalog},CancellationToken.None)).CoverPath is null,"Rechaza HTML como imagen");
        using var clockApi=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"accountId\":\"account-test\",\"artifactId\":\"app\",\"totalTime\":900}]"))));
        Check((await clockApi.GetPlaytimeAsync(session))["app"]==900,"Lee segundos por artefacto");
        using var negative=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"artifactId\":\"app\",\"totalTime\":-1}]"))));
        await RejectAsync(()=>negative.GetPlaytimeAsync(session),EpicFailure.Protocol);
        using var wrongAccount=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"accountId\":\"wrong\",\"artifactId\":\"app\",\"totalTime\":900}]"))));
        await RejectAsync(()=>wrongAccount.GetPlaytimeAsync(session),EpicFailure.Protocol);
        await RunPersonalMediaChecksAsync();
        await RunEpicStoreMediaChecksAsync();
    }

    private static async Task CheckXboxStoreMediaAsync()
    {
        const string productId = "9PGW18NPBZV5";
        const string packageFamily = "Microsoft.4297127D64EC6_8wekyb3d8bbwe";
        const string catalog = """
            {"Products":[
              {"ProductId":"9NXP44L49SHJ","LocalizedProperties":[{"Images":[{"ImagePurpose":"Poster","Uri":"//store-images.s-microsoft.com/image/wrong"}]}]},
              {"ProductId":"9PGW18NPBZV5","AlternateIds":[{"IdType":"XboxTitleId","Value":"1794566092"}],
               "Properties":{"PackageFamilyName":"Microsoft.4297127D64EC6_8wekyb3d8bbwe"},
               "LocalizedProperties":[{"CMSVideos":[
                 {"DASH":"https://unrelated.test/f0bae98a-bc6b-47ea-98e9-03d347dfbdd0-AVS.mpd","VideoPurpose":"HeroTrailer"},
                 {"DASH":"https://cdn-dynmedia-1.microsoft.com/is/content/microsoftassets/f0bae98a-bc6b-47ea-98e9-03d347dfbdd0-AVS.mpd","VideoPurpose":"trailer"},
                 {"DASH":"https://cdn-dynmedia-1.microsoft.com/is/content/microsoftassets/904db935-6385-4a2d-82ec-5dfda3c36c6d-AVS.mpd","VideoPurpose":"HeroTrailer","Caption":"Minecraft Launcher"}
               ],"Images":[
                 {"ImagePurpose":"TitledHeroArt","Uri":"//store-images.s-microsoft.com/image/titled"},
                 {"ImagePurpose":"SuperHeroArt","Uri":"//store-images.s-microsoft.com/image/hero"},
                 {"ImagePurpose":"BoxArt","Uri":"//store-images.s-microsoft.com/image/box"},
                 {"ImagePurpose":"Poster","Uri":"//store-images.s-microsoft.com/image/poster"},
                 {"ImagePurpose":"Screenshot","ImagePositionInfo":"Console/1","Uri":"//store-images.s-microsoft.com/image/console"},
                 {"ImagePurpose":"Screenshot","ImagePositionInfo":"Desktop/1","Uri":"//store-images.s-microsoft.com/image/screen"},
                 {"ImagePurpose":"Screenshot","ImagePositionInfo":"Desktop/2","Uri":"https://unrelated.test/image/ignored"}
               ]}]}
            ]}
            """;
        var parsed = XboxStoreMediaProvider.ParseCatalog(System.Text.Encoding.UTF8.GetBytes(catalog), productId);
        Check(parsed is { CoverUrl: "https://store-images.s-microsoft.com/image/poster?w=720",
            BackgroundUrl: "https://store-images.s-microsoft.com/image/hero?w=1920" }
            && parsed.Screenshots.SequenceEqual(["https://store-images.s-microsoft.com/image/screen?w=1280"]),
            "Xbox media selects the exact product, untitled hero, portrait cover and approved PC screenshots");
        Check(parsed?.Trailer is { Caption: "Minecraft Launcher" } trailer
            && XboxStoreMediaProvider.IsApprovedTrailerManifest(trailer.Manifest)
            && trailer.Manifest.AbsolutePath.EndsWith("/904db935-6385-4a2d-82ec-5dfda3c36c6d-AVS.mpd", StringComparison.Ordinal)
            && XboxStoreMediaProvider.IsApprovedTrailerSegment(new Uri(trailer.Manifest,
                "_media_/0c3/0c378562-0a08-4475-82c7-3501aa59da4c-stream.mp4?utm_medium=fmp4_dash"))
            && !XboxStoreMediaProvider.IsApprovedTrailerSegment(new Uri(trailer.Manifest, "_media_/other.txt")),
            "The Microsoft Store hero trailer uses the public playback CDN and restricts video resources");
        var body = System.Text.Encoding.UTF8.GetBytes(catalog);
        Check(XboxStoreMediaProvider.ParseCatalog(body, XboxStoreMediaProvider.CatalogIdentity(packageFamily, "xbox:1794566092")!)?.CoverUrl == parsed?.CoverUrl
            && XboxStoreMediaProvider.ParseCatalog(body, XboxStoreMediaProvider.CatalogIdentity(null, "xbox:1794566092")!)?.CoverUrl == parsed?.CoverUrl
            && XboxStoreMediaProvider.ParseCatalog(body, "title:1234") is null,
            "Xbox package and title lookups only accept matching store products");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Minecraft Launcher','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,CatalogItemId,CoverUrl)
            VALUES(1,1,'Xbox','xbox:1794566092','xbox://game/9PGW18NPBZV5',0,'9PGW18NPBZV5','https://store-images.s-microsoft.com/image/kept');
            """);
        var screenshot = Path.Combine(library.Root, "xbox-fixture.png");
        await WritePngAsync(screenshot);
        var pixels = await File.ReadAllBytesAsync(screenshot);
        var policy = new MediaPolicyService(library.Store);
        await using var jobs = new MediaWorkQueue(policy);
        var requests = 0;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri is not { Host: "displaycatalog.mp.microsoft.com" } uri || !uri.Query.Contains("bigIds=" + productId))
                throw new InvalidOperationException("The Xbox catalog request did not identify the selected product.");
            Interlocked.Increment(ref requests);
            return Json(catalog);
        }));
        using var importCatalog = new XboxStoreMediaProvider(http);
        var snapshot = await importCatalog.FillLibraryArtworkAsync(
            new AccountLibrarySnapshot("Xbox", "fixture", "Xbox", [
                new AccountLibraryGame("xbox:1794566092", "Minecraft Launcher", "xbox://game/9PGW18NPBZV5",
                    CoverUrl: "https://store-images.s-microsoft.com/image/kept", CatalogItemId: productId)
            ]), CancellationToken.None);
        Check(snapshot.Games.Single() is { CoverUrl: "https://store-images.s-microsoft.com/image/kept" } imported
            && imported.BackgroundUrl == parsed?.BackgroundUrl, "Xbox imports fill missing Store artwork and keep supplied artwork");
        requests = 0;
        using var gallery = new MediaGalleryService(library.Store, policy, jobs, new SteamStoreScreenshotProvider(),
            new IgdbMetadataProvider(new IgdbCredentialStore(library.Store)), null, (_, _) =>
                throw new InvalidOperationException("The confirmed Xbox gallery should not fall back to Steam."),
            () => new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pixels) }),
            xbox: new XboxStoreMediaProvider(http));
        var copy = new GameCopy(1, 1, "Xbox", "xbox:1794566092", "xbox://game/9PGW18NPBZV5", "", "", 0, null,
            CatalogItemId: productId, CoverUrl: "https://store-images.s-microsoft.com/image/kept");
        var game = new Game(1, "Minecraft Launcher", "Windows", "", "", "", null, "", false, false, 0, null, "", [copy]);
        var result = await gallery.LoadAsync(game, copy, MediaRequestTrigger.Selection, preferSteam: true);
        var updated = result.UpdatedArtworkGame;
        Check(requests == 1 && updated?.ArtworkSource == copy.CoverUrl && updated?.HeroArtworkSource == parsed?.BackgroundUrl
            && result.Entries.Count == 1 && result.Entries[0].Link is { Provider: "Xbox", GameCopyId: 1 }
            && result.Entries[0].Asset.Availability == MediaAvailability.LocalReady,
            "The Xbox library fills a missing banner, keeps the existing cover, and caches a screenshot for the selected copy");
        Check(updated is { BackgroundFollowsPromotionalPictures: false } && MediaGalleryService.IsPromotionalProvider("Xbox"),
            "The Xbox banner takes precedence over the official screenshot strip");
    }

    private static async Task CheckManualSteamArtworkAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var executable = Path.Combine(library.Root, "manual.exe");
        await File.WriteAllBytesAsync(executable, [0x4D, 0x5A]);
        var gameId = await library.Store.SaveGameAsync(new GameDraft("Manual fixture", "Windows", executable,
            "", library.Root, null, "", ""));
        const string appId = "4567890";
        await library.Store.SetMediaSourceAsync(gameId, "Steam", appId, exactSteamTitleMatch: true);
        var game = (await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();
        var policy = new MediaPolicyService(library.Store);
        await using var jobs = new MediaWorkQueue(policy);

        static HttpResponseMessage Png(int width, int height)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[width * height * 4], width * 4)));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) };
        }

        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/IStoreBrowseService/GetItems/v1/" => Json("""
                    {"response":{"store_items":[{"appid":4567890,"name":"Manual fixture","assets":{
                    "asset_url_format":"steam/apps/4567890/${FILENAME}?t=1",
                    "library_capsule":"hash/cover.jpg","library_hero":"hash/banner.jpg","logo":"hash/title.png"}}]}}
                    """),
                "/store_item_assets/steam/apps/4567890/hash/cover.jpg" => Png(64, 96),
                "/store_item_assets/steam/apps/4567890/hash/banner.jpg" => Png(160, 64),
                "/store_item_assets/steam/apps/4567890/hash/title.png" => Png(96, 48),
                "/api/appdetails" => Json("""
                    {"4567890":{"success":true,"data":{"screenshots":[
                    {"id":1,"path_full":"https://shared.akamai.steamstatic.com/store/missing.jpg"},
                    {"id":2,"path_full":"https://shared.fastly.steamstatic.com/store/available.jpg"}]}}}
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
            response.RequestMessage = request;
            return response;
        }));
        using var gallery = new MediaGalleryService(library.Store, policy, jobs,
            new SteamStoreScreenshotProvider(http), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), http),
            null, (_, _) => throw new InvalidOperationException("The game already has a confirmed Steam AppID."),
            () => new FakeHandler((request, _) => request.RequestUri!.AbsolutePath == "/store/available.jpg"
                ? Png(128, 72) : new HttpResponseMessage(HttpStatusCode.NotFound)),
            steamArtwork: new SteamAddGameLookupService(library.Root, http));

        await gallery.EnsureUserAddedSteamArtworkAsync(game, game.Copies.Single(), CancellationToken.None);
        var reloaded = (await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();
        Check(File.Exists(reloaded.ArtworkSource) && File.Exists(reloaded.HeroArtworkSource) && File.Exists(reloaded.LogoSource),
            "Un juego añadido anteriormente recupera la portada, el banner y el logo por su AppID de Steam");
        var result = await gallery.LoadAsync(reloaded, reloaded.Copies.Single(), MediaRequestTrigger.Selection, includeEpicStore: true);
        Check(result.State == MediaGalleryLoadState.Ready && result.Entries.Single().Link is
            { Provider: "Steam", ExternalProductId: appId, ProviderMediaId: "2" },
            "La galería de un juego añadido guarda la captura Fastly que sigue a una imagen de Steam no disponible");

        // Interrupted partial download resumes remaining screenshots on next selection without re-downloading saved ones.
        using var resumeLibrary = new TemporaryLibrary();
        await resumeLibrary.Store.InitializeAsync();
        await resumeLibrary.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Resume Fixture','Windows','steam://rungameid/9001','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget) VALUES(1,'Steam','9001','steam://rungameid/9001');");
        var resumePolicy = new MediaPolicyService(resumeLibrary.Store);
        await resumePolicy.SetCategoryAsync(MediaContentCategory.Images, new MediaContentPolicy(MediaNetworkMode.OnSelection, false, true));
        await using var resumeJobs = new MediaWorkQueue(resumePolicy);
        var resumeGame = (await resumeLibrary.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();
        var downloadedPaths = new List<string>();
        using var cancelAfterFirst = new CancellationTokenSource();
        using var resumeSteamHttp = new HttpClient(new FakeHandler((_, _) => Json("""
            {"9001":{"success":true,"data":{"screenshots":[
            {"id":1,"path_full":"https://shared.akamai.steamstatic.com/store/s1.jpg"},
            {"id":2,"path_full":"https://shared.cloudflare.steamstatic.com/store/s2.jpg"},
            {"id":3,"path_full":"https://shared.fastly.steamstatic.com/store/s3.jpg"}]}}}
            """)));
        using var resumeGallery = new MediaGalleryService(resumeLibrary.Store, resumePolicy, resumeJobs,
            new SteamStoreScreenshotProvider(resumeSteamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(resumeLibrary.Store), resumeSteamHttp),
            null, null,
            () => new FakeHandler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                lock (downloadedPaths) downloadedPaths.Add(path);
                if (path == "/store/s2.jpg" && !cancelAfterFirst.IsCancellationRequested)
                {
                    cancelAfterFirst.Cancel();
                    throw new OperationCanceledException(cancelAfterFirst.Token);
                }
                var width = path == "/store/s1.jpg" ? 64 : path == "/store/s2.jpg" ? 80 : 96;
                return Png(width, 48);
            }));
        try
        {
            await resumeGallery.LoadAsync(resumeGame, resumeGame.Copies.Single(), MediaRequestTrigger.Selection, cancelAfterFirst.Token);
        }
        catch (OperationCanceledException) { }
        var partialCached = await resumeGallery.GetCachedAsync(1);
        Check(partialCached.Entries.Count == 1, "Una descarga interrumpida conserva la primera captura ya guardada");
        var resumed = await resumeGallery.LoadAsync(resumeGame, resumeGame.Copies.Single(), MediaRequestTrigger.Selection);
        Check(resumed.Entries.Count == 3 && downloadedPaths.Count(p => p == "/store/s1.jpg") == 1,
            "La siguiente selección reanuda la descarga incompleta y completa el resto sin repetir la primera captura");
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel(); buffer.Span[0] = 42; return ValueTask.FromResult(1);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingWriteStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Synthetic disk full");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Synthetic disk full"));
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); GC.SuppressFinalize(this); }
    }

    private sealed class CancelOnWriteStream(Stream inner, CancellationTokenSource cancellation) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled(cancellation.Token);
        }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); GC.SuppressFinalize(this); }
    }
}
