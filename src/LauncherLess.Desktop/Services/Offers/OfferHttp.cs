using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

internal static class OfferHttp
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public static HttpClient CreateClient(string userAgent)
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public static async Task<(HttpStatusCode Status, byte[] Body)> GetBytesAsync(
        HttpClient http, Uri uri, string? apiKey, CancellationToken cancellationToken)
        => await SendBytesAsync(http, HttpMethod.Get, uri, null, apiKey, cancellationToken).ConfigureAwait(false);

    public static async Task<(HttpStatusCode Status, byte[] Body)> PostJsonBytesAsync(
        HttpClient http, Uri uri, string json, string? apiKey, CancellationToken cancellationToken)
        => await SendBytesAsync(http, HttpMethod.Post, uri, json, apiKey, cancellationToken).ConfigureAwait(false);

    private static async Task<(HttpStatusCode Status, byte[] Body)> SendBytesAsync(
        HttpClient http, HttpMethod method, Uri uri, string? json, string? apiKey, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.TryAddWithoutValidation("ITAD-API-Key", apiKey);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 2) throw new OfferApiException(OfferApiFailure.Service, "El proveedor de ofertas tardó demasiado en responder.", error);
                await Task.Delay(RetryDelay(attempt, null), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException error)
            {
                if (attempt == 2) throw new OfferApiException(OfferApiFailure.Service, "No se pudo conectar con el proveedor de ofertas.", error);
                await Task.Delay(RetryDelay(attempt, null), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
                {
                    var delay = RetryDelay(attempt, response.Headers.RetryAfter);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests && delay > TimeSpan.FromSeconds(30))
                        throw new OfferApiException(OfferApiFailure.RateLimited, "El proveedor ha limitado las consultas. Se reintentará en la próxima actualización.");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
                    throw Classify(response.StatusCode);

                var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
                return (response.StatusCode, body);
            }
        }

        throw new OfferApiException(OfferApiFailure.Service, "El proveedor de ofertas no respondió tras varios intentos.");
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

    private static TimeSpan RetryDelay(int attempt, System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            return until < TimeSpan.Zero ? TimeSpan.Zero : until;
        }
        return TimeSpan.FromSeconds(attempt == 0 ? 1 : 3) + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 251));
    }

    private static OfferApiException Classify(HttpStatusCode status)
    {
        if (status == HttpStatusCode.Unauthorized)
            return new OfferApiException(OfferApiFailure.Authentication, "La clave de IsThereAnyDeal no es válida. Revisa su configuración.");
        if (status == HttpStatusCode.Forbidden)
            return new OfferApiException(OfferApiFailure.Permission, "El proveedor no permite esta consulta con la clave configurada.");
        if (status == HttpStatusCode.TooManyRequests)
            return new OfferApiException(OfferApiFailure.RateLimited, "El proveedor ha limitado las consultas. Se reintentará en la próxima actualización.");
        if ((int)status >= 500)
            return new OfferApiException(OfferApiFailure.Service, "El servicio de ofertas no está disponible ahora mismo.");
        return new OfferApiException(OfferApiFailure.Protocol, $"El proveedor de ofertas respondió con HTTP {(int)status}.");
    }
}
