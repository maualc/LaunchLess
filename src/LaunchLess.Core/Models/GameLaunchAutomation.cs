namespace LaunchLess.Desktop.Models;

public enum GameLaunchToolPhase
{
    PreLaunch = 0,
    Companion = 1,
    PostExit = 2
}

public enum GameLaunchToolFailurePolicy
{
    WarnAndContinue = 0,
    AbortLaunch = 1
}

public sealed record GameLaunchTool(
    string Id,
    long GameId,
    long? GameCopyId,
    string Name,
    string ExecutablePath,
    string Arguments = "",
    string WorkingDirectory = "",
    GameLaunchToolPhase Phase = GameLaunchToolPhase.Companion,
    bool WaitForExit = true,
    int TimeoutSeconds = 30,
    GameLaunchToolFailurePolicy FailurePolicy = GameLaunchToolFailurePolicy.WarnAndContinue,
    bool AutoCloseOnGameExit = true,
    bool IsEnabled = true,
    int SortOrder = 0);

public sealed record GameLaunchEnvironmentEntry(string Key, string Value);

public sealed record GameLaunchOverrides(
    long GameId,
    string ExtraArguments,
    IReadOnlyList<GameLaunchEnvironmentEntry> EnvironmentVariables,
    DateTimeOffset UpdatedAtUtc);

public sealed record GameLaunchToolExecutionEvent(
    DateTimeOffset TimestampUtc,
    string ToolId,
    string ToolName,
    GameLaunchToolPhase Phase,
    bool Succeeded,
    int? ExitCode,
    string Message);

public sealed record GameLaunchSessionLogEntry(
    string LaunchId,
    long GameId,
    string GameTitle,
    DateTimeOffset StartedAtUtc,
    IReadOnlyList<GameLaunchToolExecutionEvent> Events);
