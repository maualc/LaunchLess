namespace LauncherLess.Desktop.Services;

public enum GameLaunchState
{
    Requested,
    WaitingForClient,
    WaitingForGame,
    GameObserved,
    WindowAvailable,
    Running,
    Ended,
    Failed,
    TimedOut,
    Interrupted
}

public sealed record GameProcessEvidence(
    int ProcessId,
    long CreationTimeUtcTicks,
    string ExecutablePath,
    nint WindowHandle,
    bool IsElevated);

public sealed record GameLaunchSnapshot(
    string LaunchId,
    long GameId,
    long GameCopyId,
    string ProfileId,
    string GameTitle,
    GameLaunchState State,
    DateTimeOffset UpdatedAtUtc,
    string? Detail = null,
    GameProcessEvidence? Process = null)
{
    public bool IsTerminal => State is GameLaunchState.Ended or GameLaunchState.Failed
        or GameLaunchState.TimedOut or GameLaunchState.Interrupted;
}

public enum GameCloseResult
{
    Closed,
    StillRunning,
    ProcessNotIdentified,
    WindowUnavailable,
    Elevated,
    AccessDenied,
    Failed
}
