using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

internal static class WindowsCloudSaveSync
{
    public static CloudSaveSyncCoordinator Create(LibraryStore store, GameSaveSnapshotService snapshots,
        EpicSessionManager epicSessions, Func<long, bool> isGameActive)
    {
        var profiles = new DownloadEngineProfileHost(store);
        return new(store, snapshots, isGameActive,
            [new LegendaryCloudSaveBackend(new LegendaryProfile(profiles, epicSessions), null),
             new GogdlCloudSaveBackend(new GogdlProfile(profiles), null)]);
    }

    private sealed class GogdlProfile(DownloadEngineProfileHost profiles) : ICloudEngineProfile
    {
        public Task<bool> IsConnectedAsync(GameCopy copy, CancellationToken ct) => profiles.HasGogCredentialsAsync(ct);
        public Task<T> UseAsync<T>(GameCopy copy, Func<string, Task<T>> action, CancellationToken ct) =>
            profiles.WithProfileAsync("Gogdl", action, ct);
    }

    private sealed class LegendaryProfile(DownloadEngineProfileHost profiles, EpicSessionManager _epicSessions) : ICloudEngineProfile
    {
        public async Task<bool> IsConnectedAsync(GameCopy copy, CancellationToken ct)
        {
            try { return await _epicSessions.GetValidAsync(ct: ct) is not null; }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        public async Task<T> UseAsync<T>(GameCopy copy, Func<string, Task<T>> action, CancellationToken ct)
        {
            var session = await _epicSessions.GetValidAsync(ct: ct);
            return await profiles.WithProfileAsync("Legendary", async directory =>
            {
                await SeedLegendarySessionAsync(directory, session, ct);
                try { return await action(directory); }
                finally { await SyncLegendarySessionBackAsync(directory, CancellationToken.None); }
            }, ct);
        }

        private static async Task SeedLegendarySessionAsync(string profileDirectory, EpicSession session, CancellationToken ct)
        {
            var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var seed = JsonSerializer.SerializeToUtf8Bytes(new
            {
                account_id = session.AccountId,
                displayName = session.DisplayName,
                access_token = session.AccessToken,
                refresh_token = session.RefreshToken,
                expires_at = session.ExpiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            });
            try { await File.WriteAllBytesAsync(path, seed, ct); }
            finally { CryptographicOperations.ZeroMemory(seed); }
        }

        private async Task SyncLegendarySessionBackAsync(string profileDirectory, CancellationToken ct)
        {
            var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
            if (!File.Exists(path)) return;
            byte[]? bytes = null;
            try
            {
                bytes = await File.ReadAllBytesAsync(path, ct);
                using var json = JsonDocument.Parse(bytes);
                var root = json.RootElement;
                string Text(string key) => root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : "";
                var accountId = Text("account_id");
                var access = Text("access_token");
                var refresh = Text("refresh_token");
                if (accountId.Length == 0 || access.Length == 0 || refresh.Length == 0) return;
                if (!DateTimeOffset.TryParse(Text("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expires))
                    return;
                var refreshExpires = DateTimeOffset.TryParse(Text("refresh_expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var re)
                    ? (DateTimeOffset?)re
                    : null;
                var current = await _epicSessions.GetCurrentWithoutRenewalAsync(ct);
                if (current is not null && string.Equals(current.AccountId, accountId, StringComparison.Ordinal)
                    && string.Equals(current.AccessToken, access, StringComparison.Ordinal)
                    && string.Equals(current.RefreshToken, refresh, StringComparison.Ordinal))
                    return;
                await _epicSessions.SaveAsync(new EpicSession
                {
                    AccountId = accountId,
                    DisplayName = Text("displayName"),
                    AccessToken = access,
                    RefreshToken = refresh,
                    ExpiresAtUtc = expires,
                    RefreshExpiresAtUtc = refreshExpires
                }, ct);
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("CloudSaveSync", "Failed syncing rotated Legendary session back to store", error);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
