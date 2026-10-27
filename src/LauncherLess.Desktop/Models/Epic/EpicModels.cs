namespace LauncherLess.Desktop.Models.Epic;

// Deliberately not a record: a session must never stringify its credentials.
public sealed class EpicSession
{
    public required string AccountId { get; init; }
    public required string DisplayName { get; init; }
    public required string AccessToken { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public DateTimeOffset? RefreshExpiresAtUtc { get; init; }
    public override string ToString() => "EpicSession [protected credentials]";
}

public sealed record EpicLibraryItem(string Namespace, string CatalogItemId, string AppName, string SandboxType, string? Title)
{
    public string Identity => $"{Namespace}:{CatalogItemId}:{AppName}";
}

public enum EpicFailure { Authentication, Permission, RateLimited, Service, Protocol }

public sealed class EpicApiException(EpicFailure failure, string message) : Exception(message)
{
    public EpicFailure Failure { get; } = failure;
}

public sealed record EpicAuthenticationResult(EpicSession Session, IReadOnlyList<EpicLibraryItem> Items);
