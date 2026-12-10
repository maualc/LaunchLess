using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Cross-platform Steam achievement provider:
/// 1) Steam Web API (when API key is configured)
/// 2) Authenticated Steam Community SSR page (when web session cookies are stored)
/// 3) Public Steam Community XML fallback (when only SteamID64 is available / public profile)
/// All snapshots are enriched with global rarity via <see cref="CoreSteamAchievementRarity"/>.
/// </summary>
public sealed class CoreSteamAchievementProvider(
    CoreSteamIntegrationService steam,
    CoreSteamCredentialStore credentials,
    CoreSteamCommunityAchievementClient community) : ICoreAchievementProvider
{
    public string Provider => "Steam";

    public bool CanHandle(GameCopy copy) => string.Equals(copy.Store, Provider, StringComparison.Ordinal);

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (!uint.TryParse(copy.ExternalId, out var appId) || appId == 0)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "The selected Steam copy does not have a valid AppID.");

        var activeMethod = await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false);
        CoreSteamWebSession? webSession = null;
        try { webSession = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        string? apiKey = null;
        try { apiKey = await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var steamId = await credentials.GetConnectedSteamIdAsync(ct).ConfigureAwait(false);
        var webSessionCanRead = webSession?.AchievementsAvailable == true;

        // 1. Prefer Web API key when available for the active account.
        if (!string.IsNullOrWhiteSpace(apiKey) && CoreSteamCredentialStore.IsValidSteamId64(steamId))
        {
            try
            {
                var apiSnapshot = await steam.GetAchievementSnapshotAsync(copy, apiKey, steamId!, ct).ConfigureAwait(false);
                var currentId = await credentials.GetConnectedSteamIdAsync(ct).ConfigureAwait(false);
                if (!string.Equals(currentId, steamId, StringComparison.Ordinal))
                    throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                        "The Steam profile changed during achievement synchronization.");
                return apiSnapshot;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or FormatException)
            {
                // Fall through to Community HTML / public XML fallback if available.
                if (!webSessionCanRead && !CoreSteamCredentialStore.IsValidSteamId64(steamId))
                    throw WrapException(ex);
            }
        }

        // 2. Authenticated Steam Community SSR page (works for private profiles when web session cookies exist).
        if (webSessionCanRead && webSession is not null
            && (string.IsNullOrWhiteSpace(steamId) || string.Equals(steamId, webSession.AccountId, StringComparison.Ordinal)))
        {
            var communitySnapshot = await community.GetAchievementSnapshotAsync(webSession, appId, ct).ConfigureAwait(false);
            await EnsureSameWebSessionAsync(webSession, activeMethod, ct).ConfigureAwait(false);
            return communitySnapshot;
        }

        // 3. Public Steam Community XML fallback (no API key or cookies required for public profiles).
        if (CoreSteamCredentialStore.IsValidSteamId64(steamId))
        {
            var xmlSnapshot = await community.GetPublicXmlAchievementSnapshotAsync(steamId!, appId, ct).ConfigureAwait(false);
            var currentId = await credentials.GetConnectedSteamIdAsync(ct).ConfigureAwait(false);
            if (!string.Equals(currentId, steamId, StringComparison.Ordinal))
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "The Steam profile changed during achievement synchronization.");
            return xmlSnapshot;
        }

        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
            "Connect Steam from Connections to sync achievements.");
    }

    private async Task EnsureSameWebSessionAsync(CoreSteamWebSession expected, string? expectedMethod, CancellationToken ct)
    {
        var current = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false);
        var currentMethod = await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false);
        if (current is null
            || !string.Equals(current.AccountId, expected.AccountId, StringComparison.Ordinal)
            || !string.Equals(current.ProfileId, expected.ProfileId, StringComparison.Ordinal)
            || !string.Equals(currentMethod, expectedMethod, StringComparison.Ordinal))
        {
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                "The Steam account changed during achievement synchronization.");
        }
    }

    private static CoreAchievementProviderException WrapException(Exception ex) => ex switch
    {
        CoreSteamConnectionRequiredException => new(AchievementSyncFailureKind.Authentication, ex.Message, ex),
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => new(AchievementSyncFailureKind.RateLimited, ex.Message, ex),
        HttpRequestException => new(AchievementSyncFailureKind.ServiceUnavailable, ex.Message, ex),
        _ => new(AchievementSyncFailureKind.Protocol, ex.Message, ex)
    };
}
