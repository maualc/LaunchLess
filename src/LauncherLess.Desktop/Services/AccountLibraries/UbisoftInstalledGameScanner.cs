using LauncherLess.Desktop.Models;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>Imports local Ubisoft Connect installations without treating them as proof of account ownership.</summary>
public sealed class UbisoftInstalledGameScanner
{
    private static readonly Regex ProductKey = new(@"^Uplay Install (?<id>\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UninstallCommand = new(
        @"(?:\""(?<path>[^\""\r\n]*\\upc\.exe)\""|(?<path>[^\s\""\\]*\\upc\.exe))\s+uplay://uninstall/(?<id>\d+)(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IconExecutable = new(@"^(?<path>.*?\.exe)(?:\s*,\s*-?\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Installer", "_CommonRedist", "Support", "BattlEye", "EasyAntiCheat", "Redist", "Redistributables", "uplay_download"
    };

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
        var product = ProductKey.Match(entry.Key);
        if (!product.Success || !entry.Publisher.StartsWith("Ubisoft", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(entry.DisplayName) || IsClientEntry(entry.DisplayName)
            || string.IsNullOrWhiteSpace(entry.InstallLocation))
            return null;

        var uninstall = UninstallCommand.Match(entry.UninstallString ?? "");
        var productId = product.Groups["id"].Value;
        if (!uninstall.Success || !string.Equals(uninstall.Groups["id"].Value, productId, StringComparison.Ordinal))
            return null;

        try
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.InstallLocation.Trim().Trim('"')));
            if (!Directory.Exists(root) || InstalledStoreScanner.HasOtherStoreInstallation(root, otherStoreInstallations)) return null;

            var clientPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(uninstall.Groups["path"].Value));
            if (!File.Exists(clientPath)) return null;

            var executable = ResolveExecutable(entry.DisplayIcon, entry.DisplayName.Trim(), root);
            if (executable is null || !IsWithinDirectory(root, executable) || !File.Exists(executable)
                || IsExcludedExecutable(executable, root))
                return null;

            return new InstalledGameImport("Ubisoft", "uplay:" + productId, entry.DisplayName.Trim(), executable, "", root);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public static string? FindClient()
    {
        var registered = InstalledStoreScanner.GetInstalledUninstallEntries()
            .Where(entry => IsClientEntry(entry.DisplayName) && !string.IsNullOrWhiteSpace(entry.InstallLocation))
            .Select(entry => Environment.ExpandEnvironmentVariables(entry.InstallLocation.Trim().Trim('"')));
        var defaults = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        }.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(root => Path.Combine(root, "Ubisoft", "Ubisoft Game Launcher"));

        return registered.Concat(defaults)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(root => new[]
            {
                Path.Combine(root, "UbisoftConnect.exe"),
                Path.Combine(root, "UbisoftGameLauncher.exe")
            })
            .FirstOrDefault(File.Exists);
    }

    private static string? ResolveExecutable(string displayIcon, string title, string root)
    {
        var icon = ParseIconExecutable(displayIcon, root);
        if (icon is not null)
            return IsWithinDirectory(root, icon) && File.Exists(icon) ? icon : null;

        var titleKey = Normalize(title).Replace("tomclancys", "", StringComparison.Ordinal);
        if (titleKey.Length < 4) return null;

        var candidates = EnumerateExecutables(root)
            .Where(path => !IsExcludedExecutable(path, root))
            .Select(path => (Path: path, Score: ScoreExecutable(path, titleKey)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ToArray();
        return candidates.Length > 0 && (candidates.Length == 1 || candidates[0].Score > candidates[1].Score)
            ? candidates[0].Path
            : null;
    }

    private static string? ParseIconExecutable(string displayIcon, string root)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        var value = displayIcon.Trim();
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            if (end <= 1) return null;
            value = value[1..end];
        }
        else
        {
            var match = IconExecutable.Match(value);
            if (!match.Success) return null;
            value = match.Groups["path"].Value.Trim();
        }

        if (!Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        value = Environment.ExpandEnvironmentVariables(value);
        return Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
    }

    private static IEnumerable<string> EnumerateExecutables(string root)
    {
        var pending = new Stack<(string Directory, int Depth)>();
        pending.Push((root, 0));
        var visitedFiles = 0;
        while (pending.Count > 0 && visitedFiles < 4096)
        {
            var (directory, depth) = pending.Pop();
            string[] executables;
            try { executables = Directory.GetFiles(directory, "*.exe", SearchOption.TopDirectoryOnly); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var executable in executables)
            {
                if (++visitedFiles >= 4096) yield break;
                yield return Path.GetFullPath(executable);
            }

            if (depth >= 5) continue;
            string[] directories;
            try { directories = Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var child in directories)
            {
                if (ExcludedDirectoryNames.Contains(Path.GetFileName(child))) continue;
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        pending.Push((child, depth + 1));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static int ScoreExecutable(string path, string titleKey)
    {
        var fileKey = Normalize(Path.GetFileNameWithoutExtension(path));
        if (fileKey.Length >= 4 && (fileKey == titleKey || titleKey.StartsWith(fileKey, StringComparison.Ordinal))) return 6;

        string productName;
        string description;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            productName = version.ProductName ?? "";
            description = version.FileDescription ?? "";
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
        var metadata = Normalize(productName);
        if (metadata.Length < 4) metadata = Normalize(description);
        metadata = metadata.Replace("tomclancy", "", StringComparison.Ordinal);
        if (metadata.Length < 4) return 0;
        if (metadata == titleKey || titleKey == metadata) return 6;
        return titleKey.Contains(metadata, StringComparison.Ordinal) || metadata.Contains(titleKey, StringComparison.Ordinal) ? 3 : 0;
    }

    private static bool IsExcludedExecutable(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileNameWithoutExtension(path);
        return segments.Take(segments.Length - 1).Any(ExcludedDirectoryNames.Contains)
            || new[] { "helper", "crash", "setup", "uninstall", "updater", "launcher", "battleye", "easyanticheat", "install", "redist", "bootstrap" }
                .Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static bool IsClientEntry(string name) => name.Equals("Ubisoft Connect", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Ubisoft Game Launcher", StringComparison.OrdinalIgnoreCase);

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
