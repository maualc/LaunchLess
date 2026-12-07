using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed record MetadataBatchCheckpoint(
    string BatchId,
    long[] RemainingGameIds,
    string[] Slots,
    bool FillOnly,
    int CompletedCount,
    int TotalCount,
    string[] PendingProviders,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Persists pending metadata batch queues so an interrupted, cancelled, or rate-limited batch
/// can be resumed later from the exact remaining games without losing completed work or manual overrides.
/// </summary>
public static class MetadataBatchCheckpointService
{
    public const string PreferenceKey = "metadata.batch.checkpoint.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<MetadataBatchCheckpoint?> LoadAsync(LibraryStore store, CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var cp = JsonSerializer.Deserialize<MetadataBatchCheckpoint>(raw, JsonOptions);
            return cp is { RemainingGameIds.Length: > 0 } ? cp : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Task SaveAsync(LibraryStore store, MetadataBatchCheckpoint checkpoint, CancellationToken ct = default)
    {
        if (checkpoint.RemainingGameIds.Length == 0)
            return ClearAsync(store, ct);
        return store.SetPreferenceAsync(PreferenceKey, JsonSerializer.Serialize(checkpoint, JsonOptions), ct);
    }

    public static async Task<MetadataBatchCheckpoint?> MarkCompletedAsync(
        LibraryStore store,
        long completedGameId,
        CancellationToken ct = default)
    {
        var current = await LoadAsync(store, ct).ConfigureAwait(false);
        if (current is null) return null;
        var remaining = current.RemainingGameIds.Where(id => id != completedGameId).ToArray();
        if (remaining.Length == 0)
        {
            await ClearAsync(store, ct).ConfigureAwait(false);
            return null;
        }
        var updated = current with
        {
            RemainingGameIds = remaining,
            CompletedCount = Math.Min(current.TotalCount, current.CompletedCount + 1),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        await SaveAsync(store, updated, ct).ConfigureAwait(false);
        return updated;
    }

    public static Task ClearAsync(LibraryStore store, CancellationToken ct = default) =>
        store.SetPreferenceAsync(PreferenceKey, "", ct);
}
