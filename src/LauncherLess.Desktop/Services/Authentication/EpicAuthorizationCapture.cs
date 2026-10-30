using System.Text.RegularExpressions;
using System.Web;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;

namespace LauncherLess.Desktop.Services.Authentication;

public static partial class EpicAuthorizationCapture
{
    [GeneratedRegex("^[A-Za-z0-9_-]{16,512}$", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationCodePattern();

    [GeneratedRegex("https?://localhost(?::[0-9]+)?/launcher/authorized\\?[^\\s\\\"'<>\\\\]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CallbackUriPattern();

    public static bool IsCallbackUri(Uri uri) => uri.IsAbsoluteUri
        && uri.Scheme is "http" or "https"
        && uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.AbsolutePath.Equals("/launcher/authorized", StringComparison.Ordinal);

    public static bool TryGetCode(Uri uri, out string code)
    {
        code = string.Empty;
        if (!IsCallbackUri(uri)) return false;
        var query = HttpUtility.ParseQueryString(uri.Query);
        var values = query.GetValues("code");
        if (values is not { Length: 1 } || !IsValidCode(values[0])) return false;
        code = values[0];
        return true;
    }

    public static bool TryGetCodeFromRedirectResponse(Uri currentPage, string pageText, out string code)
    {
        code = string.Empty;
        if (!StoreWebViewHost.IsAllowedOfficialPage("Epic", currentPage)
            || !currentPage.Host.Equals("www.epicgames.com", StringComparison.OrdinalIgnoreCase)
            || !currentPage.AbsolutePath.Equals("/id/api/redirect", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(pageText) || pageText.Length > 65_536)
            return false;
        try
        {
            code = EpicApiClient.ParseAuthorizationCode(pageText);
            return true;
        }
        catch (EpicApiException)
        {
            code = string.Empty;
            return false;
        }
    }

    public static bool TryGetCodeFromLoginPage(Uri currentPage, string pageText, out string code)
    {
        code = string.Empty;
        if (!StoreWebViewHost.IsAllowedOfficialPage("Epic", currentPage)
            || !currentPage.Host.Equals("www.epicgames.com", StringComparison.OrdinalIgnoreCase)
            || currentPage.AbsolutePath is not ("/id/login" or "/id/login/")) return false;
        var responseTypes = HttpUtility.ParseQueryString(currentPage.Query).GetValues("responseType");
        if (responseTypes is not { Length: 1 } || !string.Equals(responseTypes[0], "code", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(pageText) || pageText.Length > 65_536) return false;

        var normalized = pageText.Replace("\\/", "/", StringComparison.Ordinal).Replace("\\?", "?", StringComparison.Ordinal);
        foreach (Match match in CallbackUriPattern().Matches(normalized))
        {
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var callback) && TryGetCode(callback, out code))
                return true;
        }
        return false;
    }

    public static bool IsValidCode(string? value) =>
        !string.IsNullOrWhiteSpace(value) && AuthorizationCodePattern().IsMatch(value);
}
