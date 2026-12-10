using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

public enum SpeedTestPhase
{
    Idle,
    MeasuringPing,
    MeasuringDownload,
    MeasuringUpload,
    Completed,
    Canceled,
    Failed
}

public sealed record SpeedTestQualityRatings(
    int WebBrowsing,
    int Gaming,
    int VideoStreaming,
    int VideoCalls)
{
    public static readonly SpeedTestQualityRatings Empty = new(0, 0, 0, 0);
}

public sealed record InternetSpeedTestSnapshot(
    SpeedTestPhase Phase,
    double CurrentMbps,
    double? DownloadMbps,
    double? UploadMbps,
    double? IdlePingMs,
    double? DownloadPingMs,
    double? UploadPingMs,
    double PhaseElapsedSeconds,
    double PhaseDurationSeconds,
    SpeedTestQualityRatings Ratings,
    string? ErrorMessage = null);

public sealed class InternetSpeedTestService : IDisposable
{
    public static readonly TimeSpan DefaultPhaseDuration = TimeSpan.FromSeconds(12);
    public static readonly double[] GaugeTicks = [0, 5, 10, 50, 100, 250, 500, 750, 1000];

    private static readonly Uri DefaultCloudflareUri = new("https://speed.cloudflare.com/");
    private static readonly Uri OoklaDiscoveryUri = new("https://www.speedtest.net/api/js/servers?engine=js&https_functional=true&limit=10");
    private static readonly Lazy<byte[]> UploadPayloadBuffer = new(CreateUploadBuffer);

    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const int DownloadChunkBytes = 25 * 1024 * 1024;
    private const int DownloadReadBufferBytes = 128 * 1024;
    private const int InitialUploadChunkBytes = 512 * 1024;
    private const int MaxUploadChunkBytes = 8 * 1024 * 1024;
    private const int UploadSliceBytes = 32 * 1024;
    private const int MaxDiscoveryProbeCandidates = 6;

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly Uri? _customBaseUri;
    private readonly TimeSpan _phaseDuration;
    private readonly int _parallelStreams;
    private bool _disposed;

    public InternetSpeedTestService(
        HttpClient? httpClient = null,
        Uri? baseUri = null,
        TimeSpan? phaseDuration = null,
        int parallelStreams = 6)
    {
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = Math.Max(20, parallelStreams + 8),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(8)
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
            _ownsClient = true;
        }
        else
        {
            _http = httpClient;
            _ownsClient = false;
        }

        _customBaseUri = baseUri;
        _phaseDuration = phaseDuration is { TotalMilliseconds: >= 100 } duration ? duration : DefaultPhaseDuration;
        _parallelStreams = Math.Clamp(parallelStreams, 1, 8);
    }

    public TimeSpan PhaseDuration => _phaseDuration;

    public static double SpeedToGaugeFraction(double mbps)
    {
        if (double.IsNaN(mbps) || double.IsInfinity(mbps) || mbps <= 0) return 0;
        if (mbps >= GaugeTicks[^1]) return 1;
        var segments = GaugeTicks.Length - 1;
        for (var i = 0; i < segments; i++)
        {
            var low = GaugeTicks[i];
            var high = GaugeTicks[i + 1];
            if (mbps <= high)
            {
                var local = (mbps - low) / (high - low);
                return (i + Math.Clamp(local, 0, 1)) / segments;
            }
        }
        return 1;
    }

    public static SpeedTestQualityRatings EvaluateRatings(
        double? downloadMbps,
        double? uploadMbps,
        double? idlePingMs,
        double? downloadPingMs,
        double? uploadPingMs)
    {
        var web = 0;
        if (downloadMbps is { } down)
        {
            var pingPenalty = idlePingMs is > 120 ? 1 : 0;
            web = down switch
            {
                >= 25 => 5,
                >= 12 => 4,
                >= 5 => 3,
                >= 2 => 2,
                > 0 => 1,
                _ => 0
            };
            if (web > 1) web = Math.Max(1, web - pingPenalty);
        }

        var video = 0;
        if (downloadMbps is { } downVideo)
        {
            video = downVideo switch
            {
                >= 50 => 5,
                >= 25 => 4,
                >= 10 => 3,
                >= 5 => 2,
                > 0 => 1,
                _ => 0
            };
        }

        var gaming = 0;
        if (idlePingMs is { } idle && downloadMbps is { } downGame)
        {
            var loaded = Math.Max(downloadPingMs ?? idle, uploadPingMs ?? idle);
            var upOk = uploadMbps is null || uploadMbps.Value >= 5;
            gaming = (idle, loaded, downGame >= 25 && upOk) switch
            {
                (<= 25, <= 60, true) => 5,
                (<= 45, <= 100, true) => 4,
                (<= 75, <= 150, _) when downGame >= 10 => 3,
                (<= 120, _, _) when downGame >= 3 => 2,
                _ => 1
            };
        }

        var videoCall = 0;
        if (downloadMbps is { } downCall && uploadMbps is { } upCall)
        {
            var idleCall = idlePingMs ?? 40;
            videoCall = (downCall, upCall, idleCall) switch
            {
                (>= 15, >= 10, <= 60) => 5,
                (>= 8, >= 5, <= 90) => 4,
                (>= 4, >= 2.5, <= 130) => 3,
                (>= 1.5, >= 1, _) => 2,
                _ => 1
            };
        }

        return new SpeedTestQualityRatings(web, gaming, video, videoCall);
    }

    public async Task<InternetSpeedTestSnapshot> RunAsync(
        IProgress<InternetSpeedTestSnapshot>? progress,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var phaseSeconds = _phaseDuration.TotalSeconds;
        double? idlePingMs = null;
        double? downloadPingMs = null;
        double? uploadPingMs = null;
        double? downloadMbps = null;
        double? uploadMbps = null;

        void Emit(SpeedTestPhase phase, double currentMbps, double elapsedSeconds, string? error = null)
        {
            var ratings = EvaluateRatings(downloadMbps, uploadMbps, idlePingMs, downloadPingMs, uploadPingMs);
            progress?.Report(new InternetSpeedTestSnapshot(
                phase,
                Math.Max(0, currentMbps),
                downloadMbps,
                uploadMbps,
                idlePingMs,
                downloadPingMs,
                uploadPingMs,
                Math.Clamp(elapsedSeconds, 0, phaseSeconds),
                phaseSeconds,
                ratings,
                error));
        }

        try
        {
            // Phase 1: Discover best server + measure idle latency
            Emit(SpeedTestPhase.MeasuringPing, 0, 0);
            var endpoints = await ResolveEndpointsAsync(cancellationToken).ConfigureAwait(false);
            var endpointPool = new EndpointPool(endpoints);

            idlePingMs = await MeasureIdlePingAsync(endpointPool, cancellationToken).ConfigureAwait(false);
            if (idlePingMs is null)
            {
                var failed = CreateTerminalSnapshot(SpeedTestPhase.Failed, 0, downloadMbps, uploadMbps, idlePingMs, downloadPingMs, uploadPingMs, phaseSeconds,
                    LocalizationService.TranslateKey("SpeedTestErrorStatus"));
                progress?.Report(failed);
                return failed;
            }
            Emit(SpeedTestPhase.MeasuringPing, 0, 0);

            // Phase 2: Download (12s) — top DOWNLOAD stays empty until the 12s complete, then locks to the peak Mbps
            var downloadResult = await MeasureDownloadPhaseAsync(
                endpointPool,
                (liveMbps, loadedPing, elapsed) =>
                {
                    if (loadedPing.HasValue) downloadPingMs = loadedPing;
                    Emit(SpeedTestPhase.MeasuringDownload, liveMbps, elapsed);
                },
                cancellationToken).ConfigureAwait(false);

            if (!downloadResult.Succeeded)
            {
                var failed = CreateTerminalSnapshot(SpeedTestPhase.Failed, 0, downloadMbps, uploadMbps, idlePingMs, downloadPingMs, uploadPingMs, phaseSeconds,
                    LocalizationService.TranslateKey("SpeedTestErrorStatus"));
                progress?.Report(failed);
                return failed;
            }

            downloadMbps = downloadResult.FinalMbps;
            if (downloadResult.LoadedPingMs.HasValue) downloadPingMs = downloadResult.LoadedPingMs;
            Emit(SpeedTestPhase.MeasuringDownload, downloadMbps.Value, phaseSeconds);

            // Short settle gap before upload so download TCP buffers finish draining
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);

            // Phase 3: Upload (12s) — top UPLOAD stays empty until the 12s complete, then locks to the peak Mbps
            var uploadResult = await MeasureUploadPhaseAsync(
                endpointPool,
                (liveMbps, loadedPing, elapsed) =>
                {
                    if (loadedPing.HasValue) uploadPingMs = loadedPing;
                    Emit(SpeedTestPhase.MeasuringUpload, liveMbps, elapsed);
                },
                cancellationToken).ConfigureAwait(false);

            if (!uploadResult.Succeeded)
            {
                var failed = CreateTerminalSnapshot(SpeedTestPhase.Failed, 0, downloadMbps, uploadMbps, idlePingMs, downloadPingMs, uploadPingMs, phaseSeconds,
                    LocalizationService.TranslateKey("SpeedTestErrorStatus"));
                progress?.Report(failed);
                return failed;
            }

            uploadMbps = uploadResult.FinalMbps;
            if (uploadResult.LoadedPingMs.HasValue) uploadPingMs = uploadResult.LoadedPingMs;

            var completed = CreateTerminalSnapshot(
                SpeedTestPhase.Completed,
                0,
                downloadMbps,
                uploadMbps,
                idlePingMs,
                downloadPingMs,
                uploadPingMs,
                phaseSeconds,
                null);
            progress?.Report(completed);
            return completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var canceled = CreateTerminalSnapshot(
                SpeedTestPhase.Canceled,
                0,
                downloadMbps,
                uploadMbps,
                idlePingMs,
                downloadPingMs,
                uploadPingMs,
                phaseSeconds,
                null);
            progress?.Report(canceled);
            return canceled;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException or TimeoutException)
        {
            var failed = CreateTerminalSnapshot(
                SpeedTestPhase.Failed,
                0,
                downloadMbps,
                uploadMbps,
                idlePingMs,
                downloadPingMs,
                uploadPingMs,
                phaseSeconds,
                LocalizationService.TranslateKey("SpeedTestErrorStatus"));
            progress?.Report(failed);
            return failed;
        }
    }

    private async Task<IReadOnlyList<SpeedTestEndpoint>> ResolveEndpointsAsync(CancellationToken ct)
    {
        // When a custom HttpClient or BaseUri is injected (e.g., deterministic tests), skip external discovery.
        if (_customBaseUri is not null || !_ownsClient)
        {
            var target = _customBaseUri ?? DefaultCloudflareUri;
            return [new SpeedTestEndpoint(target, EndpointKind.Cloudflare)];
        }

        var ordered = new List<SpeedTestEndpoint>();
        var discovered = await DiscoverOoklaServersAsync(ct).ConfigureAwait(false);
        if (discovered.Count > 0)
        {
            var probeTasks = discovered
                .Take(MaxDiscoveryProbeCandidates)
                .Select(async endpoint =>
                {
                    var rtt = await TryQuickProbeAsync(endpoint, ct).ConfigureAwait(false);
                    return (Endpoint: endpoint, Rtt: rtt);
                })
                .ToArray();

            var probed = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            foreach (var item in probed.Where(p => p.Rtt.HasValue).OrderBy(p => p.Rtt!.Value))
                ordered.Add(item.Endpoint);
        }

        ordered.Add(new SpeedTestEndpoint(DefaultCloudflareUri, EndpointKind.Cloudflare));
        return ordered;
    }

    private async Task<List<SpeedTestEndpoint>> DiscoverOoklaServersAsync(CancellationToken ct)
    {
        var results = new List<SpeedTestEndpoint>();
        try
        {
            using var discoverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            discoverCts.CancelAfter(TimeSpan.FromSeconds(4));

            using var request = new HttpRequestMessage(HttpMethod.Get, OoklaDiscoveryUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Referrer = new Uri("https://www.speedtest.net/");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, discoverCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return results;

            await using var stream = await response.Content.ReadAsStreamAsync(discoverCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: discoverCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("host", out var hostProp)) continue;
                var host = hostProp.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(host)) continue;

                if (item.TryGetProperty("https_functional", out var httpsProp))
                {
                    var isHttps = httpsProp.ValueKind switch
                    {
                        JsonValueKind.Number => httpsProp.TryGetInt32(out var n) && n != 0,
                        JsonValueKind.True => true,
                        JsonValueKind.String => httpsProp.GetString() is "1" or "true" or "True",
                        _ => false
                    };
                    if (!isHttps) continue;
                }

                if (!Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var uri)) continue;
                if (seen.Add(uri.Authority))
                    results.Add(new SpeedTestEndpoint(uri, EndpointKind.Ookla));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("InternetSpeedTestService", "InternetSpeedTestService suppressed exception", diagnosticError); }

        return results;
    }

    private async Task<double?> TryQuickProbeAsync(SpeedTestEndpoint endpoint, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(2200));

            using var request = CreateRequest(HttpMethod.Get, endpoint, BuildPingPath(endpoint, "select"));
            var started = Stopwatch.GetTimestamp();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await DrainStreamAsync(response, probeCts.Token).ConfigureAwait(false);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static InternetSpeedTestSnapshot CreateTerminalSnapshot(
        SpeedTestPhase phase,
        double currentMbps,
        double? downloadMbps,
        double? uploadMbps,
        double? idlePingMs,
        double? downloadPingMs,
        double? uploadPingMs,
        double phaseSeconds,
        string? error) =>
        new(
            phase,
            Math.Max(0, currentMbps),
            downloadMbps,
            uploadMbps,
            idlePingMs,
            downloadPingMs,
            uploadPingMs,
            phase == SpeedTestPhase.Completed ? phaseSeconds : 0,
            phaseSeconds,
            EvaluateRatings(downloadMbps, uploadMbps, idlePingMs, downloadPingMs, uploadPingMs),
            error);

    private async Task<double?> MeasureIdlePingAsync(EndpointPool pool, CancellationToken ct)
    {
        var endpoint = pool.Current;

        // Warm up TCP/TLS connection before sampling RTT
        try
        {
            var warmup = await ProbePingOnceAsync(endpoint, "warmup", ct).ConfigureAwait(false);
            if (warmup is null && pool.TryAdvanceFrom(endpoint))
            {
                endpoint = pool.Current;
                _ = await ProbePingOnceAsync(endpoint, "warmup", ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("InternetSpeedTestService", "InternetSpeedTestService suppressed exception", diagnosticError); }

        var samples = new List<double>(6);
        for (var i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rtt = await ProbePingOnceAsync(pool.Current, $"idle-{i}", ct).ConfigureAwait(false);
                if (rtt.HasValue) samples.Add(rtt.Value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("InternetSpeedTestService", "InternetSpeedTestService suppressed exception", diagnosticError); }
        }

        return ComputeMedian(samples);
    }

    private async Task<double?> ProbePingOnceAsync(SpeedTestEndpoint endpoint, string tag, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = CreateRequest(HttpMethod.Get, endpoint, BuildPingPath(endpoint, tag));
        var started = Stopwatch.GetTimestamp();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await DrainStreamAsync(response, probeCts.Token).ConfigureAwait(false);
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private async Task<PhaseResult> MeasureDownloadPhaseAsync(
        EndpointPool pool,
        Action<double, double?, double> onSample,
        CancellationToken ct)
    {
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phaseCts.CancelAfter(_phaseDuration);
        var phaseToken = phaseCts.Token;

        long totalBytes = 0;
        var loadedPings = new List<double>();
        var pingLock = new object();
        var samples = new List<(double ElapsedSeconds, long Bytes)>(160);
        var started = Stopwatch.GetTimestamp();
        double peakMbps = 0;

        var workers = Enumerable.Range(0, _parallelStreams)
            .Select(workerId => RunDownloadWorkerAsync(pool, workerId, phaseToken, read => Interlocked.Add(ref totalBytes, read)))
            .ToArray();
        var pingTask = RunLoadedPingLoopAsync(pool, "dl", loadedPings, pingLock, phaseToken);

        await SampleLoopAsync(
            started,
            () => Interlocked.Read(ref totalBytes),
            () => GetMedianLocked(loadedPings, pingLock),
            samples,
            (liveMbps, loadedPing, elapsed) =>
            {
                if (liveMbps > peakMbps) peakMbps = liveMbps;
                onSample(liveMbps, loadedPing, elapsed);
            },
            phaseToken).ConfigureAwait(false);

        phaseCts.Cancel();
        await AwaitQuietlyAsync(workers.Append(pingTask)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var finalElapsed = Math.Max(0.05, Stopwatch.GetElapsedTime(started).TotalSeconds);
        var finalBytes = Interlocked.Read(ref totalBytes);
        samples.Add((finalElapsed, finalBytes));
        if (finalBytes <= 0) return new PhaseResult(false, 0, GetMedianLocked(loadedPings, pingLock));

        var endLive = ComputeLiveMbps(samples);
        if (endLive > peakMbps) peakMbps = endLive;
        var finalMbps = peakMbps > 0 ? peakMbps : ComputeSustainedMbps(samples, _phaseDuration.TotalSeconds);
        return new PhaseResult(true, finalMbps, GetMedianLocked(loadedPings, pingLock));
    }

    private async Task RunDownloadWorkerAsync(EndpointPool pool, int workerId, CancellationToken ct, Action<long> onBytes)
    {
        var buffer = new byte[DownloadReadBufferBytes];
        var sequence = 0;
        var consecutiveFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            var endpoint = pool.Current;
            try
            {
                using var request = CreateRequest(HttpMethod.Get, endpoint, BuildDownloadPath(endpoint, workerId, sequence++));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    consecutiveFailures++;
                    if (IsRateLimitedOrBlocked(response.StatusCode) || consecutiveFailures >= 2)
                    {
                        if (pool.TryAdvanceFrom(endpoint))
                        {
                            consecutiveFailures = 0;
                            continue;
                        }
                    }
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    continue;
                }

                consecutiveFailures = 0;
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stallCts.CancelAfter(TimeSpan.FromSeconds(4));
                    var read = await stream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    onBytes(read);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch
            {
                consecutiveFailures++;
                if (consecutiveFailures >= 2 && pool.TryAdvanceFrom(endpoint))
                {
                    consecutiveFailures = 0;
                    continue;
                }
                try { await Task.Delay(120, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<PhaseResult> MeasureUploadPhaseAsync(
        EndpointPool pool,
        Action<double, double?, double> onSample,
        CancellationToken ct)
    {
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phaseCts.CancelAfter(_phaseDuration);
        var phaseToken = phaseCts.Token;

        long totalBytes = 0;
        var loadedPings = new List<double>();
        var pingLock = new object();
        var samples = new List<(double ElapsedSeconds, long Bytes)>(160);
        var started = Stopwatch.GetTimestamp();
        var payload = UploadPayloadBuffer.Value;
        double peakMbps = 0;

        var workers = Enumerable.Range(0, _parallelStreams)
            .Select(workerId => RunUploadWorkerAsync(pool, workerId, payload, phaseToken, written => Interlocked.Add(ref totalBytes, written)))
            .ToArray();
        var pingTask = RunLoadedPingLoopAsync(pool, "ul", loadedPings, pingLock, phaseToken);

        await SampleLoopAsync(
            started,
            () => Interlocked.Read(ref totalBytes),
            () => GetMedianLocked(loadedPings, pingLock),
            samples,
            (liveMbps, loadedPing, elapsed) =>
            {
                if (liveMbps > peakMbps) peakMbps = liveMbps;
                onSample(liveMbps, loadedPing, elapsed);
            },
            phaseToken).ConfigureAwait(false);

        phaseCts.Cancel();
        await AwaitQuietlyAsync(workers.Append(pingTask)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var finalElapsed = Math.Max(0.05, Stopwatch.GetElapsedTime(started).TotalSeconds);
        var finalBytes = Interlocked.Read(ref totalBytes);
        samples.Add((finalElapsed, finalBytes));
        if (finalBytes <= 0) return new PhaseResult(false, 0, GetMedianLocked(loadedPings, pingLock));

        var endLive = ComputeLiveMbps(samples);
        if (endLive > peakMbps) peakMbps = endLive;
        var finalMbps = peakMbps > 0 ? peakMbps : ComputeSustainedMbps(samples, _phaseDuration.TotalSeconds);
        return new PhaseResult(true, finalMbps, GetMedianLocked(loadedPings, pingLock));
    }

    private async Task RunUploadWorkerAsync(EndpointPool pool, int workerId, byte[] payload, CancellationToken ct, Action<long> onBytes)
    {
        var chunkBytes = InitialUploadChunkBytes;
        var sequence = 0;
        var consecutiveFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            var endpoint = pool.Current;
            try
            {
                var requestStart = Stopwatch.GetTimestamp();
                using var content = new MeteredUploadContent(payload, chunkBytes, onBytes);
                using var request = CreateRequest(HttpMethod.Post, endpoint, BuildUploadPath(endpoint, workerId, sequence++, requestStart));
                request.Content = content;
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    consecutiveFailures++;
                    if (IsRateLimitedOrBlocked(response.StatusCode) || consecutiveFailures >= 2)
                    {
                        if (pool.TryAdvanceFrom(endpoint))
                        {
                            consecutiveFailures = 0;
                            continue;
                        }
                    }
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    continue;
                }

                consecutiveFailures = 0;
                await DrainStreamAsync(response, ct).ConfigureAwait(false);
                var elapsedMs = Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
                if (elapsedMs < 400 && chunkBytes < MaxUploadChunkBytes)
                    chunkBytes = Math.Min(MaxUploadChunkBytes, chunkBytes * 2);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch
            {
                consecutiveFailures++;
                if (consecutiveFailures >= 2 && pool.TryAdvanceFrom(endpoint))
                {
                    consecutiveFailures = 0;
                    continue;
                }
                try { await Task.Delay(120, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunLoadedPingLoopAsync(EndpointPool pool, string tag, List<double> target, object gate, CancellationToken ct)
    {
        var index = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var rtt = await ProbePingOnceAsync(pool.Current, $"{tag}-{index++}", ct).ConfigureAwait(false);
                if (rtt.HasValue)
                {
                    lock (gate) target.Add(rtt.Value);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("InternetSpeedTestService", "InternetSpeedTestService suppressed exception", diagnosticError); }

            try { await Task.Delay(550, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static async Task SampleLoopAsync(
        long startedTimestamp,
        Func<long> readBytes,
        Func<double?> readLoadedPing,
        List<(double ElapsedSeconds, long Bytes)> samples,
        Action<double, double?, double> onSample,
        CancellationToken phaseToken)
    {
        while (!phaseToken.IsCancellationRequested)
        {
            try { await Task.Delay(100, phaseToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var elapsed = Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds;
            var bytes = readBytes();
            samples.Add((elapsed, bytes));
            var liveMbps = ComputeLiveMbps(samples);
            onSample(liveMbps, readLoadedPing(), elapsed);
        }
    }

    internal static double ComputeLiveMbps(IReadOnlyList<(double ElapsedSeconds, long Bytes)> samples)
    {
        if (samples.Count == 0) return 0;
        var latest = samples[^1];
        if (latest.ElapsedSeconds <= 0.01 || latest.Bytes <= 0) return 0;

        // Sliding ~1.5s window once past initial ramp-up so the speedometer tracks real throughput smoothly
        const double windowSeconds = 1.5;
        if (latest.ElapsedSeconds > 0.5)
        {
            var cutoff = latest.ElapsedSeconds - windowSeconds;
            var anchor = samples[0];
            for (var i = samples.Count - 2; i >= 0; i--)
            {
                anchor = samples[i];
                if (anchor.ElapsedSeconds <= cutoff) break;
            }
            var dt = latest.ElapsedSeconds - anchor.ElapsedSeconds;
            var db = latest.Bytes - anchor.Bytes;
            if (dt >= 0.2 && db >= 0)
                return BytesPerSecondToMbps(db / dt);
        }

        return BytesPerSecondToMbps(latest.Bytes / latest.ElapsedSeconds);
    }

    internal static double ComputeSustainedMbps(IReadOnlyList<(double ElapsedSeconds, long Bytes)> samples, double phaseDurationSeconds)
    {
        if (samples.Count == 0) return 0;
        var latest = samples[^1];
        if (latest.ElapsedSeconds <= 0.01 || latest.Bytes <= 0) return 0;

        var warmupSeconds = Math.Min(1.5, phaseDurationSeconds * 0.15);
        if (latest.ElapsedSeconds > warmupSeconds + 0.5)
        {
            var anchor = samples.FirstOrDefault(s => s.ElapsedSeconds >= warmupSeconds);
            var dt = latest.ElapsedSeconds - anchor.ElapsedSeconds;
            var db = latest.Bytes - anchor.Bytes;
            if (anchor.ElapsedSeconds > 0 && dt >= 0.4 && db > 0)
                return BytesPerSecondToMbps(db / dt);
        }

        return BytesPerSecondToMbps(latest.Bytes / latest.ElapsedSeconds);
    }

    private static string BuildPingPath(SpeedTestEndpoint endpoint, string tag) =>
        endpoint.Kind == EndpointKind.Ookla
            ? $"hello?t={tag}&nocache={Stopwatch.GetTimestamp()}"
            : $"__down?bytes=0&t={tag}&n={Stopwatch.GetTimestamp()}";

    private static string BuildDownloadPath(SpeedTestEndpoint endpoint, int workerId, int sequence) =>
        endpoint.Kind == EndpointKind.Ookla
            ? $"download?size={DownloadChunkBytes}&w={workerId}&s={sequence}&nocache={Stopwatch.GetTimestamp()}"
            : $"__down?bytes={DownloadChunkBytes}&w={workerId}&s={sequence}&t={Stopwatch.GetTimestamp()}";

    private static string BuildUploadPath(SpeedTestEndpoint endpoint, int workerId, int sequence, long timestamp) =>
        endpoint.Kind == EndpointKind.Ookla
            ? $"upload?w={workerId}&s={sequence}&nocache={timestamp}"
            : $"__up?w={workerId}&s={sequence}&t={timestamp}";

    private static bool IsRateLimitedOrBlocked(HttpStatusCode code) =>
        code is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable;

    private static async Task DrainStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var sink = new byte[256];
        while (await stream.ReadAsync(sink, ct).ConfigureAwait(false) > 0) { }
    }

    private static double BytesPerSecondToMbps(double bytesPerSecond) => bytesPerSecond * 8.0 / 1_000_000.0;

    private static double? GetMedianLocked(List<double> values, object gate)
    {
        lock (gate) return ComputeMedian(values);
    }

    private static double? ComputeMedian(List<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, SpeedTestEndpoint endpoint, string relativePath)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint.BaseUri, relativePath));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        if (_ownsClient)
        {
            // Separate HTTP/1.1 connections saturate gigabit+ links more reliably than a single HTTP/2 TCP flow.
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        return request;
    }

    private static async Task AwaitQuietlyAsync(IEnumerable<Task> tasks)
    {
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("InternetSpeedTestService", "InternetSpeedTestService suppressed exception", diagnosticError); }
    }

    private static byte[] CreateUploadBuffer()
    {
        var buffer = new byte[MaxUploadChunkBytes];
        new Random(42).NextBytes(buffer);
        return buffer;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsClient) _http.Dispose();
    }

    private enum EndpointKind
    {
        Ookla,
        Cloudflare
    }

    private sealed record SpeedTestEndpoint(Uri BaseUri, EndpointKind Kind);

    private sealed class EndpointPool(IReadOnlyList<SpeedTestEndpoint> endpoints)
    {
        private readonly IReadOnlyList<SpeedTestEndpoint> _endpoints = endpoints;
        private int _index;

        public SpeedTestEndpoint Current => _endpoints[Math.Min(Volatile.Read(ref _index), _endpoints.Count - 1)];

        public bool TryAdvanceFrom(SpeedTestEndpoint failed)
        {
            while (true)
            {
                var currentIdx = Volatile.Read(ref _index);
                if (currentIdx >= _endpoints.Count - 1) return false;
                if (!ReferenceEquals(_endpoints[currentIdx], failed)) return true;
                if (Interlocked.CompareExchange(ref _index, currentIdx + 1, currentIdx) == currentIdx)
                    return true;
            }
        }
    }

    private readonly record struct PhaseResult(bool Succeeded, double FinalMbps, double? LoadedPingMs);

    private sealed class MeteredUploadContent : HttpContent
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private readonly Action<long> _onBytesWritten;

        public MeteredUploadContent(byte[] buffer, int length, Action<long> onBytesWritten)
        {
            _buffer = buffer;
            _length = Math.Clamp(length, 1, buffer.Length);
            _onBytesWritten = onBytesWritten;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            Headers.ContentLength = _length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < _length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(UploadSliceBytes, _length - offset);
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stallCts.CancelAfter(TimeSpan.FromSeconds(4));
                await stream.WriteAsync(_buffer.AsMemory(offset, count), stallCts.Token).ConfigureAwait(false);
                offset += count;
                _onBytesWritten(count);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
