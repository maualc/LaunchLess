using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services.Media;

public sealed class YouTubeApiKeyStore(string dataDirectory)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/YouTubeApiKey/v1");
    private readonly string _path = Path.Combine(Path.GetFullPath(dataDirectory), "Credentials", "youtube-api-key.bin");

    public bool IsConfigured => File.Exists(_path);

    public async Task SaveAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        apiKey = apiKey.Trim();
        if (apiKey.Length is < 8 or > 256 || apiKey.Any(char.IsControl)) throw new ArgumentException("Invalid API key.", nameof(apiKey));
        var plain = Encoding.UTF8.GetBytes(apiKey);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await File.WriteAllBytesAsync(temporary, encrypted, cancellationToken);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        byte[] encrypted;
        try { encrypted = await File.ReadAllBytesAsync(_path, cancellationToken); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        if (encrypted.Length is 0 or > 16 * 1024) { CryptographicOperations.ZeroMemory(encrypted); return null; }
        byte[] plain;
        try { plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { CryptographicOperations.ZeroMemory(encrypted); return null; }
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(encrypted); }
    }

    public void Remove() { if (File.Exists(_path)) File.Delete(_path); }
}
