using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Services.Media;

public sealed class MediaCatalogService(LibraryStore store)
{
    public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(
        MediaQueryContext context, IGameMediaProvider provider, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var candidates = await provider.FindCandidatesAsync(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var current = await store.CaptureMediaQueryAsync(context.GameId, context.GameCopyId, context.Provider, cancellationToken);
            if (current != context) throw new InvalidOperationException("La fuente del juego cambió durante la consulta.");
            if (candidates.Any(candidate => candidate.Provider != context.Provider || candidate.ExternalProductId != context.ExternalProductId))
                throw new InvalidDataException("La respuesta contiene medios de otro producto.");
            return candidates;
        }, cancellationToken);

    public Task<long> SaveAsync(MediaQueryContext context, MediaAsset asset, MediaCandidate candidate, bool pinned,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => store.SaveMediaAsync(context, asset, candidate, pinned, cancellationToken), cancellationToken);
}
