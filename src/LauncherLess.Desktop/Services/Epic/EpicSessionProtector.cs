using LauncherLess.Desktop.Models.Epic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public static class EpicSessionProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/EpicSession/v1");
    public static byte[] Protect(EpicSession session)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new EpicSession
        {
            AccountId = session.AccountId, DisplayName = session.DisplayName, RefreshToken = session.RefreshToken,
            AccessToken = "", ExpiresAtUtc = DateTimeOffset.MinValue, RefreshExpiresAtUtc = session.RefreshExpiresAtUtc
        });
        try { return ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static EpicSession Unprotect(byte[] encrypted)
    {
        var plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<EpicSession>(plain) ?? throw new CryptographicException("Sesión Epic no válida."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
