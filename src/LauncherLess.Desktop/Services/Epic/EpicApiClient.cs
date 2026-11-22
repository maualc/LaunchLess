using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Epic;

public sealed class EpicApiOptions
{
    // Public launcher compatibility profile, not a user credential. Protocol reference:
    // PlayniteExtensions 886468f, EpicAccountClient.cs (independent implementation).
    public string ClientAuthorization { get; init; } = "MzRhMDJjZjhmNDQxNGUyOWIxNTkyMTg3NmRhMzZmOWE6ZGFhZmJjY2M3Mzc3NDUwMzlkZmZlNTNkOTRmYzc2Y2Y=";
    // Public Epic Games Store desktop profile (`egs-desktop-windows`), which retains presence:_:{accountId} READ.
    public string PresenceClientId { get; init; } = "c85f4c6238b04d3399bc0080e83b83fc";
    public string PresenceClientAuthorization { get; init; } = "Yzg1ZjRjNjIzOGIwNGQzMzk5YmMwMDgwZTgzYjgzZmM6MTM3MTc1N2QtMjNlZS00Njc2LTkwY2MtZjY5NDhlOThiN2Vk";
    public Uri AccountService { get; init; } = new("https://account-public-service-prod03.ol.epicgames.com/");
    public Uri LibraryService { get; init; } = new("https://library-service.live.use1a.on.epicgames.com/");
    public Uri CatalogService { get; init; } = new("https://catalog-public-service-prod06.ol.epicgames.com/");
    public int MaxGetAttempts { get; init; } = 3;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxResponseBytes { get; init; } = 16 * 1024 * 1024;
}

public sealed partial class EpicApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly EpicApiOptions _options;
    public EpicApiClient(HttpClient? http = null, EpicApiOptions? options = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}) { Timeout = TimeSpan.FromSeconds(35) };
        _options = options ?? new EpicApiOptions();
    }

    public static string ParseAuthorizationCode(string input)
    {
        var code = input.Trim();
        if (code.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(code);
                code = Text(json.RootElement, "authorizationCode");
                if (code.Length == 0) throw new EpicApiException(EpicFailure.Authentication, "Epic devolvió authorizationCode: null. Completa primero el inicio de sesión en ese navegador, incluida su verificación, y después pulsa «Obtener código».");
            }
            catch (JsonException) { code = ""; }
        }
        code = code.Trim('"');
        if (!Regex.IsMatch(code, "^[A-Za-z0-9_-]{16,512}$", RegexOptions.CultureInvariant))
            throw new EpicApiException(EpicFailure.Authentication, "Pega el código de autorización o la respuesta JSON mostrada por Epic. Si ha caducado, solicita uno nuevo.");
        return code;
    }

    public Task<EpicSession> ExchangeCodeAsync(string input, CancellationToken cancellationToken = default) =>
        RequestSessionAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = ParseAuthorizationCode(input), ["token_type"] = "eg1" }, cancellationToken);

    public Task<EpicSession> RenewSessionAsync(string refreshToken, CancellationToken cancellationToken = default) =>
        RequestSessionAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["token_type"] = "eg1" }, cancellationToken);

    private async Task<EpicSession> RequestSessionAsync(Dictionary<string, string> form, CancellationToken ct, string? clientAuthorization = null, bool requireRefreshToken = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.AccountService, "account/api/oauth/token"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", clientAuthorization ?? _options.ClientAuthorization);
        request.Content = new FormUrlEncodedContent(form);
        using var json = await SendJsonAsync(request, ct);
        var root = json.RootElement;
        var id = Text(root, "account_id");
        var access = Text(root, "access_token");
        var refresh = Text(root, "refresh_token");
        if (id.Length == 0 || access.Length == 0 || (requireRefreshToken && refresh.Length == 0))
            throw new EpicApiException(EpicFailure.Protocol, "Epic no devolvió una sesión completa. Vuelve a conectar la cuenta.");
        var expires = ReadDate(root, "expires_at");
        if (expires is null && root.TryGetProperty("expires_in", out var seconds) && seconds.ValueKind == JsonValueKind.Number && seconds.TryGetInt64(out var lifetime) && lifetime is > 0 and < 31536000)
            expires = DateTimeOffset.UtcNow.AddSeconds(lifetime);
        if (expires is null || expires <= DateTimeOffset.UtcNow)
            throw new EpicApiException(EpicFailure.Authentication, "La sesión de Epic recibida ya ha caducado. Solicita un código nuevo.");
        return new EpicSession { AccountId = id, DisplayName = Text(root, "displayName"), AccessToken = access, RefreshToken = refresh, ExpiresAtUtc = expires.Value, RefreshExpiresAtUtc = ReadDate(root, "refresh_expires_at") };
    }

    public async Task ValidateAccountAsync(EpicSession session, CancellationToken ct = default)
    {
        using var request = Authorized(new Uri(_options.AccountService, "account/api/public/account/" + Uri.EscapeDataString(session.AccountId)), session);
        using var json = await SendJsonAsync(request, ct);
        if (!string.Equals(Text(json.RootElement, "id"), session.AccountId, StringComparison.Ordinal))
            throw new EpicApiException(EpicFailure.Authentication, "Epic devolvió una identidad distinta de la sesión. Vuelve a conectar la cuenta.");
    }

    public async Task<IReadOnlyList<EpicLibraryItem>> GetLibraryAsync(EpicSession session, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var items = new Dictionary<string, EpicLibraryItem>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 1; page <= 1000; page++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(LocalizationService.Format("Leyendo biblioteca de Epic · página {0}… (0%)", page));
            var path = "library/api/public/items?includeMetadata=true&platform=Windows" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var request = Authorized(new Uri(_options.LibraryService, path), session);
            using var json = await SendJsonAsync(request, ct);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("responseMetadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object)
                throw new EpicApiException(EpicFailure.Protocol, "La respuesta de biblioteca de Epic está incompleta. Se conserva la biblioteca anterior.");
            foreach (var value in records.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object) throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió un elemento de biblioteca incompatible.");
                var item = new EpicLibraryItem(Text(value, "namespace"), Text(value, "catalogItemId"), Text(value, "appName"), Text(value, "sandboxType"), Text(value, "title"));
                items.TryAdd(item.Identity, item);
            }
            if (metadata.TryGetProperty("nextCursor", out var next) && next.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió un cursor incompatible. La biblioteca anterior se conserva.");
            cursor = Text(metadata, "nextCursor");
            if (cursor.Length == 0) return items.Values.ToArray();
            if (!cursors.Add(cursor)) throw new EpicApiException(EpicFailure.Protocol, "Epic repitió una página. La sincronización se ha detenido sin modificar la propiedad de los juegos.");
        }
        throw new EpicApiException(EpicFailure.Protocol, "Epic superó el límite de páginas previsto. La biblioteca anterior se conserva.");
    }

    private static HttpRequestMessage Authorized(Uri uri, EpicSession session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var attempts = request.Method == HttpMethod.Get ? Math.Clamp(_options.MaxGetAttempts, 1, 5) : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var outgoing = request.Method == HttpMethod.Get ? CloneGet(request) : request;
            outgoing.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("EpicLibrary"));
            try
            {
                using var response = await _http.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var transient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                    if (transient && attempt + 1 < attempts)
                    {
                        var retryAfter = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
                        var delay = retryAfter ?? TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt));
                        if (delay > TimeSpan.FromSeconds(30)) throw HttpError(response.StatusCode);
                        await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, ct);
                        continue;
                    }
                    throw HttpError(response.StatusCode, await ReadErrorContentAsync(response.Content, ct));
                }
                if (response.Content.Headers.ContentLength > _options.MaxResponseBytes) throw new EpicApiException(EpicFailure.Protocol, "La respuesta de Epic supera el tamaño previsto. Se conserva la biblioteca anterior.");
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024]; int count;
                while ((count = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + count > _options.MaxResponseBytes) throw new EpicApiException(EpicFailure.Protocol, "La respuesta de Epic supera el tamaño previsto.");
                    await buffer.WriteAsync(chunk.AsMemory(0, count), ct);
                }
                var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
                if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) { document.Dispose(); throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una respuesta incompatible."); }
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errorCode", out _))
                {
                    var error = Text(document.RootElement, "errorCode"); document.Dispose();
                    if (error.Contains("invalid_client", StringComparison.OrdinalIgnoreCase) || error.Contains("access_denied", StringComparison.OrdinalIgnoreCase)) throw HttpError(HttpStatusCode.Forbidden);
                    if (error.Contains("oauth", StringComparison.OrdinalIgnoreCase) || error.Contains("authentication", StringComparison.OrdinalIgnoreCase)) throw HttpError(HttpStatusCode.Unauthorized);
                    throw HttpError(HttpStatusCode.ServiceUnavailable);
                }
                return document;
            }
            catch (JsonException) { throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una respuesta incompatible. No se ha sustituido la biblioteca anterior."); }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                if(attempt + 1 < attempts) await Task.Delay(_options.RetryBaseDelay * (attempt + 1), ct);
                else throw new EpicApiException(EpicFailure.Service, "No se pudo contactar con Epic. Comprueba la conexión y vuelve a intentarlo.") { IsTransient = true };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt + 1 < attempts) { await Task.Delay(_options.RetryBaseDelay * (attempt + 1), ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new EpicApiException(EpicFailure.Service, "Epic tardó demasiado en responder. Vuelve a intentarlo.") { IsTransient = true }; }
        }
        throw HttpError(HttpStatusCode.ServiceUnavailable);
    }

    private static HttpRequestMessage CloneGet(HttpRequestMessage source)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, source.RequestUri);
        foreach (var header in source.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return request;
    }

    private static async Task<string?> ReadErrorContentAsync(HttpContent content, CancellationToken ct)
    {
        const int maxBytes = 16 * 1024;
        if (content.Headers.ContentLength is > maxBytes) return null;
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (buffer.Length <= maxBytes)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxBytes + 1 - (int)buffer.Length)), ct);
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
            if (buffer.Length > maxBytes) return null;
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or NotSupportedException) { return null; }
    }

    private static EpicApiException HttpError(HttpStatusCode status, string? responseContent = null)
    {
        var authenticationRejected = status == HttpStatusCode.Unauthorized
            || status == HttpStatusCode.BadRequest && LooksLikeAuthenticationError(responseContent);
        var exception = status switch
        {
            _ when authenticationRejected => new EpicApiException(EpicFailure.Authentication, "Epic rechazó el código o la sesión. Solicita un código nuevo y vuelve a conectar."),
            HttpStatusCode.Forbidden => new EpicApiException(EpicFailure.Permission, "Epic no permite acceder a la biblioteca con esta sesión. Vuelve a conectar; si continúa, el conector necesita una actualización."),
            HttpStatusCode.BadRequest => new EpicApiException(EpicFailure.Protocol, "Epic rechazó una solicitud. Se conservan los datos anteriores."),
            HttpStatusCode.TooManyRequests => new EpicApiException(EpicFailure.RateLimited, "Epic está limitando las peticiones. Espera un momento antes de volver a sincronizar."),
            _ => new EpicApiException(EpicFailure.Service, "El servicio de Epic no está disponible. Se conservan los datos anteriores.")
        };
        exception.IsTransient = status is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
        return exception;
    }

    private static bool LooksLikeAuthenticationError(string? responseContent)
    {
        if (string.IsNullOrWhiteSpace(responseContent)) return false;
        var content = responseContent.ToLowerInvariant();
        return content.Contains("invalid_grant", StringComparison.Ordinal)
            || content.Contains("invalid_token", StringComparison.Ordinal)
            || content.Contains("invalid_client", StringComparison.Ordinal)
            || content.Contains("invalid_refresh_token", StringComparison.Ordinal)
            || content.Contains("exchange_code", StringComparison.Ordinal)
            || content.Contains("authorization_code", StringComparison.Ordinal)
            || content.Contains("authorization code", StringComparison.Ordinal)
            || content.Contains("oauth", StringComparison.Ordinal)
            || content.Contains("authentication", StringComparison.Ordinal);
    }

    internal static string Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    internal static DateTimeOffset? ReadDate(JsonElement value, string name) => DateTimeOffset.TryParse(Text(value, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? date : null;
    public void Dispose() { _presenceGate.Dispose(); if (_ownsHttp) _http.Dispose(); }
}
