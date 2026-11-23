using LauncherLess.Desktop.Services.Media;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    // Console's synthesized interface sounds: what each one is made of, the cached files, and that they really play.
    private static int RunUiSoundChecks()
    {
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckUiSoundsAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} interface sound checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task CheckUiSoundsAsync()
    {
        var sounds = Enum.GetValues<UiSound>();
        var rendered = sounds.ToDictionary(sound => sound, UiSoundSynth.Render);
        Check(rendered.Values.All(samples => samples.Length > 0 && samples.All(float.IsFinite)),
            "Cada sonido de Console se sintetiza sin valores inválidos");
        Check(rendered.Values.All(samples => samples.Max(Math.Abs) is > .3f and <= .61f),
            "Todos los sonidos quedan a un nivel parecido, sin saturar");
        double Seconds(UiSound sound) => rendered[sound].Length / (double)UiSoundSynth.SampleRate;
        Check(Seconds(UiSound.Navigate) <= .12 && Seconds(UiSound.Key) <= .45 && Seconds(UiSound.Confirm) <= .75 && Seconds(UiSound.Back) <= .7,
            "Moverse, teclear, confirmar y volver son sonidos breves");
        Check(sounds.All(sound => Math.Abs(rendered[sound][^1]) < .01f), "Los sonidos terminan en silencio, sin chasquidos");
        Check(UiSoundSynth.Render(UiSound.Confirm).SequenceEqual(rendered[UiSound.Confirm]), "La síntesis es siempre igual");
        // Approved by ear (2026-11-18): these sounds must stay exactly as they are. Change a hash only with a new approval.
        string Fingerprint(UiSound sound) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(UiSoundSynth.ToWave(rendered[sound])))[..12].ToLowerInvariant();
        Check(Fingerprint(UiSound.Navigate) == "3efc7f9c9d3c", "El sonido aprobado de moverse no ha cambiado");
        Check(Fingerprint(UiSound.SignIn) == "ecec9ca3ec47", "El sonido aprobado de elegir perfil no ha cambiado");
        Check(Fingerprint(UiSound.Back) == "6ce90d4ecfc7", "El sonido aprobado de volver no ha cambiado");
        var wave = UiSoundSynth.ToWave(rendered[UiSound.Navigate]);
        Check(wave.Length == 44 + rendered[UiSound.Navigate].Length * 2 && System.Text.Encoding.ASCII.GetString(wave, 0, 4) == "RIFF"
            && BitConverter.ToInt32(wave, 24) == UiSoundSynth.SampleRate, "Los sonidos se guardan como WAV PCM de 16 bits");
        Check(UiSoundTiming.MinimumGap(UiSound.Navigate) < UiSoundTiming.MinimumGap(UiSound.Confirm)
            && sounds.All(sound => UiSoundTiming.Gain(sound) is > 0 and <= 1),
            "Moverse admite repeticiones rápidas y cada sonido tiene su volumen relativo");

        var folder = Path.Combine(Path.GetTempPath(), "LauncherLess.Checks", "UiSounds-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "confirm-old.wav"), [1, 2, 3]);
            var files = UiSoundFiles.Write(folder);
            var again = UiSoundFiles.Write(folder);
            Check(files.Count == sounds.Length && files.All(file => File.Exists(file.Path))
                && files.Select(file => file.Path).SequenceEqual(again.Select(file => file.Path))
                && Directory.GetFiles(folder).Length == sounds.Length,
                "Los sonidos se escriben una vez en caché, con nombre según su contenido, y se borran los antiguos");
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch { } }

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var audio = new AudioPlaybackCoordinator(library.Store);
        await audio.LoadAsync();
        Check(audio.UiSoundsEnabled && audio.UiSoundVolume == AudioPlaybackCoordinator.DefaultUiSoundVolume && audio.UiSoundVolume == 40,
            "Los sonidos de Console están activados por defecto al 40 %");
        var players = AmbientField<Dictionary<UiSound, MediaPlayer>>(audio, "_uiPlayers");
        audio.PlayUiSound(UiSound.Confirm);
        await Task.Delay(400);
        Check(players.Count == 0, "Fuera de Console no se prepara ni suena ningún sonido");

        audio.EnterConsole();
        Check(await AmbientWaitAsync(() => players.Count == sounds.Length, TimeSpan.FromSeconds(10)), "Al abrir Console se preparan los sonidos");
        await Task.Delay(500);
        var confirm = players[UiSound.Confirm];
        audio.PlayUiSound(UiSound.Confirm);
        Check(await AmbientWaitAsync(() => confirm.Position > TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(3))
                && Math.Abs(confirm.Volume - .4 * UiSoundTiming.Gain(UiSound.Confirm)) < .01,
            "Confirmar suena de verdad al volumen de interfaz");
        var played = AmbientField<Dictionary<UiSound, long>>(audio, "_uiLastPlayed");
        audio.SetApplicationFocused(false);
        audio.PlayUiSound(UiSound.Navigate);
        Check(!played.ContainsKey(UiSound.Navigate), "Con otra aplicación delante los sonidos de Console no suenan");
        audio.PlayUiSound(UiSound.Ready);
        Check(played.ContainsKey(UiSound.Ready), "El aviso de juego listo suena aunque el juego esté delante");
        audio.SetApplicationFocused(true);
        audio.PlayUiSound(UiSound.Navigate);
        var first = played[UiSound.Navigate];
        audio.PlayUiSound(UiSound.Navigate);
        Check(played[UiSound.Navigate] == first, "Dos movimientos casi a la vez suenan una sola vez");
        audio.LeaveConsole();
        audio.PlayUiSound(UiSound.Back);
        Check(!played.ContainsKey(UiSound.Back), "Al cerrar Console los sonidos dejan de sonar");
    }
}
