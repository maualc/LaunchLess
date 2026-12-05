using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

/// <summary>Heroic-style Epic Games Cloud Save sync via bundled engines/legendary.exe (zero LaunchLess server).</summary>
public sealed class LegendaryCloudSaveBackend : ICloudSaveBackend
{
    private readonly ICloudEngineProfile _profiles;
    private readonly IDownloadEngineProcessRunner _runner;

    internal LegendaryCloudSaveBackend(ICloudEngineProfile profiles, IDownloadEngineProcessRunner? runner)
    {
        _profiles = profiles;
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

        if (!await _profiles.IsConnectedAsync(epicCopy, ct))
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
            exitCode = await _profiles.UseAsync(epicCopy, directory =>
                _runner.RunAsync("Legendary", ["list-saves", epicCopy.ExternalId], directory, ct: ct,
                    standardOutput: output, standardError: errorOut), ct);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.FormatKey("CloudSaveOfflineError", DownloadFailureClassifier.SanitizeDiagnostic(ex.Message)));
        }

        if (exitCode != 0)
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"Epic Cloud · {epicCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.FormatKey("CloudSaveOfflineError", DownloadFailureClassifier.SanitizeDiagnostic(errorOut.ToString())));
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

        if (!await _profiles.IsConnectedAsync(epicCopy, ct))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveEpicNotConnected"), now);

        Directory.CreateDirectory(context.LocalSaveDirectory);
        SavePathSafety.EnsureNoReparsePoints(context.LocalSaveDirectory);

        var args = BuildSyncArguments(epicCopy.ExternalId, context.LocalSaveDirectory, resolution);
        var output = new StringBuilder();
        var errorOut = new StringBuilder();
        var postListOut = new StringBuilder();
        var exitCode = await _profiles.UseAsync(epicCopy, async directory =>
        {
            var syncExit = await _runner.RunAsync("Legendary", args, directory, ct: ct, standardOutput: output, standardError: errorOut);
            if (syncExit == 0)
            {
                await _runner.RunAsync("Legendary", ["list-saves", epicCopy.ExternalId], directory, ct: ct,
                    standardOutput: postListOut);
            }
            return syncExit;
        }, ct);

        if (exitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(errorOut.ToString()) ? output.ToString().Trim() : errorOut.ToString().Trim();
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable,
                resolution == CloudSaveResolution.KeepLocalUpload ? "Upload" : "Download",
                preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveEngineFailed", "Legendary", exitCode, DownloadFailureClassifier.SanitizeDiagnostic(errText)), DateTimeOffset.UtcNow);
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

}
