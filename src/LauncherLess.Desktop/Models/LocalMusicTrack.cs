using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Models;

public sealed record LocalMusicTrack(string Path, string Title)
{
    public bool IsAvailable => File.Exists(Path);
    public string AvailabilityLabel => IsAvailable ? Title : Title + " · " + LocalizationService.TranslateKey("AudioMissingFile");
}
