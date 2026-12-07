using System.IO;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop.Services;

/// <summary>WPF adapter around <see cref="SteamAvatarSyncCore"/>.</summary>
internal static class SteamAvatarSyncService
{
    public const string FollowSteamAvatarKey = SteamAvatarSyncCore.FollowSteamAvatarKey;
    public const string LastCheckUtcKey = SteamAvatarSyncCore.LastCheckUtcKey;
    public const string LastSourceKey = SteamAvatarSyncCore.LastSourceKey;
    public const string AvatarFrameKey = SteamAvatarSyncCore.AvatarFrameKey;

    public static Task<bool> IsFollowingSteamAvatarAsync(LibraryStore store, string profileId, CancellationToken ct = default) =>
        SteamAvatarSyncCore.IsFollowingSteamAvatarAsync(store, profileId, ct);

    public static Task SetFollowSteamAvatarAsync(LibraryStore store, string profileId, bool enabled, string? sourceMarker = null, CancellationToken ct = default) =>
        SteamAvatarSyncCore.SetFollowSteamAvatarAsync(store, profileId, enabled, sourceMarker, ct);

    public static Task<string?> GetAvatarFramePathAsync(LibraryStore store, string profileId, CancellationToken ct = default) =>
        SteamAvatarSyncCore.GetAvatarFramePathAsync(store, profileId, ct);

    public static Task SetAvatarFrameAsync(LibraryStore store, string profileId, string? frameFullPath, CancellationToken ct = default) =>
        SteamAvatarSyncCore.SetAvatarFrameAsync(store, profileId, frameFullPath, ct);

    public static Task<bool> SyncIfDueAsync(
        LibraryStore store,
        LocalProfileInfo profile,
        MediaSettingsSnapshot mediaPolicy,
        SteamCommunityItemCatalog? catalog = null,
        string? steamRootOverride = null,
        TimeProvider? timeProvider = null,
        bool force = false,
        CancellationToken ct = default) =>
        SteamAvatarSyncCore.SyncIfDueAsync(
            store,
            profile,
            mediaPolicy,
            token => new SteamCredentialStore(store).GetConnectedSteamIdAsync(token),
            steamId => SteamInstallationScanner.AccountAvatarCache(steamId, steamRootOverride),
            validGif => LocalProfileAvatarWriter.SaveAnimatedAsync(store, profile, profile.Name, validGif, crop: null),
            async bytes =>
            {
                var bitmap = DecodeFrozen(bytes);
                if (bitmap is null) return false;
                await LocalProfileAvatarWriter.SaveStillAsync(store, profile, profile.Name, bitmap).ConfigureAwait(false);
                return true;
            },
            ControllerWindow.AnimatedAvatarFile,
            catalog,
            timeProvider,
            force,
            ct);

    private static BitmapSource? DecodeFrozen(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or FileFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}
