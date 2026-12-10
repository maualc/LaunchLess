using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Metadata;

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
    string Id => Name;
    Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default);
    Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default);
}
