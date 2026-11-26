using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Models;

public enum MusicTrackDisplayNameMode
{
    Clean = 0,
    FileName = 1,
    Custom = 2
}

public sealed record LocalMusicTrack(
    string Path,
    string Title,
    bool IsAmbient = false,
    MusicTrackDisplayNameMode DisplayNameMode = MusicTrackDisplayNameMode.Clean,
    string? CustomTitle = null,
    string? CleanTitle = null,
    string? FileNameTitle = null)
{
    public string ResolvedCleanTitle => string.IsNullOrWhiteSpace(CleanTitle) ? Title : CleanTitle;
    public string ResolvedFileNameTitle => string.IsNullOrWhiteSpace(FileNameTitle) ? Title : FileNameTitle;
    public bool IsAvailable => File.Exists(Path);
    public string AvailabilityLabel => IsAvailable ? Title : Title + " · " + LocalizationService.TranslateKey("AudioMissingFile");
}
