using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace LauncherLess.Desktop.Services;

internal static class NewsHttp
{
    public static HttpClient CreateSafeClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false,
            ConnectCallback = ConnectPublicAddressAsync
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }

    public static bool IsSafePublicUri(Uri parsed)
    {
        if (parsed.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(parsed.Host)
            || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Fragment))
            return false;

        var host = parsed.DnsSafeHost.TrimEnd('.');
        if (host.Length == 0
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IPAddress.TryParse(host, out var literalIp))
            return IsPublicIpAddress(literalIp);

        return host.Contains('.', StringComparison.Ordinal);
    }

    public static bool AllowRedirectScheme(Uri current, Uri next) =>
        current.Scheme != Uri.UriSchemeHttps || next.Scheme == Uri.UriSchemeHttps;

    public static bool IsPublicIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out _)) return false;
            if (b[0] is 0 or 10 or 127) return false;
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return false; // 100.64.0.0/10 CGNAT
            if (b[0] == 169 && b[1] == 254) return false; // 169.254.0.0/16 link-local & cloud metadata
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false; // 172.16.0.0/12
            if (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2))) return false;
            if (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            if (b[0] >= 224) return false; // multicast & reserved
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.IPv6Loopback)
                || address.Equals(IPAddress.IPv6None)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast)
                return false;

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out _)) return false;
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 ULA
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // 2001:db8::/32
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
                return IsPublicIpAddress(new IPAddress(b.Slice(12, 4))); // NAT64
            return true;
        }

        return false;
    }

    private static async ValueTask<Stream> ConnectPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

        if (addresses.Length == 0 || !addresses.All(IsPublicIpAddress))
            throw new HttpRequestException("The remote address is not a public internet host.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
