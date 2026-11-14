using System.IO;

namespace LauncherLess.Desktop.Services.Media;

// A short trace of how a trailer playing as Console's background starts, changes state and ends, written to
// %LOCALAPPDATA%\LauncherLess\Logs\trailer-preview.log. It holds technical events only (no game names or accounts) and is kept
// small: past 256 KB the file moves to trailer-preview.log.previous. A failure to write is never an error for the player.
internal static class TrailerPreviewLog
{
    private const long MaximumBytes = 256 * 1024;
    private static readonly object Gate = new();

    // set by the checks so their runs don't write into the real log
    internal static string? DirectoryOverride { get; set; }

    public static void Write(string message)
    {
        try
        {
            var directory = DirectoryOverride
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "Logs");
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "trailer-preview.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaximumBytes) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }
}
