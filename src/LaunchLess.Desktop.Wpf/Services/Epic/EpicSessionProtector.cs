using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Epic;

public static class EpicSessionProtector
{
    public static byte[] Protect(EpicSession session)
    {
        var plain = EpicSessionPayload.Serialize(session);
        try { return DataProtectionHelper.Protect(plain, EpicSessionPayload.Scope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static EpicSession Unprotect(byte[] encrypted)
    {
        var plain = DataProtectionHelper.Unprotect(encrypted, EpicSessionPayload.Scope);
        try { return EpicSessionPayload.Deserialize(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
