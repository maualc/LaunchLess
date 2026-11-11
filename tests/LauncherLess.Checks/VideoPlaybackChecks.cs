using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunVideoPlaybackChecksWithApplicationLoop() => RunWithWpfApplicationLoop(RunVideoPlaybackChecks);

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
        var script = File.ReadAllText(Path.Combine(playerDirectory, "player.js"));
        Check(script.Contains("video.src = \"https://launcherless-media.local/media/\" + encodeURIComponent(activePlaybackId);", StringComparison.Ordinal)
            && !script.Contains("file://", StringComparison.OrdinalIgnoreCase)
            && !script.Contains("LocalPath", StringComparison.Ordinal),
            "La página genera solicitudes de medios solo con PlaybackId y nunca recibe rutas de disco");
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
        }
        finally
        {
            try { Directory.Delete(rootPath, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
