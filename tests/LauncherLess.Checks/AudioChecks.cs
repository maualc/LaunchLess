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
            && AudioPlaybackCoordinator.NormalizeVolume(double.NaN) == 70,
            "Los controles de volumen permanecen dentro del rango válido");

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
    }
}
