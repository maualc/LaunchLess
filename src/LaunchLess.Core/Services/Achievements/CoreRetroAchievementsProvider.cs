using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services.Emulation;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Adapts <see cref="CrossPlatformRetroAchievementsService"/> to the cross-platform achievement sync pipeline.
/// </summary>
public sealed class CoreRetroAchievementsProvider(CrossPlatformRetroAchievementsService retroAchievements)
    : ICoreAchievementTargetProvider, ICoreAchievementTitleDiscoverySource, ICoreAchievementIdentityService
{
    private readonly ConcurrentDictionary<string, AchievementProgressSnapshot> _pendingProgress = new(StringComparer.Ordinal);

    public string Provider => "RetroAchievements";

    public async Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct = default)
    {
        try
        {
            return await retroAchievements.ValidateIdentityAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public Task DisconnectAsync(CancellationToken ct = default) =>
        retroAchievements.DisconnectAsync(ct);

    public async Task<IReadOnlyList<AchievementTarget>> DiscoverTitlesAsync(AchievementAccount account, CancellationToken ct = default)
    {
        try
        {
            return await retroAchievements.DiscoverRecentTitlesAsync(account, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = CacheKey(context);
        _pendingProgress.TryRemove(key, out _);

        try
        {
            var (catalog, progress) = await retroAchievements.ReadGameSnapshotsAsync(context, ct).ConfigureAwait(false);
            _pendingProgress[key] = progress;
            return catalog;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public Task<AchievementProgressSnapshot> ReadProgressAsync(
        AchievementSyncContext context,
        AchievementCatalogSnapshot catalog,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = CacheKey(context);
        if (_pendingProgress.TryRemove(key, out var progress))
            return Task.FromResult(progress);

        return ReadFreshProgressAsync(context, ct);
    }

    private async Task<AchievementProgressSnapshot> ReadFreshProgressAsync(AchievementSyncContext context, CancellationToken ct)
    {
        try
        {
            var (_, progress) = await retroAchievements.ReadGameSnapshotsAsync(context, ct).ConfigureAwait(false);
            return progress;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    private static string CacheKey(AchievementSyncContext context) =>
        $"{context.Account.ExternalAccountId}\0{context.Target.ScopeId}\0{context.Mode}";

    private static CoreAchievementProviderException WrapException(Exception ex) => ex switch
    {
        CoreAchievementProviderException existing => existing,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            new(AchievementSyncFailureKind.Authentication, ex.Message, ex),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            new(AchievementSyncFailureKind.RateLimited, ex.Message, ex),
        HttpRequestException =>
            new(AchievementSyncFailureKind.ServiceUnavailable, ex.Message, ex),
        IOException =>
            new(AchievementSyncFailureKind.Network, ex.Message, ex),
        InvalidOperationException when ex.Message.Contains("Connect a RetroAchievements", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("identity changed", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("account changed", StringComparison.OrdinalIgnoreCase) =>
            new(AchievementSyncFailureKind.Authentication, ex.Message, ex),
        _ => new(AchievementSyncFailureKind.Protocol, ex.Message, ex)
    };
}
