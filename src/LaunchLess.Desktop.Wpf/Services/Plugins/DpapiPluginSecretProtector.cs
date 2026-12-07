using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services.Plugins;

internal sealed class DpapiPluginSecretProtector : ISecretProtector
{
    public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var buffer = plaintext.ToArray();
        try { return Task.FromResult(DataProtectionHelper.Protect(buffer, scope)); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DataProtectionHelper.Unprotect(ciphertext.ToArray(), scope));
    }
}
