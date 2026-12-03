using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

/// <summary>Heroic-style Epic Games Cloud Save sync via bundled engines/legendary.exe (zero LaunchLess server).</summary>
public sealed class LegendaryCloudSaveBackend : ICloudSaveBackend
{
    private readonly EpicSessionManager _epicSessions;
    private readonly DownloadEngineProfileHost _profiles;
    private readonly IDownloadEngineProcessRunner _runner;

    public LegendaryCloudSaveBackend(LibraryStore store, EpicSessionManager epicSessions)
        : this(store, epicSessions, new DownloadEngineProcessRunner()) { }

    internal LegendaryCloudSaveBackend(LibraryStore store, EpicSessionManager epicSessions, IDownloadEngineProcessRunner? runner)
    {
        _epicSessions = epicSessions;
        _profiles = new DownloadEngineProfileHost(store);
        _runner = runner ?? new DownloadEngineProcessRunner();
    }

    public CloudSaveProviderKind Provider => CloudSaveProviderKind.EpicLegendary;

    public static IReadOnlyList<string> BuildSyncArguments(
        string appName,
        string localSaveDirectory,
        CloudSaveResolution resolution)
    {
        var args = new List<string> { "-y", "sync-saves", appName };
        if (!string.IsNullOrWhiteSpace(localSaveDirectory))
        {
            args.Add("--save-path");
            args.Add(localSaveDirectory);
        }
        switch (resolution)
        {
            case CloudSaveResolution.KeepLocalUpload:
                args.Add("--skip-download");
                args.Add("--force-upload");
                break;
            case CloudSaveResolution.UseRemoteDownload:
                args.Add("--skip-upload");
                args.Add("--force-download");
                break;
        }
        return args;
    }

    public static bool TryParseRemoteSaveTimestamp(string output, string appName, out DateTimeOffset? remoteTimestampUtc)
    {
        remoteTimestampUtc = null;
        if (string.IsNullOrWhiteSpace(output)) return false;
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var name = entry.TryGetProperty("app_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    if (!string.Equals(name, appName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.TryGetProperty("dt", out var dt) && dt.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        if (remoteTimestampUtc is null || parsed > remoteTimestampUtc) remoteTimestampUtc = parsed.ToUniversalTime();
                    }
                    else if (entry.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var unix))
                    {
                        var parsedUnix = DateTimeOffset.FromUnixTimeSeconds(unix);
                        if (remoteTimestampUtc is null || parsedUnix > remoteTimestampUtc) remoteTimestampUtc = parsedUnix;
                    }
                }
                return remoteTimestampUtc is not null;
            }
        }
        catch (JsonException) { }

        // Plain-text parsing for `legendary list-saves [<appName>]`:
        // - Game Title ("app_name")
        //  + 2026.03.15-14.22.09.manifest
        var matchedApp = false;
        var quotedApp = $"(\"{appName}\")";
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                matchedApp = false;
                continue;
            }
            if (line.StartsWith("-", StringComparison.Ordinal))
            {
                matchedApp = line.Contains(quotedApp, StringComparison.OrdinalIgnoreCase)
                    || line.Contains(appName, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (line.Contains(quotedApp, StringComparison.OrdinalIgnoreCase)
                || (!line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("*", StringComparison.Ordinal)
                    && line.Contains(appName, StringComparison.OrdinalIgnoreCase)))
            {
                matchedApp = true;
                continue;
            }
            if (matchedApp && (line.StartsWith("+", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal)))
            {
                var candidate = line.TrimStart('+', '*', ' ', '-', ':').Trim();
                var stem = candidate.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase)
                    ? candidate[..^".manifest".Length]
                    : candidate;
                if (DateTimeOffset.TryParseExact(stem, "yyyy.MM.dd-HH.mm.ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exactParsed))
                {
                    if (remoteTimestampUtc is null || exactParsed > remoteTimestampUtc) remoteTimestampUtc = exactParsed;
                }
                else if (DateTimeOffset.TryParse(stem, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    var utc = parsed.ToUniversalTime();
                    if (remoteTimestampUtc is null || utc > remoteTimestampUtc) remoteTimestampUtc = utc;
                }
            }
        }
        return remoteTimestampUtc is not null;
    }

    public async Task<CloudSaveComparison> InspectAsync(CloudSaveSyncContext context, CancellationToken ct = default)
    {
        var localLabel = string.IsNullOrWhiteSpace(context.LocalSaveDirectory)
            ? LocalizationService.TranslateKey("CloudSaveNoLocalFolder")
            : context.LocalSaveDirectory;
        var localFp = Directory.Exists(context.LocalSaveDirectory)
            ? await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct)
            : SaveFolderFingerprint.Empty;

        var epicCopy = context.StoreCopy is { Store: "Epic" } sc ? sc
            : context.Game.Copies.FirstOrDefault(c => c.Store == "Epic" && !c.IsRetired);
        if (epicCopy is null || string.IsNullOrWhiteSpace(epicCopy.ExternalId))
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.NotConfigured,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary("Epic Cloud"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveNoEpicCopy"));
        }

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.NotConfigured,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));
        }

        EpicSession? session;
        try { session = await _epicSessions.GetValidAsync(ct: ct); }
        catch { session = null; }
        if (session is null)
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveEpicNotConnected"));
        }

        var output = new StringBuilder();
        var errorOut = new StringBuilder();
        int exitCode;
        try
        {
            exitCode = await _profiles.WithProfileAsync("Legendary", async directory =>
            {
                await SeedLegendarySessionAsync(directory, session, ct);
                try
                {
                    // legendary 0.21.1 `list-saves` accepts optional <App Name> and does not support `--json`.
                    return await _runner.RunAsync("Legendary", ["list-saves", epicCopy.ExternalId], directory, ct: ct,
                        standardOutput: output, standardError: errorOut);
                }
                finally { await SyncLegendarySessionBackAsync(directory, CancellationToken.None); }
            }, ct);
        }
        catch (Exception ex)
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.FormatKey("CloudSaveOfflineError", ex.Message));
        }

        if (exitCode != 0)
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.FormatKey("CloudSaveOfflineError", errorOut.ToString().Trim()));
        }

        var hasRemote = TryParseRemoteSaveTimestamp(output.ToString(), epicCopy.ExternalId, out var remoteTs);
        var remoteUnix = remoteTs?.ToUnixTimeSeconds();
        var remoteSummary = new CloudSaveSideSummary(remoteTs, hasRemote ? 1 : 0, 0, remoteUnix?.ToString(CultureInfo.InvariantCulture), $"Epic Cloud · {epicCopy.ExternalId}");

        var state = ClassifyRemoteVsLocal(localFp, hasRemote, remoteUnix, context.Config);
        var summary = state switch
        {
            CloudSaveComparisonState.UpToDate => LocalizationService.TranslateKey("CloudSaveStateUpToDate"),
            CloudSaveComparisonState.UploadNeeded => LocalizationService.TranslateKey("CloudSaveRemoteUploadNeeded"),
            CloudSaveComparisonState.DownloadNeeded => LocalizationService.TranslateKey("CloudSaveRemoteDownloadNeeded"),
            CloudSaveComparisonState.Conflict => LocalizationService.TranslateKey("CloudSaveRemoteConflict"),
            _ => LocalizationService.TranslateKey("CloudSaveStateUnavailable")
        };

        return new CloudSaveComparison(Provider, state, localFp.ToSummary(localLabel), remoteSummary,
            localFp.Files.Keys.Take(20).ToArray(), summary, remoteUnix);
    }

    public async Task<CloudSaveSyncResult> SyncAsync(
        CloudSaveSyncContext context,
        CloudSaveResolution resolution,
        string? preSyncSnapshotId,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (resolution == CloudSaveResolution.Skip)
            return new CloudSaveSyncResult(true, CloudSaveComparisonState.Conflict, "Skipped", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveSyncSkipped"), now);

        var epicCopy = context.StoreCopy is { Store: "Epic" } sc ? sc
            : context.Game.Copies.FirstOrDefault(c => c.Store == "Epic" && !c.IsRetired);
        if (epicCopy is null || string.IsNullOrWhiteSpace(epicCopy.ExternalId))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveNoEpicCopy"), now);

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveNoLocalFolder"), now);

        EpicSession? session;
        try { session = await _epicSessions.GetValidAsync(ct: ct); }
        catch { session = null; }
        if (session is null)
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveEpicNotConnected"), now);

        Directory.CreateDirectory(context.LocalSaveDirectory);
        SavePathSafety.EnsureNoReparsePoints(context.LocalSaveDirectory);

        var args = BuildSyncArguments(epicCopy.ExternalId, context.LocalSaveDirectory, resolution);
        var output = new StringBuilder();
        var errorOut = new StringBuilder();
        var postListOut = new StringBuilder();
        var exitCode = await _profiles.WithProfileAsync("Legendary", async directory =>
        {
            await SeedLegendarySessionAsync(directory, session, ct);
            try
            {
                var syncExit = await _runner.RunAsync("Legendary", args, directory, ct: ct, standardOutput: output, standardError: errorOut);
                if (syncExit == 0)
                {
                    await _runner.RunAsync("Legendary", ["list-saves", epicCopy.ExternalId], directory, ct: ct,
                        standardOutput: postListOut);
                }
                return syncExit;
            }
            finally { await SyncLegendarySessionBackAsync(directory, CancellationToken.None); }
        }, ct);

        if (exitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(errorOut.ToString()) ? output.ToString().Trim() : errorOut.ToString().Trim();
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable,
                resolution == CloudSaveResolution.KeepLocalUpload ? "Upload" : "Download",
                preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveEngineFailed", "Legendary", exitCode, errText), DateTimeOffset.UtcNow);
        }

        var completedAt = DateTimeOffset.UtcNow;
        var updatedFp = await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct);
        var remoteUnix = TryParseRemoteSaveTimestamp(postListOut.ToString(), epicCopy.ExternalId, out var serverTs) && serverTs is not null
            ? serverTs.Value.ToUnixTimeSeconds()
            : completedAt.ToUnixTimeSeconds();
        var direction = resolution == CloudSaveResolution.KeepLocalUpload ? "Upload" : "Download";
        return new CloudSaveSyncResult(
            true,
            CloudSaveComparisonState.UpToDate,
            direction,
            preSyncSnapshotId,
            LocalizationService.FormatKey("CloudSaveEngineSyncOk", "Epic Cloud", direction),
            completedAt,
            UpdatedRemoteTimestampUnix: remoteUnix,
            UpdatedBaseManifestHash: updatedFp.ManifestHash);
    }

    internal static CloudSaveComparisonState ClassifyRemoteVsLocal(
        SaveFolderFingerprint localFp,
        bool hasRemote,
        long? remoteUnix,
        GameCloudSaveConfig config)
    {
        var hasLocal = localFp.Files.Count > 0;
        if (!hasLocal && !hasRemote) return CloudSaveComparisonState.UpToDate;
        if (hasLocal && !hasRemote) return CloudSaveComparisonState.UploadNeeded;
        if (!hasLocal && hasRemote) return CloudSaveComparisonState.DownloadNeeded;

        var localChanged = string.IsNullOrEmpty(config.LastBaseManifestHash)
            || !string.Equals(localFp.ManifestHash, config.LastBaseManifestHash, StringComparison.OrdinalIgnoreCase);
        var remoteChanged = config.LastRemoteTimestampUnix is null
            || (remoteUnix is long r && r > config.LastRemoteTimestampUnix.Value);

        if (!localChanged && !remoteChanged) return CloudSaveComparisonState.UpToDate;
        if (localChanged && !remoteChanged) return CloudSaveComparisonState.UploadNeeded;
        if (!localChanged && remoteChanged) return CloudSaveComparisonState.DownloadNeeded;
        return CloudSaveComparisonState.Conflict;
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
