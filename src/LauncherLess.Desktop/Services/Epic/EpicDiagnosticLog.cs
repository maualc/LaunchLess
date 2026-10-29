using LauncherLess.Desktop.Models.Epic;

namespace LauncherLess.Desktop.Services.Epic;

public enum EpicDiagnosticStage { Started, SessionReady, LibraryRead, CatalogRead, StoreMetadataUnavailable, InstallationsScanned, InventoryStored, StoreMetadataImported, Completed, Cancelled, Failed }

// Whitelisted fields only. Never accepts exception text, URLs, account IDs or tokens.
public sealed class EpicDiagnosticLog(string path)
{
    private static readonly object Gate = new();
    public void Write(string operation, EpicDiagnosticStage stage, EpicFailure? failure = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O}\t{operation}\t{stage}\t{failure?.ToString() ?? "-"}{Environment.NewLine}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
