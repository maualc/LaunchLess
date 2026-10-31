namespace LauncherLess.Desktop.Services;

internal static class StartupDiagnostics
{
    public static void ReportFailure(Exception error)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LauncherLess", "Logs", "startup-error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Keep only the latest failure; startup failures must not grow an unbounded log.
            File.WriteAllText(path, $"{DateTimeOffset.UtcNow:O}{Environment.NewLine}{error}");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
        {
            path = "(The diagnostic log could not be written.)";
        }
        System.Windows.MessageBox.Show("LauncherLess could not finish starting. Your library has been kept.\n\n" + path,
            "LauncherLess", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
    }
}
