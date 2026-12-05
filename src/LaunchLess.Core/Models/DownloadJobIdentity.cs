namespace LaunchLess.Desktop.Models;

public enum DownloadJobReadiness
{
    Ready,
    NeedsAccount,
    NeedsReview
}

public sealed record DownloadJobValidation(DownloadJobReadiness Readiness, string? Message = null)
{
    public bool IsReady => Readiness == DownloadJobReadiness.Ready;
}

public sealed class DownloadJobValidationException(string state, string message) : InvalidOperationException(message)
{
    public string State { get; } = state;
}

public sealed record ManagedInstallReceipt(
    string CopyStableId,
    string ReceiptId,
    string Store,
    string ExternalId,
    string? ProviderNamespace,
    string? CatalogItemId,
    string? ArtifactId,
    string Backend,
    string AccountExternalId,
    string LibraryIdentity,
    string InstallRoot,
    string InstallPath,
    int EvidenceVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<string>? InstalledDlcIds = null);
