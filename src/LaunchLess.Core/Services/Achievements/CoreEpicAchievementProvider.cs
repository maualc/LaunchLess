using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Cross-platform Epic Games achievement provider delegating to <see cref="EpicApiClient"/> and <see cref="EpicSessionManager"/>.
/// </summary>
public sealed class CoreEpicAchievementProvider(EpicApiClient api, EpicSessionManager sessions) : ICoreAchievementProvider
{
    public string Provider => "Epic";

    public bool CanHandle(GameCopy copy) => string.Equals(copy.Store, Provider, StringComparison.Ordinal);

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (string.IsNullOrWhiteSpace(copy.ProviderNamespace))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "This Epic copy does not have an achievement namespace yet. Refresh the Epic catalog and try again.");

        EpicSession session;
        try
        {
            session = await sessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        }
        catch (EpicApiException ex)
        {
            throw MapEpicException(ex);
        }

        AchievementSyncSnapshot snapshot;
        try
        {
            snapshot = await api.GetAchievementSnapshotAsync(session, copy.ProviderNamespace, ct).ConfigureAwait(false);
        }
        catch (EpicApiException ex) when (ex.Failure == EpicFailure.Authentication)
        {
            try
            {
                var renewed = await sessions.GetValidAsync(forceRenewal: true, ct: ct, rejectedAccessToken: session.AccessToken).ConfigureAwait(false);
                if (!string.Equals(renewed.AccountId, session.AccountId, StringComparison.Ordinal))
                    throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                        "The Epic account changed during achievement synchronization.");
                snapshot = await api.GetAchievementSnapshotAsync(renewed, copy.ProviderNamespace, ct).ConfigureAwait(false);
            }
            catch (EpicApiException retryEx)
            {
                throw MapEpicException(retryEx);
            }
        }
        catch (EpicApiException ex)
        {
            throw MapEpicException(ex);
        }

        var current = await sessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        if (!string.Equals(current.AccountId, session.AccountId, StringComparison.Ordinal))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                "The Epic account changed during achievement synchronization.");

        return snapshot;
    }

    private static CoreAchievementProviderException MapEpicException(EpicApiException ex) => ex.Failure switch
    {
        EpicFailure.Authentication => new(AchievementSyncFailureKind.Authentication, ex.Message, ex),
        EpicFailure.Permission => new(AchievementSyncFailureKind.Permission, ex.Message, ex),
        EpicFailure.RateLimited => new(AchievementSyncFailureKind.RateLimited, ex.Message, ex),
        EpicFailure.Service => new(AchievementSyncFailureKind.ServiceUnavailable, ex.Message, ex),
        EpicFailure.Storage => new(AchievementSyncFailureKind.Storage, ex.Message, ex),
        _ => new(AchievementSyncFailureKind.Protocol, ex.Message, ex)
    };
}
