using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Diagnostics;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed class GameMetadataService(
    LibraryStore store,
    IGameMetadataProvider provider,
    MetadataImageStore imageStore,
    LibraryOperationGate operationGate,
    IgdbCredentialStore credentials,
    CancellationToken shutdownToken = default)
{
    private readonly CancellationToken _shutdownToken = shutdownToken;
    private volatile IReadOnlyList<IGameMetadataProvider> _pluginProviders = [];
    private volatile IReadOnlyList<IGameMetadataProvider> _extraBuiltInProviders = [];
    public string ProviderName => provider.Name;
    public IReadOnlyList<IGameMetadataProvider> AvailableProviders =>
        [provider, .. _extraBuiltInProviders, .. _pluginProviders];

    public void SetExtraBuiltInProviders(IReadOnlyList<IGameMetadataProvider> builtInProviders) =>
        _extraBuiltInProviders = builtInProviders.ToArray();

    public void SetPluginProviders(IReadOnlyList<IGameMetadataProvider> pluginProviders) =>
        _pluginProviders = pluginProviders.ToArray();

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        return await provider.SearchAsync(query, linked.Token);
    }

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string providerName, MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        var target = ResolveProvider(providerName);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        return await target.SearchAsync(query, linked.Token);
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        return await provider.GetDetailsAsync(externalId, linked.Token);
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string providerName, string externalId, CancellationToken cancellationToken = default)
    {
        var target = ResolveProvider(providerName);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        return await target.GetDetailsAsync(externalId, linked.Token);
    }

    private IGameMetadataProvider ResolveProvider(string providerName) =>
        AvailableProviders.FirstOrDefault(p =>
            string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase)
            || (p is Services.Plugins.Adapters.PluginMetadataProviderAdapter adapter
                && string.Equals($"plugin:{adapter.PluginId}", providerName, StringComparison.OrdinalIgnoreCase)))
        ?? provider;

    public Task<GameMetadataSnapshot> GetSnapshotAsync(long gameId, CancellationToken cancellationToken = default) =>
        store.GetMetadataSnapshotAsync(gameId, cancellationToken);

    public async Task<BitmapSource> LoadPreviewImageAsync(string url, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        return await imageStore.LoadPreviewAsync(url, linked.Token);
    }

    public Task<IReadOnlyDictionary<long, GameMetadataSnapshot>> GetSnapshotsAsync(IEnumerable<long> gameIds, CancellationToken cancellationToken = default) =>
        store.GetMetadataSnapshotsAsync(gameIds, cancellationToken);

    public Task<bool> HasProviderCredentialsAsync(CancellationToken cancellationToken = default) => credentials.HasCredentialsAsync(cancellationToken);

    public Task<string?> GetProviderClientIdAsync(CancellationToken cancellationToken = default) => credentials.GetClientIdAsync(cancellationToken);

    public async Task SaveProviderCredentialsAsync(string clientId, string clientSecret, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await using var lease = await operationGate.EnterAsync(linked.Token);
        await credentials.SaveAsync(clientId, clientSecret, linked.Token);
        if (provider is IgdbMetadataProvider igdb) igdb.ResetAccessToken();
    }

    public async Task RemoveProviderCredentialsAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await using var lease = await operationGate.EnterAsync(linked.Token);
        await credentials.RemoveAsync(linked.Token);
        if (provider is IgdbMetadataProvider igdb) igdb.ResetAccessToken();
    }

    public Task<MetadataBatchPreview> CreatePreviewAsync(IEnumerable<GameMetadataEdit> edits, CancellationToken cancellationToken = default) =>
        store.CreateMetadataPreviewAsync(edits, cancellationToken);

    public Task<MetadataBatchPreview> CreateManualPreviewAsync(
        IEnumerable<long> gameIds,
        IReadOnlyDictionary<GameMetadataField, MetadataFieldEdit> fields,
        IReadOnlyDictionary<MetadataImageRole, MetadataImageEdit> images,
        CancellationToken cancellationToken = default)
    {
        var edits = gameIds.Distinct().Select(id => new GameMetadataEdit(id, fields, images));
        return store.CreateMetadataPreviewAsync(edits, cancellationToken);
    }

    public Task<MetadataBatchPreview> CreateCandidatePreviewAsync(
        long gameId,
        MetadataCandidate candidate,
        IEnumerable<GameMetadataField> selectedFields,
        IEnumerable<MetadataImageRole> selectedImages,
        IReadOnlyDictionary<MetadataImageRole, MetadataImagePresentation>? imagePresentations = null,
        CancellationToken cancellationToken = default)
    {
        var isPlugin = candidate.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase);
        var isRegisteredBuiltIn = AvailableProviders.Any(p => string.Equals(p.Name, candidate.Provider, StringComparison.OrdinalIgnoreCase));
        var fieldSource = isPlugin ? MetadataFieldSource.Plugin : MetadataFieldSource.Igdb;
        if (!isPlugin && !isRegisteredBuiltIn)
            throw new InvalidOperationException("La coincidencia procede de un proveedor no seleccionado.");
        var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
        foreach (var field in selectedFields.Distinct())
        {
            if (!candidate.Fields.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value)) continue;
            fields[field] = new MetadataFieldEdit(MetadataChangeAction.Set, value, fieldSource, candidate.ExternalId, ResetManualOverride: true);
        }
        var images = selectedImages.Distinct().ToDictionary(role => role, role =>
        {
            if (!candidate.Images.TryGetValue(role, out var url) || string.IsNullOrWhiteSpace(url))
                return new MetadataImageEdit(MetadataChangeAction.Keep);
            MetadataImagePresentation? presentation = null;
            if (imagePresentations is not null && imagePresentations.TryGetValue(role, out var selectedPresentation))
                presentation = selectedPresentation.Validate();
            return new MetadataImageEdit(MetadataChangeAction.Set, ProviderUrl: url, Source: fieldSource,
                ProviderId: candidate.ExternalId, Presentation: presentation);
        });
        return store.CreateMetadataPreviewAsync([
            new GameMetadataEdit(gameId, fields, images, ApproveAssociation: true,
                AssociatedProvider: candidate.Provider, AssociatedExternalId: candidate.ExternalId)
        ], cancellationToken);
    }

    public async Task<MetadataApplyReport> ApplyPreviewAsync(MetadataBatchPreview preview, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var applyToken = linked.Token;
        var results = new List<MetadataApplyItemResult>(preview.Items.Count);
        for (var index = 0; index < preview.Items.Count; index++)
        {
            var item = preview.Items[index];
            if (applyToken.IsCancellationRequested)
            {
                results.AddRange(preview.Items.Skip(index).Select(pending => new MetadataApplyItemResult(pending.GameId, pending.GameTitle, MetadataApplyState.Cancelled, "Pendiente de aplicar.")));
                break;
            }

            var prepared = new Dictionary<MetadataImageRole, PreparedMetadataImage>();
            try
            {
                foreach (var (role, edit) in item.Edit.Images)
                {
                    applyToken.ThrowIfCancellationRequested();
                    if (edit.Action == MetadataChangeAction.Set)
                        prepared[role] = await imageStore.PrepareAsync(role, edit, applyToken);
                }
                await using var lease = await operationGate.EnterAsync(applyToken);
                var result = await store.SaveMetadataPreviewItemAsync(item, preview.LibraryIdentity, prepared, applyToken);
                if (result.State != MetadataApplyState.Applied)
                    foreach (var image in prepared.Values) imageStore.DeletePrepared(image);
                results.Add(result);
            }
            catch (OperationCanceledException) when (applyToken.IsCancellationRequested)
            {
                foreach (var image in prepared.Values) imageStore.DeletePrepared(image);
                results.AddRange(preview.Items.Skip(index).Select(pending => new MetadataApplyItemResult(pending.GameId, pending.GameTitle, MetadataApplyState.Cancelled, "Pendiente de aplicar.")));
                break;
            }
            catch (Exception exception)
            {
                foreach (var image in prepared.Values) imageStore.DeletePrepared(image);
                results.Add(new MetadataApplyItemResult(item.GameId, item.GameTitle, MetadataApplyState.Failed, SafeError(exception)));
            }
        }

        if (!applyToken.IsCancellationRequested && results.Any(result => result.State == MetadataApplyState.Applied))
        {
            try
            {
                await using var lease = await operationGate.EnterAsync(applyToken);
                await imageStore.CollectUnreferencedAsync(store, applyToken);
            }
            catch (OperationCanceledException) when (applyToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceWarning("Metadata image cleanup was deferred: {0}", error.Message);
            }
        }
        return new MetadataApplyReport(results);
    }

    private static string SafeError(Exception exception) => exception switch
    {
        MetadataProviderException providerException => providerException.Message,
        InvalidDataException or IOException or ArgumentException or InvalidOperationException => exception.Message,
        _ => "No se pudo aplicar este juego. Sus datos anteriores siguen guardados."
    };
}
