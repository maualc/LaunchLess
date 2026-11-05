using LauncherLess.Desktop.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>Imports only EA games with an uninstall registration and an executable inside its install root.</summary>
public sealed class EaInstalledGameScanner
{
    private static readonly Regex ExecutablePath = new(@"^(?<path>.*?\.exe)(?:\s*,\s*-?\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IReadOnlyList<InstalledGameImport> Scan(IEnumerable<string>? otherStoreInstallations = null)
    {
        var knownOtherStoreInstallations = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        return InstalledStoreScanner.GetInstalledUninstallEntries()
        .Select(entry => Parse(entry, knownOtherStoreInstallations))
        .Where(game => game is not null)
        .Select(game => game!)
        .DistinctBy(game => game.ExternalId, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    }

    internal static InstalledGameImport? Parse(InstalledStoreScanner.InstalledApplicationEntry entry) => Parse(entry, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    internal static InstalledGameImport? Parse(InstalledStoreScanner.InstalledApplicationEntry entry, IReadOnlySet<string> otherStoreInstallations)
    {
        if (!IsElectronicArtsPublisher(entry.Publisher) || IsEaClientEntry(entry.DisplayName)
            || string.IsNullOrWhiteSpace(entry.InstallLocation) || string.IsNullOrWhiteSpace(entry.DisplayIcon))
            return null;

        try
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.InstallLocation.Trim().Trim('"')));
            if (!Directory.Exists(root) || InstalledStoreScanner.HasOtherStoreInstallation(root, otherStoreInstallations)) return null;

            var executable = ParseDisplayIcon(entry.DisplayIcon, root);
            if (executable is null || !IsWithinDirectory(root, executable) || !File.Exists(executable)
                || executable.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(segment => segment.Equals("__Installer", StringComparison.OrdinalIgnoreCase)))
                return null;

            var stableKey = string.IsNullOrWhiteSpace(entry.Key) ? StablePathId(root) : entry.Key.Trim();
            if (stableKey.Length > 160) stableKey = StablePathId(stableKey);
            var title = entry.DisplayName.Trim();
            if (title.Length == 0) return null;
            return new InstalledGameImport("EA", "ea:" + stableKey, title, executable, "", root);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ParseDisplayIcon(string displayIcon, string root)
    {
        var value = displayIcon.Trim();
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            if (end <= 1) return null;
            value = value[1..end];
        }
        else
        {
            var match = ExecutablePath.Match(value);
            if (!match.Success) return null;
            value = match.Groups["path"].Value.Trim();
        }

        value = Environment.ExpandEnvironmentVariables(value);
        if (!Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Path.IsPathRooted(value)) value = Path.Combine(root, value);
        try { return Path.GetFullPath(value); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool IsElectronicArtsPublisher(string publisher) =>
        publisher.Equals("EA", StringComparison.OrdinalIgnoreCase)
        || publisher.StartsWith("Electronic Arts", StringComparison.OrdinalIgnoreCase);

    private static bool IsEaClientEntry(string displayName) =>
        displayName.Equals("EA app", StringComparison.OrdinalIgnoreCase)
        || displayName.Equals("EA Desktop", StringComparison.OrdinalIgnoreCase)
        || displayName.Equals("Origin", StringComparison.OrdinalIgnoreCase);

    private static string StablePathId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())))[..24];

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
