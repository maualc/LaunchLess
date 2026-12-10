using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Services;

public enum LinuxPlayabilityStatus
{
    Unknown = 0,
    Native = 1,
    Playable = 2,
    Tinker = 3,
    Unsupported = 4
}

public enum LinuxPlayabilityFilterMode
{
    Any = 0,
    PlayableOnLinux = 1,
    ConfirmedPlayableOnly = 2,
    NativeOrEmulatedOnly = 3,
    UnsupportedOnly = 4
}

public sealed record LinuxPlayabilityReport(
    LinuxPlayabilityStatus Status,
    string BadgeLabel,
    string DetailReason,
    string Source,
    string? ProtonDbTier = null,
    int? SteamDeckCategory = null,
    string? AntiCheatStatus = null,
    string? AntiCheatNames = null,
    bool IsUserOverride = false)
{
    public bool MatchesFilter(LinuxPlayabilityFilterMode mode) => mode switch
    {
        LinuxPlayabilityFilterMode.PlayableOnLinux => Status != LinuxPlayabilityStatus.Unsupported,
        LinuxPlayabilityFilterMode.ConfirmedPlayableOnly => Status is LinuxPlayabilityStatus.Native
            or LinuxPlayabilityStatus.Playable
            or LinuxPlayabilityStatus.Tinker,
        LinuxPlayabilityFilterMode.NativeOrEmulatedOnly => Status == LinuxPlayabilityStatus.Native,
        LinuxPlayabilityFilterMode.UnsupportedOnly => Status == LinuxPlayabilityStatus.Unsupported,
        _ => true
    };
}

/// <summary>
/// Evaluates and caches Linux playability for library games by combining:
/// 1. User manual overrides (persisted in LibraryStore preferences),
/// 2. Deterministic local rules (emulated ROMs, native Linux executables, Xbox PC UWP exclusivity),
/// 3. AreWeAntiCheatYet community dataset (single cached JSON covering Steam, Epic, EA, Ubisoft, Battle.net, Rockstar),
/// 4. ProtonDB summary ratings (native/platinum/gold/silver/bronze/borked),
/// 5. Steam Deck compatibility reports (Verified/Playable/Unsupported).
/// </summary>
public sealed class LinuxPlayabilityService : IDisposable
{
    public const string OverridePreferencePrefix = "linux.playability.override.";
    private const string AreWeAntiCheatYetUrl = "https://raw.githubusercontent.com/AreWeAntiCheatYet/AreWeAntiCheatYet/master/games.json";
    private const string ProtonDbSummaryUrlTemplate = "https://www.protondb.com/api/v1/reports/summaries/{0}.json";
    private const string SteamDeckCompatUrlTemplate = "https://store.steampowered.com/saleaction/ajaxgetdeckappcompatibilityreport?nAppID={0}";

    private static readonly TimeSpan AntiCheatTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan AppReportTtl = TimeSpan.FromDays(14);
    private static readonly TimeSpan EmptyAppReportTtl = TimeSpan.FromDays(3);

    private sealed record AntiCheatEntry(string Name, string Status, string[] AntiCheats, string? SteamId, string? EpicId);
    private sealed record CachedAppReport(string SteamAppId, string? ProtonDbTier, int? SteamDeckCategory, DateTimeOffset CheckedAtUtc);

    private readonly LibraryStore _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheDbPath;
    private readonly string _antiCheatCachePath;
    private readonly SemaphoreSlim _dbGate = new(1, 1);
    private readonly SemaphoreSlim _networkThrottle = new(4, 4);
    private readonly ConcurrentDictionary<long, string> _overrides = new();
    private readonly ConcurrentDictionary<string, CachedAppReport> _appReports = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightAppIds = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    private volatile Dictionary<string, AntiCheatEntry> _antiCheatBySteamId = new(StringComparer.Ordinal);
    private volatile Dictionary<string, AntiCheatEntry> _antiCheatByEpicId = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, AntiCheatEntry> _antiCheatByTitle = new(StringComparer.Ordinal);
    private int _initialized;
    private bool _disposed;

    public event Action? CompatibilityUpdated;

    public LinuxPlayabilityService(LibraryStore store, string cacheDirectory, HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (string.IsNullOrWhiteSpace(cacheDirectory)) throw new ArgumentNullException(nameof(cacheDirectory));
        Directory.CreateDirectory(cacheDirectory);
        _cacheDbPath = Path.Combine(cacheDirectory, "linux-playability.db");
        _antiCheatCachePath = Path.Combine(cacheDirectory, "areweanticheatyet-games.json");
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_disposed || Interlocked.Exchange(ref _initialized, 1) == 1) return;
        try
        {
            await EnsureDatabaseSchemaAsync(ct).ConfigureAwait(false);
            await LoadCachedReportsFromDbAsync(ct).ConfigureAwait(false);
            await LoadOverridesAsync(ct).ConfigureAwait(false);
            await LoadAntiCheatCacheFromDiskAsync(ct).ConfigureAwait(false);
            CompatibilityUpdated?.Invoke();

            if (ShouldRefreshAntiCheatCache())
                _ = Task.Run(() => RefreshAntiCheatDatasetAsync(_lifetime.Token), _lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxPlayability", "Failed to initialize Linux playability cache.", ex);
        }
    }

    public async Task SetOverrideAsync(long gameId, LinuxPlayabilityStatus? overrideStatus, CancellationToken ct = default)
    {
        if (gameId <= 0 || _disposed) return;
        var key = OverridePreferencePrefix + gameId.ToString(CultureInfo.InvariantCulture);
        if (overrideStatus is null)
        {
            _overrides.TryRemove(gameId, out _);
            await _store.SetPreferenceAsync(key, "", ct).ConfigureAwait(false);
        }
        else
        {
            var value = overrideStatus == LinuxPlayabilityStatus.Unsupported ? "unsupported" : "playable";
            _overrides[gameId] = value;
            await _store.SetPreferenceAsync(key, value, ct).ConfigureAwait(false);
        }
        CompatibilityUpdated?.Invoke();
    }

    public LinuxPlayabilityReport Evaluate(Game? game, string? steamAppIdHint = null)
    {
        if (game is null)
        {
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Unknown,
                "Unverified (Linux)",
                "No compatibility data available yet.",
                "None");
        }

        // 1. User manual override always wins.
        if (game.Id > 0 && _overrides.TryGetValue(game.Id, out var rawOverride))
        {
            if (string.Equals(rawOverride, "unsupported", StringComparison.OrdinalIgnoreCase))
            {
                return new LinuxPlayabilityReport(
                    LinuxPlayabilityStatus.Unsupported,
                    "Unsupported (Manual)",
                    "Manually marked as unsupported on Linux.",
                    "Override",
                    IsUserOverride: true);
            }
            if (string.Equals(rawOverride, "playable", StringComparison.OrdinalIgnoreCase))
            {
                return new LinuxPlayabilityReport(
                    LinuxPlayabilityStatus.Playable,
                    "Playable (Manual)",
                    "Manually marked as playable on Linux.",
                    "Override",
                    IsUserOverride: true);
            }
        }

        var copies = game.SourceCopies.Where(c => !c.IsRetired).ToArray();

        // 2. Deterministic local rules.
        if (copies.Any(c => string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase)))
        {
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Native,
                "Emulated (Linux)",
                "Runs through a configured Linux emulator / RetroArch core.",
                "Local");
        }

        if (copies.Any(IsNativeLinuxLocalCopy))
        {
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Native,
                "Linux Native",
                "Local Linux executable.",
                "Local");
        }

        if (copies.Length > 0 && copies.All(c => string.Equals(c.Store, "Xbox", StringComparison.OrdinalIgnoreCase)))
        {
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Unsupported,
                "Windows / Xbox only",
                "Xbox PC / Microsoft Store (UWP/GDK) games cannot run natively on Linux.",
                "Store");
        }

        var steamAppId = ResolveSteamAppId(game, steamAppIdHint);
        var epicId = copies.FirstOrDefault(c => string.Equals(c.Store, "Epic", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.ExternalId))?.ExternalId;

        // 3. AreWeAntiCheatYet lookup (covers Steam, Epic, EA, Ubisoft, Battle.net, Rockstar).
        var antiCheat = FindAntiCheatEntry(steamAppId, epicId, game.Title);
        var acNames = antiCheat is { AntiCheats.Length: > 0 } ? string.Join(", ", antiCheat.AntiCheats) : null;
        if (antiCheat is not null && IsAntiCheatBlocked(antiCheat.Status))
        {
            var reason = string.IsNullOrWhiteSpace(acNames)
                ? $"Anti-cheat status on Linux: {antiCheat.Status} (AreWeAntiCheatYet)."
                : $"Anti-cheat blocked on Linux ({acNames} · {antiCheat.Status}).";
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Unsupported,
                "Anti-cheat incompatible",
                reason,
                "AreWeAntiCheatYet",
                AntiCheatStatus: antiCheat.Status,
                AntiCheatNames: acNames);
        }

        // 4. Cached ProtonDB + Steam Deck report (when Steam AppId is known).
        CachedAppReport? appReport = null;
        if (!string.IsNullOrWhiteSpace(steamAppId))
            _appReports.TryGetValue(steamAppId, out appReport);

        var tier = NormalizeProtonTier(appReport?.ProtonDbTier);
        var deckCat = appReport?.SteamDeckCategory;

        if (!string.IsNullOrWhiteSpace(tier))
        {
            var (status, label, desc) = tier switch
            {
                "native" => (LinuxPlayabilityStatus.Native, "Linux Native", "Native Linux build reported on ProtonDB."),
                "platinum" => (LinuxPlayabilityStatus.Playable, "ProtonDB Platinum", "Runs out of the box on Linux via Proton (Platinum)."),
                "gold" => (LinuxPlayabilityStatus.Playable, "ProtonDB Gold", "Runs well on Linux via Proton (Gold)."),
                "silver" => (LinuxPlayabilityStatus.Playable, "ProtonDB Silver", "Playable on Linux via Proton with minor issues (Silver)."),
                "bronze" => (LinuxPlayabilityStatus.Tinker, "ProtonDB Bronze", "Runs on Linux via Proton but may require tweaks (Bronze)."),
                "borked" => (LinuxPlayabilityStatus.Unsupported, "ProtonDB Borked", "Reported as unplayable on Linux (ProtonDB Borked)."),
                _ => (LinuxPlayabilityStatus.Unknown, "Unverified (Linux)", "No ProtonDB tier available yet.")
            };

            if (status != LinuxPlayabilityStatus.Unknown)
            {
                if (antiCheat is not null && IsAntiCheatSupported(antiCheat.Status) && !string.IsNullOrWhiteSpace(acNames))
                    desc = $"{desc} Anti-cheat ({acNames}): {antiCheat.Status}.";
                return new LinuxPlayabilityReport(
                    status,
                    label,
                    desc,
                    "ProtonDB",
                    ProtonDbTier: tier,
                    SteamDeckCategory: deckCat,
                    AntiCheatStatus: antiCheat?.Status,
                    AntiCheatNames: acNames);
            }
        }

        if (deckCat is 3 or 2 or 1)
        {
            if (deckCat == 3)
            {
                return new LinuxPlayabilityReport(
                    LinuxPlayabilityStatus.Playable,
                    "Steam Deck Verified",
                    "Officially verified by Valve for SteamOS / Linux.",
                    "SteamDeck",
                    SteamDeckCategory: deckCat,
                    AntiCheatStatus: antiCheat?.Status,
                    AntiCheatNames: acNames);
            }
            if (deckCat == 2)
            {
                return new LinuxPlayabilityReport(
                    LinuxPlayabilityStatus.Playable,
                    "Steam Deck Playable",
                    "Officially playable on SteamOS / Linux (may require minor tweaks).",
                    "SteamDeck",
                    SteamDeckCategory: deckCat,
                    AntiCheatStatus: antiCheat?.Status,
                    AntiCheatNames: acNames);
            }
            if (deckCat == 1 && (antiCheat is null || !IsAntiCheatSupported(antiCheat.Status)))
            {
                return new LinuxPlayabilityReport(
                    LinuxPlayabilityStatus.Unsupported,
                    "Steam Deck Unsupported",
                    "Marked as Unsupported on SteamOS / Linux by Valve.",
                    "SteamDeck",
                    SteamDeckCategory: deckCat,
                    AntiCheatStatus: antiCheat?.Status,
                    AntiCheatNames: acNames);
            }
        }

        if (antiCheat is not null && IsAntiCheatSupported(antiCheat.Status))
        {
            var detail = string.IsNullOrWhiteSpace(acNames)
                ? $"Anti-cheat supported on Linux ({antiCheat.Status})."
                : $"Anti-cheat ({acNames}) is {antiCheat.Status} on Linux.";
            return new LinuxPlayabilityReport(
                LinuxPlayabilityStatus.Playable,
                "Anti-cheat supported",
                detail,
                "AreWeAntiCheatYet",
                AntiCheatStatus: antiCheat.Status,
                AntiCheatNames: acNames);
        }

        return new LinuxPlayabilityReport(
            LinuxPlayabilityStatus.Unknown,
            "Unverified (Linux)",
            "No compatibility reports cached yet. Most single-player games work via Proton.",
            "None");
    }

    public void ScheduleBackgroundBatch(IEnumerable<string?> steamAppIds)
    {
        if (_disposed) return;
        var now = DateTimeOffset.UtcNow;
        var toFetch = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in steamAppIds)
        {
            var id = raw?.Trim();
            if (string.IsNullOrWhiteSpace(id) || !id.All(char.IsDigit) || !seen.Add(id)) continue;
            if (_appReports.TryGetValue(id, out var existing))
            {
                var ttl = (existing.ProtonDbTier is null && existing.SteamDeckCategory is null) ? EmptyAppReportTtl : AppReportTtl;
                if (now - existing.CheckedAtUtc < ttl) continue;
            }
            if (_inFlightAppIds.TryAdd(id, 0))
                toFetch.Add(id);
        }

        if (toFetch.Count == 0) return;

        _ = Task.Run(async () =>
        {
            var ct = _lifetime.Token;
            var changedSinceNotify = 0;
            var tasks = toFetch.Select(async appId =>
            {
                try
                {
                    await _networkThrottle.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var report = await FetchAndPersistAppReportAsync(appId, ct).ConfigureAwait(false);
                        if (report is not null)
                        {
                            _appReports[appId] = report;
                            if (Interlocked.Increment(ref changedSinceNotify) % 12 == 0)
                                CompatibilityUpdated?.Invoke();
                        }
                    }
                    finally
                    {
                        _networkThrottle.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    _inFlightAppIds.TryRemove(appId, out _);
                }
            }).ToArray();

            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            if (!_disposed && changedSinceNotify > 0)
                CompatibilityUpdated?.Invoke();
        }, _lifetime.Token);
    }

    public async Task<LinuxPlayabilityReport> ResolveSingleAsync(Game game, string? steamAppIdHint = null, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_disposed) return Evaluate(game, steamAppIdHint);
        if (forceRefresh)
            await RefreshAntiCheatDatasetAsync(ct).ConfigureAwait(false);

        var steamAppId = ResolveSteamAppId(game, steamAppIdHint);
        if (!string.IsNullOrWhiteSpace(steamAppId))
        {
            var needsFetch = forceRefresh || !_appReports.TryGetValue(steamAppId, out var existing)
                || (DateTimeOffset.UtcNow - existing.CheckedAtUtc) >= ((existing.ProtonDbTier is null && existing.SteamDeckCategory is null) ? EmptyAppReportTtl : AppReportTtl);
            if (needsFetch)
            {
                var fetched = await FetchAndPersistAppReportAsync(steamAppId, ct).ConfigureAwait(false);
                if (fetched is not null)
                {
                    _appReports[steamAppId] = fetched;
                    CompatibilityUpdated?.Invoke();
                }
            }
        }
        return Evaluate(game, steamAppIdHint);
    }

    private async Task<CachedAppReport?> FetchAndPersistAppReportAsync(string steamAppId, CancellationToken ct)
    {
        var protonTask = FetchProtonDbTierAsync(steamAppId, ct);
        var deckTask = FetchSteamDeckCategoryAsync(steamAppId, ct);
        await Task.WhenAll(protonTask, deckTask).ConfigureAwait(false);

        var report = new CachedAppReport(steamAppId, protonTask.Result, deckTask.Result, DateTimeOffset.UtcNow);
        await SaveAppReportToDbAsync(report, ct).ConfigureAwait(false);
        return report;
    }

    private async Task<string?> FetchProtonDbTierAsync(string steamAppId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, ProtonDbSummaryUrlTemplate, steamAppId));
            req.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("LinuxPlayability"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var tier = root.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tier) || string.Equals(tier, "pending", StringComparison.OrdinalIgnoreCase))
            {
                if (root.TryGetProperty("bestReportedTier", out var best) && best.ValueKind == JsonValueKind.String)
                    tier = best.GetString();
            }
            return NormalizeProtonTier(tier);
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> FetchSteamDeckCategoryAsync(string steamAppId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, SteamDeckCompatUrlTemplate, steamAppId));
            req.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("LinuxPlayability"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("results", out var results)
                && results.ValueKind == JsonValueKind.Object
                && results.TryGetProperty("resolved_category", out var cat)
                && cat.TryGetInt32(out var category))
            {
                return category;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private bool ShouldRefreshAntiCheatCache()
    {
        if (!File.Exists(_antiCheatCachePath)) return true;
        try
        {
            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(_antiCheatCachePath);
            return age >= AntiCheatTtl;
        }
        catch
        {
            return true;
        }
    }

    private async Task RefreshAntiCheatDatasetAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AreWeAntiCheatYetUrl);
            req.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("LinuxPlayability"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json) || json.Length < 100) return;

            var tmp = _antiCheatCachePath + ".tmp";
            await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(tmp, _antiCheatCachePath, overwrite: true);
            IndexAntiCheatJson(json);
            CompatibilityUpdated?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxPlayability", "Could not refresh AreWeAntiCheatYet dataset.", ex);
        }
    }

    private async Task LoadAntiCheatCacheFromDiskAsync(CancellationToken ct)
    {
        if (!File.Exists(_antiCheatCachePath)) return;
        try
        {
            var json = await File.ReadAllTextAsync(_antiCheatCachePath, Encoding.UTF8, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
                IndexAntiCheatJson(json);
        }
        catch { }
    }

    private void IndexAntiCheatJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            var bySteam = new Dictionary<string, AntiCheatEntry>(StringComparer.Ordinal);
            var byEpic = new Dictionary<string, AntiCheatEntry>(StringComparer.OrdinalIgnoreCase);
            var byTitle = new Dictionary<string, AntiCheatEntry>(StringComparer.Ordinal);

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
                var status = item.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(status)) continue;

                var acList = new List<string>();
                if (item.TryGetProperty("anticheats", out var acs) && acs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ac in acs.EnumerateArray())
                    {
                        if (ac.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ac.GetString()))
                            acList.Add(ac.GetString()!.Trim());
                    }
                }

                string? steamId = null;
                string? epicId = null;
                if (item.TryGetProperty("storeIds", out var storeIds) && storeIds.ValueKind == JsonValueKind.Object)
                {
                    if (storeIds.TryGetProperty("steam", out var st) && st.ValueKind == JsonValueKind.String)
                        steamId = st.GetString()?.Trim();
                    if (storeIds.TryGetProperty("epic", out var ep) && ep.ValueKind == JsonValueKind.Object
                        && ep.TryGetProperty("namespace", out var ns) && ns.ValueKind == JsonValueKind.String)
                        epicId = ns.GetString()?.Trim();
                    else if (storeIds.TryGetProperty("epic", out var epStr) && epStr.ValueKind == JsonValueKind.String)
                        epicId = epStr.GetString()?.Trim();
                }

                var entry = new AntiCheatEntry(name, status, acList.ToArray(), steamId, epicId);
                if (!string.IsNullOrWhiteSpace(steamId))
                    bySteam.TryAdd(steamId, entry);
                if (!string.IsNullOrWhiteSpace(epicId))
                    byEpic.TryAdd(epicId, entry);
                var normTitle = NormalizeTitle(name);
                if (!string.IsNullOrWhiteSpace(normTitle))
                    byTitle.TryAdd(normTitle, entry);
            }

            _antiCheatBySteamId = bySteam;
            _antiCheatByEpicId = byEpic;
            _antiCheatByTitle = byTitle;
        }
        catch { }
    }

    private AntiCheatEntry? FindAntiCheatEntry(string? steamAppId, string? epicId, string? title)
    {
        if (!string.IsNullOrWhiteSpace(steamAppId) && _antiCheatBySteamId.TryGetValue(steamAppId, out var bySteam))
            return bySteam;
        if (!string.IsNullOrWhiteSpace(epicId) && _antiCheatByEpicId.TryGetValue(epicId, out var byEpic))
            return byEpic;
        var norm = NormalizeTitle(title);
        if (!string.IsNullOrWhiteSpace(norm) && _antiCheatByTitle.TryGetValue(norm, out var byTitle))
            return byTitle;
        return null;
    }

    private async Task LoadOverridesAsync(CancellationToken ct)
    {
        var prefs = await _store.GetAllPreferencesAsync(ct).ConfigureAwait(false);
        foreach (var (key, value) in prefs)
        {
            if (!key.StartsWith(OverridePreferencePrefix, StringComparison.Ordinal)) continue;
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (long.TryParse(key[OverridePreferencePrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gameId) && gameId > 0)
                _overrides[gameId] = value.Trim();
        }
    }

    private async Task EnsureDatabaseSchemaAsync(CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SteamAppCompat (
                    SteamAppId TEXT PRIMARY KEY,
                    ProtonDbTier TEXT,
                    SteamDeckCategory INTEGER,
                    CheckedAtUtc TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task LoadCachedReportsFromDbAsync(CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SteamAppId, ProtonDbTier, SteamDeckCategory, CheckedAtUtc FROM SteamAppCompat;";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var tier = reader.IsDBNull(1) ? null : reader.GetString(1);
                int? deck = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                var checkedAt = DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : DateTimeOffset.MinValue;
                _appReports[id] = new CachedAppReport(id, tier, deck, checkedAt);
            }
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task SaveAppReportToDbAsync(CachedAppReport report, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SteamAppCompat (SteamAppId, ProtonDbTier, SteamDeckCategory, CheckedAtUtc)
                VALUES ($id, $tier, $deck, $checked)
                ON CONFLICT(SteamAppId) DO UPDATE SET
                    ProtonDbTier = excluded.ProtonDbTier,
                    SteamDeckCategory = excluded.SteamDeckCategory,
                    CheckedAtUtc = excluded.CheckedAtUtc;
                """;
            cmd.Parameters.AddWithValue("$id", report.SteamAppId);
            cmd.Parameters.AddWithValue("$tier", (object?)report.ProtonDbTier ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$deck", (object?)report.SteamDeckCategory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$checked", report.CheckedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private static string? ResolveSteamAppId(Game game, string? steamAppIdHint)
    {
        foreach (var copy in game.SourceCopies)
        {
            if (!copy.IsRetired && string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(copy.ExternalId) && copy.ExternalId.All(char.IsDigit))
            {
                return copy.ExternalId;
            }
        }
        if (!string.IsNullOrWhiteSpace(steamAppIdHint) && steamAppIdHint.Trim().All(char.IsDigit))
            return steamAppIdHint.Trim();
        return null;
    }

    private static bool IsNativeLinuxLocalCopy(GameCopy copy)
    {
        if (!string.Equals(copy.Store, "Equipo", StringComparison.OrdinalIgnoreCase)) return false;
        var target = copy.LaunchTarget?.Trim();
        if (string.IsNullOrWhiteSpace(target)) return false;
        if (!target.StartsWith('/')) return false;
        var ext = Path.GetExtension(target);
        return !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".msi", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAntiCheatBlocked(string status) =>
        status.Equals("Broken", StringComparison.OrdinalIgnoreCase)
        || status.Equals("Denied", StringComparison.OrdinalIgnoreCase);

    private static bool IsAntiCheatSupported(string status) =>
        status.Equals("Supported", StringComparison.OrdinalIgnoreCase)
        || status.Equals("Running", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeProtonTier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "native" => "native",
            "platinum" => "platinum",
            "gold" => "gold",
            "silver" => "silver",
            "bronze" => "bronze",
            "borked" => "borked",
            _ => null
        };
    }

    internal static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var sb = new StringBuilder(title.Length);
        foreach (var ch in title)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        _dbGate.Dispose();
        _networkThrottle.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
