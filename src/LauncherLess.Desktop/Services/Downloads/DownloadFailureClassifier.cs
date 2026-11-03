using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace LauncherLess.Desktop.Services.Downloads;

public sealed record DownloadFailure(string Code, string UserMessage, string? Diagnostic);

/// <summary>Converts engine and validation errors into stable, user-facing categories.</summary>
public static partial class DownloadFailureClassifier
{
    public static DownloadFailure Classify(string? rawMessage, Exception? exception = null, string? state = null)
    {
        var raw = string.Join("\n", new[] { exception?.Message, rawMessage }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var code = ClassifyCode(raw, exception, state);
        return new(code, UserMessage(code), SanitizeDiagnostic(raw));
    }

    public static string UserMessage(string code) => code switch
    {
        "InsufficientSpace" => "Insufficient disk space",
        "AuthenticationRequired" => "Sign-in required",
        "AccountMismatch" => "Reconnect the account that owns this game",
        "OwnershipUnavailable" => "Could not verify game ownership",
        "NetworkUnavailable" => "Network connection unavailable",
        "ProviderUnavailable" => "The store is temporarily unavailable",
        "RateLimited" => "The store is limiting requests; try again shortly",
        "AccessDenied" => "Cannot write to the selected folder",
        "DestinationUnavailable" => "The destination drive is unavailable",
        "VerificationFailed" => "Downloaded files could not be verified",
        "EngineMissing" => "A download component is missing; reinstall LauncherLess",
        "IdentityChanged" => "This download needs review",
        "SetupPending" => "The game is installed; setup needs attention",
        _ => "The download could not be completed"
    };

    public static string ClassifyCode(string? message, Exception? exception = null, string? state = null)
    {
        var text = string.Join("\n", new[] { exception?.Message, message }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.Equals(state, "NeedsReview", StringComparison.Ordinal)) return "IdentityChanged";
        if (string.Equals(state, "NeedsAccount", StringComparison.Ordinal))
            return text.Contains("different", StringComparison.OrdinalIgnoreCase) || text.Contains("original account", StringComparison.OrdinalIgnoreCase)
                ? "AccountMismatch" : "AuthenticationRequired";
        if (exception is FileNotFoundException or DirectoryNotFoundException) return "EngineMissing";
        if (exception is UnauthorizedAccessException) return "AccessDenied";
        if (exception is CryptographicException) return "AuthenticationRequired";
        if (SpacePattern().IsMatch(text)) return "InsufficientSpace";
        if (RateLimitPattern().IsMatch(text)) return "RateLimited";
        if (UnauthorizedPattern().IsMatch(text)) return "AuthenticationRequired";
        if (VerificationPattern().IsMatch(text)) return "VerificationFailed";
        if (AccessPattern().IsMatch(text)) return "AccessDenied";
        if (DestinationPattern().IsMatch(text)) return "DestinationUnavailable";
        if (NetworkPattern().IsMatch(text)) return "NetworkUnavailable";
        if (ProviderPattern().IsMatch(text)) return "ProviderUnavailable";
        return "Unknown";
    }

    public static string SanitizeDiagnostic(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = AnsiPattern().Replace(text, "");
        text = SecretPattern().Replace(text, "$1=[redacted]");
        text = BearerPattern().Replace(text, "Bearer [redacted]");
        text = JwtPattern().Replace(text, "[redacted token]");
        text = SignedQueryPattern().Replace(text, "$1=[redacted]");
        text = CookiePattern().Replace(text, "$1=[redacted]");
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .TakeLast(8).Select(line => line.Length > 240 ? line[^240..] : line);
        var result = string.Join(" | ", lines);
        return result.Length > 1400 ? result[^1400..] : result;
    }

    [GeneratedRegex("(?i)not enough (available )?(disk )?space|insufficient (disk )?space|no hay espacio (libre )?suficiente|espacio insuficiente")]
    private static partial Regex SpacePattern();
    [GeneratedRegex("(?i)(http[^\\s]*|status|http)[^\\r\\n]{0,20}\\b429\\b|too many requests|rate.?limit")]
    private static partial Regex RateLimitPattern();
    [GeneratedRegex("(?i)no saved credentials|login required|not logged in|unauthori[sz]ed|\\b401\\b|token expired|session expired")]
    private static partial Regex UnauthorizedPattern();
    [GeneratedRegex("(?i)verify|verification|hash mismatch|checksum mismatch|corrupt (download|file)")]
    private static partial Regex VerificationPattern();
    [GeneratedRegex("(?i)access is denied|permission denied|access denied|\\b403\\b|cannot write|no se puede escribir")]
    private static partial Regex AccessPattern();
    [GeneratedRegex("(?i)drive .*unavailable|destination .*unavailable|unit .*not available|unidad .*no está disponible")]
    private static partial Regex DestinationPattern();
    [GeneratedRegex("(?i)connection (timed out|refused|reset)|name resolution|network is unreachable|temporary failure in name resolution|no internet|dns probe")]
    private static partial Regex NetworkPattern();
    [GeneratedRegex("(?i)service unavailable|\\b50[0-4]\\b|internal server error|store is unavailable")]
    private static partial Regex ProviderPattern();
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiPattern();
    [GeneratedRegex("(?i)\\b(access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|authorization[_-]?code|exchange[_-]?code|password)[\\\"']?\\s*[:=]\\s*[\\\"']?[^\\s,\\\"'&}]+")]
    private static partial Regex SecretPattern();
    [GeneratedRegex("(?i)\\bBearer\\s+[A-Za-z0-9._~+/-]+=*")]
    private static partial Regex BearerPattern();
    [GeneratedRegex("\\beyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]{10,}(?:\\.[A-Za-z0-9_-]{5,})?\\b")]
    private static partial Regex JwtPattern();
    [GeneratedRegex("(?i)([?&](?:sig|signature|token|auth|key|code|oauth|expires|x-amz-[^=]+|x-goog-[^=]+)=)[^&\\s]+")]
    private static partial Regex SignedQueryPattern();
    [GeneratedRegex("(?i)(set-cookie:|cookie:)\\s*[^\\r\\n]+")]
    private static partial Regex CookiePattern();
}
