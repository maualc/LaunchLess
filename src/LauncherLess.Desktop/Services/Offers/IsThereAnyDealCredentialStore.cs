using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class IsThereAnyDealCredentialStore(string dataDirectory)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/IsThereAnyDealApiKey/v1");
    private readonly string _filePath = Path.Combine(Path.GetFullPath(dataDirectory), "Credentials", "isthereanydeal-api-key.bin");

    public bool IsConfigured => File.Exists(_filePath);

    public async Task SaveAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        apiKey = apiKey.Trim();
        if (apiKey.Length is < 8 or > 1024 || apiKey.Any(char.IsControl))
            throw new ArgumentException("La clave de IsThereAnyDeal no es válida.", nameof(apiKey));
        var plain = Encoding.UTF8.GetBytes(apiKey);
        byte[] protectedKey;
        try { protectedKey = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }

        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        var temporary = _filePath + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, protectedKey, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _filePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedKey);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath)) return null;
        byte[] protectedKey;
        try { protectedKey = await File.ReadAllBytesAsync(_filePath, cancellationToken).ConfigureAwait(false); }
        catch (IOException) { return null; }
        if (protectedKey.Length is 0 or > 16 * 1024) { CryptographicOperations.ZeroMemory(protectedKey); return null; }
        byte[] plain;
        try { plain = ProtectedData.Unprotect(protectedKey, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { CryptographicOperations.ZeroMemory(protectedKey); return null; }
        try { return Encoding.UTF8.GetString(plain); }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedKey);
        }
    }

    public Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_filePath)) File.Delete(_filePath);
        return Task.CompletedTask;
    }
}
