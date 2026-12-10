namespace LaunchLess.Desktop.Services.Media;

internal static class MediaStorageLocation
{
    public const string RootPreference = "media.storageRoot";

    public static string DefaultRoot(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "Media", "Library");
}
