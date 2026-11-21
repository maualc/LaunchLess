using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;

namespace LauncherLess.Desktop.Services.Media;

/// <summary>Timing and loudness of each interface sound relative to the interface volume.</summary>
public static class UiSoundTiming
{
    /// <summary>The same cue asked for again within this time plays once (moving fast through a list, a press seen twice).</summary>
    public static TimeSpan MinimumGap(UiSound sound) => sound switch
    {
        UiSound.Navigate => TimeSpan.FromMilliseconds(45),
        UiSound.Key => TimeSpan.FromMilliseconds(30),
        _ => TimeSpan.FromMilliseconds(90)
    };

    public static double Gain(UiSound sound) => sound switch
    {
        UiSound.Navigate => 0.7,
        UiSound.Launch => 0.75,
        UiSound.Section => 0.8,
        UiSound.SignIn or UiSound.Ready => 0.9,
        _ => 0.85
    };
}

/// <summary>
/// The synthesized sounds written once as WAV files in the application cache, named after their content, so the media player
/// can open them and a change in the synthesis replaces them.
/// </summary>
internal static class UiSoundFiles
{
    public static string Folder => Path.Combine(AppDataPaths.ApplicationRoot, "Cache", "UiSounds");

    public static IReadOnlyList<(UiSound Sound, string Path)> Write() => Write(Folder);

    public static IReadOnlyList<(UiSound Sound, string Path)> Write(string folder)
    {
        Directory.CreateDirectory(folder);
        var files = new List<(UiSound, string)>();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sound in Enum.GetValues<UiSound>())
        {
            var wave = UiSoundSynth.ToWave(UiSoundSynth.Render(sound));
            var hash = Convert.ToHexString(SHA256.HashData(wave))[..12].ToLowerInvariant();
            var path = Path.Combine(folder, sound.ToString().ToLowerInvariant() + "-" + hash + ".wav");
            if (!File.Exists(path) || new FileInfo(path).Length != wave.Length)
            {
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, wave);
                File.Move(temporary, path, overwrite: true);
            }
            keep.Add(path);
            files.Add((sound, path));
        }
        foreach (var old in Directory.EnumerateFiles(folder, "*.wav"))
        {
            if (keep.Contains(old)) continue;
            try { File.Delete(old); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return files;
    }
}
