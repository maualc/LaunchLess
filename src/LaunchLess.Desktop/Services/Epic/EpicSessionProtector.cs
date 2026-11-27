using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Epic;

public static class EpicSessionProtector
{
    private const string EntropyScope = "EpicSession/v1";
    public static byte[] Protect(EpicSession session)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new EpicSession
        {
            AccountId = session.AccountId, DisplayName = session.DisplayName, RefreshToken = session.RefreshToken,
            AccessToken = "", ExpiresAtUtc = DateTimeOffset.MinValue, RefreshExpiresAtUtc = session.RefreshExpiresAtUtc
        });
        try { return DataProtectionHelper.Protect(plain, EntropyScope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static EpicSession Unprotect(byte[] encrypted)
    {
        var plain = DataProtectionHelper.Unprotect(encrypted, EntropyScope);
        try { return JsonSerializer.Deserialize<EpicSession>(plain) ?? throw new CryptographicException("Sesión Epic no válida."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
