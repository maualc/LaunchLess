using LauncherLess.Desktop.Services.Media;

internal static partial class Program
{
    private static async Task RunAudioChecksAsync()
    {
        var state = new AudioPlaybackStateMachine();
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.GameLaunch, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video) && state.IsInterrupted,
            "Cerrar un vídeo no reanuda música mientras continúa el lanzamiento de una partida");
        Check(state.End(AudioInterruptionReason.GameLaunch) && !state.IsInterrupted,
            "La música se reanuda al terminar la última interrupción si estaba activa antes");

        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.FocusLoss, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.FocusLoss) && state.End(AudioInterruptionReason.Video),
            "El orden de regreso de foco y cierre de vídeo no altera la reanudación pendiente");

        state.Begin(AudioInterruptionReason.GameLaunch, musicWasPlaying: true);
        state.CancelAutomaticResume();
        Check(!state.End(AudioInterruptionReason.GameLaunch),
            "Una pausa manual cancela la reanudación automática tras la partida");
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video),
            "La música no se inicia al cerrar un vídeo si antes estaba detenida");

        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video) && state.End(AudioInterruptionReason.Video),
            "Vídeos superpuestos liberan por separado sus pausas de audio");
        Check(AudioPlaybackCoordinator.IsSupportedMusicPath("theme.mp3")
            && AudioPlaybackCoordinator.IsSupportedMusicPath("theme.flac")
            && !AudioPlaybackCoordinator.IsSupportedMusicPath("launcher.exe"),
            "La lista local acepta formatos de audio admitidos y rechaza ejecutables");
        Check(AudioPlaybackCoordinator.NormalizeVolume(-10) == 0
            && AudioPlaybackCoordinator.NormalizeVolume(130) == 100
            && AudioPlaybackCoordinator.NormalizeVolume(double.NaN) == 50,
            "Los controles de volumen permanecen dentro del rango válido");
        Check(AudioPlaybackCoordinator.DefaultMusicVolume == 50,
            "El volumen de la música es 50 % por defecto");
        Check(Math.Abs(AmbientIntro.Level(40, AmbientIntro.Factor) - 50) < 1e-9 && AmbientIntro.Level(100, AmbientIntro.Factor) == 100
            && AmbientIntro.Level(0, AmbientIntro.Factor) == 0 && AmbientIntro.Level(40, 1) == 40,
            "Al entrar la música ambiental sube de 40 a 50 %, sin pasar de 100 ni sonar si está a 0");
        Check(AmbientIntro.FactorAt(0) == AmbientIntro.Factor && Math.Abs(AmbientIntro.FactorAt(1) - 1) < 1e-9
            && Enumerable.Range(0, 20).All(step => AmbientIntro.FactorAt(step / 20d) >= AmbientIntro.FactorAt((step + 1) / 20d))
            && Math.Abs(AmbientIntro.Level(40, AmbientIntro.FactorAt(1)) - 40) < 1e-9 && AmbientIntro.FactorAt(double.NaN) == 1,
            "El volumen baja de forma progresiva hasta el valor elegido por el usuario");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("audio.music.volume", "35");
        var firstProfile = await library.Store.GetActiveLocalProfileIdAsync();
        var secondProfile = await library.Store.CreateLocalProfileAsync("Audio settings profile");
        await library.Store.SwitchLocalProfileAsync(secondProfile.Id);
        Check(await library.Store.GetPreferenceAsync("audio.music.volume") is null,
            "Las preferencias de música pertenecen al perfil local activo");
        await library.Store.SetPreferenceAsync("audio.music.volume", "80");
        await library.Store.SetProfilePreferenceAsync(firstProfile, "audio.music.volume", "42");
        Check(await library.Store.GetPreferenceAsync("audio.music.volume") == "80",
            "Guardar el audio para un perfil concreto no modifica el perfil activo");
        await library.Store.SwitchLocalProfileAsync(firstProfile);
        var firstProfileAudio = await library.Store.GetProfilePreferencesAsync(firstProfile, ["audio.music.volume"]);
        Check(firstProfileAudio["audio.music.volume"] == "42",
            "Las lecturas por perfil recuperan sus preferencias aunque cambie el perfil activo");

        var ambient = AmbientMusicCatalog.Options;
        Check(ambient.Count == 2 && ambient[0].Id == AmbientMusicCatalog.DefaultId && ambient[1].Id == "contemplation",
            "La música ambiental ofrece Calm Ambient como base y Contemplation como alternativa");
        Check(ambient.All(option => option.IsAvailable),
            "Las dos pistas ambientales se copian junto a la aplicación");
        Check(AmbientMusicCatalog.Resolve(null) == ambient[0] && AmbientMusicCatalog.Resolve("borrada") == ambient[0]
            && AmbientMusicCatalog.Resolve("contemplation") == ambient[1],
            "Una pista ambiental desconocida vuelve a Calm Ambient");
        Check(AmbientMusicCatalog.LoopLength(ambient[0].Path, TimeSpan.FromSeconds(208)) == TimeSpan.FromSeconds(189)
            && AmbientMusicCatalog.LoopLength(ambient[1].Path, TimeSpan.FromSeconds(120)) == TimeSpan.FromSeconds(120)
            && AmbientMusicCatalog.LoopLength(ambient[0].Path, TimeSpan.FromSeconds(100)) == TimeSpan.FromSeconds(100)
            && AmbientMusicCatalog.LoopLength("otra.mp3", TimeSpan.FromSeconds(208)) == TimeSpan.FromSeconds(208),
            "El bucle de Calm Ambient se cierra donde acaba la música, antes de su cola en silencio");
        Check(ambient.All(option => option.ToTrack().IsAmbient && AudioPlaybackCoordinator.IsSupportedMusicPath(option.Path)),
            "Las pistas ambientales se reproducen como música marcada para bucle");

        var length = TimeSpan.FromSeconds(210);
        var fade = AmbientLoop.CrossfadeLength(length);
        Check(fade == TimeSpan.FromSeconds(8) && AmbientLoop.CrossfadeLength(TimeSpan.FromSeconds(20)) == TimeSpan.FromSeconds(5)
            && AmbientLoop.CrossfadeLength(TimeSpan.Zero) == TimeSpan.Zero,
            "El fundido del bucle dura 8 s y se acorta en pistas muy cortas");
        Check(!AmbientLoop.ShouldPrepare(TimeSpan.FromSeconds(13), fade) && AmbientLoop.ShouldPrepare(TimeSpan.FromSeconds(12), fade)
            && !AmbientLoop.ShouldStart(TimeSpan.FromSeconds(9), fade) && AmbientLoop.ShouldStart(TimeSpan.FromSeconds(8), fade),
            "La siguiente copia se prepara 4 s antes de que empiece el fundido");
        var start = AmbientLoop.Gains(0);
        var middle = AmbientLoop.Gains(.5);
        var end = AmbientLoop.Gains(1);
        Check(start == (0, 1) && Math.Abs(end.Incoming - 1) < 1e-9 && Math.Abs(end.Outgoing) < 1e-9
            && Math.Abs(middle.Incoming - middle.Outgoing) < 1e-9,
            "El fundido entra desde silencio y deja salir el final por completo");
        Check(Enumerable.Range(0, 21).All(step =>
            {
                var (incoming, outgoing) = AmbientLoop.Gains(step / 20d);
                return Math.Abs(incoming * incoming + outgoing * outgoing - 1) < 1e-9;
            }) && AmbientLoop.Gains(double.NaN) == (0, 1) && AmbientLoop.Gains(7) == AmbientLoop.Gains(1),
            "La potencia total del fundido es constante y tolera valores fuera de rango");

        Check(ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "El audio considera la app en foco solo con ventana activa, visible, sin minimizar y en primer plano");
        Check(!ApplicationAudioFocus.Evaluate(false, 100, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "Sin ventana WPF visible, activa y sin minimizar el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 100, 99, 42, foregroundVisible: true, foregroundMinimized: false),
            "Si otra aplicación está en primer plano el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 0, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "Sin ventana en primer plano el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: true, foregroundMinimized: true)
            && !ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: false, foregroundMinimized: false),
            "Una ventana minimizada u oculta en Win32 no cuenta como foco para la música");
    }
}
