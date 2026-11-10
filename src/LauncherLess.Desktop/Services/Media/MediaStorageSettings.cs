using LauncherLess.Desktop.Infrastructure;
using System.IO;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Media;

public static class MediaStorageSettings
{
    public const string RootPreference = "media.storageRoot";
    public const string ManagedRootsPreference = "media.storageRoots";
    public const long DefaultMaximumAssetBytes = 512L * 1024 * 1024;
    public const long DefaultMaximumCacheBytes = 2L * 1024 * 1024 * 1024;

    public static string DefaultRoot(LibraryStore store) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!, "Media", "Library");

    public static Task<string> GetRootAsync(LibraryStore store, CancellationToken ct = default) => Task.Run(async () =>
    {
        var saved = await store.GetPreferenceAsync(RootPreference, ct);
        return string.IsNullOrWhiteSpace(saved) ? DefaultRoot(store) : saved;
    }, ct);

    public static Task<IReadOnlyList<string>> GetManagedRootsAsync(LibraryStore store, CancellationToken ct = default) => Task.Run(async () =>
    {
        var roots = new List<string> { DefaultRoot(store) };
        try
        {
            var saved = await store.GetPreferenceAsync(ManagedRootsPreference, ct);
            if (!string.IsNullOrWhiteSpace(saved) && JsonSerializer.Deserialize<string[]>(saved) is { } values)
                roots.AddRange(values);
        }
        catch (JsonException) { }
        roots.Add(await GetRootAsync(store, ct));
        return (IReadOnlyList<string>)roots.Select(NormalizeRoot).Where(path => path is not null).Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(64).ToArray();
    }, ct);

    public static Task SetRootAsync(LibraryStore store, string root, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Selecciona una carpeta absoluta.", nameof(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("La carpeta seleccionada no existe.");
        _ = new MediaFileStore(new MediaStorageOptions(full, DefaultMaximumAssetBytes, DefaultMaximumCacheBytes));
        MediaFileStore.ValidateStorageRoot(full);
        var roots = await GetManagedRootsAsync(store, ct);
        var updatedRoots = roots.Append(full).Select(NormalizeRoot).Where(path => path is not null).Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(64).ToArray();
        await store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RootPreference] = full,
            [ManagedRootsPreference] = JsonSerializer.Serialize(updatedRoots)
        }, ct);
    }, ct);

    public static async Task<MediaFileStore> CreateStoreAsync(LibraryStore store, CancellationToken ct = default, MediaWorkQueue? jobs = null) =>
        new(new MediaStorageOptions(await GetRootAsync(store, ct), DefaultMaximumAssetBytes, DefaultMaximumCacheBytes), jobs);

    private static string? NormalizeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return null;
            return full;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }
}
