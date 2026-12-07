using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Core.Services.Metadata;

/// <summary>
/// Cross-platform IGDB credential store backed by <see cref="ISecretProtector"/> (DPAPI on Windows,
/// Secret Service / encrypted keystore on Linux) and <see cref="LibraryStore"/> preferences, with
/// thread-safe in-memory Twitch OAuth bearer token caching.
/// </summary>
public sealed class CoreIgdbCredentialStore(LibraryStore store, ISecretProtector protector)
{
    private const string EntropyScope = "IGDBCredential/v1";
    private const string ClientIdKey = "metadata.igdb.clientId";
    private const string ClientSecretKey = "metadata.igdb.clientSecret.protected";

    private readonly object _tokenGate = new();
    private string? _cachedToken;
    private string? _cachedClientId;
    private DateTimeOffset _cachedExpiresAtUtc;

    public async Task SaveAsync(string clientId, string clientSecret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(clientSecret);

        clientId = clientId.Trim();
        if (clientId.Length is < 5 or > 200 || clientId.Any(char.IsControl))
            throw new ArgumentException("El Client ID de IGDB no es válido.", nameof(clientId));
        if (string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Length > 512)
            throw new ArgumentException("El Client Secret de IGDB no es válido.", nameof(clientSecret));

        var plain = Encoding.UTF8.GetBytes(clientSecret);
        byte[] protectedSecret;
        try
        {
            protectedSecret = await protector.ProtectAsync(plain, EntropyScope, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        try
        {
            await store.SetPreferenceAsync(ClientIdKey, clientId, ct).ConfigureAwait(false);
            await store.SetPreferenceAsync(ClientSecretKey, Convert.ToBase64String(protectedSecret), ct).ConfigureAwait(false);
            ClearCachedToken();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedSecret);
        }
    }

    public async Task<string?> GetClientIdAsync(CancellationToken ct = default)
    {
        var value = await store.GetPreferenceAsync(ClientIdKey, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public async Task<bool> HasCredentialsAsync(CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(ClientIdKey, ct).ConfigureAwait(false))
        && !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(ClientSecretKey, ct).ConfigureAwait(false));

    public async Task<CoreIgdbCredentials?> GetAsync(CancellationToken ct = default)
    {
        var clientId = await store.GetPreferenceAsync(ClientIdKey, ct).ConfigureAwait(false);
        var encoded = await store.GetPreferenceAsync(ClientSecretKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(encoded))
            return null;

        byte[] protectedSecret;
        try
        {
            protectedSecret = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return null;
        }

        byte[] plain;
        try
        {
            plain = await protector.UnprotectAsync(protectedSecret, EntropyScope, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CryptographicException or InvalidDataException)
        {
            CryptographicOperations.ZeroMemory(protectedSecret);
            return null;
        }

        try
        {
            var chars = new char[Encoding.UTF8.GetCharCount(plain)];
            Encoding.UTF8.GetChars(plain, chars);
            return new CoreIgdbCredentials(clientId.Trim(), chars);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedSecret);
        }
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        ClearCachedToken();
        await store.DeletePreferencesAsync([ClientIdKey, ClientSecretKey], ct).ConfigureAwait(false);
    }

    public bool TryGetCachedToken(out string accessToken, out string clientId)
    {
        lock (_tokenGate)
        {
            if (!string.IsNullOrWhiteSpace(_cachedToken)
                && !string.IsNullOrWhiteSpace(_cachedClientId)
                && _cachedExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                accessToken = _cachedToken;
                clientId = _cachedClientId;
                return true;
            }
        }

        accessToken = string.Empty;
        clientId = string.Empty;
        return false;
    }

    public void CacheToken(string clientId, string accessToken, DateTimeOffset expiresAtUtc)
    {
        lock (_tokenGate)
        {
            _cachedClientId = clientId;
            _cachedToken = accessToken;
            _cachedExpiresAtUtc = expiresAtUtc;
        }
    }

    public void ClearCachedToken()
    {
        lock (_tokenGate)
        {
            _cachedToken = null;
            _cachedClientId = null;
            _cachedExpiresAtUtc = DateTimeOffset.MinValue;
        }
    }
}

public sealed class CoreIgdbCredentials(string clientId, char[] clientSecret) : IDisposable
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
