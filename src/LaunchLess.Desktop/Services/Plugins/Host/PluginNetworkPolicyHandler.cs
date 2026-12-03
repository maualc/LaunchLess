using System.Net;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Plugins.Host;

internal sealed class PluginNetworkPolicyHandler : DelegatingHandler
{
    private readonly HashSet<string> _allowedHosts;

    public PluginNetworkPolicyHandler(IEnumerable<string> allowedHosts)
        : base(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        })
    {
        _allowedHosts = allowedHosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("La petición del plugin no tiene URI.");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Los plugins solo pueden realizar peticiones HTTPS.");
        if (!_allowedHosts.Contains(uri.Host))
            throw new UnauthorizedAccessException($"El plugin no tiene permiso para conectar con '{uri.Host}'.");
        return base.SendAsync(request, cancellationToken);
    }
}
