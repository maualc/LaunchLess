using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Text;

namespace LaunchLess.Desktop.Services.Downloads;

/// <summary>
/// Short-lived loopback HTTP CONNECT/forward proxy for a single engine download.
/// A single token bucket is shared by every connection opened by that engine.
/// HTTPS payload bytes are counted on the tunnel, so TLS remains end-to-end.
/// </summary>
internal sealed class EngineDownloadProxy : IAsyncDisposable
{
    private const int MaximumHeaderBytes = 16 * 1024;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _handlers = new();
    private readonly SharedByteRateLimiter _limiter;
    private readonly IWebProxy? _upstreamProxy = WebRequest.DefaultWebProxy;
    private readonly Task _acceptLoop;
    private int _nextId;
    private bool _disposed;

    private EngineDownloadProxy(long rateBytesPerSecond)
    {
        _limiter = new SharedByteRateLimiter(rateBytesPerSecond);
        _listener.Start(16);
        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        ProxyAddress = $"http://127.0.0.1:{endpoint.Port}";
        _acceptLoop = AcceptLoopAsync();
    }

    public string ProxyAddress { get; }
    public static Task<EngineDownloadProxy> StartAsync(long rateBytesPerSecond)
    {
        if (rateBytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(rateBytesPerSecond));
        return Task.FromResult(new EngineDownloadProxy(rateBytesPerSecond));
    }
    public void UpdateRate(long rateBytesPerSecond) => _limiter.UpdateRate(rateBytesPerSecond);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                client.NoDelay = true;
                var id = Interlocked.Increment(ref _nextId);
                _clients[id] = client;
                var handler = HandleClientAsync(id, client, _shutdown.Token);
                _handlers[id] = handler;
                _ = handler.ContinueWith(completedTask =>
                {
                    _handlers.TryRemove(id, out var ignoredHandler);
                    _clients.TryRemove(id, out var ignoredClient);
                    client.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested) { }
        catch (SocketException) when (_shutdown.IsCancellationRequested) { }
    }

    private async Task HandleClientAsync(int id, TcpClient client, CancellationToken shutdown)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        try
        {
            var clientStream = client.GetStream();
            var header = await ReadHeaderAsync(clientStream, linked.Token);
            var lines = Encoding.ASCII.GetString(header).Split("\r\n", StringSplitOptions.None);
            var requestLine = lines.FirstOrDefault() ?? "";
            var requestParts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestParts.Length != 3) return;

            if (string.Equals(requestParts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                var (host, port) = ParseAuthority(requestParts[1], 443);
                var destination = new UriBuilder(Uri.UriSchemeHttps, host, port).Uri;
                var upstream = ResolveUpstream(destination);
                using var remote = new TcpClient();
                await remote.ConnectAsync(upstream?.Host ?? host, upstream?.Port ?? port, linked.Token);
                Stream remoteStream = remote.GetStream();
                using var upstreamTls = upstream?.Scheme == "https" ? new SslStream(remoteStream, leaveInnerStreamOpen: true) : null;
                if (upstreamTls is not null)
                {
                    await upstreamTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = upstream!.Host }, linked.Token);
                    remoteStream = upstreamTls;
                }
                if (upstream is not null)
                {
                    var authority = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
                    var authorization = ProxyAuthorization(upstream);
                    var connect = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: Keep-Alive\r\n{authorization}\r\n";
                    await remoteStream.WriteAsync(Encoding.ASCII.GetBytes(connect), linked.Token);
                    var upstreamResponse = Encoding.ASCII.GetString(await ReadHeaderAsync(remoteStream, linked.Token));
                    if (!upstreamResponse.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase)
                        && !upstreamResponse.StartsWith("HTTP/1.0 200", StringComparison.OrdinalIgnoreCase))
                    {
                        await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"), linked.Token);
                        return;
                    }
                }
                await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), linked.Token);
                await RelayAsync(clientStream, remoteStream, limitRemoteToClient: true, linked.Token);
                return;
            }

            if (!Uri.TryCreate(requestParts[1], UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")) return;
            var defaultPort = uri.Scheme == "https" ? 443 : 80;
            var httpUpstream = ResolveUpstream(uri);
            using (var remote = new TcpClient())
            {
                await remote.ConnectAsync(httpUpstream?.Host ?? uri.Host,
                    httpUpstream?.Port ?? (uri.IsDefaultPort ? defaultPort : uri.Port), linked.Token);
                Stream remoteStream = remote.GetStream();
                using var upstreamTls = httpUpstream?.Scheme == "https" ? new SslStream(remoteStream, leaveInnerStreamOpen: true) : null;
                if (upstreamTls is not null)
                {
                    await upstreamTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = httpUpstream!.Host }, linked.Token);
                    remoteStream = upstreamTls;
                }
                var path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
                var forwardedTarget = httpUpstream is null ? path : uri.AbsoluteUri;
                var forwarded = new StringBuilder().Append(requestParts[0]).Append(' ').Append(forwardedTarget).Append(' ').Append(requestParts[2]).Append("\r\n");
                foreach (var line in lines.Skip(1))
                {
                    if (line.Length == 0 || line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)) continue;
                    forwarded.Append(line).Append("\r\n");
                }
                if (httpUpstream is not null && ProxyAuthorization(httpUpstream) is { Length: > 0 } proxyAuthorization)
                    forwarded.Append(proxyAuthorization).Append("\r\n");
                forwarded.Append("\r\n");
                await remoteStream.WriteAsync(Encoding.ASCII.GetBytes(forwarded.ToString()), linked.Token);
                await RelayAsync(clientStream, remoteStream, limitRemoteToClient: true, linked.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch (ArgumentException) { }
        finally
        {
            _clients.TryRemove(id, out _);
            client.Dispose();
        }
    }

    private async Task RelayAsync(Stream clientStream, Stream remoteStream, bool limitRemoteToClient, CancellationToken ct)
    {
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clientToServer = PumpAsync(clientStream, remoteStream, limited: false, relay.Token);
        var serverToClient = PumpAsync(remoteStream, clientStream, limited: limitRemoteToClient, relay.Token);
        await Task.WhenAny(clientToServer, serverToClient);
        relay.Cancel();
        try { await Task.WhenAll(clientToServer, serverToClient); }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
    }

    private async Task PumpAsync(Stream source, Stream destination, bool limited, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct);
            if (read == 0) return;
            if (limited) await _limiter.WriteAsync(destination, buffer.AsMemory(0, read), ct);
            else await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static async Task<byte[]> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        using var header = new MemoryStream();
        var one = new byte[1];
        var matched = 0;
        while (header.Length < MaximumHeaderBytes)
        {
            var read = await stream.ReadAsync(one, ct);
            if (read == 0) throw new IOException("The proxy client closed before sending request headers.");
            header.WriteByte(one[0]);
            matched = (matched, one[0]) switch
            {
                (0, 13) => 1,
                (1, 10) => 2,
                (2, 13) => 3,
                (3, 10) => 4,
                (_, 13) => 1,
                _ => 0
            };
            if (matched == 4) return header.ToArray();
        }
        throw new IOException("The proxy request headers exceed the supported size.");
    }

    private static (string Host, int Port) ParseAuthority(string authority, int fallbackPort)
    {
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close < 0) throw new ArgumentException("Malformed proxy destination.");
            var host = authority[1..close];
            var port = close + 1 < authority.Length && authority[close + 1] == ':'
                ? int.Parse(authority[(close + 2)..], System.Globalization.CultureInfo.InvariantCulture) : fallbackPort;
            return (host, port);
        }
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], out var parsedPort)) return (authority, fallbackPort);
        return (authority[..colon], parsedPort);
    }

    private Uri? ResolveUpstream(Uri destination)
    {
        if (_upstreamProxy is null) return null;
        try
        {
            if (_upstreamProxy.IsBypassed(destination)) return null;
            var proxy = _upstreamProxy.GetProxy(destination);
            if (proxy is null || proxy == destination) return null;
            if (proxy.Scheme is not ("http" or "https")) throw new IOException("The configured upstream proxy protocol is unsupported.");
            return proxy;
        }
        catch (IOException) { throw; }
        catch (Exception error) when (error is InvalidOperationException or UriFormatException)
        { throw new IOException("Could not resolve the configured upstream proxy.", error); }
    }

    private string ProxyAuthorization(Uri proxyUri)
    {
        if (proxyUri.Scheme != "https" || _upstreamProxy?.Credentials is null) return "";
        var credential = _upstreamProxy.Credentials.GetCredential(proxyUri, "Basic");
        if (credential is null) return "";
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(credential.UserName + ":" + credential.Password));
        return "Proxy-Authorization: Basic " + payload + "\r\n";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _listener.Stop();
        foreach (var client in _clients.Values) client.Dispose();
        try { await _acceptLoop; } catch (OperationCanceledException) { }
        var handlers = _handlers.Values.ToArray();
        try { await Task.WhenAll(handlers); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("EngineDownloadProxy", "EngineDownloadProxy suppressed exception", diagnosticError); }
        _shutdown.Dispose();
    }

    private sealed class SharedByteRateLimiter
    {
        private const double MaximumBurstBytes = 256 * 1024;
        private readonly object _gate = new();
        private long _rateBytesPerSecond;
        private double _tokens = MaximumBurstBytes;
        private long _lastTimestamp = Stopwatch.GetTimestamp();

        public SharedByteRateLimiter(long rateBytesPerSecond) => _rateBytesPerSecond = rateBytesPerSecond;

        public void UpdateRate(long rateBytesPerSecond)
        {
            if (rateBytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(rateBytesPerSecond));
            lock (_gate)
            {
                Refill();
                _rateBytesPerSecond = rateBytesPerSecond;
                _tokens = Math.Min(_tokens, MaximumBurstBytes);
            }
        }

        public async Task WriteAsync(Stream destination, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var offset = 0;
            while (offset < data.Length)
            {
                int count;
                int delayMs;
                lock (_gate)
                {
                    Refill();
                    if (_rateBytesPerSecond == 0) count = Math.Min(16 * 1024, data.Length - offset);
                    else
                    {
                        count = Math.Min(data.Length - offset, (int)Math.Min(16 * 1024, Math.Floor(_tokens)));
                        if (count > 0) _tokens -= count;
                    }
                    delayMs = count > 0 || _rateBytesPerSecond == 0 ? 0
                        : Math.Clamp((int)Math.Ceiling((1 - _tokens) * 1000d / _rateBytesPerSecond), 1, 1000);
                }
                if (count == 0) { await Task.Delay(delayMs, ct); continue; }
                await destination.WriteAsync(data.Slice(offset, count), ct);
                offset += count;
            }
        }

        private void Refill()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
            _lastTimestamp = now;
            if (_rateBytesPerSecond > 0 && elapsed > 0)
                _tokens = Math.Min(MaximumBurstBytes, _tokens + elapsed * _rateBytesPerSecond);
            else if (_rateBytesPerSecond == 0) _tokens = MaximumBurstBytes;
        }
    }
}
