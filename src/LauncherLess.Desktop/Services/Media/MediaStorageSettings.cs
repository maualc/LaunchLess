using LauncherLess.Desktop.Infrastructure;
using System.IO;

namespace LauncherLess.Desktop.Services.Media;

public static class MediaStorageSettings
{
    public const string RootPreference = "media.storageRoot";
    public const long DefaultMaximumAssetBytes = 512L * 1024 * 1024;
    public const long DefaultMaximumCacheBytes = 2L * 1024 * 1024 * 1024;

    public static string DefaultRoot(LibraryStore store) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!, "Media", "Library");

    public static Task<string> GetRootAsync(LibraryStore store, CancellationToken ct = default) => Task.Run(async () =>
    {
        var saved = await store.GetPreferenceAsync(RootPreference, ct);
        return string.IsNullOrWhiteSpace(saved) ? DefaultRoot(store) : saved;
    }, ct);

    public static Task SetRootAsync(LibraryStore store, string root, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Selecciona una carpeta absoluta.", nameof(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("La carpeta seleccionada no existe.");
        _ = new MediaFileStore(new MediaStorageOptions(full, DefaultMaximumAssetBytes, DefaultMaximumCacheBytes));
        MediaFileStore.ValidateStorageRoot(full);
        await store.SetPreferenceAsync(RootPreference, full, ct);
    }, ct);

    public static async Task<MediaFileStore> CreateStoreAsync(LibraryStore store, CancellationToken ct = default) =>
        new(new MediaStorageOptions(await GetRootAsync(store, ct), DefaultMaximumAssetBytes, DefaultMaximumCacheBytes));
}
