using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxDiscordPresence : IAsyncDisposable
{
    private readonly Func<DiscordPresenceActivity?> _getActivity;
    private readonly Func<IReadOnlyList<string>> _socketPaths;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _configuration;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;

    public LinuxDiscordPresence(Func<DiscordPresenceActivity?> getActivity, Func<IReadOnlyList<string>>? socketPaths = null)
    {
        _getActivity = getActivity;
        _socketPaths = socketPaths ?? (() => EnumerateSocketPaths());
    }

    public static IReadOnlyList<string> EnumerateSocketPaths(Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var directories = new List<string>(5);
        var runtime = getEnvironment("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime) && Path.IsPathRooted(runtime))
        {
            directories.Add(runtime);
            directories.Add(Path.Combine(runtime, "app", "com.discordapp.Discord"));
            directories.Add(Path.Combine(runtime, "app", "dev.vencord.Vesktop"));
            directories.Add(Path.Combine(runtime, "snap.discord"));
        }
        var tmp = getEnvironment("TMPDIR");
        if (!string.IsNullOrWhiteSpace(tmp) && Path.IsPathRooted(tmp)) directories.Add(tmp);
        directories.Add("/tmp");

        var paths = new List<string>(directories.Count * 10);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            var normalized = directory.TrimEnd('/');
            if (normalized.Length == 0) normalized = "/";
            if (!seen.Add(normalized)) continue;
            for (var index = 0; index < 10; index++)
                paths.Add(Path.Combine(normalized, $"discord-ipc-{index}"));
        }
        return paths;
    }

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || (enabled && _configuration is not null)) return;
            _configuration?.Cancel();
            _configuration = null;
            if (!enabled) return;
            var configuration = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            _configuration = configuration;
            var previous = _worker;
            _worker = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    await RunAsync(configuration.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (configuration.IsCancellationRequested) { }
                catch (Exception error)
                {
                    AppDiagnosticsLog.Warning("DiscordPresence", "Linux Discord presence stopped", error);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_configuration, configuration)) _configuration = null;
                        configuration.Dispose();
                    }
                }
            });
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var reconnectDelay = 1;
        while (!ct.IsCancellationRequested)
        {
            if (_getActivity() is null)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                await using var connection = await ConnectAsync(ct).ConfigureAwait(false);
                reconnectDelay = 1;
                DiscordPresenceActivity? last = null;
                try
                {
                    var incoming = DiscordIpcProtocol.ReadFrameAsync(connection, ct);
                    while (!ct.IsCancellationRequested)
                    {
                        var activity = _getActivity();
                        if (last != activity)
                        {
                            await DiscordIpcProtocol.SendActivityAsync(connection, activity, ct).ConfigureAwait(false);
                            last = activity;
                        }
                        var tick = Task.Delay(500, ct);
                        if (await Task.WhenAny(incoming, tick).ConfigureAwait(false) != incoming) continue;
                        var frame = await incoming.ConfigureAwait(false);
                        if (frame.Op == 2) throw new IOException("Discord closed the IPC connection.");
                        if (frame.Op == 3) await DiscordIpcProtocol.WriteFrameAsync(connection, 4, frame.Data, ct).ConfigureAwait(false);
                        if (frame.Op == 1)
                        {
                            using var response = JsonDocument.Parse(frame.Data);
                            if (response.RootElement.TryGetProperty("evt", out var type) && type.GetString() == "ERROR")
                                throw new IOException("Discord rejected the activity.");
                        }
                        incoming = DiscordIpcProtocol.ReadFrameAsync(connection, ct);
                    }
                }
                finally
                {
                    if (last is not null)
                    {
                        using var clear = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                        try { await DiscordIpcProtocol.SendActivityAsync(connection, null, clear.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                    }
                }
            }
            catch (Exception error) when (error is IOException or SocketException or UnauthorizedAccessException or JsonException or TimeoutException
                || (error is OperationCanceledException && !ct.IsCancellationRequested))
            {
                await Task.Delay(TimeSpan.FromSeconds(reconnectDelay), ct).ConfigureAwait(false);
                reconnectDelay = Math.Min(reconnectDelay * 2, 15);
            }
        }
    }

    private async Task<NetworkStream> ConnectAsync(CancellationToken ct)
    {
        foreach (var path in _socketPaths())
        {
            if (!Path.Exists(path)) continue;
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectTimeout.CancelAfter(TimeSpan.FromMilliseconds(250));
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), connectTimeout.Token).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                try
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handshake.CancelAfter(TimeSpan.FromSeconds(3));
                    await DiscordIpcProtocol.HandshakeAsync(stream, handshake.Token).ConfigureAwait(false);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException or TimeoutException
                || (error is OperationCanceledException && !ct.IsCancellationRequested))
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new IOException("Discord Unix IPC socket is unavailable.");
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _shutdown.Cancel();
            worker = _worker;
        }
        try { await worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException) { }
        _shutdown.Dispose();
    }
}
