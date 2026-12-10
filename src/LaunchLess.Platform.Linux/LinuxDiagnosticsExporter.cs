using System.Runtime.Versioning;
using System.Text;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public static class LinuxDiagnosticsExporter
{
    private static readonly string[] InspectedTools = ["umu-run", "gamemoderun", "mangohud", "gamescope", "flatpak", "pactl", "wpctl", "ffmpeg"];

    public static string BuildReport(
        string appVersion,
        XdgPlatformPaths paths,
        LinuxSteamInstallation? steam = null,
        LinuxGameCompatibility? compatibility = null,
        int libraryGameCount = 0,
        Func<string, string?>? getEnvironment = null,
        string osReleasePath = "/etc/os-release",
        string devDirectory = "/dev")
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var sb = new StringBuilder(AppDiagnosticsLog.ExportReport(appVersion, paths.DataDirectory));
        sb.AppendLine();
        sb.AppendLine("Linux Environment (sanitized):");
        sb.AppendLine($"  Distribution: {AppDiagnosticsLog.Sanitize(ReadDistributionName(osReleasePath))}");
        sb.AppendLine($"  PackageChannel: {DetectPackageChannel(paths, getEnvironment)}");
        sb.AppendLine($"  DisplaySession: {DetectDisplaySession(getEnvironment)}");
        sb.AppendLine($"  LibraryGames: {libraryGameCount}");

        var searchDirs = (getEnvironment("PATH") ?? "/usr/local/bin:/usr/bin:/bin")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .ToArray();
        var availableTools = InspectedTools.Where(tool => FindTool(searchDirs, tool)).ToArray();
        sb.AppendLine($"  GamingTools: {(availableTools.Length == 0 ? "none detected on PATH" : string.Join(", ", availableTools))}");

        if (steam is not null)
        {
            var clients = steam.FindClients();
            sb.AppendLine($"  SteamClients: {(clients.Count == 0 ? "none" : string.Join(", ", clients.Select(client => client.Distribution)))}");
        }
        if (compatibility is not null)
            sb.AppendLine($"  ProtonInstallations: {compatibility.FindProtonInstallations().Count}");

        sb.AppendLine($"  ControllerHidrawAccess: {CheckHidrawAccess(devDirectory)}");
        var localSecretKey = Path.Combine(paths.StateDirectory, "secrets", "master-key");
        sb.AppendLine($"  SecretStorage: {(File.Exists(localSecretKey) ? "Local 0600 AES fallback present (migrate to Secret Service when keyring is unlocked)" : "Secret Service (org.freedesktop.secrets)")}");
        return sb.ToString();
    }

    internal static string ReadDistributionName(string osReleasePath = "/etc/os-release")
    {
        try
        {
            if (!File.Exists(osReleasePath)) return "Linux (unknown /etc/os-release)";
            foreach (var line in File.ReadLines(osReleasePath))
            {
                if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                    return line[12..].Trim().Trim('"');
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return "Linux";
    }

    private static string DetectPackageChannel(XdgPlatformPaths paths, Func<string, string?> getEnvironment)
    {
        var isPortable = File.Exists(Path.Combine(paths.PackageDirectory, "portable.marker"));
        if (!string.IsNullOrWhiteSpace(getEnvironment("FLATPAK_ID")) || File.Exists("/.flatpak-info")) return "Flatpak";
        if (!string.IsNullOrWhiteSpace(getEnvironment("APPIMAGE"))) return isPortable ? "AppImage (Portable)" : "AppImage";
        return isPortable ? "Portable" : "Native";
    }

    private static string DetectDisplaySession(Func<string, string?> getEnvironment)
    {
        var flags = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(getEnvironment("GAMESCOPE_WAYLAND_DISPLAY"))) flags.Add("Gamescope");
        if (!string.IsNullOrWhiteSpace(getEnvironment("WAYLAND_DISPLAY"))) flags.Add("Wayland");
        if (!string.IsNullOrWhiteSpace(getEnvironment("DISPLAY"))) flags.Add("X11");
        return flags.Count == 0 ? "Headless" : string.Join(" + ", flags);
    }

    private static bool FindTool(string[] searchDirs, string name) =>
        searchDirs.Any(dir =>
        {
            var candidate = Path.Combine(dir, name);
            return File.Exists(candidate);
        });

    private static string CheckHidrawAccess(string devDirectory)
    {
        try
        {
            if (!Directory.Exists(devDirectory)) return "unavailable";
            var hidrawDevices = Directory.EnumerateFiles(devDirectory, "hidraw*").Take(16).ToArray();
            if (hidrawDevices.Length == 0) return "no hidraw devices";
            var readable = 0;
            foreach (var device in hidrawDevices)
            {
                try
                {
                    using var stream = File.Open(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    readable++;
                }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
            }
            return readable > 0
                ? $"accessible ({readable}/{hidrawDevices.Length} readable)"
                : $"restricted (0/{hidrawDevices.Length} readable — install steam-devices or game-devices-udev for DualSense/Switch Pro)";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "unavailable";
        }
    }
}
