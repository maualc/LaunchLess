using System.Security.Cryptography;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services.AccountLibraries;

public static class NileProfileArchive
{
    public static byte[] CreateProtectedCandidate(NileRegistration registration)
    {
        var archive = NileProfilePayload.CreateCandidate(registration);
        try { return DataProtectionHelper.Protect(archive, "DownloadEngineProfile/v1"); }
        finally { CryptographicOperations.ZeroMemory(archive); }
    }
}
