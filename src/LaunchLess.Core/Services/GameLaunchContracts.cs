namespace LaunchLess.Desktop.Services;

public enum GameLaunchState
{
    Requested,
    WaitingForClient,
    // The store client is open but waiting for the person to choose an account; nothing LaunchLess can do for them.
    WaitingForAccount,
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

public sealed record EmulatedLaunchEvidence(string ContentPath, string ExecutablePath, string WorkingDirectory,
    IReadOnlyList<string> Arguments, long? EmulatorProfileId, int ProcessId);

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
    internal DateTimeOffset? ObservedAtUtc { get; init; }
    internal string? Store { get; init; }
    public EmulatedLaunchEvidence? Emulation { get; init; }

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

// A launch that ended normally, with the play time LaunchLess measured. Persisted is false for Steam and Epic games started by
// their client: the store's own playtime covers them, so no PlaySession is written and TotalPlaytimeSeconds stays null.
public sealed record GameSessionSummary(
    string LaunchId,
    long GameId,
    string ProfileId,
    string GameTitle,
    long DurationSeconds,
    long? TotalPlaytimeSeconds,
    bool Persisted);
