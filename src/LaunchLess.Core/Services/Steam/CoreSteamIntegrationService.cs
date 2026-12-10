using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Steam;

/// <summary>
/// Cross-platform Steam library, Family Sharing, playtime, and Store metadata integration service.
/// Persists snapshots directly into <see cref="LibraryStore"/> using the same schema and rules as WPF.
/// </summary>
public sealed class CoreSteamIntegrationService(
    LibraryStore store,
    CoreSteamWebApiClient api,
    CoreSteamCredentialStore? credentials = null)
{
    private const int MetadataImportBatchSize = 8;
    private readonly ConcurrentDictionary<(long GameId, uint AppId), SemaphoreSlim> _metadataLocks = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameMatchLocks = new();

    public Task<IReadOnlyList<SteamOwnedGame>> ReadApiLibraryAsync(string apiKey, string steamId, CancellationToken ct = default) =>
        api.GetOwnedGamesAsync(apiKey, steamId, ct);

    public Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken ct = default) =>
        api.FindExactAppIdByTitleAsync(title, ct);

    public Task<SteamStoreMetadata?> GetStoreMetadataAsync(uint appId, CancellationToken ct = default) =>
        api.GetStoreMetadataAsync(appId, ct);

    public Task<CoreSteamStoreAppDetails?> GetStoreAppDetailsAsync(uint appId, CancellationToken ct = default) =>
        api.GetStoreAppDetailsAsync(appId, ct);

    public async Task<SteamSyncReport> SyncLibraryAsync(
        string apiKey,
        string steamId,
        CancellationToken ct = default,
        IProgress<int>? progress = null)
    {
        ValidateCredentials(apiKey, steamId);
        progress?.Report(0);
        var games = await api.GetOwnedGamesAsync(apiKey, steamId, ct).ConfigureAwait(false);
        progress?.Report(25);
        return await ImportLibrarySnapshotAsync(games, steamId, ct, progress).ConfigureAwait(false);
    }

    public async Task<SteamSyncReport> SyncLibraryWithAccessTokenAsync(
        string accessToken,
        string steamId,
        CancellationToken ct = default,
        IProgress<int>? progress = null)
    {
        ValidateSteamId(steamId);
        progress?.Report(0);
        var games = await api.GetOwnedGamesWithAccessTokenAsync(accessToken, steamId, ct).ConfigureAwait(false);
        progress?.Report(25);
        return await ImportLibrarySnapshotAsync(games, steamId, ct, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// Syncs the Steam library using whichever credential (web session or Web API key) is currently saved.
    /// </summary>
    public async Task<SteamSyncReport> SyncConnectedLibraryAsync(
        CancellationToken ct = default,
        IProgress<int>? progress = null)
    {
        if (credentials is null)
            throw new InvalidOperationException("No Steam credential store was provided.");

        var method = await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false);
        CoreSteamWebSession? webSession = null;
        if (!string.Equals(method, "api", StringComparison.OrdinalIgnoreCase))
        {
            try { webSession = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }

        if (webSession is not null)
        {
            try
            {
                return await SyncLibraryWithAccessTokenAsync(webSession.AuthorizationToken, webSession.AccountId, ct, progress).ConfigureAwait(false);
            }
            catch (CoreSteamConnectionRequiredException) when (string.Equals(method, "web", StringComparison.OrdinalIgnoreCase))
            {
                // Fall back to API key if one is saved for the same SteamID.
                var fallbackKey = await TryReadApiKeyAsync(ct).ConfigureAwait(false);
                var fallbackId = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fallbackKey) && !string.IsNullOrWhiteSpace(fallbackId) && string.Equals(fallbackId, webSession.AccountId, StringComparison.Ordinal))
                    return await SyncLibraryAsync(fallbackKey, fallbackId, ct, progress).ConfigureAwait(false);
                throw;
            }
        }

        if (string.Equals(method, "web", StringComparison.OrdinalIgnoreCase))
            throw new CoreSteamConnectionRequiredException("Steam web session needs reconnection. Sign in to Steam again.");

        var apiKey = await TryReadApiKeyAsync(ct).ConfigureAwait(false);
        var steamId = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(steamId))
            throw new CoreSteamConnectionRequiredException("Connect Steam from Connections to sync your library.");

        return await SyncLibraryAsync(apiKey, steamId, ct, progress).ConfigureAwait(false);
    }

    public async Task<SteamSyncReport> ImportLibrarySnapshotAsync(
        IReadOnlyList<SteamOwnedGame> games,
        string steamId,
        CancellationToken ct = default,
        IProgress<int>? progress = null)
    {
        var report = await SaveLibrarySnapshotAsync(games, steamId, ct).ConfigureAwait(false);
        progress?.Report(50);
        return await EnrichLibraryMetadataAsync(report, ct, progress).ConfigureAwait(false);
    }

    public async Task<SteamSyncReport> SaveLibrarySnapshotAsync(
        IReadOnlyList<SteamOwnedGame> games,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateSteamId(steamId);
        var report = await store.UpsertSteamGamesAsync(games, steamId, ct).ConfigureAwait(false);
        await store.EnsureAchievementAccountAsync(new AchievementAccount("Steam", steamId, steamId), ct).ConfigureAwait(false);
        return report;
    }

    public async Task<SteamSyncReport> EnrichLibraryMetadataAsync(
        SteamSyncReport report,
        CancellationToken ct = default,
        IProgress<int>? progress = null,
        int batchSize = MetadataImportBatchSize)
    {
        var steamTargets = await store.GetStoreMetadataImportTargetsAsync("Steam", batchSize, ct).ConfigureAwait(false);
        var nonSteamBudget = steamTargets.Count < batchSize
            ? batchSize - steamTargets.Count
            : Math.Min(4, Math.Max(1, batchSize / 2));
        var nonSteamTargets = await store.GetNonSteamMetadataImportTargetsAsync(nonSteamBudget, ct).ConfigureAwait(false);
        if (nonSteamTargets.Count > 0 && steamTargets.Count + nonSteamTargets.Count > batchSize)
            steamTargets = steamTargets.Take(Math.Max(1, batchSize - nonSteamTargets.Count)).ToArray();

        var totalWork = Math.Max(1, steamTargets.Count + nonSteamTargets.Count);
        var updated = 0;
        var finished = 0;

        await Parallel.ForEachAsync(
            steamTargets,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (target, token) =>
            {
                if (await EnsureSteamStoreMetadataAsync(target.GameId, target.ExternalId, token, requireSteamCopy: true).ConfigureAwait(false))
                    Interlocked.Increment(ref updated);
                progress?.Report(50 + Interlocked.Increment(ref finished) * 50 / totalWork);
            }).ConfigureAwait(false);

        await Parallel.ForEachAsync(
            nonSteamTargets,
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
            async (target, token) =>
            {
                if (await EnsureSteamStoreMetadataForNonSteamTargetAsync(target, token).ConfigureAwait(false))
                    Interlocked.Increment(ref updated);
                progress?.Report(50 + Interlocked.Increment(ref finished) * 50 / totalWork);
            }).ConfigureAwait(false);

        progress?.Report(100);
        var pending = (await store.GetStoreMetadataImportTargetsAsync("Steam", 1, ct).ConfigureAwait(false)).Count > 0
            || (await store.GetNonSteamMetadataImportTargetsAsync(1, ct).ConfigureAwait(false)).Count > 0;
        return report with { MetadataGamesUpdated = updated, HasPendingMetadata = pending };
    }

    public async Task<int> EnrichPendingStoreMetadataAsync(CancellationToken ct = default, int batchSize = MetadataImportBatchSize)
    {
        var emptyReport = new SteamSyncReport(0, 0, 0, 0);
        var enriched = await EnrichLibraryMetadataAsync(emptyReport, ct, progress: null, batchSize: batchSize).ConfigureAwait(false);
        return enriched.MetadataGamesUpdated;
    }

    public async Task<(uint? AppId, bool Updated)> EnsureSteamStoreMetadataForGameAsync(
        Game game,
        GameCopy? selectedCopy = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var resolved = await ResolveSteamAppIdAsync(game, selectedCopy, ct).ConfigureAwait(false);
        if (resolved is not { } match)
            return (null, false);

        var updated = await EnsureSteamStoreMetadataAsync(
            game.Id,
            match.AppId.ToString(CultureInfo.InvariantCulture),
            ct,
            requireSteamCopy: match.HasSteamCopy).ConfigureAwait(false);
        return (match.AppId, updated);
    }

    public async Task<(uint AppId, bool HasSteamCopy)?> ResolveSteamAppIdAsync(
        Game game,
        GameCopy? selectedCopy = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (selectedCopy is { Store: "Steam", IsRetired: false }
            && selectedCopy.GameId == game.Id
            && TryParseAppId(selectedCopy.ExternalId, out var selectedAppId))
        {
            return (selectedAppId, true);
        }

        var activeSteamIds = game.SourceCopies
            .Where(copy => copy.Store == "Steam" && !copy.IsRetired)
            .Select(copy => copy.ExternalId)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        if (activeSteamIds.Length == 1 && TryParseAppId(activeSteamIds[0], out var copyAppId))
            return (copyAppId, true);

        var candidates = CollectTitleCandidates(game, selectedCopy);
        var matched = await ResolveNonSteamAppIdAsync(game.Id, candidates, ct).ConfigureAwait(false);
        return matched is { } appId ? (appId, false) : null;
    }

    public async Task<bool> EnsureSteamStoreMetadataAsync(
        long gameId,
        string externalId,
        CancellationToken ct = default,
        bool requireSteamCopy = true)
    {
        if (!TryParseAppId(externalId, out var appId))
            return false;

        var gate = _metadataLocks.GetOrAdd((gameId, appId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var appIdText = appId.ToString(CultureInfo.InvariantCulture);
            if (!await store.IsStoreMetadataImportDueAsync(gameId, "Steam", appIdText, ct).ConfigureAwait(false)
                && (await store.GetPreferenceAsync("controller.support.Steam." + appIdText, ct).ConfigureAwait(false) is not null
                    || await store.GetPreferenceAsync("controller.backfill.Steam." + appIdText, ct).ConfigureAwait(false) is not null))
            {
                return false;
            }

            await store.SetPreferenceAsync("controller.backfill.Steam." + appIdText, "true", ct).ConfigureAwait(false);

            SteamStoreMetadata? metadata;
            try
            {
                metadata = await api.GetStoreMetadataAsync(appId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "Steam", appIdText, "Unavailable", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
                return false;
            }

            if (metadata is null)
            {
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "Steam", appIdText, "NoStoreData", TimeSpan.FromDays(30), ct).ConfigureAwait(false);
                return false;
            }

            return await store.SaveSteamStoreMetadataAsync(gameId, metadata, ct, requireSteamCopy).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(
        GameCopy copy,
        string apiKey,
        string steamId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ValidateCredentials(apiKey, steamId);
        if (copy.Store != "Steam" || !TryParseAppId(copy.ExternalId, out var appId))
            throw new InvalidOperationException("The selected copy does not have a valid Steam AppID.");
        return await api.GetAchievementSnapshotAsync(apiKey, steamId, appId, ct).ConfigureAwait(false);
    }

    public async Task<int> SyncAchievementsAsync(
        long gameId,
        uint appId,
        string apiKey,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateCredentials(apiKey, steamId);
        var achievements = await api.GetAchievementsAsync(apiKey, steamId, appId, ct).ConfigureAwait(false);
        await store.SaveSteamAchievementsAsync(gameId, appId, achievements, ct).ConfigureAwait(false);
        return achievements.Count(a => a.IsUnlocked);
    }

    public static void ValidateCredentials(string apiKey, string steamId)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Enter your Steam Web API key.");
        if (apiKey.Length > 256 || apiKey.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("The Steam Web API key format is invalid.");
        ValidateSteamId(steamId);
    }

    public static void ValidateSteamId(string steamId)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(steamId))
            throw new InvalidOperationException("Enter a valid 17-digit SteamID64.");
    }

    private async Task<string?> TryReadApiKeyAsync(CancellationToken ct)
    {
        if (credentials is null)
            return null;
        try { return await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    private async Task<bool> EnsureSteamStoreMetadataForNonSteamTargetAsync(NonSteamMetadataImportTarget target, CancellationToken ct)
    {
        uint appId;
        if (TryParseAppId(target.ResolvedSteamAppId, out var existingAppId))
        {
            appId = existingAppId;
        }
        else
        {
            var candidates = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(target.SourceTitle)) candidates.Add(target.SourceTitle);
            if (!string.IsNullOrWhiteSpace(target.Title)) candidates.Add(target.Title);
            if (await ResolveNonSteamAppIdAsync(target.GameId, candidates, ct).ConfigureAwait(false) is not { } resolved)
                return false;
            appId = resolved;
        }

        return await EnsureSteamStoreMetadataAsync(target.GameId, appId.ToString(CultureInfo.InvariantCulture), ct, requireSteamCopy: false).ConfigureAwait(false);
    }

    private async Task<uint?> ResolveNonSteamAppIdAsync(long gameId, IReadOnlyList<string> titleCandidates, CancellationToken ct)
    {
        var gate = _gameMatchLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await store.GetResolvedSteamAppIdAsync(gameId, ct).ConfigureAwait(false) is { } persisted)
                return persisted;

            if (titleCandidates.Count == 0)
                return null;
            var matchKey = SteamStoreAppSearchService.NormalizeTitle(titleCandidates[0]);
            if (matchKey.Length == 0)
                return null;

            if (!await store.IsSteamTitleMatchDueAsync(gameId, matchKey, ct).ConfigureAwait(false))
                return null;

            uint? matchedAppId;
            try
            {
                matchedAppId = await api.FindAppIdByTitlesAsync(titleCandidates, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "SteamMatch", matchKey, "Unavailable", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
                return null;
            }

            if (matchedAppId is null)
            {
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "SteamMatch", matchKey, "NoSteamMatch", TimeSpan.FromDays(7), ct).ConfigureAwait(false);
                return null;
            }

            return matchedAppId;
        }
        finally
        {
            gate.Release();
        }
    }

    private static IReadOnlyList<string> CollectTitleCandidates(Game game, GameCopy? selectedCopy)
    {
        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var normalized = SteamStoreAppSearchService.NormalizeTitle(value);
            if (normalized.Length == 0 || !seen.Add(normalized)) return;
            result.Add(value.Trim());
        }

        if (selectedCopy is { IsRetired: false } && selectedCopy.GameId == game.Id)
            Add(selectedCopy.SourceTitle);
        Add(game.Title);
        foreach (var copy in game.SourceCopies)
        {
            if (!copy.IsRetired)
                Add(copy.SourceTitle);
        }
        return result;
    }

    private static bool TryParseAppId(string? externalId, out uint appId)
    {
        appId = 0;
        return !string.IsNullOrWhiteSpace(externalId)
            && uint.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId > 0;
    }
}
