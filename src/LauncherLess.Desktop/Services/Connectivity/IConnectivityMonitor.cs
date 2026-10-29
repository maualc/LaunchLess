namespace LauncherLess.Desktop.Services.Connectivity;

public enum ConnectivityState
{
    Unknown,
    Available,
    Unavailable
}

public interface IConnectivityMonitor : IDisposable
{
    ConnectivityState Current { get; }
    event Action<ConnectivityState>? Changed;
    void Refresh();
}
