using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Downloads;

internal static class GogAuthorization
{
    public const string ClientId = "46899977096215655";
    private const string PublicClientSecret = "9d85c43b1482497dbbce61f6e4aa173a433796eeae2ca8c5f6129f2dc4de46d9";
    private static readonly Uri RedirectUri = new("https://embed.gog.com/on_login_success?origin=client");

    public static Uri LoginUri => new("https://auth.gog.com/auth?client_id=" + ClientId
        + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri.AbsoluteUri)
        + "&response_type=code&layout=client2");

    public static bool TryGetCode(Uri callback, out string code)
    {
        code = "";
        if (!callback.IsAbsoluteUri || callback.Scheme != Uri.UriSchemeHttps
            || callback.UserInfo.Length != 0 || (!callback.IsDefaultPort && callback.Port != 443)
            || !callback.Host.Equals("embed.gog.com", StringComparison.OrdinalIgnoreCase)
            || callback.AbsolutePath != "/on_login_success") return false;
        foreach (var item in callback.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('=', 2);
            if (pair.Length == 2 && Uri.UnescapeDataString(pair[0]).Equals("code", StringComparison.OrdinalIgnoreCase))
            {
                code = Uri.UnescapeDataString(pair[1]);
                return code.Length is > 8 and < 2048 && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
            }
        }
        return false;
    }

    public static async Task<string> SaveCodeAsync(string code, string authConfigPath, CancellationToken ct, string? expectedAccountId = null)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 2048) throw new InvalidOperationException("GOG no devolvió un código de autorización válido.");
        var uri = new Uri("https://auth.gog.com/token?client_id=" + ClientId
            + "&client_secret=" + PublicClientSecret
            + "&grant_type=authorization_code&redirect_uri=" + Uri.EscapeDataString(RedirectUri.AbsoluteUri)
            + "&code=" + Uri.EscapeDataString(code));
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("gogdl/1.3.0 (Heroic Games Launcher)");
        using var response = await client.GetAsync(uri, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("GOG no pudo completar la autorización. Cierra esta ventana y vuelve a conectar la cuenta.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var token = document.RootElement;
        if (!token.TryGetProperty("access_token", out var access) || access.ValueKind != JsonValueKind.String
            || !token.TryGetProperty("refresh_token", out var refresh) || refresh.ValueKind != JsonValueKind.String
            || !token.TryGetProperty("expires_in", out var expires) || !expires.TryGetInt64(out var lifetime) || lifetime <= 0)
            throw new InvalidOperationException("GOG devolvió una sesión incompleta. Vuelve a conectar la cuenta.");
        var accountId = ReadAccountId(token);
        if (!string.IsNullOrWhiteSpace(expectedAccountId)
            && !string.Equals(accountId, expectedAccountId, StringComparison.Ordinal))
            throw new InvalidOperationException("La autorización GOG pertenece a otra cuenta que la biblioteca conectada. Se conservaron las credenciales anteriores.");
        var config = new Dictionary<string, object?>
        {
            [ClientId] = new
            {
                user_id = accountId,
                access_token = access.GetString(), refresh_token = refresh.GetString(), expires_in = lifetime,
                token_type = token.TryGetProperty("token_type", out var type) ? type.GetString() : "bearer",
                scope = token.TryGetProperty("scope", out var scope) ? scope.GetString() : "",
                loginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            }
        };
        await File.WriteAllBytesAsync(authConfigPath, JsonSerializer.SerializeToUtf8Bytes(config), ct);
        LaunchLess.Core.Platform.FileSystemPaths.EnsurePrivateFile(authConfigPath);
        return accountId;
    }

    public static string? ReadAccountId(string authConfigPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(authConfigPath));
            if (!document.RootElement.TryGetProperty(ClientId, out var credentials) || credentials.ValueKind != JsonValueKind.Object) return null;
            return ReadAccountId(credentials);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static async Task<(string AccountId, string AccessToken, DateTimeOffset ExpiresAtUtc)?> ReadOrRefreshAccessTokenAsync(
        string authConfigPath,
        HttpClient http,
        CancellationToken ct)
    {
        if (!File.Exists(authConfigPath)) return null;
        string? accountId;
        string? accessToken;
        string? refreshToken;
        long expiresIn = 0;
        long loginTime = 0;
        string tokenType = "bearer";
        string scope = "";
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(authConfigPath, ct).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty(ClientId, out var credentials) || credentials.ValueKind != JsonValueKind.Object)
                return null;
            accountId = ReadAccountId(credentials);
            accessToken = credentials.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null;
            refreshToken = credentials.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
            if (credentials.TryGetProperty("expires_in", out var exp)) exp.TryGetInt64(out expiresIn);
            if (credentials.TryGetProperty("loginTime", out var lt)) lt.TryGetInt64(out loginTime);
            if (credentials.TryGetProperty("token_type", out var tt) && tt.ValueKind == JsonValueKind.String) tokenType = tt.GetString() ?? "bearer";
            if (credentials.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String) scope = sc.GetString() ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(accountId)) return null;
        var expiresAt = loginTime > 0 && expiresIn > 0
            ? DateTimeOffset.FromUnixTimeSeconds(loginTime + expiresIn)
            : DateTimeOffset.MinValue;
        if (!string.IsNullOrWhiteSpace(accessToken) && expiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
            return (accountId, accessToken, expiresAt);

        if (string.IsNullOrWhiteSpace(refreshToken))
            return !string.IsNullOrWhiteSpace(accessToken) ? (accountId, accessToken, DateTimeOffset.UtcNow.AddMinutes(5)) : null;

        var uri = new Uri("https://auth.gog.com/token?client_id=" + ClientId
            + "&client_secret=" + PublicClientSecret
            + "&grant_type=refresh_token&refresh_token=" + Uri.EscapeDataString(refreshToken));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("gogdl/1.3.0 (Heroic Games Launcher)");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var refreshedDoc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = refreshedDoc.RootElement;
        if (!root.TryGetProperty("access_token", out var newAccess) || newAccess.ValueKind != JsonValueKind.String)
            return null;
        var nextAccess = newAccess.GetString();
        if (string.IsNullOrWhiteSpace(nextAccess)) return null;
        var nextRefresh = root.TryGetProperty("refresh_token", out var newRefresh) && newRefresh.ValueKind == JsonValueKind.String
            ? newRefresh.GetString() ?? refreshToken
            : refreshToken;
        var nextLifetime = root.TryGetProperty("expires_in", out var newExp) && newExp.TryGetInt64(out var secs) && secs > 0 ? secs : 3600L;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var updated = new Dictionary<string, object?>
        {
            [ClientId] = new
            {
                user_id = accountId,
                access_token = nextAccess,
                refresh_token = nextRefresh,
                expires_in = nextLifetime,
                token_type = root.TryGetProperty("token_type", out var nt) && nt.ValueKind == JsonValueKind.String ? nt.GetString() : tokenType,
                scope = root.TryGetProperty("scope", out var ns) && ns.ValueKind == JsonValueKind.String ? ns.GetString() : scope,
                loginTime = nowUnix
            }
        };
        await File.WriteAllBytesAsync(authConfigPath, JsonSerializer.SerializeToUtf8Bytes(updated), ct).ConfigureAwait(false);
        LaunchLess.Core.Platform.FileSystemPaths.EnsurePrivateFile(authConfigPath);
        return (accountId, nextAccess, DateTimeOffset.FromUnixTimeSeconds(nowUnix + nextLifetime));
    }

    private static string ReadAccountId(JsonElement token)
    {
        if (!token.TryGetProperty("user_id", out var value))
            throw new InvalidOperationException("GOG no devolvió una identidad de cuenta verificable. Vuelve a autorizar la cuenta.");
        var id = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetInt64(out var number) && number > 0 => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(id) || id.Length > 32 || id.Any(character => !char.IsAsciiDigit(character)) || id.All(character => character == '0'))
            throw new InvalidOperationException("GOG no devolvió una identidad de cuenta verificable. Vuelve a autorizar la cuenta.");
        return id;
    }
}
