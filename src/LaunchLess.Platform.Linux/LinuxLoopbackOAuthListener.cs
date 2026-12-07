using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed partial class LinuxLoopbackOAuthListener : IAuthBrowserHost
{
    public bool SupportsEmbeddedBrowser => false;
    public bool SupportsLoopbackOAuth => true;

    public async Task<Uri?> AuthenticateAsync(Uri authorizeUri, Uri expectedCallbackPrefix, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeUri);
        ArgumentNullException.ThrowIfNull(expectedCallbackPrefix);
        if (!expectedCallbackPrefix.IsLoopback)
            throw new ArgumentException("Loopback OAuth listener requires a 127.0.0.1 or localhost callback URI.", nameof(expectedCallbackPrefix));

        using var listener = new TcpListener(IPAddress.Loopback, expectedCallbackPrefix.Port);
        listener.Start(backlog: 4);
        var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var callbackPath = string.IsNullOrEmpty(expectedCallbackPrefix.AbsolutePath) ? "/callback" : expectedCallbackPrefix.AbsolutePath;

        var opened = await OpenSystemBrowserAsync(authorizeUri, ct).ConfigureAwait(false);
        if (!opened) return null;

        return await WaitForCallbackAsync(listener, actualPort, callbackPath, ct).ConfigureAwait(false);
    }

    public async Task<string?> AuthenticateSteamOpenIdAsync(CancellationToken ct = default)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 4);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var callbackUri = new Uri($"http://127.0.0.1:{port}/steam/callback");
        var openIdUri = BuildSteamOpenIdUri(callbackUri);

        if (!await OpenSystemBrowserAsync(openIdUri, ct).ConfigureAwait(false))
            return null;

        var received = await WaitForCallbackAsync(listener, port, "/steam/callback", ct).ConfigureAwait(false);
        return received is null ? null : TryParseSteamIdFromOpenIdCallback(received);
    }

    public static Uri BuildSteamOpenIdUri(Uri callbackUri)
    {
        var realm = $"{callbackUri.Scheme}://{callbackUri.Authority}/";
        var query = string.Join('&',
            "openid.ns=" + Uri.EscapeDataString("http://specs.openid.net/auth/2.0"),
            "openid.mode=checkid_setup",
            "openid.return_to=" + Uri.EscapeDataString(callbackUri.AbsoluteUri),
            "openid.realm=" + Uri.EscapeDataString(realm),
            "openid.identity=" + Uri.EscapeDataString("http://specs.openid.net/auth/2.0/identifier_select"),
            "openid.claimed_id=" + Uri.EscapeDataString("http://specs.openid.net/auth/2.0/identifier_select"));
        return new Uri("https://steamcommunity.com/openid/login?" + query);
    }

    public static string? TryParseSteamIdFromOpenIdCallback(Uri callbackUri)
    {
        if (string.IsNullOrEmpty(callbackUri.Query)) return null;
        foreach (var pair in callbackUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length != 2) continue;
            var key = Uri.UnescapeDataString(kv[0]);
            if (key is not ("openid.claimed_id" or "openid.identity")) continue;
            var val = Uri.UnescapeDataString(kv[1]);
            var match = SteamOpenIdRegex().Match(val);
            if (match.Success) return match.Groups["id"].Value;
        }
        return null;
    }

    internal static async Task<Uri?> WaitForCallbackAsync(TcpListener listener, int port, string expectedPath, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));

        while (!deadline.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var buffer = new byte[8192];
            var read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (read <= 0) continue;

            var requestText = Encoding.ASCII.GetString(buffer, 0, read);
            var firstLineEnd = requestText.IndexOf("\r\n", StringComparison.Ordinal);
            var firstLine = firstLineEnd > 0 ? requestText[..firstLineEnd] : requestText;
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 405, "Method Not Allowed", "Unsupported request.", deadline.Token).ConfigureAwait(false);
                continue;
            }

            var target = parts[1];
            if (!Uri.TryCreate($"http://127.0.0.1:{port}{target}", UriKind.Absolute, out var callbackUri))
            {
                await WriteResponseAsync(stream, 400, "Bad Request", "Invalid callback request.", deadline.Token).ConfigureAwait(false);
                continue;
            }

            if (!callbackUri.AbsolutePath.Equals(expectedPath, StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "Waiting for LaunchLess callback.", deadline.Token).ConfigureAwait(false);
                continue;
            }

            const string html = """
                <!doctype html>
                <html><head><meta charset="utf-8"><title>LaunchLess</title>
                <style>body{background:#14161A;color:#F2F4F7;font-family:system-ui,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0}
                .card{background:#1E2127;border:1px solid #343A46;border-radius:12px;padding:28px 36px;text-align:center;max-width:420px}
                h1{margin:0 0 8px;font-size:20px}p{margin:0;color:#B4BED0;font-size:14px}</style></head>
                <body><div class="card"><h1>LaunchLess connected</h1><p>Authentication received. You can close this browser tab and return to LaunchLess.</p></div></body></html>
                """;
            await WriteResponseAsync(stream, 200, "OK", html, deadline.Token, "text/html; charset=utf-8").ConfigureAwait(false);
            return callbackUri;
        }
        return null;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, string body, CancellationToken ct, string contentType = "text/plain; charset=utf-8")
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> OpenSystemBrowserAsync(Uri uri, CancellationToken ct)
    {
        if (await XdgPortalClient.TryOpenUriAsync(uri.AbsoluteUri, ct).ConfigureAwait(false))
            return true;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, ArgumentList = { uri.AbsoluteUri } });
            return p is not null;
        }
        catch { return false; }
    }

    [GeneratedRegex(@"^https?://steamcommunity\.com/openid/id/(?<id>7656\d{13})/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamOpenIdRegex();
}
