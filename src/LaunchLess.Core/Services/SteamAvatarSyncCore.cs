using System.Globalization;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Cross-platform Steam avatar synchronization ("Seguir mi avatar de Steam") and avatar frame preferences
/// shared by Windows (WPF) and Linux (Avalonia). Runs at most once every 24 hours automatically (or immediately
/// when forced), preferring the equipped animated avatar and falling back to the local <c>avatarcache</c> file.
/// </summary>
public static class SteamAvatarSyncCore
{
    public const string FollowSteamAvatarKey = "appearance.avatar.followSteam";
    public const string LastCheckUtcKey = "appearance.avatar.followSteamLastCheckUtc";
    public const string LastSourceKey = "appearance.avatar.followSteamSource";
    public const string AvatarFrameKey = "appearance.avatarFrame";

    public static readonly TimeSpan MinimumAutoSyncInterval = TimeSpan.FromHours(24);

    public static async Task<bool> IsFollowingSteamAvatarAsync(LibraryStore store, string profileId, CancellationToken ct = default) =>
        string.Equals(await store.GetLocalProfilePreferenceAsync(profileId, FollowSteamAvatarKey, ct).ConfigureAwait(false),
            "true", StringComparison.OrdinalIgnoreCase);

    public static Task SetFollowSteamAvatarAsync(LibraryStore store, string profileId, bool enabled, string? sourceMarker = null, CancellationToken ct = default)
    {
        var prefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FollowSteamAvatarKey] = enabled ? "true" : "false"
        };
        if (enabled)
        {
            prefs[LastCheckUtcKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(sourceMarker)) prefs[LastSourceKey] = sourceMarker;
        }
        return store.SetLocalProfilePreferencesAsync(profileId, prefs, ct);
    }

    public static async Task<string?> GetAvatarFramePathAsync(LibraryStore store, string profileId, CancellationToken ct = default)
    {
        var stored = await store.GetLocalProfilePreferenceAsync(profileId, AvatarFrameKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try
        {
            var full = Path.IsPathRooted(stored)
                ? Path.GetFullPath(stored)
                : Path.GetFullPath(Path.Combine(store.AppDataRoot, stored.Replace('/', Path.DirectorySeparatorChar)));
            return File.Exists(full) ? full : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    public static Task SetAvatarFrameAsync(LibraryStore store, string profileId, string? frameFullPath, CancellationToken ct = default)
    {
        var stored = "";
        if (!string.IsNullOrWhiteSpace(frameFullPath))
        {
            try
            {
                var root = Path.GetFullPath(store.AppDataRoot);
                var full = Path.GetFullPath(frameFullPath);
                stored = full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetRelativePath(root, full).Replace('\\', '/')
                    : full;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                stored = frameFullPath;
            }
        }
        return store.SetLocalProfilePreferencesAsync(profileId, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AvatarFrameKey] = stored
        }, ct);
    }

    /// <summary>Saves raw still avatar image bytes directly to the profile's avatar path (cross-platform).</summary>
    public static async Task SaveStillAvatarFileAsync(
        LibraryStore store,
        LocalProfileInfo profile,
        string name,
        byte[] imageBytes,
        AvatarCropMetadata? crop = null,
        CancellationToken ct = default)
    {
        var relative = LocalProfileAvatarStorage.RelativePathFor(profile.Id);
        var target = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = relative }, createPath: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, imageBytes, ct).ConfigureAwait(false);
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
        var animated = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = LocalProfileAvatarStorage.AnimatedRelativePathFor(profile.Id) });
        LocalProfileAvatarStorage.DeleteOtherFormat(store.AppDataRoot, profile, relative);
        AvatarCropMetadata.DeleteSidecar(animated);
        AvatarCropMetadata.SaveSidecar(target, crop);
        await store.UpdateLocalProfileIdentityAsync(profile.Id, name, relative, ct).ConfigureAwait(false);
    }

    /// <summary>Saves an animated GIF avatar file directly to the profile's animated avatar path (cross-platform).</summary>
    public static async Task SaveAnimatedAvatarFileAsync(
        LibraryStore store,
        LocalProfileInfo profile,
        string name,
        string sourceGifPath,
        AvatarCropMetadata? crop = null,
        CancellationToken ct = default)
    {
        var relative = LocalProfileAvatarStorage.AnimatedRelativePathFor(profile.Id);
        var target = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = relative }, createPath: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var bytes = await File.ReadAllBytesAsync(sourceGifPath, ct).ConfigureAwait(false);
        var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
        var still = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = LocalProfileAvatarStorage.RelativePathFor(profile.Id) });
        LocalProfileAvatarStorage.DeleteOtherFormat(store.AppDataRoot, profile, relative);
        AvatarCropMetadata.DeleteSidecar(still);
        AvatarCropMetadata.SaveSidecar(target, crop);
        await store.UpdateLocalProfileIdentityAsync(profile.Id, name, relative, ct).ConfigureAwait(false);
    }

    public static async Task<string?> ResolveBasicSteamIdAsync(LibraryStore store, CancellationToken ct = default)
    {
        var steamId = await store.GetPreferenceAsync("steam.id", ct).ConfigureAwait(false);
        if (IsValidSteamId64(steamId)) return steamId;
        var externalId = await store.GetActiveProviderAccountExternalIdAsync("Steam", ct).ConfigureAwait(false);
        return IsValidSteamId64(externalId) ? externalId : null;
    }

    private static bool IsValidSteamId64(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length is >= 15 and <= 20 && value.All(char.IsAsciiDigit);

    public static async Task<bool> SyncIfDueAsync(
        LibraryStore store,
        LocalProfileInfo profile,
        MediaSettingsSnapshot mediaPolicy,
        Func<CancellationToken, Task<string?>> getConnectedSteamIdAsync,
        Func<string, string?> findLocalAvatarCache,
        Func<string, Task> saveAnimatedGifAsync,
        Func<byte[], Task<bool>> saveStillBytesAsync,
        Func<string, string?>? validateGifFile = null,
        SteamCommunityItemCatalog? catalog = null,
        TimeProvider? timeProvider = null,
        bool force = false,
        CancellationToken ct = default)
    {
        if (!await IsFollowingSteamAvatarAsync(store, profile.Id, ct).ConfigureAwait(false))
            return false;

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (!force)
        {
            var lastCheckText = await store.GetLocalProfilePreferenceAsync(profile.Id, LastCheckUtcKey, ct).ConfigureAwait(false);
            if (DateTimeOffset.TryParse(lastCheckText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastCheck)
                && now - lastCheck < MinimumAutoSyncInterval)
                return false;
        }

        var steamId = await getConnectedSteamIdAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(steamId)) return false;

        var previousSource = await store.GetLocalProfilePreferenceAsync(profile.Id, LastSourceKey, ct).ConfigureAwait(false) ?? "";
        var updated = false;
        string? newSource = null;

        var allowOnline = mediaPolicy.Images.NetworkMode != MediaNetworkMode.Off && mediaPolicy.Images.AllowPersistentDownloads;
        SteamEquippedItems? equipped = null;
        var ownsCatalog = false;
        if (allowOnline)
        {
            if (catalog is null)
            {
                catalog = new SteamCommunityItemCatalog(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!);
                ownsCatalog = true;
            }
            try
            {
                equipped = await catalog.GetEquippedAsync(steamId, LocalizationService.SteamLanguage, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                equipped = null;
            }
        }

        try
        {
            if (equipped?.AnimatedAvatar is { GifFile: not null } animated && catalog is not null)
            {
                var sourceId = $"animated:{animated.AppId}:{animated.GifFile}";
                var gifPath = await catalog.DownloadAsync(animated, animated: true, ct).ConfigureAwait(false);
                var validGif = gifPath is null ? null
                    : validateGifFile is not null ? validateGifFile(gifPath)
                    : File.Exists(gifPath) && UserAvatarLibraryCore.HasGifHeader(await File.ReadAllBytesAsync(gifPath, ct).ConfigureAwait(false)) ? gifPath : null;
                if (validGif is not null)
                {
                    if (!string.Equals(previousSource, sourceId, StringComparison.Ordinal))
                    {
                        await saveAnimatedGifAsync(validGif).ConfigureAwait(false);
                        updated = true;
                    }
                    newSource = sourceId;
                }
            }
            else if (equipped is not null || !allowOnline)
            {
                var cachedFixed = findLocalAvatarCache(steamId);
                if (cachedFixed is not null && File.Exists(cachedFixed))
                {
                    var bytes = await File.ReadAllBytesAsync(cachedFixed, ct).ConfigureAwait(false);
                    var hash = UserAvatarLibraryCore.ComputeSha256(bytes);
                    var sourceId = $"fixed:{hash}";
                    if (!string.Equals(previousSource, sourceId, StringComparison.Ordinal)
                        || !string.Equals(profile.AvatarPath, LocalProfileAvatarStorage.RelativePathFor(profile.Id), StringComparison.Ordinal))
                    {
                        if (await saveStillBytesAsync(bytes).ConfigureAwait(false))
                            updated = true;
                    }
                    newSource = sourceId;
                }
            }
        }
        finally
        {
            if (ownsCatalog) catalog?.Dispose();
        }

        var prefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LastCheckUtcKey] = now.ToString("O", CultureInfo.InvariantCulture)
        };
        if (newSource is not null) prefs[LastSourceKey] = newSource;
        await store.SetLocalProfilePreferencesAsync(profile.Id, prefs, ct).ConfigureAwait(false);
        return updated;
    }
}
