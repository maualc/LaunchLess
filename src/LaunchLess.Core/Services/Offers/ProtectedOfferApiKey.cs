using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services.Offers;

public sealed class ProtectedOfferApiKey(LibraryStore store, ISecretProtector protector) : IOfferApiKeyReader
{
    private const string Preference = "offers.isThereAnyDeal.protected";
    private const string Scope = "IsThereAnyDealApiKey/v1";

    public async Task SaveAsync(string value, CancellationToken ct = default)
    {
        var key = value.Trim();
        if (key.Length is < 8 or > 1024 || key.Any(character => !char.IsAscii(character) || char.IsControl(character)))
            throw new ArgumentException("Enter a valid IsThereAnyDeal API key.", nameof(value));

        var bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            var ciphertext = await protector.ProtectAsync(bytes, Scope, ct).ConfigureAwait(false);
            await store.SetPreferenceAsync(Preference, Convert.ToBase64String(ciphertext), ct).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        var encoded = await store.GetPreferenceAsync(Preference, cancellationToken).ConfigureAwait(false);
        if (encoded is not { Length: > 0 and <= 4096 }) return null;
        try
        {
            var bytes = await protector.UnprotectAsync(Convert.FromBase64String(encoded), Scope, cancellationToken)
                .ConfigureAwait(false);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (error is CryptographicException or FormatException) { return null; }
    }

    public Task RemoveAsync(CancellationToken ct = default) => store.DeletePreferencesAsync([Preference], ct);
}
