using System.Drawing;
using System.IO;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public enum LaunchReturnMethod
{
    Direct,
    Emulator,
    ClientProtocol,
    ManagedEngine
}

public enum LaunchReturnExitReason
{
    NormalExit,
    ProcessLost,
    Timeout,
    Interrupted,
    ClientDialogDetected
}

public sealed record ConsoleLaunchReturnContext(
    string LaunchId,
    long GameId,
    long CopyId,
    string Screen,
    long? DetailGameId,
    long? FocusedGameId,
    int LibraryPage,
    double ScrollOffset,
    string? ActiveFilterPresetId,
    Rectangle MonitorBounds,
    DateTimeOffset LaunchedAtUtc,
    LaunchReturnMethod LaunchMethod);

public sealed record LaunchReturnOutcome(
    string LaunchId,
    long GameId,
    LaunchReturnMethod LaunchMethod,
    LaunchReturnExitReason ExitReason,
    bool DisplayChanged,
    int ForegroundAttempts,
    int RestoreLatencyMs,
    string? BlockingProcessName,
    bool GamepadReacquired,
    bool FocusRestored,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// Bounded, privacy-safe ring buffer of Console launch-return outcomes for diagnostics and tests.
/// Stores only executable filenames (never paths, user names, or account identifiers).
/// </summary>
public static class GameLaunchReturnDiagnostics
{
    public const int MaxEntries = 50;

    private static readonly object Gate = new();
    private static readonly Queue<LaunchReturnOutcome> Outcomes = new(MaxEntries);

    public static LaunchReturnOutcome Record(LaunchReturnOutcome outcome)
    {
        var sanitized = outcome with
        {
            BlockingProcessName = SanitizeProcessFileName(outcome.BlockingProcessName),
            ForegroundAttempts = Math.Max(0, outcome.ForegroundAttempts),
            RestoreLatencyMs = Math.Max(0, outcome.RestoreLatencyMs)
        };

        lock (Gate)
        {
            while (Outcomes.Count >= MaxEntries) Outcomes.Dequeue();
            Outcomes.Enqueue(sanitized);
        }

        var summary = FormatLine(sanitized);
        if (sanitized.FocusRestored) AppDiagnosticsLog.Info("LaunchReturn", summary);
        else AppDiagnosticsLog.Warning("LaunchReturn", summary);
        return sanitized;
    }

    public static IReadOnlyList<LaunchReturnOutcome> Snapshot()
    {
        lock (Gate) return [.. Outcomes];
    }

    public static void Clear()
    {
        lock (Gate) Outcomes.Clear();
    }

    public static IReadOnlyList<string> ExportSummaryLines()
    {
        var items = Snapshot();
        if (items.Count == 0) return [];
        return items.Select(FormatLine).ToArray();
    }

    public static LaunchReturnMethod ClassifyLaunchMethod(GameCopy? copy)
    {
        if (copy is null) return LaunchReturnMethod.Direct;
        if (!string.IsNullOrWhiteSpace(copy.InstallBackend)) return LaunchReturnMethod.ManagedEngine;
        if (string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase)) return LaunchReturnMethod.Emulator;
        if (!string.IsNullOrWhiteSpace(copy.LaunchTarget) && copy.LaunchTarget.Contains("://", StringComparison.Ordinal))
            return LaunchReturnMethod.ClientProtocol;
        if (copy.Store is "Steam" or "Epic" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox")
            return LaunchReturnMethod.ClientProtocol;
        return LaunchReturnMethod.Direct;
    }

    public static LaunchReturnExitReason ClassifyExitReason(
        GameLaunchState? terminalState,
        bool clientDialogDetected,
        bool processLost = false)
    {
        if (clientDialogDetected) return LaunchReturnExitReason.ClientDialogDetected;
        return terminalState switch
        {
            GameLaunchState.TimedOut => LaunchReturnExitReason.Timeout,
            GameLaunchState.Interrupted => LaunchReturnExitReason.Interrupted,
            GameLaunchState.Failed => LaunchReturnExitReason.ProcessLost,
            GameLaunchState.Ended => processLost ? LaunchReturnExitReason.ProcessLost : LaunchReturnExitReason.NormalExit,
            _ => processLost ? LaunchReturnExitReason.ProcessLost : LaunchReturnExitReason.NormalExit
        };
    }

    public static string? SanitizeProcessFileName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return null;
        var trimmed = nameOrPath.Trim().Trim('"');
        var fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        fileName = fileName.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (fileName.Length > 120) fileName = fileName[..120];
        return fileName;
    }

    private static string FormatLine(LaunchReturnOutcome item)
    {
        var blocker = string.IsNullOrEmpty(item.BlockingProcessName) ? "none" : item.BlockingProcessName;
        return $"method={item.LaunchMethod} exit={item.ExitReason} focus={(item.FocusRestored ? "ok" : "blocked")} " +
               $"attempts={item.ForegroundAttempts} latencyMs={item.RestoreLatencyMs} displayChanged={item.DisplayChanged} " +
               $"gamepad={item.GamepadReacquired} blocker={blocker}";
    }
}
