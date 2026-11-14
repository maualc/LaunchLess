using LauncherLess.Desktop;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services;
using System.Diagnostics;
using System.IO.Compression;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunVideoPlaybackChecksWithApplicationLoop() => RunWithWpfApplicationLoop(RunVideoPlaybackChecks);

    private static int RunSteamTrailerLiveChecksWithApplicationLoop() => RunWithWpfApplicationLoop(RunSteamTrailerLiveChecks);

    private static int RunVideoPlaybackDiagnosticWithApplicationLoop() => RunWithWpfApplicationLoop(RunVideoPlaybackDiagnostic);

    private static int RunWithWpfApplicationLoop(Func<int> runChecks)
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exitCode = 1;
        application.Dispatcher.BeginInvoke(new Action(() =>
        {
            try { exitCode = runChecks(); }
            finally { application.Shutdown(exitCode); }
        }));
        application.Run();
        return exitCode;
    }

    private static int RunVideoPlaybackChecks()
    {
        try
        {
            RunVideoPlaybackContractChecks();
            RunPreviewEndDetectorChecks();
            RunVideoPlaybackRuntimeCheck();
            Console.WriteLine($"PASS: {_checks} video playback checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int RunVideoPlaybackDiagnostic()
    {
        try
        {
            var rootPath = Path.Combine(Path.GetTempPath(), "LauncherLess-player-diagnostic-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rootPath);
            try { RunSyntheticCodecCheck("h264-aac.mp4", "MP4 · H.264 Baseline + AAC", rootPath); }
            finally { try { Directory.Delete(rootPath, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            Console.WriteLine($"PASS: {_checks} video player diagnostic checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int RunSteamTrailerLiveChecks()
    {
        try
        {
            using var provider = new SteamStoreTrailerProvider();
            var context = new MediaQueryContext("public-live-check", 1, 1, "Steam", "620", 0);
            var candidatesTask = provider.FindCandidatesAsync(context, CancellationToken.None);
            PumpDispatcherUntil(candidatesTask);
            var candidates = candidatesTask.GetAwaiter().GetResult();
            var playlist = VideoPlaybackMediaResolver.CreateTrailerPlaylist(candidates, out var error);
            Check(playlist.Count > 0, "Steam devuelve un manifiesto DASH H.264 válido para Portal 2" + (error.Length == 0 ? "" : $" ({error})"));
            if (playlist.Count == 0) return 1;

            var player = new VideoPlayerWindow(consoleMode: false);
            try
            {
                player.Show();
                PumpDispatcherUntil(player.OpenAsync(playlist, 0, muted: true));
                PumpDispatcherUntil(WaitForPlayerResolutionAsync(player, TimeSpan.FromSeconds(50)));
                Check(player.HasDisplayedFirstFrame,
                    $"WebView2 reproduce DASH/H.264/AAC en streaming y confirma el primer fotograma (estado={player.PlaybackState}, error={player.LastMediaErrorCode})");
            }
            finally { player.Close(); }

            using var library = new TemporaryLibrary();
            PumpDispatcherUntil(library.Store.InitializeAsync());
            PumpDispatcherUntil(library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Portal 2','Windows','steam://rungameid/620','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(1,1,'Steam','620','steam://rungameid/620',0);"));
            PumpDispatcherUntil(library.Store.SetMediaSourceAsync(1, "Steam", "620"));
            var cachePolicy = new MediaPolicyService(library.Store);
            PumpDispatcherUntil(cachePolicy.SetCategoryAsync(MediaContentCategory.Trailers,
                new MediaContentPolicy(MediaNetworkMode.Manual, AllowStreaming: false, AllowPersistentDownloads: true)));
            var cacheJobs = new MediaWorkQueue(cachePolicy);
            var cacheCatalog = new MediaCatalogService(library.Store, cachePolicy, cacheJobs);
            using var trailerCache = new SteamDashTrailerCacheService(library.Store, cacheCatalog, cachePolicy, cacheJobs);
            try
            {
                var cacheContextTask = library.Store.CaptureMediaQueryAsync(1, 1, "Steam");
                PumpDispatcherUntil(cacheContextTask);
                var cachedAssetTask = trailerCache.DownloadAsync(cacheContextTask.GetAwaiter().GetResult(), candidates[0], MediaRequestTrigger.Manual);
                PumpDispatcherUntil(cachedAssetTask);
                var cachedAsset = cachedAssetTask.GetAwaiter().GetResult();
                Check(cachedAsset.StorageKind == MediaStorageKind.Managed && cachedAsset.SourceUri is null
                    && cachedAsset.LocalPath is { } cachedPath && File.Exists(cachedPath)
                    && cachedAsset.Height is > 0 and <= 720 && cachedAsset.DurationMilliseconds is > 0 and <= 60_000,
                    "La descarga pública de Steam crea una caché local sin URL y limitada a 720p/un minuto, incluso con streaming desactivado");
                var offlinePlaylist = VideoPlaybackMediaResolver.CreatePlaylist(cachedAsset, [cachedAsset], out var offlineIndex, out _);
                var offlinePlayer = new VideoPlayerWindow(consoleMode: false);
                try
                {
                    offlinePlayer.Show();
                    PumpDispatcherUntil(offlinePlayer.OpenAsync(offlinePlaylist, offlineIndex, muted: true));
                    PumpDispatcherUntil(WaitForPlayerResolutionAsync(offlinePlayer, TimeSpan.FromSeconds(50)));
                    Check(offlinePlayer.HasDisplayedFirstFrame,
                        $"La caché DASH de Steam se reproduce desde el paquete local (estado={offlinePlayer.PlaybackState}, error={offlinePlayer.LastMediaErrorCode}, status={offlinePlayer.LastMediaResponseStatus}, requests={offlinePlayer.MediaRequestCount}, page={offlinePlayer.LastPageMessageType}, host={offlinePlayer.LastPageMessageHost})");
                }
                finally { offlinePlayer.Close(); }
            }
            finally { PumpDispatcherUntil(cacheJobs.DisposeAsync().AsTask()); }
            Console.WriteLine($"PASS: {_checks} live Steam trailer checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void RunVideoPlaybackContractChecks()
    {
        var playbackId = Guid.NewGuid().ToString("N");
        var staleId = Guid.NewGuid().ToString("N");
        var metadata = $$"""{"type":"metadata","playbackId":"{{playbackId}}","positionSeconds":0,"durationSeconds":91.25,"volume":0.7,"muted":false,"seekable":true}""";
        Check(VideoPlaybackProtocol.TryReadEvent(metadata, playbackId, out var parsed)
            && parsed is { Type: "metadata", Seekable: true, DurationSeconds: 91.25, Muted: false },
            "El reproductor acepta metadatos tipados y acotados del clip actual");
        Check(!VideoPlaybackProtocol.TryReadEvent(metadata.Replace(playbackId, staleId, StringComparison.Ordinal), playbackId, out _),
            "Los eventos de reproducción tardíos se descartan por PlaybackId");
        Check(!VideoPlaybackProtocol.TryReadEvent($$"""{"type":"state","playbackId":"{{playbackId}}","state":"executeScript"}""", playbackId, out _)
            && !VideoPlaybackProtocol.TryReadEvent($$"""{"type":"time","playbackId":"{{playbackId}}","positionSeconds":-1,"durationSeconds":20}""", playbackId, out _)
            && !VideoPlaybackProtocol.TryReadEvent(new string('x', 16 * 1024 + 1), playbackId, out _),
            "El protocolo rechaza estados desconocidos, posiciones negativas y mensajes sobredimensionados");

        var commandJson = VideoPlaybackProtocol.SerializeCommand(new VideoPlaybackHostCommand("load", playbackId,
            "capture.mp4 \"quoted\"", PositionSeconds: 0));
        using (var command = JsonDocument.Parse(commandJson))
        {
            var root = command.RootElement;
            Check(root.TryGetProperty("type", out var type) && type.GetString() == "load"
                && root.TryGetProperty("playbackId", out var commandId) && commandId.GetString() == playbackId
                && root.GetProperty("title").GetString() == "capture.mp4 \"quoted\""
                && !root.TryGetProperty("localPath", out _),
                "Los comandos host/página se serializan como JSON tipado sin exponer rutas locales");
        }

        var machine = new VideoPlaybackStateMachine();
        Check(machine.Begin(playbackId) && machine.State == VideoPlaybackState.Preparing && !machine.HasFirstFrame,
            "La reproducción inicia en Preparing y conserva el fondo hasta el primer fotograma");
        Check(!machine.MarkFirstFrame(staleId) && machine.MarkFirstFrame(playbackId)
            && machine.State == VideoPlaybackState.Ready && machine.HasFirstFrame,
            "Solo el primer fotograma del PlaybackId vigente retira el fondo estático");
        Check(machine.Move(playbackId, VideoPlaybackState.Playing)
            && machine.Move(playbackId, VideoPlaybackState.Buffering)
            && machine.Move(playbackId, VideoPlaybackState.Paused)
            && machine.Move(playbackId, VideoPlaybackState.Ended),
            "La máquina de estados cubre reproducción, buffering, pausa y fin");
        Check(machine.Begin(staleId) && machine.State == VideoPlaybackState.Preparing
            && !machine.Move(playbackId, VideoPlaybackState.Failed),
            "Cambiar de elemento invalida errores tardíos del vídeo anterior");
        machine.Dispose();
        Check(machine.State == VideoPlaybackState.Disposed && !machine.Begin(playbackId),
            "Cerrar el reproductor deja un estado terminal Disposed");

        Check(VideoByteRangeParser.TryParse("bytes=5-14", 64, out var bounded) && bounded == new VideoByteRange(5, 14)
            && VideoByteRangeParser.TryParse("bytes=60-", 64, out var openEnded) && openEnded == new VideoByteRange(60, 63)
            && VideoByteRangeParser.TryParse("bytes=-8", 64, out var suffix) && suffix == new VideoByteRange(56, 63),
            "El streaming local resuelve rangos cerrados, abiertos y de sufijo");
        Check(!VideoByteRangeParser.TryParse("bytes=64-80", 64, out _)
            && !VideoByteRangeParser.TryParse("bytes=0-1,4-5", 64, out _)
            && !VideoByteRangeParser.TryParse("items=0-1", 64, out _),
            "El streaming rechaza rangos imposibles o múltiples");

        var rootPath = Path.Combine(Path.GetTempPath(), "LauncherLess-video-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        try
        {
            var mediaPath = Path.Combine(rootPath, "synthetic-capture.mp4");
            var sourceBytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
            File.WriteAllBytes(mediaPath, sourceBytes);
            using (var partial = VideoMediaResponse.Create(mediaPath, "video/mp4", "GET", "bytes=9-17"))
            {
                using var buffer = new MemoryStream();
                partial.Content!.CopyTo(buffer);
                Check(partial.StatusCode == 206 && partial.Headers.Contains("Content-Range: bytes 9-17/64", StringComparison.Ordinal)
                    && partial.Headers.Contains("Content-Length: 9", StringComparison.Ordinal)
                    && buffer.ToArray().SequenceEqual(sourceBytes[9..18]),
                    "La respuesta parcial transmite únicamente los bytes solicitados para permitir búsqueda");
            }
            using (var complete = VideoMediaResponse.Create(mediaPath, "video/mp4", "GET", null))
            {
                using var buffer = new MemoryStream();
                complete.Content!.CopyTo(buffer);
                Check(complete.StatusCode == 200 && buffer.ToArray().SequenceEqual(sourceBytes),
                    "La respuesta sin Range sirve el clip completo");
            }
            using var head = VideoMediaResponse.Create(mediaPath, "video/mp4", "HEAD", null);
            using var unsatisfiable = VideoMediaResponse.Create(mediaPath, "video/mp4", "GET", "bytes=90-100");
            using var rejectedMethod = VideoMediaResponse.Create(mediaPath, "video/mp4", "POST", null);
            Check(head.StatusCode == 200 && head.Content is null && head.Headers.Contains("Content-Length: 64", StringComparison.Ordinal)
                && unsatisfiable.StatusCode == 416 && unsatisfiable.Headers.Contains("Content-Range: bytes */64", StringComparison.Ordinal)
                && rejectedMethod.StatusCode == 405,
                "La respuesta maneja HEAD, rangos fuera de archivo y métodos no permitidos");

            var selected = new MediaAsset("clip", GameMediaKind.PersonalClip, MediaStorageKind.ExternalReference,
                mediaPath, null, null, "video/mp4", sourceBytes.Length, null, null, null, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
            var screenshot = selected with { Id = "image", Kind = GameMediaKind.PersonalScreenshot };
            var unavailable = selected with { Id = "missing", LocalPath = Path.Combine(rootPath, "missing.mp4"), Availability = MediaAvailability.Missing };
            var playlist = VideoPlaybackMediaResolver.CreatePlaylist(selected, [screenshot, selected, unavailable], out var selectedIndex, out var resolveError);
            Check(playlist.Count == 1 && selectedIndex == 0 && playlist[0].PlaybackId.Length == 32
                && playlist[0].LocalPath == Path.GetFullPath(mediaPath) && string.IsNullOrEmpty(resolveError),
                "La lista solo aprueba clips locales vigentes mediante un identificador opaco");
            Check(!VideoPlaybackMediaResolver.TryApprove(screenshot, out _, out _)
                && !VideoPlaybackMediaResolver.TryApprove(selected with { LocalPath = "relative.mp4" }, out _, out _)
                && !VideoPlaybackMediaResolver.TryApprove(selected with { LocalPath = Path.Combine(rootPath, "unknown.bin") }, out _, out _),
                "El servicio no acepta imágenes, rutas relativas ni formatos sin una regla de reproducción");
            Check(File.ReadAllBytes(mediaPath).SequenceEqual(sourceBytes),
                "La reproducción de referencia no modifica ni copia el archivo original");

            var cachedTrailerPath = CreateTrailerCacheFixture(rootPath);
            var cachedTrailer = new MediaAsset("cached-trailer", GameMediaKind.Trailer, MediaStorageKind.Managed,
                cachedTrailerPath, null, Path.GetFileNameWithoutExtension(cachedTrailerPath),
                SteamDashTrailerCacheService.PackageMimeType, new FileInfo(cachedTrailerPath).Length,
                640, 360, 3000, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
            Check(SteamDashTrailerCacheService.TryValidatePackage(cachedTrailerPath, cachedTrailer.ContentHash, out var cacheInfo)
                && cacheInfo is { AppId: "570", MediaId: "21", Width: 640, Height: 360, DurationMilliseconds: 3000 },
                "La caché DASH valida su manifiesto, identidad Steam, duración y resolución antes de reproducir");
            Check(VideoPlaybackMediaResolver.TryApprove(cachedTrailer, out var cachedItem, out _)
                && cachedItem is { LocalPath: not null, StreamUri.Host: "launcherless-media.local" },
                "Un trailer DASH gestionado se reproduce desde el transporte local sin conservar su URL remota");
            Check(SteamDashTrailerCacheService.TryOpenPackageEntry(cachedTrailerPath, "video/segment-00001.m4s",
                    out var entryStream, out var entryArchive, out var entryFile, out var entryType, out var entryLength)
                && entryStream is not null && entryArchive is not null && entryFile is not null
                && entryType == "video/mp4" && entryLength == 4,
                "El host abre únicamente las entradas multimedia incluidas y tipadas dentro del paquete");
            if (entryStream is not null && entryArchive is not null && entryFile is not null)
            {
                using (entryStream) using (entryArchive) using (entryFile)
                using (var entryBuffer = new MemoryStream())
                {
                    entryStream.CopyTo(entryBuffer);
                    Check(entryBuffer.ToArray().SequenceEqual(new byte[] { 1, 2, 3, 4 }),
                        "La entrada offline sirve los bytes del segmento almacenado");
                }
            }
            var opensAudio = SteamDashTrailerCacheService.TryOpenPackageEntry(cachedTrailerPath, "audio/init.m4s",
                out var audioStream, out var audioArchive, out var audioFile, out var audioType, out _);
            if (audioStream is not null && audioArchive is not null && audioFile is not null)
            { audioStream.Dispose(); audioArchive.Dispose(); audioFile.Dispose(); }
            Check(opensAudio && audioType == "audio/mp4",
                "La pista AAC se sirve con su tipo MIME de audio");
            Check(!SteamDashTrailerCacheService.TryValidatePackage(cachedTrailerPath, new string('f', 64), out _)
                && !SteamDashTrailerCacheService.TryOpenPackageEntry(cachedTrailerPath, "../cache.json",
                    out _, out _, out _, out _, out _)
                && !SteamDashTrailerCacheService.TryOpenPackageEntry(cachedTrailerPath, "cache.json",
                    out _, out _, out _, out _, out _),
                "La caché rechaza hashes discrepantes, rutas relativas y el acceso al manifiesto interno");
        }
        finally
        {
            try { Directory.Delete(rootPath, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var playerDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "VideoPlayer");
        Check(File.Exists(Path.Combine(playerDirectory, "index.html"))
            && File.Exists(Path.Combine(playerDirectory, "player.css"))
            && File.Exists(Path.Combine(playerDirectory, "player.js")),
            "La página local del reproductor y sus recursos se copian con la aplicación");
        var bundledDash = Path.Combine(playerDirectory, "dash.all.min.js");
        Check(File.Exists(bundledDash) && File.Exists(Path.Combine(playerDirectory, "DASHJS-LICENSE.md"))
            && File.Exists(Path.Combine(playerDirectory, "dash.all.min.js.LICENSE.txt"))
            && File.ReadAllText(bundledDash).Length > 100_000
            && File.ReadAllText(Path.Combine(playerDirectory, "DASHJS-VERSION.txt")).Contains("5.3.0", StringComparison.Ordinal),
            "DASH.js y sus licencias quedan incluidos como dependencias locales versionadas");
        var script = File.ReadAllText(Path.Combine(playerDirectory, "player.js"));
        Check(script.Contains("video.src = \"https://launcherless-media.local/media/\" + encodeURIComponent(activePlaybackId);", StringComparison.Ordinal)
            && !script.Contains("file://", StringComparison.OrdinalIgnoreCase)
            && !script.Contains("LocalPath", StringComparison.Ordinal),
            "La página genera solicitudes de medios solo con PlaybackId y nunca recibe rutas de disco");
    }

    private static string CreateTrailerCacheFixture(string rootPath)
    {
        const string manifest = """
            <?xml version="1.0" encoding="utf-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT3S">
              <Period id="0" duration="PT3S">
                <AdaptationSet id="0" contentType="video"><Representation id="video" mimeType="video/mp4" codecs="avc1.4d401e" bandwidth="400000" width="640" height="360"><SegmentList timescale="1" duration="3" startNumber="1"><Initialization sourceURL="video/init.m4s"/><SegmentURL media="video/segment-00001.m4s"/></SegmentList></Representation></AdaptationSet>
                <AdaptationSet id="1" contentType="audio"><Representation id="audio" mimeType="audio/mp4" codecs="mp4a.40.2" bandwidth="128000"><SegmentList timescale="1" duration="3" startNumber="1"><Initialization sourceURL="audio/init.m4s"/><SegmentURL media="audio/segment-00001.m4s"/></SegmentList></Representation></AdaptationSet>
              </Period>
            </MPD>
            """;
        var stagingPath = Path.Combine(rootPath, "fixture.lltrailer.tmp");
        using (var file = File.Create(stagingPath))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "manifest.mpd", Encoding.UTF8.GetBytes(manifest));
            WriteZipEntry(archive, "cache.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 1,
                Provider = "Steam",
                AppId = "570",
                MediaId = "21",
                DisplayName = "Fixture trailer",
                Width = 640,
                Height = 360,
                DurationMilliseconds = 3000
            }));
            WriteZipEntry(archive, "video/init.m4s", [0, 0, 0, 0]);
            WriteZipEntry(archive, "video/segment-00001.m4s", [1, 2, 3, 4]);
            WriteZipEntry(archive, "audio/init.m4s", [0, 0, 0, 0]);
            WriteZipEntry(archive, "audio/segment-00001.m4s", [5, 6, 7, 8]);
        }
        string hash;
        using (var source = File.OpenRead(stagingPath))
            hash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        var finalPath = Path.Combine(rootPath, hash + ".lltrailer");
        File.Move(stagingPath, finalPath);
        return finalPath;
    }

    private static void WriteZipEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var output = entry.Open();
        output.Write(bytes);
    }

    private static void RunVideoPlaybackRuntimeCheck()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "LauncherLess-player-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        try
        {
            var invalidPath = Path.Combine(rootPath, "synthetic-invalid-codec.mp4");
            File.WriteAllBytes(invalidPath, [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0]);
            var invalidAsset = CreateRuntimeAsset("invalid", invalidPath);
            var invalidPlaylist = VideoPlaybackMediaResolver.CreatePlaylist(invalidAsset, [invalidAsset], out var invalidIndex, out _);
            var invalidPlayer = new VideoPlayerWindow(consoleMode: false);
            invalidPlayer.Show();
            PumpDispatcherUntil(invalidPlayer.OpenAsync(invalidPlaylist, invalidIndex));
            PumpDispatcherUntil(WaitForPlayerResolutionAsync(invalidPlayer, TimeSpan.FromSeconds(30)));
            Check(invalidPlayer.PlaybackState == VideoPlaybackState.Failed && invalidPlayer.OffersExternalPlayback && !invalidPlayer.HasDisplayedFirstFrame,
                "WebView2 informa el fallo de un MP4 sintético no decodificable y deja disponible el fallback externo");
            invalidPlayer.Close();

            var fixtures = new[]
            {
                (FileName: "h264-aac.mp4", Description: "MP4 · H.264 Baseline + AAC"),
                (FileName: "vp8-vorbis.webm", Description: "WebM · VP8 + Vorbis"),
                (FileName: "vp9-opus.webm", Description: "WebM · VP9 + Opus")
            };
            foreach (var fixture in fixtures)
                RunSyntheticCodecCheck(fixture.FileName, fixture.Description, rootPath);
            RunEmbeddedPreviewEndCheck(rootPath);
            RunEmbeddedPreviewWatchdogCheck(rootPath);
        }
        finally
        {
            try { Directory.Delete(rootPath, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void RunPreviewEndDetectorChecks()
    {
        static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
        var detector = new PreviewEndDetector();
        var neverEnded = true;
        for (var second = 0.0; second < 130; second += .5) neverEnded &= !detector.Observe(second, 133.4, At(second));
        Check(neverEnded, "Un tráiler que avanza con normalidad nunca se da por terminado");

        detector = new();
        Check(!detector.Observe(133.3, 133.4, At(0)) && !detector.Observe(133.3, 133.4, At(.9)),
            "Una posición recién llegada al final espera antes de darse por terminada");
        Check(detector.Observe(133.3, 133.4, At(1)), "Una posición que se queda en el final se da por terminada tras un segundo");

        detector = new();
        detector.Observe(131, 133.4, At(0));
        Check(!detector.Observe(131, 133.4, At(2.4)) && detector.Observe(131, 133.4, At(2.5)),
            "Una posición parada en los últimos segundos se da por terminada tras dos segundos y medio");

        detector = new();
        detector.Observe(50, 133.4, At(0));
        Check(!detector.Observe(50, 133.4, At(60)), "Un vídeo parado lejos del final no se da por terminado");

        detector = new();
        detector.Observe(131, 133.4, At(0));
        detector.Observe(131.3, 133.4, At(2));
        Check(!detector.Observe(131.3, 133.4, At(4.4)) && detector.Observe(131.3, 133.4, At(4.5)),
            "Si la posición avanza, la espera empieza de nuevo");

        detector = new();
        Check(!detector.Observe(10, double.PositiveInfinity, At(0)) && !detector.Observe(10, double.PositiveInfinity, At(100))
            && !detector.Observe(0, 0, At(200)), "Sin una duración válida nunca se da por terminado");
    }

    // The watchdog: when the page never reports "ended", the preview still goes away once its position is stuck at the end.
    // A listener that swallows the page's own "ended" report stands in for whatever stops it in practice.
    private static void RunEmbeddedPreviewWatchdogCheck(string rootPath)
    {
        Console.WriteLine("Runtime vigilancia del final del tráiler: iniciando prueba WebView2.");
        var mediaPath = Path.Combine(rootPath, "preview-watchdog.mp4");
        File.WriteAllBytes(mediaPath, Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", "h264-aac.mp4.b64"))));
        var asset = CreateRuntimeAsset("preview-watchdog", mediaPath);
        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(asset, [asset], out _, out _);
        var background = new System.Windows.Controls.Grid();
        var host = new Window { Content = background, Width = 640, Height = 360, ShowInTaskbar = false, Left = -20000, Top = -20000 };
        var player = new VideoPlayerWindow(consoleMode: true, previewMode: true);
        try
        {
            host.Show();
            background.Children.Add(player.DetachBackgroundSurface());
            var ended = false;
            var pageReportedEnd = false;
            player.PreviewEnded += (_, _) => ended = true;
            PumpDispatcherUntil(player.OpenAsync(playlist, 0, muted: true, .35));
            PumpDispatcherUntil(WaitForPlayerResolutionAsync(player, TimeSpan.FromSeconds(30)));
            Check(player.HasDisplayedFirstFrame, "El tráiler incrustado muestra su primer fotograma antes de la prueba de vigilancia");
            PumpDispatcherUntil(player.ExecutePageScriptAsync(
                "document.getElementById('video').addEventListener('ended', event => event.stopImmediatePropagation(), true); 'ok'"));
            var watching = Stopwatch.StartNew();
            while (watching.Elapsed < TimeSpan.FromSeconds(20) && player.PlaybackState != VideoPlaybackState.Disposed)
            {
                PumpDispatcherUntil(Task.Delay(100));
                pageReportedEnd |= player.PlaybackState == VideoPlaybackState.Ended;
            }
            Check(!pageReportedEnd, "La página no informa del final cuando se le quita su aviso");
            Check(ended && player.PlaybackState == VideoPlaybackState.Disposed,
                "La vigilancia retira el tráiler incrustado aunque la página no avise de que ha terminado");
        }
        finally
        {
            player.Close();
            host.Close();
        }
    }

    // A trailer that plays as Console's background (a surface inside a panel) must not leave its last frame there when it ends:
    // it fades out over the game's own background and the player releases itself.
    private static void RunEmbeddedPreviewEndCheck(string rootPath)
    {
        Console.WriteLine("Runtime tráiler incrustado: iniciando prueba WebView2.");
        var mediaPath = Path.Combine(rootPath, "preview-end.mp4");
        File.WriteAllBytes(mediaPath, Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", "h264-aac.mp4.b64"))));
        var asset = CreateRuntimeAsset("preview-end", mediaPath);
        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(asset, [asset], out _, out _);
        var background = new System.Windows.Controls.Grid();
        var host = new Window { Content = background, Width = 640, Height = 360, ShowInTaskbar = false, Left = -20000, Top = -20000 };
        var player = new VideoPlayerWindow(consoleMode: true, previewMode: true);
        try
        {
            host.Show();
            var surface = player.DetachBackgroundSurface();
            background.Children.Add(surface);
            var ended = false;
            player.PreviewEnded += (_, _) => ended = true;
            PumpDispatcherUntil(player.OpenAsync(playlist, 0, muted: true, .35));
            PumpDispatcherUntil(WaitForPlayerResolutionAsync(player, TimeSpan.FromSeconds(30)));
            Check(player.HasDisplayedFirstFrame, "El tráiler incrustado muestra su primer fotograma sobre el fondo");
            PumpDispatcherUntil(WaitForPlayerStateAsync(player, VideoPlaybackState.Ended, TimeSpan.FromSeconds(15)));
            PumpDispatcherUntil(Task.Delay(1800));
            Check(ended, "Al terminar, el tráiler incrustado avisa de que ha acabado");
            Check(player.PlaybackState == VideoPlaybackState.Disposed,
                "Al terminar, el tráiler incrustado se libera en vez de quedarse en el último fotograma");
            Check(surface.Opacity == 0, "La superficie del tráiler se desvanece por completo y deja ver el fondo del juego");
        }
        finally
        {
            player.Close();
            host.Close();
        }
    }

    private static void RunSyntheticCodecCheck(string fileName, string description, string rootPath)
    {
        Console.WriteLine($"Runtime {description}: iniciando prueba WebView2.");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", fileName + ".b64");
        var mediaPath = Path.Combine(rootPath, fileName);
        File.WriteAllBytes(mediaPath, Convert.FromBase64String(File.ReadAllText(fixturePath)));
        var selected = CreateRuntimeAsset(fileName, mediaPath);
        var next = selected with { Id = fileName + "-next" };
        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(selected, [selected, next], out var selectedIndex, out _);
        var player = new VideoPlayerWindow(consoleMode: false);
        try
        {
            player.Show();
            PumpDispatcherUntil(player.OpenAsync(playlist, selectedIndex));
            PumpDispatcherUntil(WaitForPlayerResolutionAsync(player, TimeSpan.FromSeconds(30)));
            PumpDispatcherUntil(player.CapturePageRuntimeStatusAsync());
            var played = player.HasDisplayedFirstFrame;
            Check(played || player.PlaybackState == VideoPlaybackState.Failed && player.OffersExternalPlayback,
                $"{description} se reproduce o ofrece una salida recuperable en el runtime de WebView2");
            var initialDiagnostics = $"estado={player.PlaybackState}, detail={player.StartupFailureDetail}, pageReady={player.PageReadyConfirmed}, page={player.PageScriptStatus}, messages={player.PageMessageCount}, lastType={player.LastPageMessageType}, accepted={player.LastPageMessageAccepted}, source={player.LastPageMessageHost}, requests={player.MediaRequestCount}, status={player.LastMediaResponseStatus}, mediaError={player.LastMediaErrorCode}, duration={player.DurationSeconds:F2}";
            if (played)
            {
                Check(player.DurationSeconds >= 3.5 && player.DurationSeconds <= 4.5 && player.IsSeekable,
                    $"{description} informa duración y rango de búsqueda válidos");
                player.HandleControllerAction(ControllerAction.Confirm);
                PumpDispatcherUntil(WaitForPlayerStateAsync(player, VideoPlaybackState.Paused, TimeSpan.FromSeconds(2)));
                Check(player.PlaybackState == VideoPlaybackState.Paused, $"A confirma reproducir/pausar para {description}");
                player.HandleControllerAction(ControllerAction.Right);
                PumpDispatcherUntil(WaitForPositionAsync(player, player.DurationSeconds - .15, TimeSpan.FromSeconds(2)));
                Check(player.PositionSeconds >= player.DurationSeconds - .15, $"Derecha busca dentro del rango de {description}");
                player.HandleControllerAction(ControllerAction.Left);
                PumpDispatcherUntil(WaitForPositionAsync(player, .15, TimeSpan.FromSeconds(2), atMost: true));
                Check(player.PositionSeconds <= .15, $"Izquierda vuelve al inicio del rango de {description}");
            }

            var oldPlaybackId = player.ActivePlaybackId;
            player.HandleControllerAction(ControllerAction.Next);
            PumpDispatcherUntil(WaitForPlaybackChangeAsync(player, oldPlaybackId, TimeSpan.FromSeconds(3)));
            Check(player.ActivePlaybackId is not null && player.ActivePlaybackId != oldPlaybackId,
                $"RB avanza al siguiente clip con un PlaybackId nuevo para {description}");
            PumpDispatcherUntil(WaitForPlayerResolutionAsync(player, TimeSpan.FromSeconds(30)));
            player.HandleControllerAction(ControllerAction.Back);
            Check(player.PlaybackState == VideoPlaybackState.Disposed,
                $"B cierra y libera el reproductor después de {description}");
            var outcome = played ? "primer fotograma confirmado"
                : $"fallback externo disponible ({initialDiagnostics})";
            Console.WriteLine($"Runtime {description}: {outcome}.");
        }
        finally { player.Close(); }
    }

    private static MediaAsset CreateRuntimeAsset(string id, string path) => new(id, GameMediaKind.PersonalClip,
        MediaStorageKind.ExternalReference, path, null, null, Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4",
        new FileInfo(path).Length, null, null, null, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);

    private static async Task WaitForPlayerResolutionAsync(VideoPlayerWindow player, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout
            && player.PlaybackState != VideoPlaybackState.Failed
            && !player.HasDisplayedFirstFrame)
            await Task.Delay(50);
    }

    private static async Task WaitForPlayerStateAsync(VideoPlayerWindow player, VideoPlaybackState state, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout && player.PlaybackState != state) await Task.Delay(30);
    }

    private static async Task WaitForPlaybackChangeAsync(VideoPlayerWindow player, string? previousId, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout && player.ActivePlaybackId == previousId) await Task.Delay(30);
    }

    private static async Task WaitForPositionAsync(VideoPlayerWindow player, double target, TimeSpan timeout, bool atMost = false)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout && (atMost ? player.PositionSeconds > target : player.PositionSeconds < target))
            await Task.Delay(30);
    }

    private static void PumpDispatcherUntil(Task task)
    {
        if (task.IsCompleted) { task.GetAwaiter().GetResult(); return; }
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
