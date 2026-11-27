using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>
/// Wraps Windows DPAPI protection using LaunchLess entropy while seamlessly decrypting
/// payloads created before the rename from LauncherLess.
/// </summary>
internal static class DataProtectionHelper
{
    public static byte[] Protect(byte[] plain, string scope) =>
        ProtectedData.Protect(plain, Encoding.UTF8.GetBytes($"LaunchLess/{scope}"), DataProtectionScope.CurrentUser);

    public static byte[] Unprotect(byte[] encrypted, string scope)
    {
        try
        {
            return ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes($"LaunchLess/{scope}"), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes($"LauncherLess/{scope}"), DataProtectionScope.CurrentUser);
        }
    }
}
