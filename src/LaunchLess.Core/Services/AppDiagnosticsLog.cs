using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Bounded in-memory diagnostic ring buffer with automatic secret redaction.
/// Captures operational warnings, failures, and guarded UI handler exceptions so users
/// can export a shareable diagnostic report without exposing tokens, cookies, API keys, or usernames.
/// </summary>
public static partial class AppDiagnosticsLog
{
    public const int MaxEntries = 400;

    public sealed record Entry(
        DateTimeOffset TimestampUtc,
        string Level,
        string Category,
        string Message,
        string? ExceptionType = null);

    private static readonly object Gate = new();
    private static readonly Queue<Entry> Entries = new(MaxEntries);
    public static Func<IReadOnlyList<string>>? PluginSummaryProvider { get; set; }

    public static void Info(string category, string message) => Record("INFO", category, message);

    public static void Warning(string category, string message, Exception? error = null) =>
        Record("WARN", category, message, error);

    public static void Error(string category, string message, Exception? error = null) =>
        Record("ERROR", category, message, error);

    public static void Record(string level, string category, string message, Exception? error = null)
    {
        var sanitizedCategory = string.IsNullOrWhiteSpace(category) ? "General" : category.Trim();
        var detail = error is null
            ? message
            : string.IsNullOrWhiteSpace(message)
                ? $"{error.GetType().Name}: {error.Message}"
                : $"{message} ({error.GetType().Name}: {error.Message})";
        var entry = new Entry(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant(),
            sanitizedCategory,
            Sanitize(detail),
            error?.GetType().Name);

        lock (Gate)
        {
            while (Entries.Count >= MaxEntries) Entries.Dequeue();
            Entries.Enqueue(entry);
        }
    }

    public static IReadOnlyList<Entry> Snapshot()
    {
        lock (Gate) return [.. Entries];
    }

    public static void Clear()
    {
        lock (Gate) Entries.Clear();
    }

    /// <summary>
    /// Executes a UI-triggered asynchronous operation safely so unhandled exceptions in <c>async void</c>
    /// event handlers are logged (sanitized) instead of terminating the WPF process.
    /// </summary>
    public static async Task RunSafelyAsync(
        Func<Task> action,
        string category,
        Action<string>? onUserError = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected cancellation during shutdown or tab switch.
        }
        catch (Exception error)
        {
            Error(category, "Unhandled UI operation error", error);
            if (onUserError is not null)
            {
                try { onUserError(LocalizationService.Translate(error.Message)); }
                catch { }
            }
        }
    }

    public static string ExportReport(string appVersion, string? appDataRoot = null)
    {
        var entries = Snapshot();
        var sb = new StringBuilder(4096);
        sb.AppendLine("LaunchLess Diagnostic Report (sanitized — no credentials, tokens, or cookies)");
        sb.AppendLine($"GeneratedUtc: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine($"AppVersion: {Sanitize(appVersion)}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Culture: {CultureInfo.CurrentCulture.Name} / UI: {LocalizationService.CurrentCode}");
        if (!string.IsNullOrWhiteSpace(appDataRoot))
            sb.AppendLine($"DataRoot: {Sanitize(appDataRoot)}");
        var pluginLines = PluginSummaryProvider?.Invoke();
        if (pluginLines is { Count: > 0 })
        {
            sb.AppendLine($"Plugins ({pluginLines.Count}):");
            foreach (var line in pluginLines) sb.AppendLine("  - " + Sanitize(line));
        }
        var launchReturnLines = GameLaunchReturnDiagnostics.ExportSummaryLines();
        if (launchReturnLines.Count > 0)
        {
            sb.AppendLine($"LaunchReturn ({launchReturnLines.Count}):");
            foreach (var line in launchReturnLines) sb.AppendLine("  - " + Sanitize(line));
        }
        sb.AppendLine($"CapturedEntries: {entries.Count}/{MaxEntries}");
        sb.AppendLine(new string('-', 72));
        if (entries.Count == 0)
        {
            sb.AppendLine("(No diagnostic events recorded during this session.)");
        }
        else
        {
            foreach (var entry in entries)
            {
                sb.Append(entry.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                sb.Append(" [").Append(entry.Level).Append("] [").Append(entry.Category).Append("] ");
                sb.AppendLine(entry.Message);
            }
        }
        return sb.ToString();
    }

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = text;
        result = AuthHeaderRegex().Replace(result, "$1 [REDACTED]");
        result = UbisoftTicketRegex().Replace(result, "$1=[REDACTED]");
        result = JsonSecretFieldRegex().Replace(result, "$1\"[REDACTED]\"");
        result = KeyValueSecretRegex().Replace(result, "$1=[REDACTED]");
        result = WindowsUserPathRegex().Replace(result, "$1<user>");
        result = UnixUserPathRegex().Replace(result, "$1<user>");
        return result;
    }

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(?i)\b((?:rm_v1|ubi_v1)\s+t)\s*=\s*[^\s,;""']+", RegexOptions.CultureInvariant)]
    private static partial Regex UbisoftTicketRegex();

    [GeneratedRegex(@"(?i)(""(?:access_?token|refresh_?token|rememberMeTicket|ticket|token|api_?key|apikey|secret|password|cookie|set-cookie|session_?id|sid|remid|authorization)""\s*:\s*)""[^""]*""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretFieldRegex();

    [GeneratedRegex(@"(?i)\b(access_?token|refresh_?token|rememberMeTicket|ticket|token|api_?key|apikey|secret|password|cookie|set-cookie|session_?id|sessionid|sid|remid)\s*[:=]\s*[^\s&;,\]""']+", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)([A-Za-z]:\\Users\\)[^\\/\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(?i)(/(?:Users|home)/)[^/\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixUserPathRegex();
}
