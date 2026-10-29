using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services.Metadata;

public sealed class IgdbCredentialStore(LibraryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/IGDBCredential/v1");
    private const string ClientIdKey = "metadata.igdb.clientId";
    private const string ClientSecretKey = "metadata.igdb.clientSecret.protected";

    public async Task SaveAsync(string clientId, string clientSecret, CancellationToken cancellationToken = default)
    {
        clientId = clientId.Trim();
        if (clientId.Length is < 5 or > 200 || clientId.Any(char.IsControl)) throw new ArgumentException("El Client ID de IGDB no es válido.", nameof(clientId));
        if (string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Length > 512) throw new ArgumentException("El Client Secret de IGDB no es válido.", nameof(clientSecret));

        var plain = Encoding.UTF8.GetBytes(clientSecret);
        byte[] protectedSecret;
        try { protectedSecret = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try
        {
            await store.SetPreferenceAsync(ClientIdKey, clientId, cancellationToken);
            await store.SetPreferenceAsync(ClientSecretKey, Convert.ToBase64String(protectedSecret), cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(protectedSecret); }
    }

    public async Task<string?> GetClientIdAsync(CancellationToken cancellationToken = default)
    {
        var value = await store.GetPreferenceAsync(ClientIdKey, cancellationToken);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public async Task<bool> HasCredentialsAsync(CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(ClientIdKey, cancellationToken))
        && !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(ClientSecretKey, cancellationToken));

    public async Task<IgdbCredentials?> GetAsync(CancellationToken cancellationToken = default)
    {
        var clientId = await store.GetPreferenceAsync(ClientIdKey, cancellationToken);
        var encoded = await store.GetPreferenceAsync(ClientSecretKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(encoded)) return null;
        byte[] protectedSecret;
        try { protectedSecret = Convert.FromBase64String(encoded); }
        catch (FormatException) { return null; }
        byte[] plain;
        try { plain = ProtectedData.Unprotect(protectedSecret, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { CryptographicOperations.ZeroMemory(protectedSecret); return null; }
        try
        {
            var chars = new char[Encoding.UTF8.GetCharCount(plain)];
            Encoding.UTF8.GetChars(plain, chars);
            return new IgdbCredentials(clientId, chars);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedSecret);
        }
    }

    public Task RemoveAsync(CancellationToken cancellationToken = default) => store.DeletePreferencesAsync([ClientIdKey, ClientSecretKey], cancellationToken);
}

public sealed class IgdbCredentials(string clientId, char[] clientSecret) : IDisposable
{
    private char[]? _clientSecret = clientSecret;
    public string ClientId { get; } = clientId;
    public ReadOnlySpan<char> ClientSecret => _clientSecret ?? [];

    public void Dispose()
    {
        var secret = Interlocked.Exchange(ref _clientSecret, null);
        if (secret is not null) Array.Clear(secret);
    }
}
