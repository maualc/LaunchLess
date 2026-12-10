using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed record ScreenScraperCredentials(
    string UserName,
    string Password,
    string? DevId = null,
    string? DevPassword = null);

public sealed record TheGamesDbCredentials(string ApiKey);

/// <summary>
/// Cross-platform encrypted credential store (DPAPI on Windows, Secret Service on Linux via ISecretProtector)
/// for optional retro metadata providers (ScreenScraper and TheGamesDB). Never logs or exports secrets.
/// </summary>
public sealed class RetroScraperCredentialStore(LibraryStore store, ISecretProtector protector)
{
    private const string ScreenScraperEntropy = "ScreenScraperCredential/v1";
    private const string TheGamesDbEntropy = "TheGamesDbCredential/v1";

    public async Task SaveScreenScraperAsync(ScreenScraperCredentials creds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(creds.UserName) || string.IsNullOrWhiteSpace(creds.Password))
            throw new ArgumentException("Introduce usuario y contraseña de tu cuenta de ScreenScraper.");

        var prefs = new Dictionary<string, string>
        {
            ["metadata.screenscraper.username"] = creds.UserName.Trim(),
            ["metadata.screenscraper.password.protected"] = await ProtectStringAsync(creds.Password, ScreenScraperEntropy, ct).ConfigureAwait(false),
            ["metadata.screenscraper.devId"] = creds.DevId?.Trim() ?? "",
            ["metadata.screenscraper.devPassword.protected"] = string.IsNullOrWhiteSpace(creds.DevPassword)
                ? "" : await ProtectStringAsync(creds.DevPassword, ScreenScraperEntropy, ct).ConfigureAwait(false)
        };
        await store.SetPreferencesAsync(prefs, ct).ConfigureAwait(false);
    }

    public async Task<ScreenScraperCredentials?> GetScreenScraperAsync(CancellationToken ct = default)
    {
        var user = await store.GetPreferenceAsync("metadata.screenscraper.username", ct).ConfigureAwait(false);
        var passProtected = await store.GetPreferenceAsync("metadata.screenscraper.password.protected", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(passProtected)) return null;

        var devId = await store.GetPreferenceAsync("metadata.screenscraper.devId", ct).ConfigureAwait(false);
        var devPassProtected = await store.GetPreferenceAsync("metadata.screenscraper.devPassword.protected", ct).ConfigureAwait(false);
        return new ScreenScraperCredentials(
            user.Trim(),
            await UnprotectStringAsync(passProtected, ScreenScraperEntropy, ct).ConfigureAwait(false),
            string.IsNullOrWhiteSpace(devId) ? null : devId.Trim(),
            string.IsNullOrWhiteSpace(devPassProtected) ? null : await UnprotectStringAsync(devPassProtected, ScreenScraperEntropy, ct).ConfigureAwait(false));
    }

    public Task RemoveScreenScraperAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([
            "metadata.screenscraper.username",
            "metadata.screenscraper.password.protected",
            "metadata.screenscraper.devId",
            "metadata.screenscraper.devPassword.protected"], ct);

    public async Task SaveTheGamesDbAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Introduce tu clave API pública de TheGamesDB.");
        var protectedKey = await ProtectStringAsync(apiKey.Trim(), TheGamesDbEntropy, ct).ConfigureAwait(false);
        await store.SetPreferenceAsync("metadata.tgdb.apiKey.protected", protectedKey, ct).ConfigureAwait(false);
    }

    public async Task<TheGamesDbCredentials?> GetTheGamesDbAsync(CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync("metadata.tgdb.apiKey.protected", ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(raw)
            ? null
            : new TheGamesDbCredentials(await UnprotectStringAsync(raw, TheGamesDbEntropy, ct).ConfigureAwait(false));
    }

    public Task RemoveTheGamesDbAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync(["metadata.tgdb.apiKey.protected"], ct);

    private async Task<string> ProtectStringAsync(string plainText, string entropy, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var cipher = await protector.ProtectAsync(bytes, entropy, ct).ConfigureAwait(false);
            return Convert.ToBase64String(cipher);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> UnprotectStringAsync(string protectedBase64, string entropy, CancellationToken ct)
    {
        var protectedBytes = Convert.FromBase64String(protectedBase64);
        var plain = await protector.UnprotectAsync(protectedBytes, entropy, ct).ConfigureAwait(false);
        try { return Encoding.UTF8.GetString(plain); }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }
}
