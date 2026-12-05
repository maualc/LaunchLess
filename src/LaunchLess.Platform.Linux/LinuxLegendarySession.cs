using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
internal sealed class LinuxLegendarySession(EpicSessionManager sessions)
{
    public async Task<T> UseAsync<T>(string directory, string account, Func<Task<T>> action, CancellationToken ct)
    {
        var session = await sessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        if (session.AccountId != account)
            throw new DownloadJobValidationException("NeedsAccount", "Reconnect the Epic account that owns this game.");

        Directory.CreateDirectory(DownloadEngineProfilePaths.LegendaryDirectory(directory));
        var file = DownloadEngineProfilePaths.LegendarySession(directory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            account_id = session.AccountId,
            displayName = session.DisplayName,
            access_token = session.AccessToken,
            refresh_token = session.RefreshToken,
            expires_at = session.ExpiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            refresh_expires_at = session.RefreshExpiresAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        });
        try
        {
            File.Delete(file);
            await LinuxEngineProfiles.WritePrivateFileAsync(file, bytes, ct).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        try { return await action().ConfigureAwait(false); }
        finally
        {
            try { await ReadRefreshedAsync(file, session).ConfigureAwait(false); }
            finally { File.Delete(file); }
        }
    }

    private async Task ReadRefreshedAsync(string file, EpicSession original)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 1024 * 1024) return;
        try
        {
            await using var stream = File.OpenRead(file);
            using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            var root = json.RootElement;
            if (Read(root, "account_id") != original.AccountId || Read(root, "refresh_token") is not { Length: > 0 } refresh
                || refresh == original.RefreshToken || Read(root, "access_token") is not { Length: > 0 } access
                || !DateTimeOffset.TryParse(Read(root, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)) return;
            var refreshExpiry = DateTimeOffset.TryParse(Read(root, "refresh_expires_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : original.RefreshExpiresAtUtc;
            await sessions.SaveEngineRefreshAsync(original, new EpicSession
            {
                AccountId = original.AccountId, DisplayName = Read(root, "displayName") ?? original.DisplayName,
                AccessToken = access, RefreshToken = refresh, ExpiresAtUtc = expires, RefreshExpiresAtUtc = refreshExpiry
            }).ConfigureAwait(false);
        }
        catch (JsonException) { }
    }

    private static string? Read(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
