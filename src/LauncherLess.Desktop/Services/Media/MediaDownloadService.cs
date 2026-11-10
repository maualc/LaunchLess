using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Media;

public sealed class MediaDownloadService : IMediaTransferService, IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> TransferGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly MediaFileStore _storage;
    private readonly MediaPolicyService _policy;
    private readonly HashSet<string> _allowedHosts;
    private readonly string _provider;
    private readonly Func<Uri, bool> _providerUriPolicy;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate;
    private readonly MediaWorkQueue? _jobs;

    public MediaDownloadService(MediaFileStore storage, MediaPolicyService policy, string provider, IEnumerable<string> allowedHosts,
        Func<Uri, bool> providerUriPolicy, MediaWorkQueue? jobs = null)
        : this(storage, policy, provider, allowedHosts, providerUriPolicy,
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, jobs) { }

    internal MediaDownloadService(MediaFileStore storage, MediaPolicyService policy, string provider, IEnumerable<string> allowedHosts,
        Func<Uri, bool> providerUriPolicy, HttpMessageHandler handler, MediaWorkQueue? jobs = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        _provider = provider;
        _providerUriPolicy = providerUriPolicy ?? throw new ArgumentNullException(nameof(providerUriPolicy));
        _allowedHosts = new HashSet<string>(allowedHosts ?? throw new ArgumentNullException(nameof(allowedHosts)), StringComparer.OrdinalIgnoreCase);
        if (_allowedHosts.Count == 0) throw new ArgumentException("Se requiere al menos un servidor autorizado.", nameof(allowedHosts));
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
        _gate = TransferGates.GetOrAdd(storage.StorageRoot, _ => new SemaphoreSlim(2, 2));
        _jobs = jobs;
    }

    public Task<MediaAsset> PrepareAsync(MediaCandidate candidate, CancellationToken cancellationToken) =>
        PrepareAsync(candidate, MediaRequestTrigger.Manual, cancellationToken);

    public Task<MediaAsset> PrepareAsync(MediaCandidate candidate, MediaRequestTrigger trigger, CancellationToken cancellationToken) =>
        _jobs is null
            ? Task.Run(() => PrepareCoreAsync(candidate, trigger, cancellationToken, null), cancellationToken)
            : EnqueueTransferAsync(candidate, trigger, cancellationToken);

    private async Task<MediaAsset> EnqueueTransferAsync(MediaCandidate candidate, MediaRequestTrigger trigger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var workClass = candidate.Kind == GameMediaKind.PromotionalScreenshot ? MediaWorkClass.ImageTransfer : MediaWorkClass.HeavyMedia;
        var ticket = await _jobs!.EnqueueAsync($"{_provider} · {candidate.ExternalProductId}", candidate.Kind,
            MediaNetworkOperation.PersistentDownload, trigger, workClass,
            (progress, token) => PrepareCoreAsync(candidate, trigger, token, progress), cancellationToken);
        return await ticket.Completion;
    }

    private async Task<MediaAsset> PrepareCoreAsync(MediaCandidate candidate, MediaRequestTrigger trigger, CancellationToken ct,
        IProgress<MediaWorkProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await _policy.EnsureAllowedAsync(candidate.Kind, MediaNetworkOperation.PersistentDownload, trigger, ct);
        if (candidate.Provider != _provider) throw new ArgumentException("El medio pertenece a otro proveedor.", nameof(candidate));
        var uri = candidate.SourceUri ?? throw new ArgumentException("El medio no tiene una dirección de descarga.");
        ValidateUri(uri);
        await _gate.WaitAsync(ct);
        string? staging = null;
        try
        {
            for (var redirects = 0; redirects <= 3; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (redirects == 3 || response.Headers.Location is null) throw new InvalidDataException("Demasiadas redirecciones de medios.");
                    uri = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                    ValidateUri(uri);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > _storage.MaximumAssetBytes) throw new InvalidDataException("El medio supera el límite permitido.");
                progress?.Report(new MediaWorkProgress(0, response.Content.Headers.ContentLength, "MediaJobStageDownloading"));
                staging = _storage.CreateTransferPath();
                await using (var input = await response.Content.ReadAsStreamAsync(ct))
                await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var buffer = new byte[65536]; long total = 0; int read;
                    while ((read = await input.ReadAsync(buffer, ct)) != 0)
                    {
                        total += read;
                        if (total > _storage.MaximumAssetBytes) throw new InvalidDataException("El medio supera el límite permitido.");
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        progress?.Report(new MediaWorkProgress(total, response.Content.Headers.ContentLength, "MediaJobStageDownloading"));
                    }
                    if (total == 0) throw new InvalidDataException("El medio está vacío.");
                }
                return await _storage.ImportLocalAsync(staging, candidate.Kind, MediaStorageKind.Managed, ct);
            }
            throw new InvalidDataException("No se pudo descargar el medio.");
        }
        finally
        {
            if (staging is not null) { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            _gate.Release();
        }
    }

    private void ValidateUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.HostNameType != UriHostNameType.Dns
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || !_allowedHosts.Contains(uri.IdnHost)
            || !_providerUriPolicy(uri))
            throw new InvalidDataException("La dirección de medios no pertenece a un servidor autorizado.");
    }

    public void Dispose() => _http.Dispose();
}
