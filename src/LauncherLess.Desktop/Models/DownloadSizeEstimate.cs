namespace LauncherLess.Desktop.Models;

/// <summary>
/// Engine-reported sizes are deliberately split by meaning. A transfer estimate is
/// never treated as the amount of free disk space an installation requires.
/// </summary>
public sealed record DownloadSizeEstimate(
    long? DownloadBytes,
    long? InstalledBytes,
    long? TemporaryBytes,
    long? RequiredFreeBytes,
    string? AffectedVolume,
    bool IsExact,
    bool? IsContentLanguageSupported = null,
    string? Note = null)
{
    public static DownloadSizeEstimate Unknown(string? note = null) =>
        new(null, null, null, null, null, false, null, note);
}
