using System.Net.NetworkInformation;

namespace LaunchLess.Desktop.Services.Connectivity;

public sealed class WindowsConnectivityMonitor : IConnectivityMonitor
{
    private readonly object _gate = new();
    private ConnectivityState _current;
    private bool _disposed;

    public WindowsConnectivityMonitor()
    {
        _current = ReadCurrent();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Refresh();
    }

    public ConnectivityState Current
    {
        get { lock (_gate) return _current; }
    }

    public event Action<ConnectivityState>? Changed;

    private static ConnectivityState ReadCurrent()
    {
        try { return NetworkInterface.GetIsNetworkAvailable() ? ConnectivityState.Available : ConnectivityState.Unavailable; }
        catch { return ConnectivityState.Unknown; }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Refresh();
    private void OnNetworkAddressChanged(object? sender, EventArgs e) => Refresh();

    public void Refresh()
    {
        var next = ReadCurrent();
        Action<ConnectivityState>? changed;
        lock (_gate)
        {
            if (_disposed || next == _current) return;
            _current = next;
            changed = Changed;
        }
        if (changed is null) return;
        foreach (Action<ConnectivityState> handler in changed.GetInvocationList())
            try { handler(next); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("WindowsConnectivityMonitor", "WindowsConnectivityMonitor suppressed exception", diagnosticError); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Changed = null;
        }
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
    }
}
