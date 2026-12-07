using LaunchLess.Desktop.Models;
using Microsoft.Win32;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services;

public sealed record ExternalClientInfo(string Store, string DisplayName, string Scheme, Uri DownloadUrl);

// Single source of truth for checking whether an external store client (Steam, Epic Games Launcher, GOG Galaxy, etc.)
// is actually installed on this PC. A leftover registry key without a real executable on disk is treated as not installed.
public static class ExternalClientAvailability
{
    private static readonly HashSet<string> DisallowedInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "rundll32"
    };

    private static readonly Dictionary<string, ExternalClientInfo> Clients = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Steam"] = new("Steam", "Steam", "steam", new Uri("https://store.steampowered.com/about/")),
        ["Epic"] = new("Epic", "Epic Games Launcher", "com.epicgames.launcher", new Uri("https://store.epicgames.com/download")),
        ["Epic Games"] = new("Epic", "Epic Games Launcher", "com.epicgames.launcher", new Uri("https://store.epicgames.com/download")),
        ["Epic Games Launcher"] = new("Epic", "Epic Games Launcher", "com.epicgames.launcher", new Uri("https://store.epicgames.com/download")),
        ["GOG"] = new("GOG", "GOG Galaxy", "goggalaxy", new Uri("https://www.gog.com/galaxy")),
        ["GOG Galaxy"] = new("GOG", "GOG Galaxy", "goggalaxy", new Uri("https://www.gog.com/galaxy")),
        ["EA"] = new("EA", "EA app", "origin2", new Uri("https://www.ea.com/ea-app")),
        ["EA app"] = new("EA", "EA app", "origin2", new Uri("https://www.ea.com/ea-app")),
        ["Ubisoft"] = new("Ubisoft", "Ubisoft Connect", "uplay", new Uri("https://ubisoftconnect.com/")),
        ["Ubisoft Connect"] = new("Ubisoft", "Ubisoft Connect", "uplay", new Uri("https://ubisoftconnect.com/")),
        ["BattleNet"] = new("BattleNet", "Battle.net", "battlenet", new Uri("https://download.battle.net/")),
        ["Battle.net"] = new("BattleNet", "Battle.net", "battlenet", new Uri("https://download.battle.net/")),
        ["Rockstar"] = new("Rockstar", "Rockstar Games Launcher", "", new Uri("https://www.rockstargames.com/launcher")),
        ["Rockstar Games"] = new("Rockstar", "Rockstar Games Launcher", "", new Uri("https://www.rockstargames.com/launcher")),
        ["Xbox"] = new("Xbox", "Xbox", "xbox", new Uri("https://www.xbox.com/apps/xbox-app-for-pc")),
        ["Xbox app"] = new("Xbox", "Xbox", "xbox", new Uri("https://www.xbox.com/apps/xbox-app-for-pc")),
        ["Itch"] = new("Itch", "itch.io", "itch", new Uri("https://itch.io/app")),
        ["itch.io"] = new("Itch", "itch.io", "itch", new Uri("https://itch.io/app"))
    };

    public static ExternalClientInfo? TryGetClientInfo(string? store)
    {
        if (string.IsNullOrWhiteSpace(store)) return null;
        return Clients.TryGetValue(store.Trim(), out var info) ? info : null;
    }

    public static bool IsProtocolClientInstalled(string scheme) =>
        !string.IsNullOrWhiteSpace(FindProtocolExecutable(scheme));

    public static string? FindProtocolExecutable(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme)) return null;
        var clean = scheme.Trim().TrimEnd(':');
        if (clean.Length == 0 || clean.IndexOfAny(['\\', '/', ' ']) >= 0) return null;
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(clean + @"\shell\open\command");
            var command = key?.GetValue(null) as string;
            return TryResolveProtocolExecutable(command, File.Exists, out var executable) ? executable : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return null;
        }
    }

    public static bool TryResolveProtocolExecutable(string? command, Func<string, bool> fileExists, out string? executablePath)
    {
        executablePath = null;
        if (string.IsNullOrWhiteSpace(command)) return false;
        var expanded = Environment.ExpandEnvironmentVariables(command).TrimStart();
        if (expanded.Length == 0) return false;

        if (expanded[0] == '"')
        {
            var endQuote = expanded.IndexOf('"', 1);
            if (endQuote <= 1) return false;
            var quoted = expanded[1..endQuote];
            if (!IsValidClientExecutable(quoted, fileExists, out var normalized)) return false;
            executablePath = normalized;
            return true;
        }

        // First try the leading whitespace-delimited token (e.g. C:\Steam\steam.exe "%1").
        var spaceIndex = expanded.IndexOfAny([' ', '\t']);
        var firstToken = spaceIndex < 0 ? expanded : expanded[..spaceIndex];
        if (IsValidClientExecutable(firstToken, fileExists, out var direct))
        {
            executablePath = direct;
            return true;
        }

        // Also support unquoted paths containing spaces (e.g. C:\Program Files (x86)\Steam\steam.exe "%1").
        var searchStart = 0;
        while (searchStart < expanded.Length)
        {
            var exeIndex = expanded.IndexOf(".exe", searchStart, StringComparison.OrdinalIgnoreCase);
            if (exeIndex < 0) break;
            var end = exeIndex + 4;
            if (end == expanded.Length || char.IsWhiteSpace(expanded[end]))
            {
                var candidate = expanded[..end].Trim();
                if (IsValidClientExecutable(candidate, fileExists, out var resolved))
                {
                    executablePath = resolved;
                    return true;
                }
            }
            searchStart = end;
        }

        return false;
    }

    public static string? InferMissingClientStore(GameCopy? copy, Exception? error = null)
    {
        if (copy is null) return null;
        if (copy.Store == "Steam")
        {
            if (error is not null && !LooksLikeMissingClientError(error, Clients["Steam"])) return null;
            var snapshot = SteamClientProbe.Read();
            var hasExe = !string.IsNullOrWhiteSpace(snapshot.ExecutablePath) && File.Exists(snapshot.ExecutablePath);
            if (!hasExe && !snapshot.IsRunning && !IsProtocolClientInstalled("steam"))
                return "Steam";
        }
        else if (copy.Store == "Epic" && !copy.IsManagedInstallation)
        {
            if (error is not null && !LooksLikeMissingClientError(error, Clients["Epic"])) return null;
            if (!IsProtocolClientInstalled("com.epicgames.launcher"))
                return "Epic";
        }
        else if (copy.Store == "Rockstar")
        {
            if (error is not null && !LooksLikeMissingClientError(error, Clients["Rockstar"])) return null;
            if (AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher() is null)
                return "Rockstar";
        }
        else if (TryGetClientInfo(copy.Store) is { Scheme.Length: > 0 } info && !copy.IsManagedInstallation)
        {
            if (error is not null && !LooksLikeMissingClientError(error, info)) return null;
            if (!IsProtocolClientInstalled(info.Scheme))
                return info.Store;
        }

        return null;
    }

    private static bool LooksLikeMissingClientError(Exception error, ExternalClientInfo client)
    {
        if (error is System.ComponentModel.Win32Exception or FileNotFoundException) return true;
        var message = error.Message;
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains(client.DisplayName, StringComparison.OrdinalIgnoreCase)
            || message.Contains(client.Store, StringComparison.OrdinalIgnoreCase)
            || message.Contains("cliente", StringComparison.OrdinalIgnoreCase)
            || message.Contains("client", StringComparison.OrdinalIgnoreCase)
            || message.Contains("launcher", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryOpenDownloadPage(string store, out string? errorMessage)
    {
        errorMessage = null;
        var client = TryGetClientInfo(store);
        if (client is null || client.DownloadUrl.Scheme != Uri.UriSchemeHttps)
        {
            errorMessage = LocalizationService.Translate("Cliente oficial no compatible.");
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(client.DownloadUrl.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            errorMessage = LocalizationService.FormatKey("ExternalClientDownloadOpenFailed", client.DisplayName);
            return false;
        }
    }

    private static bool IsValidClientExecutable(string rawPath, Func<string, bool> fileExists, out string? normalized)
    {
        normalized = null;
        var candidate = rawPath.Trim();
        if (candidate.Length == 0 || candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        try
        {
            var full = Path.GetFullPath(candidate.Replace('/', '\\'));
            if (!Path.IsPathFullyQualified(full)) return false;
            if (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase)) return false;
            var name = Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(name) || DisallowedInterpreters.Contains(name)) return false;
            if (!fileExists(full)) return false;
            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
