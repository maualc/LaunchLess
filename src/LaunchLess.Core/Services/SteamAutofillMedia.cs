namespace LaunchLess.Desktop.Services;

public sealed record SteamAutofillMedia(
    uint AppId,
    string? LocalBackgroundPath,
    string? BackgroundSourceUrl,
    string? LocalLogoPath,
    string? LogoSourceUrl,
    string? LocalCoverPath = null)
{
    public bool HasArtwork => !string.IsNullOrWhiteSpace(LocalCoverPath)
        || !string.IsNullOrWhiteSpace(LocalBackgroundPath)
        || !string.IsNullOrWhiteSpace(LocalLogoPath);
}
