using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RetroAchievementsSyncSummary(
    string DisplayName,
    string AccountId,
    string Mode,
    int RecentGamesCount,
    int IndexedHashesCount);

public sealed record RetroAchievementsGameProgressResult(
    int RaGameId,
    string Title,
    int TotalAchievements,
    int SoftcoreUnlocked,
    int HardcoreUnlocked,
    bool IsMainSet,
    bool IsEligibleForCompletion,
    AchievementSyncSummary SoftcoreSummary,
    AchievementSyncSummary HardcoreSummary);

/// <summary>
/// Cross-platform RetroAchievements Web API service and encrypted credential store
/// (Secret Service on Linux, DPAPI on Windows via <see cref="ISecretProtector"/>).
/// Supports account validation, Softcore/Hardcore preference, game progress sync,
/// console ROM hash index caching, catalog search, and manual/hash ROM linking in <see cref="LibraryStore"/>.
/// </summary>
public sealed class CrossPlatformRetroAchievementsService(HttpClient http, LibraryStore store, ISecretProtector protector)
{
    public static readonly Uri ApiKeysUri = new("https://retroachievements.org/settings");
    private static readonly Uri ApiBase = new("https://retroachievements.org/API/");
    private const string ProviderName = "RetroAchievements";
    private const string SecretPurpose = "RetroAchievementsCredential/v1";
    private const string UserPref = "achievements.retroachievements.username";
    private const string KeyPref = "achievements.retroachievements.apiKey.protected";
    private const string AccountIdPref = "achievements.retroachievements.accountId";
    private const string ModePref = "achievements.retroachievements.mode";

    public async Task<AchievementAccount> ConnectAsync(string userName, string apiKey, CancellationToken ct = default)
    {
        var cleanUser = userName?.Trim() ?? "";
        var cleanKey = apiKey?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(cleanUser) || string.IsNullOrWhiteSpace(cleanKey))
            throw new ArgumentException("Enter both your RetroAchievements username and Web API key.");

        using var doc = await GetAsync("API_GetUserProfile.php", cleanKey, [("u", cleanUser)], ct).ConfigureAwait(false);
        var accountId = ReadString(doc.RootElement, "ULID");
        var displayName = ReadString(doc.RootElement, "User");
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(displayName))
            throw new InvalidOperationException("RetroAchievements could not validate the username or Web API key.");

        var protectedKey = await ProtectAsync(cleanKey, ct).ConfigureAwait(false);
        await store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [UserPref] = displayName,
            [KeyPref] = protectedKey,
            [AccountIdPref] = accountId
        }, ct).ConfigureAwait(false);

        var account = new AchievementAccount(ProviderName, accountId, displayName);
        await store.EnsureAchievementAccountAsync(account, ct).ConfigureAwait(false);
        return account;
    }

    public async Task<AchievementAccount?> GetSavedAccountAsync(CancellationToken ct = default)
    {
        var user = await store.GetPreferenceAsync(UserPref, ct).ConfigureAwait(false);
        var key = await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false);
        var id = await store.GetPreferenceAsync(AccountIdPref, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(id))
            return null;
        return new AchievementAccount(ProviderName, id, user);
    }

    public async Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct = default)
    {
        var (saved, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
        using var profileDoc = await GetAsync("API_GetUserProfile.php", apiKey, [("u", saved.DisplayName)], ct).ConfigureAwait(false);
        var actualId = ReadString(profileDoc.RootElement, "ULID");
        var actualName = ReadString(profileDoc.RootElement, "User");
        if (string.IsNullOrWhiteSpace(actualId) || !string.Equals(actualId, saved.ExternalAccountId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(actualName))
            throw new InvalidOperationException("RetroAchievements identity changed. Reconnect your account.");
        return new AchievementAccount(ProviderName, actualId, actualName);
    }

    public async Task<string> GetPreferredModeAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(ModePref, ct).ConfigureAwait(false);
        return string.Equals(saved, AchievementMode.Hardcore, StringComparison.OrdinalIgnoreCase)
            ? AchievementMode.Hardcore
            : AchievementMode.Softcore;
    }

    public Task SetPreferredModeAsync(string mode, CancellationToken ct = default)
    {
        var normalized = string.Equals(mode, AchievementMode.Hardcore, StringComparison.OrdinalIgnoreCase)
            ? AchievementMode.Hardcore
            : AchievementMode.Softcore;
        return store.SetPreferenceAsync(ModePref, normalized, ct);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await store.DisconnectAchievementProviderAsync(ProviderName, ct).ConfigureAwait(false);
        await store.DeletePreferencesAsync([UserPref, KeyPref, AccountIdPref], ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AchievementTarget>> DiscoverRecentTitlesAsync(
        AchievementAccount account,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var (saved, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
        if (!string.Equals(saved.ExternalAccountId, account.ExternalAccountId, StringComparison.Ordinal))
            throw new InvalidOperationException("RetroAchievements account changed during discovery.");

        using var summary = await GetAsync("API_GetUserSummary.php", apiKey,
            [("u", account.ExternalAccountId), ("g", "100"), ("a", "0")], ct).ConfigureAwait(false);
        if (!TryGet(summary.RootElement, "RecentlyPlayed", out var recent) || recent.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("RetroAchievements response did not contain RecentlyPlayed history.");

        var result = new List<AchievementTarget>();
        foreach (var game in recent.EnumerateArray())
        {
            var id = ReadNumber(game, "GameID");
            var title = ReadString(game, "Title");
            if (id is null or <= 0 || string.IsNullOrWhiteSpace(title))
                continue;

            var system = ReadString(game, "ConsoleID") ?? ReadString(game, "ConsoleName") ?? "";
            var idText = id.Value.ToString(CultureInfo.InvariantCulture);
            result.Add(new AchievementTarget(ProviderName, idText, idText, system, title, SourceKind: "Remote"));
        }

        return result;
    }

    /// <summary>
    /// Ensures the hash index for <paramref name="consoleId"/> is cached in <see cref="LibraryStore"/>.
    /// Returns the number of hashes written when refreshed, or 0 if already cached and fresh.
    /// </summary>
    public async Task<int> EnsureConsoleIndexCachedAsync(
        int consoleId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (consoleId <= 0)
            return 0;

        if (!forceRefresh)
        {
            var cachedAt = await store.GetRetroAchievementsConsoleCacheTimestampAsync(consoleId, ct).ConfigureAwait(false);
            if (cachedAt is not null && cachedAt.Value > DateTimeOffset.UtcNow.AddDays(-7))
                return 0;
        }

        var (_, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
        using var listDoc = await GetAsync("API_GetGameList.php", apiKey,
            [("i", consoleId.ToString(CultureInfo.InvariantCulture)), ("f", "0"), ("h", "1")], ct).ConfigureAwait(false);
        var entries = ParseGameList(consoleId, listDoc.RootElement);
        await store.SaveRetroAchievementsHashIndexAsync(consoleId, entries, ct).ConfigureAwait(false);
        return entries.Count;
    }

    /// <summary>
    /// Looks up a ROM MD5 hash in the cached console index, refreshing the console index first if needed.
    /// </summary>
    public async Task<IReadOnlyList<RetroAchievementsHashEntry>> LookupByHashAsync(
        int consoleId,
        string md5Hash,
        CancellationToken ct = default)
    {
        if (consoleId <= 0 || string.IsNullOrWhiteSpace(md5Hash))
            return [];

        if (await store.GetRetroAchievementsConsoleCacheTimestampAsync(consoleId, ct).ConfigureAwait(false) is null
            && await GetSavedAccountAsync(ct).ConfigureAwait(false) is not null)
        {
            try { await EnsureConsoleIndexCachedAsync(consoleId, forceRefresh: false, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Could not populate RA hash index for console {consoleId}.", ex);
            }
        }

        return await store.LookupRetroAchievementsByHashAsync(consoleId, md5Hash, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches RetroAchievements games in the local console index, automatically fetching the index if empty and connected.
    /// </summary>
    public async Task<IReadOnlyList<RetroAchievementsCatalogGame>> SearchGamesInConsoleIndexAsync(
        int consoleId,
        string query,
        CancellationToken ct = default,
        int limit = 40)
    {
        if (consoleId > 0
            && await store.GetRetroAchievementsConsoleCacheTimestampAsync(consoleId, ct).ConfigureAwait(false) is null
            && await GetSavedAccountAsync(ct).ConfigureAwait(false) is not null)
        {
            await EnsureConsoleIndexCachedAsync(consoleId, forceRefresh: false, ct).ConfigureAwait(false);
        }

        return await store.SearchRetroAchievementsCatalogAsync(consoleId > 0 ? consoleId : null, query ?? "", limit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Links an emulated game copy to a RetroAchievements game (either via automatic hash match or manual user selection).
    /// </summary>
    public async Task LinkCopyToRetroAchievementsGameAsync(
        long copyId,
        int raGameId,
        string? matchedHash,
        CancellationToken ct = default)
    {
        if (copyId <= 0)
            throw new ArgumentOutOfRangeException(nameof(copyId));
        if (raGameId <= 0)
            throw new ArgumentOutOfRangeException(nameof(raGameId));

        var raGameIdText = raGameId.ToString(CultureInfo.InvariantCulture);
        var romMeta = await store.GetRomCopyMetadataAsync(copyId, ct).ConfigureAwait(false);
        var consoleId = romMeta?.RaConsoleId ?? 0;

        string? title = null;
        string? coverUrl = null;
        var platformVariant = consoleId > 0 ? consoleId.ToString(CultureInfo.InvariantCulture) : (romMeta?.SystemKey ?? "");

        if (!string.IsNullOrWhiteSpace(matchedHash) && consoleId > 0)
        {
            var hashMatches = await store.LookupRetroAchievementsByHashAsync(consoleId, matchedHash, ct).ConfigureAwait(false);
            var exact = hashMatches.FirstOrDefault(item => string.Equals(item.RaGameId, raGameIdText, StringComparison.Ordinal));
            if (exact is not null)
            {
                title = exact.Title;
                coverUrl = exact.BoxArtUrl ?? exact.ImageIconUrl;
                platformVariant = exact.RaConsoleId.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            var catalogMatches = await store.SearchRetroAchievementsCatalogAsync(
                consoleId > 0 ? consoleId : null,
                raGameIdText,
                limit: 10,
                ct: ct).ConfigureAwait(false);
            var exact = catalogMatches.FirstOrDefault(item => string.Equals(item.RaGameId, raGameIdText, StringComparison.Ordinal));
            if (exact is not null)
            {
                title = exact.Title;
                coverUrl = exact.BoxArtUrl ?? exact.ImageIconUrl;
                platformVariant = exact.RaConsoleId.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (string.IsNullOrWhiteSpace(title) && await GetSavedAccountAsync(ct).ConfigureAwait(false) is { } saved)
        {
            try
            {
                var (_, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
                using var doc = await GetAsync("API_GetGameInfoAndUserProgress.php", apiKey,
                    [("u", saved.ExternalAccountId), ("g", raGameIdText), ("a", "1")], ct).ConfigureAwait(false);
                title = ReadString(doc.RootElement, "Title");
                coverUrl = BuildMediaUrl(ReadString(doc.RootElement, "ImageBoxArt"))
                    ?? BuildMediaUrl(ReadString(doc.RootElement, "ImageIcon"));
                var apiConsole = ReadNumber(doc.RootElement, "ConsoleID");
                if (apiConsole is > 0)
                    platformVariant = apiConsole.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Could not fetch metadata for RA game {raGameIdText} while linking.", ex);
            }
        }

        var matchSource = string.IsNullOrWhiteSpace(matchedHash) ? "UserConfirmed" : "HashMatch";
        await store.BindRomToRetroAchievementsAsync(
            copyId,
            raGameIdText,
            string.IsNullOrWhiteSpace(title) ? $"RA #{raGameIdText}" : title.Trim(),
            platformVariant,
            coverUrl,
            matchSource,
            ct).ConfigureAwait(false);
    }

    public Task UnlinkCopyAsync(long copyId, CancellationToken ct = default)
    {
        if (copyId <= 0)
            throw new ArgumentOutOfRangeException(nameof(copyId));
        return store.UnbindRomRetroAchievementsAsync(copyId, ct);
    }

    /// <summary>
    /// Reads official achievements and both Softcore and Hardcore progress for a RetroAchievements game
    /// via <c>API_GetGameInfoAndUserProgress.php</c> and persists them into <see cref="LibraryStore"/>
    /// respecting LaunchLess's single-platinum rule for main official non-empty sets.
    /// </summary>
    public async Task<RetroAchievementsGameProgressResult> SyncGameProgressAsync(
        long gameId,
        long copyId,
        int raGameId,
        CancellationToken ct = default)
    {
        if (raGameId <= 0)
            throw new ArgumentOutOfRangeException(nameof(raGameId));

        var (saved, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
        var raGameIdText = raGameId.ToString(CultureInfo.InvariantCulture);
        var existingTarget = copyId > 0
            ? await store.GetRetroAchievementsTargetForCopyAsync(copyId, ct).ConfigureAwait(false)
            : null;

        using var doc = await GetAsync("API_GetGameInfoAndUserProgress.php", apiKey,
            [("u", saved.ExternalAccountId), ("g", raGameIdText), ("a", "1")], ct).ConfigureAwait(false);

        var parsed = ParseGameInfoAndUserProgress(doc.RootElement, raGameIdText, saved, LocalizationService.CurrentCode);

        var platformVariant = !string.IsNullOrWhiteSpace(existingTarget?.PlatformVariant)
            ? existingTarget.PlatformVariant
            : parsed.ConsoleIdText;
        var title = !string.IsNullOrWhiteSpace(parsed.Title) ? parsed.Title : (existingTarget?.Title ?? $"RA #{raGameIdText}");

        var target = new AchievementTarget(
            ProviderName,
            raGameIdText,
            raGameIdText,
            platformVariant,
            title,
            gameId > 0 ? gameId : existingTarget?.GameId,
            copyId > 0 ? copyId : existingTarget?.GameCopyId,
            existingTarget?.AssociationRevision ?? 0,
            SourceKind: existingTarget?.SourceKind ?? "Remote",
            SetRole: parsed.Catalog.SetRole,
            IsOfficialSet: parsed.Catalog.IsOfficialSet,
            EligibleForCompletion: parsed.Catalog.EligibleForCompletion);

        var softcoreContext = await store.GetAchievementSyncContextAsync(target, AchievementMode.Softcore, parsed.Catalog.Locale, ct).ConfigureAwait(false);
        var hardcoreContext = await store.GetAchievementSyncContextAsync(target, AchievementMode.Hardcore, parsed.Catalog.Locale, ct).ConfigureAwait(false);

        var softcoreSnapshot = new AchievementSyncSnapshot(
            parsed.Catalog,
            parsed.SoftcoreProgress,
            softcoreContext.Target,
            softcoreContext.ConnectionRevision);
        var hardcoreSnapshot = new AchievementSyncSnapshot(
            parsed.Catalog,
            parsed.HardcoreProgress,
            hardcoreContext.Target,
            hardcoreContext.ConnectionRevision);

        var softcoreSummary = await store.SaveAchievementSnapshotAsync(softcoreSnapshot, ct).ConfigureAwait(false);
        var hardcoreSummary = await store.SaveAchievementSnapshotAsync(hardcoreSnapshot, ct).ConfigureAwait(false);

        if (target.GameId is > 0 && target.GameCopyId is > 0)
        {
            try
            {
                var backlogSync = new RetroAchievementsBacklogSyncService(store);
                await backlogSync.ApplyIfEnabledForCopyIdAsync(target.GameId, target.GameCopyId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Auto-backlog check skipped for RA game {raGameIdText}.", ex);
            }
        }

        return new RetroAchievementsGameProgressResult(
            raGameId,
            title,
            parsed.Catalog.Definitions.Count,
            parsed.SoftcoreProgress.States.Count(s => s.State == AchievementState.Unlocked),
            parsed.HardcoreProgress.States.Count(s => s.State == AchievementState.Unlocked),
            parsed.IsMainSet,
            parsed.Catalog.EligibleForCompletion,
            softcoreSummary,
            hardcoreSummary);
    }

    /// <summary>
    /// Syncs achievement progress (both Softcore and Hardcore) for every RetroAchievements-linked ROM in <see cref="LibraryStore"/>.
    /// </summary>
    public async Task<AchievementBatchSummary> SyncAllLinkedGamesAsync(
        CancellationToken ct = default,
        IProgress<AchievementSyncQueueProgress>? progress = null)
    {
        var targets = await store.GetBoundRetroAchievementsTargetsAsync(ct).ConfigureAwait(false);
        var unique = targets
            .Where(t => !string.IsNullOrWhiteSpace(t.ExternalTitleId) && int.TryParse(t.ExternalTitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
            .DistinctBy(t => (t.ExternalTitleId, t.GameCopyId))
            .ToArray();

        var finished = 0;
        var updated = 0;
        var unsupported = 0;
        var failed = 0;
        AchievementSyncFailureKind? firstFailure = null;

        foreach (var target in unique)
        {
            ct.ThrowIfCancellationRequested();
            var raId = int.Parse(target.ExternalTitleId, NumberStyles.Integer, CultureInfo.InvariantCulture);
            string outcome;
            try
            {
                var result = await SyncGameProgressAsync(target.GameId ?? 0, target.GameCopyId ?? 0, raId, ct).ConfigureAwait(false);
                if (result.TotalAchievements == 0)
                {
                    unsupported++;
                    outcome = "no achievements";
                }
                else
                {
                    updated++;
                    outcome = $"{result.SoftcoreUnlocked}/{result.TotalAchievements} (HC {result.HardcoreUnlocked})";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                firstFailure ??= ClassifyFailure(ex);
                outcome = "error; cached progress kept";
                try
                {
                    var mode = await GetPreferredModeAsync(ct).ConfigureAwait(false);
                    var ctx = await store.GetAchievementSyncContextAsync(target, mode, LocalizationService.CurrentCode, ct).ConfigureAwait(false);
                    await store.RecordAchievementSyncFailureAsync(ctx, firstFailure.Value.ToString(), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception recordEx) when (recordEx is not OperationCanceledException)
                {
                    AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Could not record RA sync failure for {target.ExternalTitleId}.", recordEx);
                }
            }

            finished++;
            progress?.Report(new AchievementSyncQueueProgress(
                finished,
                unique.Length,
                $"RetroAchievements · {target.Title ?? target.ExternalTitleId}",
                outcome));
        }

        return new AchievementBatchSummary(unique.Length, updated, Cached: 0, unsupported, NotExposed: 0, failed, firstFailure);
    }

    /// <summary>
    /// Reads catalog + progress for a single <see cref="AchievementSyncContext"/> without writing to <see cref="LibraryStore"/>.
    /// Used by achievement sync providers that manage persistence through <c>CoreAchievementSyncService</c>.
    /// </summary>
    public async Task<(AchievementCatalogSnapshot Catalog, AchievementProgressSnapshot Progress)> ReadGameSnapshotsAsync(
        AchievementSyncContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Target.Provider != ProviderName
            || context.Account.Provider != ProviderName
            || !AchievementMode.IsValid(context.Mode)
            || context.Mode == AchievementMode.Default)
        {
            throw new InvalidOperationException("RetroAchievements requires Softcore or Hardcore mode and a valid RA target.");
        }

        var (saved, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);
        if (!string.Equals(saved.ExternalAccountId, context.Account.ExternalAccountId, StringComparison.Ordinal))
            throw new InvalidOperationException("RetroAchievements account changed during synchronization.");

        using var doc = await GetAsync("API_GetGameInfoAndUserProgress.php", apiKey,
            [("u", context.Account.ExternalAccountId), ("g", context.Target.ExternalTitleId), ("a", "1")], ct).ConfigureAwait(false);

        var locale = string.IsNullOrWhiteSpace(context.Locale) ? LocalizationService.CurrentCode : context.Locale;
        var parsed = ParseGameInfoAndUserProgress(doc.RootElement, context.Target.ExternalTitleId, context.Account, locale);
        var progress = context.Mode == AchievementMode.Hardcore ? parsed.HardcoreProgress : parsed.SoftcoreProgress;
        return (parsed.Catalog, progress);
    }

    public async Task<RetroAchievementsSyncSummary> SyncSummaryAndHashIndexAsync(
        IReadOnlyCollection<int>? consoleIdsToIndex = null,
        CancellationToken ct = default)
    {
        var (saved, apiKey) = await RequireCredentialsAsync(ct).ConfigureAwait(false);

        // Validate identity hasn't changed before pulling progress
        using (var profileDoc = await GetAsync("API_GetUserProfile.php", apiKey, [("u", saved.DisplayName)], ct).ConfigureAwait(false))
        {
            var actualId = ReadString(profileDoc.RootElement, "ULID");
            if (!string.Equals(actualId, saved.ExternalAccountId, StringComparison.Ordinal))
                throw new InvalidOperationException("RetroAchievements identity changed. Reconnect your account.");
        }

        var recentCount = 0;
        using (var summaryDoc = await GetAsync("API_GetUserSummary.php", apiKey,
            [("u", saved.ExternalAccountId), ("g", "50"), ("a", "0")], ct).ConfigureAwait(false))
        {
            if (TryGet(summaryDoc.RootElement, "RecentlyPlayed", out var recent) && recent.ValueKind == JsonValueKind.Array)
                recentCount = recent.GetArrayLength();
        }

        var indexed = 0;
        if (consoleIdsToIndex is { Count: > 0 })
        {
            foreach (var consoleId in consoleIdsToIndex.Where(id => id > 0).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                using var listDoc = await GetAsync("API_GetGameList.php", apiKey,
                    [("i", consoleId.ToString(CultureInfo.InvariantCulture)), ("f", "0"), ("h", "1")], ct).ConfigureAwait(false);
                var entries = ParseGameList(consoleId, listDoc.RootElement);
                await store.SaveRetroAchievementsHashIndexAsync(consoleId, entries, ct).ConfigureAwait(false);
                indexed += entries.Count;
            }
        }

        var mode = await GetPreferredModeAsync(ct).ConfigureAwait(false);
        var backlogSync = new RetroAchievementsBacklogSyncService(store);
        if (await backlogSync.IsEnabledAsync(ct).ConfigureAwait(false))
        {
            var boundTargets = await store.GetBoundRetroAchievementsTargetsAsync(ct).ConfigureAwait(false);
            foreach (var target in boundTargets)
            {
                try { await backlogSync.ApplyIfEnabledForCopyIdAsync(target.GameId, target.GameCopyId, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Auto-backlog check skipped for RA target {target.ExternalTitleId}.", ex);
                }
            }
        }
        return new RetroAchievementsSyncSummary(saved.DisplayName, saved.ExternalAccountId, mode, recentCount, indexed);
    }

    internal static ParsedGameProgress ParseGameInfoAndUserProgress(
        JsonElement root,
        string expectedRaGameId,
        AchievementAccount account,
        string locale)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("RetroAchievements returned an invalid game payload.");

        var actualId = ReadNumber(root, "ID");
        if (actualId is not null && !string.Equals(actualId.Value.ToString(CultureInfo.InvariantCulture), expectedRaGameId, StringComparison.Ordinal))
            throw new InvalidOperationException("RetroAchievements returned data for a different game.");

        var title = ReadString(root, "Title") ?? "";
        var consoleIdText = ReadNumber(root, "ConsoleID")?.ToString(CultureInfo.InvariantCulture) ?? "";
        var expectedCount = ReadNumber(root, "NumAchievements");
        var isMainSet = ReadNumber(root, "ParentGameID") is null or 0;
        var now = DateTimeOffset.UtcNow;

        var definitions = new List<AchievementDefinition>();
        var softcoreStates = new List<AchievementPlayerState>();
        var hardcoreStates = new List<AchievementPlayerState>();

        if (TryGet(root, "Achievements", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in items.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var achievement = property.Value;
                var id = ReadNumber(achievement, "ID")?.ToString(CultureInfo.InvariantCulture) ?? property.Name;
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                    continue;

                var name = ReadString(achievement, "Title");
                if (string.IsNullOrWhiteSpace(name))
                    name = "Unnamed achievement";
                var description = ReadString(achievement, "Description") ?? "";
                var badge = ReadString(achievement, "BadgeName");
                var unlockedIcon = BuildBadgeUrl(badge, locked: false);
                var lockedIcon = BuildBadgeUrl(badge, locked: true) ?? unlockedIcon;
                var points = checked((int)Math.Clamp(ReadNumber(achievement, "Points") ?? 0, 0, int.MaxValue));
                var tier = ReadString(achievement, "type");

                definitions.Add(new AchievementDefinition(
                    id,
                    "main",
                    name,
                    name,
                    description,
                    description,
                    lockedIcon,
                    unlockedIcon,
                    IsSecret: false,
                    IsBase: true,
                    Tier: string.IsNullOrWhiteSpace(tier) ? null : tier,
                    ScoreValue: points,
                    ScoreUnit: "puntos RetroAchievements"));

                var earnedSoftcore = ReadDate(achievement, "DateEarned");
                var earnedHardcore = ReadDate(achievement, "DateEarnedHardcore");
                // Hardcore unlocks always imply Softcore unlock on RetroAchievements.
                var effectiveSoftcore = earnedSoftcore ?? earnedHardcore;

                softcoreStates.Add(new AchievementPlayerState(
                    id,
                    "main",
                    effectiveSoftcore is null ? AchievementState.Locked : AchievementState.Unlocked,
                    null,
                    null,
                    effectiveSoftcore));

                hardcoreStates.Add(new AchievementPlayerState(
                    id,
                    "main",
                    earnedHardcore is null ? AchievementState.Locked : AchievementState.Unlocked,
                    null,
                    null,
                    earnedHardcore));
            }
        }
        else if (expectedCount is > 0)
        {
            throw new InvalidOperationException("RetroAchievements returned an incomplete achievement catalog.");
        }

        if (expectedCount is not null && expectedCount.Value != definitions.Count)
            throw new InvalidOperationException("RetroAchievements returned a partial achievement catalog; saved data is preserved.");

        // Single LaunchLess platinum rule: only main official non-empty sets are eligible for completion/platinum.
        var eligibleForCompletion = isMainSet && definitions.Count > 0;
        var catalogStatus = definitions.Count == 0 ? "Unsupported" : "Supported";
        var catalog = new AchievementCatalogSnapshot(
            ProviderName,
            expectedRaGameId,
            locale,
            definitions,
            IsComplete: true,
            now,
            Status: catalogStatus,
            SetRole: isMainSet ? "Main" : "Subset",
            IsOfficialSet: true,
            EligibleForCompletion: eligibleForCompletion);

        var progressStatus = definitions.Count == 0 ? "Unsupported" : "Current";
        var softcoreProgress = new AchievementProgressSnapshot(
            ProviderName,
            expectedRaGameId,
            account,
            softcoreStates,
            [],
            IsComplete: definitions.Count > 0 && softcoreStates.Count == definitions.Count,
            Status: progressStatus,
            now,
            AwardsComplete: false,
            Mode: AchievementMode.Softcore);

        var hardcoreProgress = new AchievementProgressSnapshot(
            ProviderName,
            expectedRaGameId,
            account,
            hardcoreStates,
            [],
            IsComplete: definitions.Count > 0 && hardcoreStates.Count == definitions.Count,
            Status: progressStatus,
            now,
            AwardsComplete: false,
            Mode: AchievementMode.Hardcore);

        return new ParsedGameProgress(title, consoleIdText, isMainSet, catalog, softcoreProgress, hardcoreProgress);
    }

    internal static IReadOnlyList<RetroAchievementsHashEntry> ParseGameList(int consoleId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return [];
        var now = DateTimeOffset.UtcNow;
        var entries = new List<RetroAchievementsHashEntry>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = ReadNumber(item, "ID");
            var title = ReadString(item, "Title");
            if (id is null or <= 0 || string.IsNullOrWhiteSpace(title)) continue;
            if (!TryGet(item, "Hashes", out var hashes) || hashes.ValueKind != JsonValueKind.Array) continue;

            var numAchievements = (int)Math.Clamp(ReadNumber(item, "NumAchievements") ?? 0, 0, int.MaxValue);
            var points = (int)Math.Clamp(ReadNumber(item, "Points") ?? 0, 0, int.MaxValue);
            var icon = BuildMediaUrl(ReadString(item, "ImageIcon"));
            var boxArt = BuildMediaUrl(ReadString(item, "ImageBoxArt")) ?? icon;
            var gameId = id.Value.ToString(CultureInfo.InvariantCulture);

            foreach (var h in hashes.EnumerateArray())
            {
                if (h.ValueKind != JsonValueKind.String) continue;
                var hash = h.GetString()!.Trim().ToLowerInvariant();
                if (hash.Length != 32 || !hash.All(Uri.IsHexDigit)) continue;
                entries.Add(new RetroAchievementsHashEntry(
                    consoleId, hash, gameId, title.Trim(), icon, boxArt, numAchievements, points, now));
            }
        }
        return entries;
    }

    private async Task<(AchievementAccount Account, string ApiKey)> RequireCredentialsAsync(CancellationToken ct)
    {
        var saved = await GetSavedAccountAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Connect a RetroAchievements account first.");
        var rawKey = await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("RetroAchievements API key is missing. Reconnect the account.");
        var apiKey = await UnprotectAsync(rawKey, ct).ConfigureAwait(false);
        return (saved, apiKey);
    }

    private async Task<JsonDocument> GetAsync(string path, string apiKey, IReadOnlyList<(string Name, string Value)> parameters, CancellationToken ct)
    {
        var query = string.Join("&", parameters.Append(("y", apiKey))
            .Select(p => $"{Uri.EscapeDataString(p.Item1)}={Uri.EscapeDataString(p.Item2)}"));
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, path + "?" + query));
        req.Headers.UserAgent.ParseAdd("LaunchLess/retroachievements");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == (HttpStatusCode)429)
            throw new HttpRequestException("RetroAchievements rate limit reached. Try again shortly.", null, HttpStatusCode.TooManyRequests);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("RetroAchievements rejected the username or Web API key.", null, resp.StatusCode);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"RetroAchievements returned HTTP {(int)resp.StatusCode}.", null, resp.StatusCode);

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && TryGet(doc.RootElement, "Error", out var err))
        {
            var message = err.GetString() ?? "Remote error";
            doc.Dispose();
            throw new InvalidOperationException($"RetroAchievements: {message}");
        }
        return doc;
    }

    private async Task<string> ProtectAsync(string plainText, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var cipher = await protector.ProtectAsync(bytes, SecretPurpose, ct).ConfigureAwait(false);
            try { return Convert.ToBase64String(cipher); }
            finally { CryptographicOperations.ZeroMemory(cipher); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> UnprotectAsync(string base64, CancellationToken ct)
    {
        var cipher = Convert.FromBase64String(base64);
        try
        {
            var plain = await protector.UnprotectAsync(cipher, SecretPurpose, ct).ConfigureAwait(false);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static AchievementSyncFailureKind ClassifyFailure(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => AchievementSyncFailureKind.Authentication,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => AchievementSyncFailureKind.RateLimited,
        HttpRequestException => AchievementSyncFailureKind.ServiceUnavailable,
        IOException => AchievementSyncFailureKind.Network,
        _ => AchievementSyncFailureKind.Protocol
    };

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
        => TryGet(element, name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;

    private static long? ReadNumber(JsonElement element, string name)
        => TryGet(element, name, out var v) && long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name)
    {
        var raw = ReadString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? BuildBadgeUrl(string? badgeName, bool locked)
    {
        if (string.IsNullOrWhiteSpace(badgeName))
            return null;
        var clean = badgeName.Trim();
        if (clean.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            return null;
        if (clean.Length < 5 && clean.All(char.IsAsciiDigit))
            clean = clean.PadLeft(5, '0');
        var suffix = locked ? "_lock.png" : ".png";
        return $"https://media.retroachievements.org/Badge/{clean}{suffix}";
    }

    private static string? BuildMediaUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return trimmed.StartsWith('/') ? "https://media.retroachievements.org" + trimmed : null;
    }

    internal sealed record ParsedGameProgress(
        string Title,
        string ConsoleIdText,
        bool IsMainSet,
        AchievementCatalogSnapshot Catalog,
        AchievementProgressSnapshot SoftcoreProgress,
        AchievementProgressSnapshot HardcoreProgress);
}
