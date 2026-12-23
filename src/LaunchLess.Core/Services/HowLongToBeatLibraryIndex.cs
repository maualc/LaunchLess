using System.Collections.Concurrent;
using System.Diagnostics;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Single-query O(1) in-memory library index for HowLongToBeat estimates with persisted 14-day negative cache
/// and polite concurrency-1 rate-limited hydration (>= 350 ms spacing).
/// </summary>
public sealed class HowLongToBeatLibraryIndex(LibraryStore store)
{
    public static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromDays(14);
    public static readonly TimeSpan DefaultRequestDelay = TimeSpan.FromMilliseconds(350);

    private volatile ConcurrentDictionary<long, GameHowLongToBeat> _entries = new();
    private readonly SemaphoreSlim _hydrationGate = new(1, 1);

    public int CachedEstimateCount => _entries.Values.Count(e => e.HasAnyEstimate);
    public int TotalIndexedRows => _entries.Count;
    public long LastLoadElapsedMs { get; private set; }

    public event EventHandler? Updated;

    public async Task<int> LoadAsync(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        // Fill a new index off the UI thread. Readers keep the previous one until the load succeeds.
        var map = new ConcurrentDictionary<long, GameHowLongToBeat>(Environment.ProcessorCount, _entries.Count);
        await Task.Run(() => store.ReadAllHowLongToBeatAsync(map, cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _entries = map;
        sw.Stop();
        LastLoadElapsedMs = sw.ElapsedMilliseconds;
        Updated?.Invoke(this, EventArgs.Empty);
        return map.Count;
    }

    public bool TryGet(long gameId, out GameHowLongToBeat entry)
    {
        if (_entries.TryGetValue(gameId, out var raw) && raw.HasAnyEstimate)
        {
            entry = raw;
            return true;
        }
        entry = default!;
        return false;
    }

    public bool TryGetRaw(long gameId, out GameHowLongToBeat entry) =>
        _entries.TryGetValue(gameId, out entry!);

    public bool IsNegativeCacheFresh(long gameId, DateTimeOffset? now = null)
    {
        if (!_entries.TryGetValue(gameId, out var entry) || !entry.IsNegativeCacheEntry)
            return false;
        var reference = now ?? DateTimeOffset.UtcNow;
        return entry.NotFoundObservedAtUtc is { } observed && reference - observed < NegativeCacheTtl;
    }

    public void Set(GameHowLongToBeat entry)
    {
        _entries[entry.GameId] = entry;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(long gameId)
    {
        if (_entries.TryRemove(gameId, out _))
            Updated?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyDictionary<long, int> BuildMainMinutesMap()
    {
        var map = new Dictionary<long, int>(_entries.Count);
        foreach (var (id, entry) in _entries)
        {
            if (entry.MainStoryMinutes is > 0)
                map[id] = entry.MainStoryMinutes.Value;
        }
        return map;
    }

    public Game ApplyToGame(Game game)
    {
        if (!TryGet(game.Id, out var hltb))
            return game.HltbMainMinutes is null && game.HltbCompactSummary == "—"
                ? game
                : game with { HltbMainMinutes = null, HltbCompactSummary = "—" };

        var compact = hltb.MainStoryMinutes is > 0
            ? GameHowLongToBeat.FormatMinutes(hltb.MainStoryMinutes)
            : hltb.MainExtraMinutes is > 0
                ? GameHowLongToBeat.FormatMinutes(hltb.MainExtraMinutes)
                : GameHowLongToBeat.FormatMinutes(hltb.CompletionistMinutes);
        return game with
        {
            HltbMainMinutes = hltb.MainStoryMinutes ?? hltb.MainExtraMinutes,
            HltbCompactSummary = compact
        };
    }

    /// <summary>
    /// Politely hydrates missing HLTB durations with strict concurrency = 1, >= 350 ms delay between requests,
    /// and persisted 14-day negative caching for titles with no match.
    /// </summary>
    public async Task<(int UpdatedCount, int NotFoundCount)> HydrateMissingAsync(
        IReadOnlyList<Game> games,
        HowLongToBeatService service,
        int maxGames = 30,
        TimeSpan? delayBetweenRequests = null,
        Action<int, int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!await _hydrationGate.WaitAsync(0, cancellationToken))
            return (0, 0);

        var delay = delayBetweenRequests is { TotalMilliseconds: >= 0 } d ? d : DefaultRequestDelay;
        var updatedCount = 0;
        var notFoundCount = 0;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var targets = games
                .Where(g => !g.IsHidden && !TryGet(g.Id, out _) && !IsNegativeCacheFresh(g.Id, now))
                .OrderByDescending(g => g.IsInstalled)
                .ThenByDescending(g => g.CompletionStatus == GameCompletionStatus.PlanToPlay)
                .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                .Take(Math.Max(1, maxGames))
                .ToArray();

            for (var i = 0; i < targets.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var game = targets[i];
                progress?.Invoke(i + 1, targets.Length);
                try
                {
                    var fetched = await service.GetOrFetchAsync(game.Id, game.Title, forceRefresh: false, ct: cancellationToken);
                    if (fetched is { HasAnyEstimate: true })
                    {
                        _entries[game.Id] = fetched;
                        updatedCount++;
                    }
                    else
                    {
                        var ts = DateTimeOffset.UtcNow;
                        await store.RecordHowLongToBeatNotFoundAsync(game.Id, ts, cancellationToken);
                        _entries[game.Id] = new GameHowLongToBeat(game.Id, null, string.Empty, null, null, null, ts)
                        {
                            NotFoundObservedAtUtc = ts
                        };
                        notFoundCount++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLog.Warning("HowLongToBeatLibraryIndex", $"HLTB hydration skipped for {game.Title}", ex);
                }

                if (i + 1 < targets.Length && delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }

            if (updatedCount > 0 || notFoundCount > 0)
                Updated?.Invoke(this, EventArgs.Empty);

            return (updatedCount, notFoundCount);
        }
        finally
        {
            _hydrationGate.Release();
        }
    }
}
