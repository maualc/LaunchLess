namespace LauncherLess.Desktop.Services.Downloads;

public enum DownloadQueueStorageState
{
    Ready,
    TemporarilyUnavailable,
    PersistentFailure,
    WorkerFailure
}

internal sealed class DownloadQueueStorageException(
    DownloadQueueStorageState state,
    string operation,
    Exception innerException)
    : IOException($"Could not {operation} in the download queue storage.", innerException)
{
    public DownloadQueueStorageState State { get; } = state;
    public string Operation { get; } = operation;
}
