using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Platform.Windows;

public sealed class WindowsPlatformPaths : IPlatformPaths
{
    public static WindowsPlatformPaths Current { get; } = new();

    public string PackageDirectory => AppContext.BaseDirectory;
    public string DataDirectory => AppDataPaths.ApplicationRoot;
    public string ConfigDirectory => AppDataPaths.ApplicationRoot;
    public string CacheDirectory => Path.Combine(AppDataPaths.ApplicationRoot, "Cache");
    public string StateDirectory => AppDataPaths.ApplicationRoot;
    public string RuntimeDirectory => AppDataPaths.ApplicationRoot;
}

public sealed class DpapiSecretProtector : ISecretProtector
{
    public static DpapiSecretProtector Shared { get; } = new();

    public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DataProtectionHelper.Protect(plaintext.ToArray(), scope));
    }

    public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DataProtectionHelper.Unprotect(ciphertext.ToArray(), scope));
    }
}
