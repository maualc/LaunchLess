using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxActivationRequest(
    bool? ConsoleMode = null,
    string? Game = null,
    bool Gamescope = false,
    bool SafeMode = false,
    bool Portable = false,
    bool Minimized = false)
{
    public static LinuxActivationRequest FromArguments(IReadOnlyList<string> arguments)
    {
        bool? console = null;
        string? game = null;
        var gamescope = false;
        var safeMode = false;
        var portable = false;
        var minimized = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            switch (arguments[index])
            {
                case "--console": console = true; break;
                case "--desktop": console = false; break;
                case "--gamescope": gamescope = true; console = true; break;
                case "--safe-mode": safeMode = true; break;
                case "--portable": portable = true; break;
                case "--minimized": minimized = true; break;
                case "--game" when index + 1 < arguments.Count: game = arguments[++index]; break;
            }
        }
        return new(console, game, gamescope, safeMode, portable, minimized);
    }
}

[SupportedOSPlatform("linux")]
internal sealed class LinuxInstanceActivation : IDisposable
{
    private const int MaximumMessageSize = 4096;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(1);
    private readonly Socket _listener;
    private readonly string _socketPath;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private LinuxInstanceActivation(Socket listener, string socketPath, Action<LinuxActivationRequest> activate)
    {
        _listener = listener;
        _socketPath = socketPath;
        _loop = ListenAsync(activate, _stop.Token);
    }

    public static LinuxInstanceActivation Listen(string socketPath, Action<LinuxActivationRequest> activate)
    {
        var listener = CreateSocket();
        var bound = false;
        try
        {
            File.Delete(socketPath);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            bound = true;
            listener.Listen(4);
            return new(listener, socketPath, activate);
        }
        catch
        {
            listener.Dispose();
            if (bound) File.Delete(socketPath);
            throw;
        }
    }

    public static async Task<bool> SendAsync(string socketPath, LinuxActivationRequest request, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request);
        if (payload.Length > MaximumMessageSize) throw new ArgumentException("The LaunchLess activation request is too long.");
        var endpoint = new UnixDomainSocketEndPoint(socketPath);
        var frame = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(sizeof(int)));

        for (var attempt = 0; attempt < 8; attempt++)
        {
            using var socket = CreateSocket();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ConnectionTimeout);
            try { await socket.ConnectAsync(endpoint, deadline.Token); }
            catch (SocketException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
            using var stream = new NetworkStream(socket);
            try
            {
                await stream.WriteAsync(frame, deadline.Token);
                var response = new byte[1];
                await stream.ReadExactlyAsync(response, deadline.Token);
                return response[0] == 1;
            }
            catch (IOException) { return false; }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        }
        return false;
    }

    private async Task ListenAsync(Action<LinuxActivationRequest> activate, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await _listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(ConnectionTimeout);
                using var stream = new NetworkStream(client);
                try
                {
                    var header = new byte[sizeof(int)];
                    await stream.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
                    var size = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (size is <= 0 or > MaximumMessageSize) continue;
                    var payload = new byte[size];
                    await stream.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
                    if (JsonSerializer.Deserialize<LinuxActivationRequest>(payload) is not { } request) continue;
                    activate(request);
                    await stream.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is JsonException or IOException or OperationCanceledException) { }
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested
            && error is ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    private static Socket CreateSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        try { _loop.GetAwaiter().GetResult(); }
        finally
        {
            _stop.Dispose();
            File.Delete(_socketPath);
        }
    }
}
