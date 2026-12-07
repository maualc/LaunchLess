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
