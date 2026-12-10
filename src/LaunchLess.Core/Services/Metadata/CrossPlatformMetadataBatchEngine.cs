using System.Diagnostics;
using System.Net.Http;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Emulation;

namespace LaunchLess.Desktop.Services.Metadata;

/// <summary>
/// Cross-platform metadata search, per-field &amp; per-image source-priority batch preview,
/// validated image download/apply, resumable batch checkpointing, ROM hash lookup, and safe batch undo
/// shared by Windows and Linux (Avalonia).
/// </summary>
public sealed class CrossPlatformMetadataBatchEngine
{
    private readonly LibraryStore _store;
    private readonly IReadOnlyList<IGameMetadataProvider> _availableProviders;
    private readonly CoreMetadataImageStore? _imageStore;

    public CrossPlatformMetadataBatchEngine(
        LibraryStore store,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        CoreMetadataImageStore? imageStore = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(availableProviders);
        _store = store;
        _availableProviders = availableProviders;
        _imageStore = imageStore;
    }

    public IReadOnlyList<IGameMetadataProvider> AvailableProviders => _availableProviders;
    public CoreMetadataImageStore? ImageStore => _imageStore;

    public Task<MetadataBatchPreview> CreateSourceBatchPreviewAsync(
        IReadOnlyList<Game> games,
        IReadOnlySet<string> slots,
        bool fillOnly,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        CreateSourceBatchPreviewCoreAsync(
            _store,
            games,
            _availableProviders,
            slots,
            fillOnly,
            includeImages: _imageStore is not null,
            progress,
            ct);

    public Task<MetadataBatchPreview> CreateSingleCandidatePreviewAsync(
        Game game,
        IGameMetadataProvider provider,
        MetadataCandidate candidate,
        IReadOnlySet<GameMetadataField> selectedFields,
        bool overwriteManual = false,
        IReadOnlySet<MetadataImageRole>? selectedImages = null,
        IReadOnlyDictionary<MetadataImageRole, MetadataImagePresentation>? imagePresentations = null,
        CancellationToken ct = default)
    {
        var effectiveImages = selectedImages;
        if (effectiveImages is null && _imageStore is not null)
        {
            effectiveImages = candidate.Images
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => pair.Key)
                .ToHashSet();
        }

        return CreateSingleCandidatePreviewCoreAsync(
            _store,
            game,
            provider,
            candidate,
            selectedFields,
            effectiveImages,
            overwriteManual,
            imagePresentations,
            ct);
    }

    public Task<MetadataApplyReport> ApplyPreviewAsync(
        MetadataBatchPreview preview,
        CancellationToken ct = default) =>
        ApplyPreviewAsync(_store, preview, _imageStore, ct);

    public Task<MetadataApplyReport> UndoBatchAsync(
        string batchId,
        string libraryIdentity,
        CancellationToken ct = default) =>
        UndoBatchAsync(_store, batchId, libraryIdentity, ct);

    public Task<MetadataBatchPreview?> ResumePendingBatchPreviewAsync(
        IReadOnlyList<Game> allGames,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        ResumePendingBatchPreviewCoreAsync(_store, allGames, _availableProviders, includeImages: _imageStore is not null, progress, ct);

    /// <summary>
    /// Resolves retro metadata for an emulated ROM copy by computing CRC32/MD5/SHA-1 checksums
    /// for ScreenScraper and falling back to TheGamesDB title lookup when configured.
    /// </summary>
    public Task<MetadataCandidate?> FindRetroMetadataByRomAsync(long copyId, CancellationToken ct = default) =>
        FindRetroMetadataByRomAsync(_store, copyId, _availableProviders, ct);

    public static Task<MetadataBatchPreview> CreateSourceBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> games,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IReadOnlySet<string> slots,
        bool fillOnly,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        CreateSourceBatchPreviewCoreAsync(
            store,
            games,
            availableProviders,
            slots,
            fillOnly,
            includeImages: false,
            progress,
            ct);

    public static Task<MetadataBatchPreview> CreateSourceBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> games,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IReadOnlySet<string> slots,
        bool fillOnly,
        CoreMetadataImageStore imageStore,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imageStore);
        return CreateSourceBatchPreviewCoreAsync(
            store,
            games,
            availableProviders,
            slots,
            fillOnly,
            includeImages: true,
            progress,
            ct);
    }

    private static async Task<MetadataBatchPreview> CreateSourceBatchPreviewCoreAsync(
        LibraryStore store,
        IReadOnlyList<Game> games,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IReadOnlySet<string> slots,
        bool fillOnly,
        bool includeImages,
        IProgress<string>? progress,
        CancellationToken ct)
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

            if (includeImages)
            {
                foreach (var slot in Enum.GetValues<MetadataImageRole>())
                {
                    if (!slots.Contains(slot.ToString())) continue;
                    var current = snapshot.Images.GetValueOrDefault(slot);
                    var hasValue = current is not null && File.Exists(current.LocalPath);
                    if (current?.IsManual == true
                        || (fillOnly && hasValue)
                        || (slot == MetadataImageRole.Cover
                            && (!string.IsNullOrWhiteSpace(game.CoverPath) || (fillOnly && game.HasSteamCopy))))
                        continue;

                    foreach (var providerId in GetOrder(slot.ToString(), current?.PinnedProvider))
                    {
                        var (candidate, failed) = await ReadCandidateAsync(providerId).ConfigureAwait(false);
                        if (failed && hasValue) break;
                        if (candidate?.Images.GetValueOrDefault(slot) is { } url && !string.IsNullOrWhiteSpace(url))
                        {
                            if (!hasValue || current is null || current.ProviderUrl != url || current.ProviderId != candidate.ExternalId
                                || !string.Equals(current.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase))
                            {
                                images[slot] = new MetadataImageEdit(
                                    MetadataChangeAction.Set,
                                    ProviderUrl: url,
                                    Source: GetSource(providerId),
                                    ProviderId: candidate.ExternalId,
                                    Presentation: current?.Presentation)
                                {
                                    ProviderKey = providerId
                                };
                            }
                            break;
                        }
                        if (hasValue && string.Equals(current?.SourceLabel, providerId, StringComparison.OrdinalIgnoreCase)) break;
                    }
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

    public static Task<MetadataBatchPreview> CreateSingleCandidatePreviewAsync(
        LibraryStore store,
        Game game,
        IGameMetadataProvider provider,
        MetadataCandidate candidate,
        IReadOnlySet<GameMetadataField> selectedFields,
        bool overwriteManual = false,
        CancellationToken ct = default) =>
        CreateSingleCandidatePreviewCoreAsync(
            store,
            game,
            provider,
            candidate,
            selectedFields,
            selectedImages: null,
            overwriteManual,
            imagePresentations: null,
            ct);

    public static Task<MetadataBatchPreview> CreateSingleCandidatePreviewAsync(
        LibraryStore store,
        Game game,
        IGameMetadataProvider provider,
        MetadataCandidate candidate,
        IReadOnlySet<GameMetadataField> selectedFields,
        IReadOnlySet<MetadataImageRole>? selectedImages,
        bool overwriteManual = false,
        IReadOnlyDictionary<MetadataImageRole, MetadataImagePresentation>? imagePresentations = null,
        CancellationToken ct = default) =>
        CreateSingleCandidatePreviewCoreAsync(
            store,
            game,
            provider,
            candidate,
            selectedFields,
            selectedImages,
            overwriteManual,
            imagePresentations,
            ct);

    private static async Task<MetadataBatchPreview> CreateSingleCandidatePreviewCoreAsync(
        LibraryStore store,
        Game game,
        IGameMetadataProvider provider,
        MetadataCandidate candidate,
        IReadOnlySet<GameMetadataField> selectedFields,
        IReadOnlySet<MetadataImageRole>? selectedImages,
        bool overwriteManual,
        IReadOnlyDictionary<MetadataImageRole, MetadataImagePresentation>? imagePresentations,
        CancellationToken ct)
    {
        var snapshot = await store.GetMetadataSnapshotAsync(game.Id, ct).ConfigureAwait(false);
        var source = GetSource(provider.Id);
        var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
        foreach (var field in selectedFields)
        {
            if (field == GameMetadataField.UserRating) continue;
            var current = snapshot.Fields.GetValueOrDefault(field);
            if (current?.IsManualOverride == true && !overwriteManual) continue;
            if (candidate.Fields.GetValueOrDefault(field) is { } raw && TryNormalize(field, raw, out _))
            {
                fields[field] = new MetadataFieldEdit(
                    MetadataChangeAction.Set,
                    raw,
                    source,
                    candidate.ExternalId,
                    ResetManualOverride: overwriteManual)
                {
                    ProviderKey = provider.Id
                };
            }
        }

        var images = new Dictionary<MetadataImageRole, MetadataImageEdit>();
        if (selectedImages is { Count: > 0 })
        {
            foreach (var role in selectedImages)
            {
                var current = snapshot.Images.GetValueOrDefault(role);
                if (current?.IsManual == true && !overwriteManual) continue;
                if (!candidate.Images.TryGetValue(role, out var url) || string.IsNullOrWhiteSpace(url)) continue;

                MetadataImagePresentation? presentation = null;
                if (imagePresentations is not null && imagePresentations.TryGetValue(role, out var selectedPresentation))
                    presentation = selectedPresentation.Validate();
                else
                    presentation = current?.Presentation;

                images[role] = new MetadataImageEdit(
                    MetadataChangeAction.Set,
                    ProviderUrl: url,
                    Source: source,
                    ProviderId: candidate.ExternalId,
                    Presentation: presentation)
                {
                    ProviderKey = provider.Id,
                    ReplaceProtectedImage = overwriteManual
                };
            }
        }

        var edit = new GameMetadataEdit(
            game.Id,
            fields,
            images,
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

    public static Task<MetadataApplyReport> ApplyPreviewAsync(
        LibraryStore store,
        MetadataBatchPreview preview,
        CancellationToken ct = default) =>
        ApplyPreviewAsync(store, preview, imageStore: null, ct);

    public static async Task<MetadataApplyReport> ApplyPreviewAsync(
        LibraryStore store,
        MetadataBatchPreview preview,
        CoreMetadataImageStore? imageStore,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(preview);

        var results = new List<MetadataApplyItemResult>(preview.Items.Count);
        for (var index = 0; index < preview.Items.Count; index++)
        {
            var item = preview.Items[index];
            if (ct.IsCancellationRequested)
            {
                results.AddRange(preview.Items.Skip(index).Select(pending =>
                    new MetadataApplyItemResult(pending.GameId, pending.GameTitle, MetadataApplyState.Cancelled, "Pendiente de aplicar.")));
                break;
            }

            var hasEffectiveChanges = item.Edit.Fields.Values.Any(e => e.Action != MetadataChangeAction.Keep || e.UseAutomaticSource)
                || item.ImageChanges > 0
                || item.Edit.ApproveAssociation;
            if (!hasEffectiveChanges)
            {
                results.Add(new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Unchanged, "Sin cambios."));
                continue;
            }

            var prepared = new Dictionary<MetadataImageRole, PreparedMetadataImage>();
            try
            {
                foreach (var (role, edit) in item.Edit.Images)
                {
                    ct.ThrowIfCancellationRequested();
                    if (edit.Action != MetadataChangeAction.Set) continue;
                    if (imageStore is null)
                        throw new InvalidOperationException("No hay un almacén de imágenes configurado para descargar y guardar los medios de metadatos.");
                    prepared[role] = await imageStore.PrepareAsync(role, edit, ct).ConfigureAwait(false);
                }

                var saved = await store.SaveMetadataPreviewItemAsync(item, preview.LibraryIdentity, prepared, ct).ConfigureAwait(false);
                if (saved.State != MetadataApplyState.Applied && imageStore is not null)
                {
                    foreach (var image in prepared.Values)
                        imageStore.DeletePrepared(image);
                }
                results.Add(saved);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (imageStore is not null)
                {
                    foreach (var image in prepared.Values)
                        imageStore.DeletePrepared(image);
                }
                results.AddRange(preview.Items.Skip(index).Select(pending =>
                    new MetadataApplyItemResult(pending.GameId, pending.GameTitle, MetadataApplyState.Cancelled, "Pendiente de aplicar.")));
                break;
            }
            catch (Exception error)
            {
                if (imageStore is not null)
                {
                    foreach (var image in prepared.Values)
                        imageStore.DeletePrepared(image);
                }
                results.Add(new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Failed, SafeError(error)));
            }
        }

        if (imageStore is not null && !ct.IsCancellationRequested && results.Any(result => result.State == MetadataApplyState.Applied))
        {
            try
            {
                await imageStore.CollectUnreferencedAsync(store, gracePeriod: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceWarning("Metadata image cleanup was deferred: {0}", error.Message);
            }
        }

        return new MetadataApplyReport(results);
    }

    public static Task<MetadataApplyReport> UndoBatchAsync(
        LibraryStore store,
        string batchId,
        string libraryIdentity,
        CancellationToken ct = default) =>
        store.UndoMetadataBatchAsync(batchId, libraryIdentity, ct);

    public static Task<MetadataBatchPreview?> ResumePendingBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> allGames,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        ResumePendingBatchPreviewCoreAsync(store, allGames, availableProviders, includeImages: false, progress, ct);

    public static Task<MetadataBatchPreview?> ResumePendingBatchPreviewAsync(
        LibraryStore store,
        IReadOnlyList<Game> allGames,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        CoreMetadataImageStore imageStore,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imageStore);
        return ResumePendingBatchPreviewCoreAsync(store, allGames, availableProviders, includeImages: true, progress, ct);
    }

    private static async Task<MetadataBatchPreview?> ResumePendingBatchPreviewCoreAsync(
        LibraryStore store,
        IReadOnlyList<Game> allGames,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        bool includeImages,
        IProgress<string>? progress,
        CancellationToken ct)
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
        return await CreateSourceBatchPreviewCoreAsync(
            store,
            subset,
            availableProviders,
            cp.Slots.ToHashSet(StringComparer.OrdinalIgnoreCase),
            cp.FillOnly,
            includeImages,
            progress,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks up retro metadata for an emulated ROM copy by computing CRC32/MD5/SHA-1 hashes against
    /// <see cref="ScreenScraperMetadataProvider"/> and falling back to <see cref="TheGamesDbMetadataProvider"/>
    /// by cleaned ROM title when ScreenScraper is unavailable or returns no match.
    /// </summary>
    public static async Task<MetadataCandidate?> FindRetroMetadataByRomAsync(
        LibraryStore store,
        long copyId,
        IReadOnlyList<IGameMetadataProvider> availableProviders,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(availableProviders);
        if (copyId <= 0) throw new ArgumentOutOfRangeException(nameof(copyId));

        var games = await store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
        var copy = games
            .SelectMany(g => g.SourceCopies)
            .FirstOrDefault(c => c.Id == copyId);

        if (copy is null || copy.Store != "Emulador" || copy.IsRetired || !File.Exists(copy.ExternalId))
            throw new InvalidOperationException("Selecciona una copia emulada disponible.");

        var romMetadata = await store.GetRomCopyMetadataAsync(copyId, ct).ConfigureAwait(false);
        var screenScraper = availableProviders.OfType<ScreenScraperMetadataProvider>().FirstOrDefault();
        var theGamesDb = availableProviders.OfType<TheGamesDbMetadataProvider>().FirstOrDefault();
        if (screenScraper is null && theGamesDb is null)
            throw new InvalidOperationException("No hay proveedores retro (ScreenScraper o TheGamesDB) disponibles.");

        if (screenScraper is not null)
        {
            var checksums = await RomHashCalculator.ComputeFileChecksumsAsync(copy.ExternalId, ct: ct).ConfigureAwait(false);
            var fileSize = new FileInfo(copy.ExternalId).Length;
            try
            {
                var matched = await screenScraper.LookupByRomHashAsync(
                    romMetadata?.SystemKey,
                    Path.GetFileName(copy.ExternalId),
                    md5: checksums?.Md5,
                    crc32: checksums?.Crc32,
                    fileSizeBytes: fileSize,
                    cancellationToken: ct,
                    sha1: checksums?.Sha1).ConfigureAwait(false);
                if (matched is not null)
                    return matched;
            }
            catch (MetadataProviderException ex) when (ex.Failure is MetadataProviderFailure.MissingCredentials or MetadataProviderFailure.NotFound)
            {
                if (theGamesDb is null) throw;
            }
        }

        if (theGamesDb is not null)
        {
            var (cleanTitle, _, _) = RomTitleCleaner.ParseFileName(copy.ExternalId);
            var queryTitle = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : copy.SourceTitle;
            if (!string.IsNullOrWhiteSpace(queryTitle))
            {
                var results = await theGamesDb.SearchAsync(new MetadataSearchQuery(queryTitle, romMetadata?.SystemKey), ct).ConfigureAwait(false);
                if (results.Count > 0)
                    return results[0];
            }
        }

        return null;
    }

    private static MetadataFieldSource GetSource(string providerId) =>
        Enum.TryParse<MetadataFieldSource>(providerId, ignoreCase: true, out var source) && source != MetadataFieldSource.Manual
            ? source
            : MetadataFieldSource.Plugin;

    private static bool TryNormalize(GameMetadataField field, string raw, out string? normalized)
    {
        normalized = null;
        try { normalized = MetadataValueCodec.Normalize(field, raw); }
        catch (ArgumentException) { }
        return normalized is not null;
    }

    private static string SafeError(Exception exception) => exception switch
    {
        MetadataProviderException providerException => providerException.Message,
        InvalidDataException or IOException or ArgumentException or InvalidOperationException => exception.Message,
        _ => "No se pudo aplicar este juego. Sus datos anteriores siguen guardados."
    };
}
