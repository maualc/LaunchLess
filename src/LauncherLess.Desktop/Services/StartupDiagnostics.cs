namespace LauncherLess.Desktop.Services;

internal static class StartupDiagnostics
{
    public static void ReportFailure(Exception error)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LauncherLess", "Logs", "startup-error.log");
        var message = CreateFailureMessage(error, path, (file, text) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        });
        System.Windows.MessageBox.Show(message, "LauncherLess", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
    }

    internal static string CreateFailureMessage(Exception error, string path, Action<string, string> writeLog)
    {
        try
        {
            // Keep only the latest failure; startup failures must not grow an unbounded log.
            writeLog(path, $"{DateTimeOffset.UtcNow:O}{Environment.NewLine}{error}");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
        {
            path = "(The diagnostic log could not be written.)";
        }
        return "LauncherLess could not finish starting. Your library has been kept.\n\n" + path;
    }
}
