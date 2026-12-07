namespace LaunchLess.Desktop.Services;

internal static class StartupDiagnostics
{
    public static void ReportFailure(Exception error)
    {
        var path = Path.Combine(Infrastructure.AppDataPaths.LogsRoot, "startup-error.log");
        var message = CreateFailureMessage(error, path, (file, text) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        });
        if (Infrastructure.AppDataPaths.IsPortable)
        {
            DialogService.Show(LocalizationService.FormatKey("PortableStartupFailed", error.Message),
                LocalizationService.TranslateKey("PortableMode"), AppDialogButtons.OK, AppDialogKind.Error);
        }
        else
            System.Windows.MessageBox.Show(message, "LaunchLess", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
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
        return "LaunchLess could not finish starting. Your library has been kept.\n\n" + path;
    }
}
