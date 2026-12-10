using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;

namespace LaunchLess.Desktop.Services.Downloads;

internal sealed class NileCandidateVerifier(DownloadEngineProfileHost profiles)
{
    private readonly DownloadEngineProcessRunner _runner = new();

    public async Task<(AccountLibrarySnapshot Snapshot, byte[] ProtectedProfile)> VerifyAsync(NileRegistration registration, CancellationToken ct)
    {
        var candidate = NileProfileArchive.CreateProtectedCandidate(registration);
        try
        {
            return await VerifyProfileAsync(candidate, registration.AccountId, registration.DisplayName, ct);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(candidate); }
    }

    public Task<(AccountLibrarySnapshot Snapshot, byte[] ProtectedProfile)> VerifyProfileAsync(byte[] candidate,
        string accountId, string displayName, CancellationToken ct) => profiles.WithCandidateAsync(candidate,
        directory => NileLibraryVerifier.ReadAsync(_runner, directory, accountId, displayName, ct), ct);
}
