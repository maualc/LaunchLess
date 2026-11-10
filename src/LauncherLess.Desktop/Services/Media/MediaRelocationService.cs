using LauncherLess.Desktop.Infrastructure;
using System.IO;

namespace LauncherLess.Desktop.Services.Media;

public sealed record MediaRelocationResult(int Copied, int AlreadyInFolder, int Unavailable, IReadOnlyList<string> PreviousFolders);

public sealed class MediaRelocationService(LibraryStore store)
{
    public Task<MediaRelocationResult> CopyExistingAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => CopyExistingCoreAsync(cancellationToken), cancellationToken);

    private async Task<MediaRelocationResult> CopyExistingCoreAsync(CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(await MediaStorageSettings.GetRootAsync(store, ct)));
        var destination = new MediaFileStore(new MediaStorageOptions(root, MediaStorageSettings.DefaultMaximumAssetBytes, MediaStorageSettings.DefaultMaximumCacheBytes));
        var snapshot = await store.GetManagedMediaForRelocationAsync(ct);
        var updates = new List<MediaLocationUpdate>(); var unchanged = 0; var unavailable = 0;
        var previousFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var originals = Path.Combine(root, "Originals");
        foreach (var asset in snapshot.Assets)
        {
            ct.ThrowIfCancellationRequested();
            if (asset.Availability != MediaAvailability.LocalReady || string.IsNullOrWhiteSpace(asset.LocalPath)
                || string.IsNullOrWhiteSpace(asset.ContentHash) || !File.Exists(asset.LocalPath))
            {
                unavailable++;
                continue;
            }
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(asset.LocalPath)), originals, StringComparison.OrdinalIgnoreCase))
            {
                unchanged++;
                continue;
            }
            var copied = await destination.ImportLocalAsync(asset.LocalPath, asset.Kind, MediaStorageKind.Managed, ct);
            if (!string.Equals(copied.ContentHash, asset.ContentHash, StringComparison.OrdinalIgnoreCase) || copied.LocalPath is null)
                throw new InvalidDataException("Un archivo multimedia cambió o está dañado; no se cambiaron las referencias.");
            updates.Add(new MediaLocationUpdate(asset.AssetId, asset.LocalPath, asset.ContentHash, copied.LocalPath));
            previousFolders.Add(Path.GetDirectoryName(Path.GetFullPath(asset.LocalPath))!);
        }
        await store.CommitMediaRelocationAsync(snapshot.Identity, root, updates, ct);
        return new MediaRelocationResult(updates.Count, unchanged, unavailable, previousFolders.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }
}
