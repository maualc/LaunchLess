using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using System.Globalization;
using System.IO;
using System.Text;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

/// <summary>Heroic-style GOG Cloud Save sync via bundled engines/gogdl.exe save-sync (zero LaunchLess server).</summary>
public sealed class GogdlCloudSaveBackend : ICloudSaveBackend
{
    private readonly ICloudEngineProfile _profiles;
    private readonly IDownloadEngineProcessRunner _runner;

    internal GogdlCloudSaveBackend(ICloudEngineProfile profiles, IDownloadEngineProcessRunner? runner)
    {
        _profiles = profiles;
        _runner = runner ?? new DownloadEngineProcessRunner();
    }

    public CloudSaveProviderKind Provider => CloudSaveProviderKind.GogGogdl;

    public static IReadOnlyList<string> BuildSyncArguments(
        string externalId,
        string localSaveDirectory,
        long lastTimestampUnix,
        string? remoteSlotName,
        CloudSaveResolution resolution,
        string targetOs = "windows")
    {
        var os = string.Equals(targetOs, "linux", StringComparison.OrdinalIgnoreCase) ? "linux" : "windows";
        var args = new List<string>
        {
            "save-sync",
            "--ts", Math.Max(0, lastTimestampUnix).ToString(CultureInfo.InvariantCulture),
            "--os", os
        };
        if (!string.IsNullOrWhiteSpace(remoteSlotName))
        {
            args.Add("--name");
            args.Add(remoteSlotName.Trim());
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
        args.Add(localSaveDirectory);
        args.Add(externalId);
        return args;
    }

    public async Task<CloudSaveComparison> InspectAsync(CloudSaveSyncContext context, CancellationToken ct = default)
    {
        var localLabel = string.IsNullOrWhiteSpace(context.LocalSaveDirectory)
            ? LocalizationService.TranslateKey("CloudSaveNoLocalFolder")
            : context.LocalSaveDirectory;
        var localFp = Directory.Exists(context.LocalSaveDirectory)
            ? await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct)
            : SaveFolderFingerprint.Empty;

        var gogCopy = context.StoreCopy is { Store: "GOG" } sc ? sc
            : context.Game.Copies.FirstOrDefault(c => c.Store == "GOG" && !c.IsRetired);
        if (gogCopy is null || string.IsNullOrWhiteSpace(gogCopy.ExternalId))
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.NotConfigured,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary("GOG Cloud"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveNoGogCopy"));
        }

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.NotConfigured,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"GOG Cloud · {gogCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));
        }

        var hasAuth = await _profiles.IsConnectedAsync(gogCopy, ct);
        if (!hasAuth)
        {
            return new CloudSaveComparison(Provider, CloudSaveComparisonState.Unavailable,
                localFp.ToSummary(localLabel), SaveFolderFingerprint.Empty.ToSummary($"GOG Cloud · {gogCopy.ExternalId}"),
                Array.Empty<string>(), LocalizationService.TranslateKey("CloudSaveGogNotConnected"));
        }

        var lastRemoteTs = context.Config.LastRemoteTimestampUnix is long unix && unix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : (DateTimeOffset?)null;
        var remoteSummary = new CloudSaveSideSummary(lastRemoteTs, 0, 0, null,
            string.IsNullOrWhiteSpace(context.Config.RemoteSlotName)
                ? $"GOG Cloud · {gogCopy.ExternalId}"
                : $"GOG Cloud · {gogCopy.ExternalId} ({context.Config.RemoteSlotName})");

        CloudSaveComparisonState state;
        if (localFp.Files.Count == 0 && context.Config.LastRemoteTimestampUnix is null)
            state = CloudSaveComparisonState.DownloadNeeded;
        else
            // gogdl does not expose a read-only remote state query, so always ask for an explicit
            // direction instead of assuming UpToDate or silently force-overwriting newer cloud saves.
            state = CloudSaveComparisonState.Conflict;

        var summary = state switch
        {
            CloudSaveComparisonState.DownloadNeeded => LocalizationService.TranslateKey("CloudSaveRemoteDownloadNeeded"),
            CloudSaveComparisonState.Conflict => LocalizationService.TranslateKey("CloudSaveGogChooseDirection"),
            _ => LocalizationService.TranslateKey("CloudSaveStateUnavailable")
        };

        return new CloudSaveComparison(Provider, state, localFp.ToSummary(localLabel), remoteSummary,
            localFp.Files.Keys.Take(20).ToArray(), summary, context.Config.LastRemoteTimestampUnix);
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

        var gogCopy = context.StoreCopy is { Store: "GOG" } sc ? sc
            : context.Game.Copies.FirstOrDefault(c => c.Store == "GOG" && !c.IsRetired);
        if (gogCopy is null || string.IsNullOrWhiteSpace(gogCopy.ExternalId))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveNoGogCopy"), now);

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveNoLocalFolder"), now);

        if (!await _profiles.IsConnectedAsync(gogCopy, ct))
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveGogNotConnected"), now);

        Directory.CreateDirectory(context.LocalSaveDirectory);
        SavePathSafety.EnsureNoReparsePoints(context.LocalSaveDirectory);

        var targetOs = OperatingSystem.IsLinux()
            && !string.IsNullOrWhiteSpace(gogCopy.LaunchTarget)
            && !gogCopy.LaunchTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !gogCopy.LaunchTarget.Contains("drive_c", StringComparison.OrdinalIgnoreCase)
                ? "linux"
                : "windows";

        var args = BuildSyncArguments(
            gogCopy.ExternalId,
            context.LocalSaveDirectory,
            context.Config.LastRemoteTimestampUnix ?? 0,
            context.Config.RemoteSlotName,
            resolution,
            targetOs);

        var output = new StringBuilder();
        var errorOut = new StringBuilder();
        var exitCode = await _profiles.UseAsync(gogCopy, directory =>
            _runner.RunAsync("Gogdl", args, directory, ct: ct, standardOutput: output, standardError: errorOut), ct);

        if (exitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(errorOut.ToString()) ? output.ToString().Trim() : errorOut.ToString().Trim();
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable,
                resolution == CloudSaveResolution.KeepLocalUpload ? "Upload" : "Download",
                preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveEngineFailed", "gogdl", exitCode, DownloadFailureClassifier.SanitizeDiagnostic(errText)), DateTimeOffset.UtcNow);
        }

        var completedAt = DateTimeOffset.UtcNow;
        var updatedFp = await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct);
        var remoteUnix = TryParseGogTimestamp(output.ToString(), out var gogTs) ? gogTs : completedAt.ToUnixTimeSeconds();
        var direction = resolution == CloudSaveResolution.KeepLocalUpload ? "Upload" : "Download";
        return new CloudSaveSyncResult(
            true,
            CloudSaveComparisonState.UpToDate,
            direction,
            preSyncSnapshotId,
            LocalizationService.FormatKey("CloudSaveEngineSyncOk", "GOG Cloud", direction),
            completedAt,
            UpdatedRemoteTimestampUnix: remoteUnix,
            UpdatedBaseManifestHash: updatedFp.ManifestHash);
    }

    private static bool TryParseGogTimestamp(string stdout, out long unixSeconds)
    {
        unixSeconds = 0;
        var trimmed = stdout?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return false;
        var lastLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        if (double.TryParse(lastLine, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 && seconds < long.MaxValue)
        {
            unixSeconds = (long)Math.Floor(seconds);
            return true;
        }
        return false;
    }

}
