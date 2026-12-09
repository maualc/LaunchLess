using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Media;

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
