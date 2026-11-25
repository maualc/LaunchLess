using LauncherLess.Desktop.Services.Media;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    private const BindingFlags AmbientFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    // Plays the real ambient track and jumps near its end to watch the loop: the start of the track fades in over its end.
    private static int RunAmbientPlaybackChecks()
    {
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckAmbientPlaybackAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} ambient playback checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static T AmbientField<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, AmbientFlags)!.GetValue(owner)!;

    private static async Task<bool> AmbientWaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(40);
        }
        return condition();
    }

    private static async Task CheckAmbientPlaybackAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var audio = new AudioPlaybackCoordinator(library.Store);
        await audio.LoadAsync();
        var calm = AmbientMusicCatalog.Resolve("calm-ambient");
        Check(audio.AmbientMusicEnabled && Equals(audio.SelectedAmbientOption, calm),
            "La música ambiental está activada y usa Calm Ambient por defecto");
        Check(!audio.IsPlaying, "La música no suena hasta que Console la pide");

        audio.StartAmbientWhenReady();
        Check(await AmbientWaitAsync(() => audio.IsPlaying && audio.CurrentTrack is { IsAmbient: true } track
                && string.Equals(track.Path, calm.Path, StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(8)),
            "Console arranca la pista ambiental sin lista propia");
        var player = AmbientField<MediaPlayer>(audio, "_player");
        Check(await AmbientWaitAsync(() => player.Position > TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(8)),
            "La pista ambiental avanza de verdad");
        Check(await AmbientWaitAsync(() => player.NaturalDuration.HasTimeSpan, TimeSpan.FromSeconds(5)),
            "La duración de la pista ambiental es conocida");
        Check(audio.MusicVolume == 50 && Math.Abs(player.Volume - .625) < .01,
            "La música ambiental empieza al 62,5 % con el volumen por defecto de 50 %");
        audio.SettleAmbientVolume();
        await Task.Delay(1500);
        Check(player.Volume < .625 && player.Volume > .5, "Al entrar en el perfil el volumen baja de forma progresiva");
        Check(await AmbientWaitAsync(() => Math.Abs(player.Volume - .5) < .005, TimeSpan.FromSeconds(6)),
            "El volumen termina en el 50 % predeterminado");

        // jump to 14 s before the end: the next copy is prepared, then fades in over the last 8 s
        var length = AmbientMusicCatalog.LoopLength(calm.Path, player.NaturalDuration.TimeSpan);
        Check(length == TimeSpan.FromSeconds(189) && player.NaturalDuration.TimeSpan > TimeSpan.FromSeconds(205),
            "El bucle de Calm Ambient termina en 189 s, antes de los 20 s finales en silencio");
        player.Position = length - TimeSpan.FromSeconds(14);
        Check(await AmbientWaitAsync(() => AmbientField<bool>(audio, "_loopFading"), TimeSpan.FromSeconds(14)),
            "Al acercarse al final empieza el fundido cruzado");
        var incoming = AmbientField<MediaPlayer>(audio, "_player");
        var outgoing = AmbientField<MediaPlayer>(audio, "_loopOutgoing");
        Check(!ReferenceEquals(incoming, player) && ReferenceEquals(outgoing, player),
            "El principio entra con un reproductor nuevo mientras el final sale");
        await Task.Delay(4000);
        var level = audio.MusicVolume / 100d;
        var combined = incoming.Volume * incoming.Volume + outgoing.Volume * outgoing.Volume;
        Check(incoming.Volume > .1 && outgoing.Volume > .1 && Math.Abs(combined - level * level) < .08,
            "A mitad del fundido ambos suenan y la potencia total se mantiene");
        Check(await AmbientWaitAsync(() => !AmbientField<bool>(audio, "_loopFading"), TimeSpan.FromSeconds(10)),
            "El fundido cruzado termina");
        Check(audio.IsPlaying && AmbientField<object?>(audio, "_loopOutgoing") is null
                && incoming.Position < TimeSpan.FromSeconds(20) && Math.Abs(incoming.Volume - level) < .01,
            "Tras el bucle suena el principio de la pista a volumen normal");

        // pausing stops the loop machinery, and Play starts the ambient track again
        audio.PauseByUser();
        Check(!audio.IsPlaying && AmbientField<object?>(audio, "_loopNext") is null, "Pausar detiene la música ambiental");
        audio.PlayByUser();
        Check(await AmbientWaitAsync(() => audio.IsPlaying && audio.CurrentTrack is { IsAmbient: true }, TimeSpan.FromSeconds(8)),
            "Reproducir vuelve a iniciar la pista ambiental");

        // the user can swap to the other track from settings
        var contemplation = AmbientMusicCatalog.Resolve("contemplation");
        audio.SelectedAmbientOption = contemplation;
        Check(audio.IsPlaying && string.Equals(audio.CurrentTrack?.Path, contemplation.Path, StringComparison.OrdinalIgnoreCase),
            "Elegir Contemplation cambia la pista ambiental que suena");
        Check(await AmbientWaitAsync(() => library.Store.GetPreferenceAsync("audio.ambient.track").GetAwaiter().GetResult() == "contemplation",
                TimeSpan.FromSeconds(4)),
            "La pista ambiental elegida se guarda en el perfil");

        audio.AmbientMusicEnabled = false;
        Check(!audio.IsPlaying && audio.CurrentTrack is null, "Desactivar la música ambiental la detiene");
        Check(await AmbientWaitAsync(() => library.Store.GetPreferenceAsync("audio.ambient.enabled").GetAwaiter().GetResult() == "false",
                TimeSpan.FromSeconds(4)),
            "La opción de música ambiental se guarda en el perfil");
        audio.PlayByUser();
        Check(!audio.IsPlaying, "Sin lista propia ni música ambiental no suena nada");

        // the ambient music belongs to Console: leaving it stops the music, and the desktop does not play it
        audio.AmbientMusicEnabled = true;
        Check(await AmbientWaitAsync(() => audio.IsPlaying && audio.CurrentTrack is { IsAmbient: true }, TimeSpan.FromSeconds(8)),
            "Volver a activar la música ambiental en Console la inicia");
        audio.LeaveConsole();
        Check(await AmbientWaitAsync(() => !audio.IsPlaying && audio.CurrentTrack is null, TimeSpan.FromSeconds(2)),
            "Al cerrar Console la música ambiental se detiene");
        audio.PlayByUser();
        Check(!audio.IsPlaying && audio.CurrentTrack is null, "En escritorio la música ambiental no se reproduce");
        audio.StartAmbientWhenReady();
        Check(await AmbientWaitAsync(() => audio.IsPlaying && audio.CurrentTrack is { IsAmbient: true }, TimeSpan.FromSeconds(8)),
            "Al volver a Console la música ambiental arranca de nuevo");

        // focus loss closes the player, blocks spurious reactivation and video-end resume while unfocused, and resumes on real focus return
        var appFocused = true;
        audio.SetApplicationFocusProbe(() => appFocused);
        appFocused = false;
        audio.SetApplicationFocused(false);
        Check(!audio.IsPlaying && AmbientField<object?>(audio, "_player") is null,
            "Al perder foco o minimizar, la música de Console se detiene y cierra el reproductor");
        audio.SetApplicationFocused(true);
        Check(!audio.IsPlaying && AmbientField<object?>(audio, "_player") is null,
            "Una reactivación espuria mientras la app sigue sin foco real no reanuda la música");
        using (audio.SuspendForVideo()) { }
        Check(!audio.IsPlaying && AmbientField<object?>(audio, "_player") is null,
            "Terminar un vídeo en segundo plano mientras la app sigue sin foco no reanuda la música");
        appFocused = true;
        audio.SetApplicationFocused(true);
        Check(await AmbientWaitAsync(() => audio.IsPlaying && AmbientField<object?>(audio, "_player") is not null, TimeSpan.FromSeconds(8)),
            "Al recuperar el foco real la música ambiental vuelve a sonar");

        // even without an explicit Deactivated event, the focus watchdog stops music if the app is no longer foreground
        appFocused = false;
        Check(await AmbientWaitAsync(() => !audio.IsPlaying && AmbientField<object?>(audio, "_player") is null, TimeSpan.FromSeconds(3)),
            "El vigilante de foco detiene y cierra la música si la app pierde foco sin evento de ventana");
        appFocused = true;
        audio.SetApplicationFocused(true);
        Check(await AmbientWaitAsync(() => audio.IsPlaying && AmbientField<object?>(audio, "_player") is not null, TimeSpan.FromSeconds(8)),
            "Tras detenerse por el vigilante de foco, la música se reanuda al volver el foco");
        audio.SetApplicationFocusProbe(null);

        audio.LeaveConsole();
        await audio.AddMusicFilesAsync([calm.Path]);
        audio.PlayByUser();
        Check(await AmbientWaitAsync(() => audio.GetPlaybackProgress().Duration > TimeSpan.Zero,
                TimeSpan.FromSeconds(8)), "La barra obtiene la duracion de una pista importada");
        audio.Seek(TimeSpan.FromSeconds(30));
        Check(await AmbientWaitAsync(() => audio.GetPlaybackProgress().Position >= TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(4)), "La barra permite saltar a otro punto de la cancion");
        audio.PauseByUser();
        var pausedAt = audio.GetPlaybackProgress().Position;
        await Task.Delay(300);
        Check(Math.Abs((audio.GetPlaybackProgress().Position - pausedAt).TotalSeconds) < 0.2,
            "El progreso queda quieto durante la pausa");
        audio.PlayByUser();
        Check(await AmbientWaitAsync(() => audio.GetPlaybackProgress().Position > pausedAt + TimeSpan.FromSeconds(0.15),
                TimeSpan.FromSeconds(5)), "Reproducir retoma la cancion desde donde se pauso");
        audio.PauseByUser();
        audio.Seek(TimeSpan.FromSeconds(60));
        audio.PlayByUser();
        Check(await AmbientWaitAsync(() => audio.GetPlaybackProgress().Position > TimeSpan.FromSeconds(60.15),
                TimeSpan.FromSeconds(5)), "Reproducir retoma la posicion elegida durante la pausa");
        audio.StopByUser();
        Check(await AmbientWaitAsync(() => audio.GetPlaybackProgress().Position < TimeSpan.FromSeconds(0.2),
                TimeSpan.FromSeconds(4)), "Detener reinicia el progreso");

        // Starting music on Desktop and then entering Console must stop the Desktop music cleanly.
        audio.PlayByUser();
        Check(await AmbientWaitAsync(() => audio.IsPlaying && AmbientField<object?>(audio, "_player") is not null,
                TimeSpan.FromSeconds(8)), "La música arranca en escritorio antes de entrar en consola");
        audio.EnterConsole();
        Check(!audio.IsPlaying && AmbientField<object?>(audio, "_player") is null
                && audio.GetPlaybackProgress().Position == TimeSpan.Zero,
            "Al entrar en modo consola se detiene la música iniciada en el escritorio");
        audio.StartAmbientWhenReady();
        Check(!audio.IsPlaying,
            "Con lista propia, entrar en modo consola mantiene la música detenida hasta que el usuario la inicie");

    }
}
