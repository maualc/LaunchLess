using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed partial class GameMetadataService
{
    public async Task<MetadataBatchPreview> CreateSourceBatchPreviewAsync(IReadOnlyList<Game> games, IReadOnlySet<string> slots, bool fillOnly,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var ct = linked.Token;
        var identity = await store.GetMetadataLibraryIdentityAsync(ct);
        var stamp = await store.ReadMetadataPolicyStampAsync(ct);
        var rules = LibraryStore.ParseMetadataSourceRules(stamp.Rules);
        var snapshots = await store.GetMetadataSnapshotsAsync(games.Select(game => game.Id), ct);
        var providers = AvailableProviders.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var edits = new List<GameMetadataEdit>(games.Count);
        var notes = new Dictionary<long, string>();
        var candidates = new Dictionary<(string Provider, string Id), (MetadataCandidate? Candidate, bool Unavailable)>();
        var unavailableProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batchId = Guid.NewGuid().ToString("N");
        var remainingIds = games.Select(g => g.Id).ToList();
        var completed = 0;
        for (var index = 0; index < games.Count; index++)
        {
            if (ct.IsCancellationRequested)
            {
                if (remainingIds.Count > 0)
                {
                    await MetadataBatchCheckpointService.SaveAsync(
                        store,
                        new MetadataBatchCheckpoint(batchId, remainingIds.ToArray(), slots.ToArray(), fillOnly, completed, games.Count, unavailableProviders.ToArray(), DateTimeOffset.UtcNow),
                        CancellationToken.None);
                }
                ct.ThrowIfCancellationRequested();
            }
            var game = games[index];
            var snapshot = snapshots[game.Id];
            var emulated = game.Copies.Any(copy => !copy.IsRetired && copy.Store == "Emulador")
                && game.Copies.All(copy => copy.IsRetired || copy.Store == "Emulador");
            progress?.Report(LocalizationService.Format("Revisando {0} de {1} · {2}", index + 1, games.Count, game.Title));
            var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
            var images = new Dictionary<MetadataImageRole, MetadataImageEdit>();
            var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IEnumerable<string> GetOrder(string slot, string? pin)
            {
                var order = rules.GetOrder(emulated, slot);
                var defaults = emulated ? providers.Keys : new[] { "Steam", "Epic" }.Concat(providers.Keys);
                return (pin is null ? [] : new[] { pin }).Concat(order.Length == 0 ? defaults : order)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
            }

            async Task<(MetadataCandidate? Candidate, bool Unavailable)> ReadCandidateAsync(string providerId)
            {
                if (!snapshot.Associations.TryGetValue(providerId, out var association)) return (null, false);
                if (!providers.TryGetValue(providerId, out var source))
                {
                    // Store imports refresh their own confirmed data.
                    if (providerId is "Steam" or "Epic") return (null, false);
                    unavailable.Add(providerId);
                    return (null, true);
                }
                var key = (source.Id, association.ExternalId);
                if (!candidates.TryGetValue(key, out var outcome))
                {
                    if (unavailableProviders.Contains(source.Id))
                    {
                        unavailable.Add(source.Id);
                        return (null, true);
                    }
                    try
                    {
                        var candidate = await source.GetDetailsAsync(association.ExternalId, ct);
                        outcome = string.Equals(candidate.Provider, source.Id, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(candidate.ExternalId, association.ExternalId, StringComparison.Ordinal)
                            ? (candidate, false) : (null, true);
                    }
                    catch (MetadataProviderException exception)
                    {
                        if (exception.Failure is MetadataProviderFailure.Authentication or MetadataProviderFailure.MissingCredentials
                            or MetadataProviderFailure.RateLimited or MetadataProviderFailure.Network or MetadataProviderFailure.ServiceUnavailable)
                            unavailableProviders.Add(source.Id);
                        outcome = (null, true);
                    }
                    catch (Exception exception) when (exception is HttpRequestException
                        || exception is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        unavailableProviders.Add(source.Id);
                        outcome = (null, true);
                    }
                    candidates.Add(key, outcome);
                }
                if (outcome.Unavailable) unavailable.Add(providerId);
                return outcome;
            }

            foreach (var slot in Enum.GetValues<GameMetadataField>())
            {
                if (slot == GameMetadataField.UserRating || !slots.Contains(slot.ToString())) continue;
                var current = snapshot.Fields.GetValueOrDefault(slot);
                var hasValue = !string.IsNullOrWhiteSpace(current?.Value);
                if (current?.IsManualOverride == true || fillOnly && hasValue) continue;
                foreach (var providerId in GetOrder(slot.ToString(), current?.PinnedProvider))
                {
                    var (candidate, failed) = await ReadCandidateAsync(providerId);
                    if (failed && hasValue) break;
                    if (candidate?.Fields.GetValueOrDefault(slot) is { } raw
                        && TryNormalizeCandidate(slot, raw, out var normalized))
                    {
                        if (current is null || !string.Equals(current.Value, normalized, StringComparison.Ordinal)
                            || !string.Equals(current.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)
                            || current.ProviderId != candidate.ExternalId)
                            fields[slot] = new(MetadataChangeAction.Set, raw, GetSource(providerId), candidate.ExternalId)
                                { ProviderKey = providerId };
                        break;
                    }
                    if (hasValue && string.Equals(current?.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)) break;
                }
            }

            foreach (var slot in Enum.GetValues<MetadataImageRole>())
            {
                if (!slots.Contains(slot.ToString())) continue;
                var current = snapshot.Images.GetValueOrDefault(slot);
                var hasValue = current is not null && File.Exists(current.LocalPath);
                if (current?.IsManual == true || fillOnly && hasValue || slot == MetadataImageRole.Cover
                    && (!string.IsNullOrWhiteSpace(game.CoverPath) || fillOnly && game.HasSteamCopy)) continue;
                foreach (var providerId in GetOrder(slot.ToString(), current?.PinnedProvider))
                {
                    var (candidate, failed) = await ReadCandidateAsync(providerId);
                    if (failed && hasValue) break;
                    if (candidate?.Images.GetValueOrDefault(slot) is { } url && !string.IsNullOrWhiteSpace(url))
                    {
                        if (!hasValue || current is null || current.ProviderUrl != url || current.ProviderId != candidate.ExternalId
                            || !string.Equals(current.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase))
                            images[slot] = new(MetadataChangeAction.Set, ProviderUrl: url, Source: GetSource(providerId),
                                ProviderId: candidate.ExternalId, Presentation: current?.Presentation) { ProviderKey = providerId };
                        break;
                    }
                    if (hasValue && string.Equals(current?.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)) break;
                }
            }

            if (unavailable.Count > 0)
                notes[game.Id] = LocalizationService.Format("Fuentes pendientes: {0}", string.Join(", ", unavailable));
            else if (!snapshot.Associations.Keys.Any(providers.ContainsKey))
                notes[game.Id] = LocalizationService.Translate("Revisa y confirma una coincidencia en el Gestor.");
            edits.Add(new GameMetadataEdit(game.Id, fields, images) { ExpectedRevision = snapshot.Revision });
            remainingIds.Remove(game.Id);
            completed++;
        }

        if (unavailableProviders.Count > 0)
        {
            var pendingGameIds = notes.Keys.ToArray();
            if (pendingGameIds.Length > 0)
            {
                await MetadataBatchCheckpointService.SaveAsync(
                    store,
                    new MetadataBatchCheckpoint(batchId, pendingGameIds, slots.ToArray(), fillOnly, games.Count - pendingGameIds.Length, games.Count, unavailableProviders.ToArray(), DateTimeOffset.UtcNow),
                    ct);
            }
        }
        else
        {
            await MetadataBatchCheckpointService.ClearAsync(store, ct);
        }

        var preview = await store.CreateMetadataPreviewAsync(edits, ct);
        if (preview.LibraryIdentity != identity || stamp != await store.ReadMetadataPolicyStampAsync(ct))
            throw new InvalidOperationException("La biblioteca o sus prioridades cambiaron. Vuelve a preparar la revisión.");
        var undoBatch = Guid.NewGuid().ToString("N");
        return preview with
        {
            Items = preview.Items.Select(item => item with
            {
                SourcePolicy = stamp, UndoBatchId = undoBatch, ReviewNote = notes.GetValueOrDefault(item.GameId)
            }).ToArray()
        };
    }

    public async Task<MetadataBatchPreview?> ResumeSourceBatchPreviewAsync(
        IReadOnlyList<Game> allLibraryGames,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var checkpoint = await MetadataBatchCheckpointService.LoadAsync(store, cancellationToken);
        if (checkpoint is null) return null;
        var wanted = checkpoint.RemainingGameIds.ToHashSet();
        var remaining = allLibraryGames.Where(g => wanted.Contains(g.Id)).ToArray();
        if (remaining.Length == 0)
        {
            await MetadataBatchCheckpointService.ClearAsync(store, cancellationToken);
            return null;
        }
        var slotSet = checkpoint.Slots.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return await CreateSourceBatchPreviewAsync(remaining, slotSet, checkpoint.FillOnly, progress, cancellationToken);
    }

    public async Task<MetadataApplyReport> UndoSourceBatchAsync(string batchId, string identity, CancellationToken ct)
    {
        await using var lease = await operationGate.EnterAsync(ct);
        return await store.UndoMetadataBatchAsync(batchId, identity, ct);
    }

    private static bool TryNormalizeCandidate(GameMetadataField slot, string value, out string? normalized)
    {
        normalized = null;
        try { normalized = MetadataValueCodec.Normalize(slot, value); }
        catch (ArgumentException) { }
        return normalized is not null;
    }
}
