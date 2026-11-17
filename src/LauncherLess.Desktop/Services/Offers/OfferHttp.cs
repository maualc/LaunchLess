using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

internal static class OfferHttp
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);

    public static HttpClient CreateClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public static async Task<(HttpStatusCode Status, byte[] Body)> GetBytesAsync(
        HttpClient http, Uri uri, string? apiKey, CancellationToken cancellationToken,
        TimeProvider? timeProvider = null, Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
        => await SendBytesAsync(http, HttpMethod.Get, uri, null, apiKey, cancellationToken, timeProvider, delayAsync, extraHeaders).ConfigureAwait(false);

    public static async Task<(HttpStatusCode Status, byte[] Body)> PostJsonBytesAsync(
        HttpClient http, Uri uri, string json, string? apiKey, CancellationToken cancellationToken,
        TimeProvider? timeProvider = null, Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
        => await SendBytesAsync(http, HttpMethod.Post, uri, json, apiKey, cancellationToken, timeProvider, delayAsync, extraHeaders).ConfigureAwait(false);

    private static async Task<(HttpStatusCode Status, byte[] Body)> SendBytesAsync(
        HttpClient http, HttpMethod method, Uri uri, string? json, string? apiKey, CancellationToken cancellationToken,
        TimeProvider? timeProvider, Func<TimeSpan, CancellationToken, Task>? delayAsync, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        timeProvider ??= TimeProvider.System;
        delayAsync ??= static (duration, token) => Task.Delay(duration, token);
        using var totalDeadline = new CancellationTokenSource(TotalTimeout, timeProvider);
        using var totalTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, totalDeadline.Token);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            totalTimeout.Token.ThrowIfCancellationRequested();
            TimeSpan? retryDelay = null;
            var retryFailure = OfferApiFailure.Service;
            var currentUri = uri;
            var currentMethod = method;
            var currentJson = json;

            using var attemptDeadline = new CancellationTokenSource(RequestTimeout, timeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(totalTimeout.Token, attemptDeadline.Token);
            var shouldRetryAttempt = false;

            for (var redirectCount = 0; redirectCount <= 5; redirectCount++)
            {
                using var request = new HttpRequestMessage(currentMethod, currentUri);
                if (currentJson is not null) request.Content = new StringContent(currentJson, Encoding.UTF8, "application/json");
                var sameSecureOrigin = currentUri.Scheme == Uri.UriSchemeHttps
                    && string.Equals(currentUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase)
                    && currentUri.Port == uri.Port;
                if (sameSecureOrigin)
                {
                    if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.TryAddWithoutValidation("ITAD-API-Key", apiKey);
                    if (extraHeaders is not null) foreach (var (name, value) in extraHeaders) request.Headers.TryAddWithoutValidation(name, value);
                }

                HttpResponseMessage response;
                try
                {
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
                {
                    if (totalTimeout.IsCancellationRequested)
                        throw new OfferApiException(OfferApiFailure.Service, "La consulta de ofertas superó el límite total de 60 segundos.", error);
                    if (attempt == 2) throw new OfferApiException(OfferApiFailure.Service, "El proveedor de ofertas tardó demasiado en responder.", error);
                    retryDelay = RetryDelay(attempt, null, timeProvider.GetUtcNow());
                    shouldRetryAttempt = true;
                    break;
                }
                catch (HttpRequestException error)
                {
                    if (attempt == 2) throw new OfferApiException(OfferApiFailure.Service, "No se pudo conectar con el proveedor de ofertas.", error);
                    retryDelay = RetryDelay(attempt, null, timeProvider.GetUtcNow());
                    shouldRetryAttempt = true;
                    break;
                }

                using (response)
                {
                    if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        if (redirectCount == 5 || response.Headers.Location is not { } location
                            || !Uri.TryCreate(currentUri, location, out var nextUri)
                            || nextUri.Scheme != Uri.UriSchemeHttps)
                            throw new OfferApiException(OfferApiFailure.Protocol, "El proveedor devolvió una redirección no válida o insegura.");
                        if (response.StatusCode == HttpStatusCode.SeeOther
                            || (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect && currentMethod == HttpMethod.Post))
                        {
                            currentMethod = HttpMethod.Get;
                            currentJson = null;
                        }
                        currentUri = nextUri;
                        continue;
                    }

                    if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
                    {
                        var delay = RetryDelay(attempt, response.Headers.RetryAfter, timeProvider.GetUtcNow());
                        if (delay > MaximumRetryDelay)
                            throw new OfferApiException(response.StatusCode == HttpStatusCode.TooManyRequests ? OfferApiFailure.RateLimited : OfferApiFailure.Service,
                                "El proveedor solicita esperar más de 30 segundos. Se volverá a consultar en la próxima actualización.");
                        retryDelay = delay;
                        retryFailure = response.StatusCode == HttpStatusCode.TooManyRequests ? OfferApiFailure.RateLimited : OfferApiFailure.Service;
                        shouldRetryAttempt = true;
                        break;
                    }
                    if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
                        throw Classify(response.StatusCode);

                    try
                    {
                        var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
                        return (response.StatusCode, body);
                    }
                    catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (totalTimeout.IsCancellationRequested)
                            throw new OfferApiException(OfferApiFailure.Service, "La consulta de ofertas superó el límite total de 60 segundos.", error);
                        throw new OfferApiException(OfferApiFailure.Service, "La respuesta del proveedor tardó demasiado en descargarse.", error);
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException)
                    {
                        throw new OfferApiException(OfferApiFailure.Service, "No se pudo descargar la respuesta del proveedor de ofertas.", error);
                    }
                }
            }

            // Dispose the response before waiting, so pooled connections are not held during backoff.
            if (!shouldRetryAttempt || attempt == 2)
                throw new OfferApiException(retryFailure, "El proveedor de ofertas no respondió tras varios intentos.");
            await DelayBeforeRetryAsync(retryDelay ?? TimeSpan.Zero, totalTimeout.Token, cancellationToken, delayAsync).ConfigureAwait(false);
        }

        throw new OfferApiException(OfferApiFailure.Service, "El proveedor de ofertas no respondió tras varios intentos.");
    }

    private static async Task DelayBeforeRetryAsync(TimeSpan delay, CancellationToken totalToken, CancellationToken callerToken,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        if (delay > MaximumRetryDelay) throw new OfferApiException(OfferApiFailure.Service, "El proveedor solicita un periodo de espera mayor al permitido.");
        if (delay >= TotalTimeout) throw new OfferApiException(OfferApiFailure.Service, "La consulta de ofertas agotó su presupuesto total.");
        try { await delayAsync(delay, totalToken).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!callerToken.IsCancellationRequested)
        {
            throw new OfferApiException(OfferApiFailure.Service, "La consulta de ofertas superó el límite total de 60 segundos.", error);
        }
    }

    public static Uri WithQuery(string baseUrl, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var query = string.Join("&", parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new Uri($"{baseUrl}?{query}", UriKind.Absolute);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
            throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta del proveedor supera el límite permitido.");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes)
                throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta del proveedor supera el límite permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    private static TimeSpan RetryDelay(int attempt, System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
    {
        if (retryAfter?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter?.Date is { } date)
        {
            var until = date - now;
            return until < TimeSpan.Zero ? TimeSpan.Zero : until;
        }
        return TimeSpan.FromSeconds(attempt == 0 ? 1 : 3) + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 251));
    }

    private static OfferApiException Classify(HttpStatusCode status)
    {
        if (status == HttpStatusCode.Unauthorized)
            return new OfferApiException(OfferApiFailure.Authentication, "La clave de IsThereAnyDeal no es válida. Revisa su configuración.");
        if (status == HttpStatusCode.Forbidden)
            return new OfferApiException(OfferApiFailure.Permission, "El proveedor no permite esta consulta en este momento.");
        if (status == HttpStatusCode.TooManyRequests)
            return new OfferApiException(OfferApiFailure.RateLimited, "El proveedor ha limitado las consultas. Se reintentará en la próxima actualización.");
        if ((int)status >= 500)
            return new OfferApiException(OfferApiFailure.Service, "El servicio de ofertas no está disponible ahora mismo.");
        return new OfferApiException(OfferApiFailure.Protocol, $"El proveedor de ofertas respondió con HTTP {(int)status}.");
    }
}
