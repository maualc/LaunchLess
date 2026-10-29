using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services.Metadata;

public enum MetadataProviderFailure
{
    MissingCredentials,
    Authentication,
    Network,
    RateLimited,
    NotFound,
    InvalidResponse,
    ServiceUnavailable
}

public sealed class MetadataProviderException(MetadataProviderFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public MetadataProviderFailure Failure { get; } = failure;
}

public interface IGameMetadataProvider
{
    string Name { get; }
    Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default);
    Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default);
}
