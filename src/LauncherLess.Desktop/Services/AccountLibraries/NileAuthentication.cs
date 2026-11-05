using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace LauncherLess.Desktop.Services.AccountLibraries;

// Protocol reference: Nile v1.2.0, nile/api/authorization.py.
// An attempt is deliberately not a record: generated ToString() must not expose PKCE material.
public sealed class NileAuthenticationAttempt
{
    internal string Verifier { get; }
    internal string ClientId { get; }
    internal string Serial { get; }
    public Uri LoginUri { get; }

    internal NileAuthenticationAttempt(string verifier, string clientId, string serial, Uri loginUri)
        => (Verifier, ClientId, Serial, LoginUri) = (verifier, clientId, serial, loginUri);
}

public sealed class NileRegistration
{
    public string AccountId { get; }
    public string DisplayName { get; }
    internal JsonObject Profile { get; }
    internal NileRegistration(string accountId, string displayName, JsonObject profile)
        => (AccountId, DisplayName, Profile) = (accountId, displayName, profile);
}

public sealed class NileAuthentication(HttpClient http)
{
    private const string DeviceType = "A2UMVHOX7UP4V7";

    public static NileAuthenticationAttempt CreateAttempt()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var serial = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var clientId = Convert.ToHexString(Encoding.ASCII.GetBytes(serial + "#" + DeviceType)).ToLowerInvariant();
        var query = HttpUtility.ParseQueryString("");
        query["openid.ns"] = "http://specs.openid.net/auth/2.0";
        query["openid.claimed_id"] = "http://specs.openid.net/auth/2.0/identifier_select";
        query["openid.identity"] = "http://specs.openid.net/auth/2.0/identifier_select";
        query["openid.mode"] = "checkid_setup";
        query["openid.oa2.scope"] = "device_auth_access";
        query["openid.ns.oa2"] = "http://www.amazon.com/ap/ext/oauth/2";
        query["openid.oa2.response_type"] = "code";
        query["openid.oa2.code_challenge_method"] = "S256";
        query["openid.oa2.client_id"] = "device:" + clientId;
        query["language"] = "en_US";
        query["marketPlaceId"] = "ATVPDKIKX0DER";
        query["openid.return_to"] = "https://www.amazon.com";
        query["openid.pape.max_auth_age"] = "0";
        query["openid.assoc_handle"] = "amzn_sonic_games_launcher";
        query["pageId"] = "amzn_sonic_games_launcher";
        query["openid.oa2.code_challenge"] = challenge;
        return new(verifier, clientId, serial, new Uri("https://amazon.com/ap/signin?" + query));
    }

    public static bool TryReadAuthorizationCode(Uri uri, out string code)
    {
        code = "";
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || !uri.Host.Equals("www.amazon.com", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath != "/" || uri.Fragment.Length != 0) return false;
        var values = HttpUtility.ParseQueryString(uri.Query).GetValues("openid.oa2.authorization_code");
        if (values is not { Length: 1 } || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 4096
            || values[0]!.Any(char.IsControl)) return false;
        code = values[0]!;
        return true;
    }

    public async Task<NileRegistration> RegisterAsync(NileAuthenticationAttempt attempt, string code, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (string.IsNullOrWhiteSpace(code) || code.Length > 4096 || code.Any(char.IsControl))
            throw new InvalidOperationException("Amazon no devolvió una autorización válida.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.amazon.com/auth/register");
        request.Headers.UserAgent.ParseAdd("AGSLauncher/1.0.0");
        request.Content = JsonContent.Create(new
        {
            auth_data = new { authorization_code = code, client_domain = "DeviceLegacy", client_id = attempt.ClientId,
                code_algorithm = "SHA-256", code_verifier = attempt.Verifier, use_global_authentication = false },
            registration_data = new { app_name = "AGSLauncher for Windows", app_version = "1.0.0", device_model = "Windows",
                device_name = (string?)null, device_serial = attempt.Serial, device_type = DeviceType, domain = "Device", os_version = "10.0.19044.0" },
            requested_extensions = new[] { "customer_info", "device_info" },
            requested_token_type = new[] { "bearer", "mac_dms" }, user_context_map = new { }
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Amazon no aceptó la autorización. Vuelve a iniciar sesión.");
        if (response.Content.Headers.ContentLength > 1024 * 1024) throw new InvalidOperationException("La respuesta de Amazon es demasiado grande.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int length;
        while ((length = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + length > 1024 * 1024) throw new InvalidOperationException("La respuesta de Amazon es demasiado grande.");
            buffer.Write(chunk, 0, length);
        }
        try
        {
            var root = JsonNode.Parse(buffer.ToArray()) as JsonObject;
            var profile = root?["response"]?["success"] as JsonObject;
            var account = profile?["extensions"]?["customer_info"]?["user_id"]?.GetValue<string>();
            var name = profile?["extensions"]?["customer_info"]?["given_name"]?.GetValue<string>();
            var access = profile?["tokens"]?["bearer"]?["access_token"]?.GetValue<string>();
            var refresh = profile?["tokens"]?["bearer"]?["refresh_token"]?.GetValue<string>();
            var serial = profile?["extensions"]?["device_info"]?["device_serial_number"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(access)
                || string.IsNullOrWhiteSpace(refresh) || !string.Equals(serial, attempt.Serial, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Amazon devolvió una sesión incompleta o de otro dispositivo.");
            profile!["NILE"] = new JsonObject { ["token_obtain_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            return new(account, name, profile);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("Amazon devolvió una sesión que no se pudo verificar.");
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
