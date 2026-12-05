using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Desktop.Services.SaveGames.Cloud;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    public CloudSaveSyncCoordinator CreateCloudSaveSync(GameSaveSnapshotService snapshots, Func<long, bool> isGameActive)
        => new(_store, snapshots, isGameActive,
            [new LegendaryCloudSaveBackend(new CloudProfile(this, "Legendary"), _runner),
             new GogdlCloudSaveBackend(new CloudProfile(this, "Gogdl"), _runner)], useLinuxPaths: true);

    private sealed class CloudProfile(LinuxDownloadQueue queue, string engine) : ICloudEngineProfile
    {
        public async Task<bool> IsConnectedAsync(GameCopy copy, CancellationToken ct)
        {
            if (!CanDownload(copy)) return false;
            var account = await queue._store.GetActiveProviderAccountExternalIdAsync(copy.Store, ct).ConfigureAwait(false);
            if (account is null) return false;
            if (engine == "Gogdl")
                return IsGogProductId(copy.ExternalId)
                    && await queue._store.GetDownloadEngineProfileAccountIdAsync(engine, ct).ConfigureAwait(false) == account;
            if (!IsEpicAppName(copy.ExternalId)) return false;
            try { return (await queue._epic.GetValidAsync(ct: ct).ConfigureAwait(false)).AccountId == account; }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        public async Task<T> UseAsync<T>(GameCopy copy, Func<string, Task<T>> action, CancellationToken ct)
        {
            var account = await queue._store.GetActiveProviderAccountExternalIdAsync(copy.Store, ct).ConfigureAwait(false)
                ?? throw AccountRequired(copy.Store);
            return await queue._profiles.UseAsync(engine, account, directory =>
            {
                if (engine == "Legendary")
                    return queue._legendary.UseAsync(directory, account, () => action(directory), ct);
                if (GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json")) != account)
                    throw AccountRequired(copy.Store);
                return action(directory);
            }, ct).ConfigureAwait(false);
        }
    }

    private static bool IsEpicAppName(string name) =>
        name.Length is > 0 and <= 256 && !name.StartsWith('-') && !name.Any(char.IsControl);
}
