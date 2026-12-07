using System.Net.Http;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Metadata;

/// <summary>
/// Cross-platform metadata search, per-field source-priority batch preview, transactional apply,
/// resumable batch checkpointing, and safe batch undo shared by Windows and Linux (Avalonia).
/// </summary>
public static class CrossPlatformMetadataBatchEngine
{
    public static async Task<MetadataBatchPreview> CreateSourceBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> games,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IReadOnlySet<string> slots,
        bool fillOnly,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var identity = await store.GetMetadataLibraryIdentityAsync(ct).ConfigureAwait(false);
        var stamp = await store.ReadMetadataPolicyStampAsync(ct).ConfigureAwait(false);
        var rules = LibraryStore.ParseMetadataSourceRules(stamp.Rules);
        var snapshots = await store.GetMetadataSnapshotsAsync(games.Select(g => g.Id), ct).ConfigureAwait(false);
        var providers = availableProviders.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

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
                        CancellationToken.None).ConfigureAwait(false);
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
                        var candidate = await source.GetDetailsAsync(association.ExternalId, ct).ConfigureAwait(false);
                        outcome = string.Equals(candidate.Provider, source.Id, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(candidate.ExternalId, association.ExternalId, StringComparison.Ordinal)
                            ? (candidate, false) : (null, true);
                    }
                    catch (MetadataProviderException ex)
                    {
                        if (ex.Failure is MetadataProviderFailure.Authentication or MetadataProviderFailure.MissingCredentials
                            or MetadataProviderFailure.RateLimited or MetadataProviderFailure.Network or MetadataProviderFailure.ServiceUnavailable)
                            unavailableProviders.Add(source.Id);
                        outcome = (null, true);
                    }
                    catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                    {
                        unavailableProviders.Add(source.Id);
                        outcome = (null, true);
                    }
                    candidates[key] = outcome;
                }
                if (outcome.Unavailable) unavailable.Add(providerId);
                return outcome;
            }

            foreach (var slot in Enum.GetValues<GameMetadataField>())
            {
                if (slot == GameMetadataField.UserRating || !slots.Contains(slot.ToString())) continue;
                var current = snapshot.Fields.GetValueOrDefault(slot);
                var hasValue = !string.IsNullOrWhiteSpace(current?.Value);
                if (current?.IsManualOverride == true || (fillOnly && hasValue)) continue;

                foreach (var providerId in GetOrder(slot.ToString(), current?.PinnedProvider))
                {
                    var (candidate, failed) = await ReadCandidateAsync(providerId).ConfigureAwait(false);
                    if (failed && hasValue) break;
                    if (candidate?.Fields.GetValueOrDefault(slot) is { } raw && TryNormalize(slot, raw, out var normalized))
                    {
                        if (current is null || !string.Equals(current.Value, normalized, StringComparison.Ordinal)
                            || !string.Equals(current.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)
                            || current.ProviderId != candidate.ExternalId)
                        {
                            fields[slot] = new(MetadataChangeAction.Set, raw, GetSource(providerId), candidate.ExternalId) { ProviderKey = providerId };
                        }
                        break;
                    }
                    if (hasValue && string.Equals(current?.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)) break;
                }
            }

            if (unavailable.Count > 0)
                notes[game.Id] = LocalizationService.Format("Fuentes pendientes: {0}", string.Join(", ", unavailable));
            else if (!snapshot.Associations.Keys.Any(providers.ContainsKey))
                notes[game.Id] = LocalizationService.Translate("Confirma primero una coincidencia para este juego.");

            edits.Add(new GameMetadataEdit(game.Id, fields, images) { ExpectedRevision = snapshot.Revision });
            remainingIds.Remove(game.Id);
            completed++;
        }

        if (unavailableProviders.Count > 0 && notes.Count > 0)
        {
            await MetadataBatchCheckpointService.SaveAsync(
                store,
                new MetadataBatchCheckpoint(batchId, notes.Keys.ToArray(), slots.ToArray(), fillOnly, games.Count - notes.Count, games.Count, unavailableProviders.ToArray(), DateTimeOffset.UtcNow),
                ct).ConfigureAwait(false);
        }
        else
        {
            await MetadataBatchCheckpointService.ClearAsync(store, ct).ConfigureAwait(false);
        }

        var preview = await store.CreateMetadataPreviewAsync(edits, ct).ConfigureAwait(false);
        if (preview.LibraryIdentity != identity || stamp != await store.ReadMetadataPolicyStampAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("La biblioteca o sus prioridades cambiaron. Vuelve a preparar la revisión.");

        var undoBatch = Guid.NewGuid().ToString("N");
        return preview with
        {
            Items = preview.Items.Select(item => item with
            {
                SourcePolicy = stamp,
                UndoBatchId = undoBatch,
                ReviewNote = notes.GetValueOrDefault(item.GameId)
            }).ToArray()
        };
    }

    public static async Task<MetadataBatchPreview> CreateSingleCandidatePreviewAsync(
        LibraryStore store,
        Game game,
        IGameMetadataProvider provider,
        MetadataCandidate candidate,
        IReadOnlySet<GameMetadataField> selectedFields,
        bool overwriteManual = false,
        CancellationToken ct = default)
    {
        var snapshot = await store.GetMetadataSnapshotAsync(game.Id, ct).ConfigureAwait(false);
        var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
        foreach (var field in selectedFields)
        {
            if (field == GameMetadataField.UserRating) continue;
            var current = snapshot.Fields.GetValueOrDefault(field);
            if (current?.IsManualOverride == true && !overwriteManual) continue;
            if (candidate.Fields.GetValueOrDefault(field) is { } raw && TryNormalize(field, raw, out _))
            {
                fields[field] = new(MetadataChangeAction.Set, raw, GetSource(provider.Id), candidate.ExternalId)
                {
                    ProviderKey = provider.Id
                };
            }
        }
        var edit = new GameMetadataEdit(
            game.Id,
            fields,
            new Dictionary<MetadataImageRole, MetadataImageEdit>(),
            ApproveAssociation: true,
            AssociatedProvider: provider.Id,
            AssociatedExternalId: candidate.ExternalId)
        {
            ExpectedRevision = snapshot.Revision
        };
        var preview = await store.CreateMetadataPreviewAsync([edit], ct).ConfigureAwait(false);
        var undoBatch = Guid.NewGuid().ToString("N");
        return preview with
        {
            Items = preview.Items.Select(item => item with { UndoBatchId = undoBatch }).ToArray()
        };
    }

    public static async Task<MetadataApplyReport> ApplyPreviewAsync(
        LibraryStore store,
        MetadataBatchPreview preview,
        CancellationToken ct = default)
    {
        var results = new List<MetadataApplyItemResult>(preview.Items.Count);
        var emptyImages = new Dictionary<MetadataImageRole, PreparedMetadataImage>();
        foreach (var item in preview.Items)
        {
            ct.ThrowIfCancellationRequested();
            var hasEffectiveChanges = item.Edit.Fields.Values.Any(e => e.Action != MetadataChangeAction.Keep || e.UseAutomaticSource)
                || item.ImageChanges > 0
                || item.Edit.ApproveAssociation;
            if (!hasEffectiveChanges)
            {
                results.Add(new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Unchanged, "Sin cambios."));
                continue;
            }
            var saved = await store.SaveMetadataPreviewItemAsync(item, preview.LibraryIdentity, emptyImages, ct).ConfigureAwait(false);
            results.Add(saved);
        }
        return new MetadataApplyReport(results);
    }

    public static Task<MetadataApplyReport> UndoBatchAsync(
        LibraryStore store,
        string batchId,
        string libraryIdentity,
        CancellationToken ct = default) =>
        store.UndoMetadataBatchAsync(batchId, libraryIdentity, ct);

    public static async Task<MetadataBatchPreview?> ResumePendingBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> allGames,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var cp = await MetadataBatchCheckpointService.LoadAsync(store, ct).ConfigureAwait(false);
        if (cp is null) return null;
        var wanted = cp.RemainingGameIds.ToHashSet();
        var subset = allGames.Where(g => wanted.Contains(g.Id)).ToArray();
        if (subset.Length == 0)
        {
            await MetadataBatchCheckpointService.ClearAsync(store, ct).ConfigureAwait(false);
            return null;
        }
        return await CreateSourceBatchPreviewAsync(
            store,
            subset,
            availableProviders,
            cp.Slots.ToHashSet(StringComparer.OrdinalIgnoreCase),
            cp.FillOnly,
            progress,
            ct).ConfigureAwait(false);
    }

    private static MetadataFieldSource GetSource(string providerId) =>
        string.Equals(providerId, "IGDB", StringComparison.OrdinalIgnoreCase)
            ? MetadataFieldSource.Igdb
            : MetadataFieldSource.Plugin;

    private static bool TryNormalize(GameMetadataField field, string raw, out string? normalized)
    {
        normalized = null;
        try { normalized = MetadataValueCodec.Normalize(field, raw); }
        catch (ArgumentException) { }
        return normalized is not null;
    }
}
