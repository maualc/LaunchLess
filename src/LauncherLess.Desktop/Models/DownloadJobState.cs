namespace LauncherLess.Desktop.Models;

public enum DownloadJobState
{
    Queued,
    Downloading,
    Paused,
    SetupPending,
    Completed,
    Failed,
    Canceled,
    NeedsAccount,
    NeedsReview
}

public static class DownloadJobStateCodec
{
    private static readonly IReadOnlyDictionary<DownloadJobState, HashSet<DownloadJobState>> AllowedTransitions =
        new Dictionary<DownloadJobState, HashSet<DownloadJobState>>
        {
            [DownloadJobState.Queued] = [DownloadJobState.Downloading, DownloadJobState.Paused, DownloadJobState.Canceled, DownloadJobState.Failed, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.Downloading] = [DownloadJobState.Queued, DownloadJobState.Paused, DownloadJobState.SetupPending, DownloadJobState.Completed, DownloadJobState.Canceled, DownloadJobState.Failed, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.Paused] = [DownloadJobState.Queued, DownloadJobState.Canceled, DownloadJobState.Failed, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.SetupPending] = [DownloadJobState.Queued, DownloadJobState.Completed, DownloadJobState.Canceled, DownloadJobState.Failed, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.Completed] = [DownloadJobState.NeedsReview],
            [DownloadJobState.Failed] = [DownloadJobState.Queued, DownloadJobState.Canceled, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.Canceled] = [DownloadJobState.Queued, DownloadJobState.NeedsAccount, DownloadJobState.NeedsReview],
            [DownloadJobState.NeedsAccount] = [DownloadJobState.Queued, DownloadJobState.Canceled, DownloadJobState.Failed, DownloadJobState.NeedsReview],
            [DownloadJobState.NeedsReview] = [DownloadJobState.Canceled]
        };

    public static DownloadJobState Parse(string? value) => value switch
    {
        "Queued" => DownloadJobState.Queued,
        "Downloading" => DownloadJobState.Downloading,
        "Paused" => DownloadJobState.Paused,
        "SetupPending" => DownloadJobState.SetupPending,
        "Completed" => DownloadJobState.Completed,
        "Failed" => DownloadJobState.Failed,
        "Canceled" or "Cancelled" => DownloadJobState.Canceled,
        "NeedsAccount" => DownloadJobState.NeedsAccount,
        _ => DownloadJobState.NeedsReview
    };

    public static string Normalize(string? value) => Parse(value) switch
    {
        DownloadJobState.Queued => "Queued",
        DownloadJobState.Downloading => "Downloading",
        DownloadJobState.Paused => "Paused",
        DownloadJobState.SetupPending => "SetupPending",
        DownloadJobState.Completed => "Completed",
        DownloadJobState.Failed => "Failed",
        DownloadJobState.Canceled => "Canceled",
        DownloadJobState.NeedsAccount => "NeedsAccount",
        _ => "NeedsReview"
    };

    public static bool IsTransitionAllowed(string? current, string? next)
    {
        var currentState = Parse(current);
        var nextState = Parse(next);
        return currentState == nextState || AllowedTransitions.TryGetValue(currentState, out var allowed) && allowed.Contains(nextState);
    }
}
