using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Windows.Management.Deployment;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Detects locally installed Xbox / Microsoft Store / PC Game Pass games on Windows without modifying
/// WindowsApps permissions. Combines WinRT PackageManager enumeration (requiring game manifest evidence)
/// with .GamingRoot / XboxGames folder inspection of MicrosoftGame.config files.
/// </summary>
public sealed class XboxInstalledGameScanner
{
    public const string PackagedLaunchScheme = "xbox-app";
    public const string XboxAppAumid = "Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App";
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const long MaximumGamingRootBytes = 64 * 1024;

    private static readonly string[] ExcludedPackagePrefixes =
    [
        "Microsoft.Windows",
        "Microsoft.Xbox",
        "Microsoft.Gaming",
        "Microsoft.Store",
        "Microsoft.DesktopAppInstaller",
        "Microsoft.VCLibs",
        "Microsoft.UI.",
        "Microsoft.NET.",
        "Microsoft.DirectX",
        "Microsoft.Services.",
        "Microsoft.SecHealth",
        "Microsoft.Edge",
        "Microsoft.Office",
        "Microsoft.Bing",
        "Microsoft.Zune",
        "Microsoft.Photos",
        "Microsoft.ScreenSketch",
        "Microsoft.Paint",
        "Microsoft.Notepad",
        "Microsoft.Calculator",
        "Microsoft.Teams",
        "Microsoft.Copilot",
        "Microsoft.OneDrive",
        "Microsoft.YourPhone",
        "Microsoft.People",
        "Microsoft.Todos",
        "Microsoft.Outlook",
        "Microsoft.PowerAutomate",
        "Microsoft.Clipchamp",
        "Microsoft.GetHelp",
        "Microsoft.Getstarted",
        "Microsoft.HEIF",
        "Microsoft.HEVC",
        "Microsoft.VP9",
        "Microsoft.WebMedia",
        "Microsoft.Webp",
        "Microsoft.AV1",
        "Microsoft.RawImage",
        "Microsoft.LanguageExperiencePack",
        "Windows.",
        "MicrosoftWindows.",
        "NVIDIACorp.",
        "AdvancedMicroDevices",
        "IntelCorp",
        "RealtekSemiconductor",
        "DolbyLaboratories",
        "AppUp."
    ];

    internal sealed record MicrosoftGameConfigInfo(
        string? IdentityName,
        string? TitleIdDecimal,
        string? StoreId,
        string? DisplayName,
        string? ExecutableName,
        string? AppId);

    public IReadOnlyList<InstalledGameImport> Scan(IEnumerable<string>? otherStoreInstallations = null)
    {
        var others = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        var games = new Dictionary<string, InstalledGameImport>(StringComparer.OrdinalIgnoreCase);
        var packagesByIdentityName = new Dictionary<string, (string FamilyName, string DisplayName, string InstalledPath)>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in EnumerateUserPackages())
        {
            if (string.IsNullOrWhiteSpace(package.Name) || string.IsNullOrWhiteSpace(package.FamilyName))
                continue;
            packagesByIdentityName.TryAdd(package.Name, (package.FamilyName, package.DisplayName, package.InstalledPath));

            if (string.IsNullOrWhiteSpace(package.InstalledPath)
                || !Directory.Exists(package.InstalledPath)
                || InstalledStoreScanner.HasOtherStoreInstallation(package.InstalledPath, others))
                continue;

            var config = TryReadMicrosoftGameConfig(package.InstalledPath);
            if (config is null) continue;

            var title = ResolveDisplayTitle(config.DisplayName, package.DisplayName, package.Name);
            if (string.IsNullOrWhiteSpace(title)) continue;

            var appId = string.IsNullOrWhiteSpace(config.AppId) ? "App" : config.AppId;
            var aumid = $"{package.FamilyName}!{appId}";
            var externalId = BuildExternalId(config.TitleIdDecimal, config.StoreId, package.FamilyName);
            var import = new InstalledGameImport(
                "Xbox",
                externalId,
                title,
                $"{PackagedLaunchScheme}://{aumid}",
                "",
                package.InstalledPath,
                ProviderNamespace: config.TitleIdDecimal,
                CatalogItemId: config.StoreId ?? package.FamilyName);
            games.TryAdd(import.ExternalId, import);
        }

        // Complement with Win32 / unpacked games stored in .GamingRoot or \XboxGames folders on fixed drives.
        foreach (var root in DiscoverXboxGameRoots())
        {
            foreach (var import in ScanGameRootDirectory(root, packagesByIdentityName, others))
            {
                if (!games.Values.Any(existing =>
                    string.Equals(existing.ExternalId, import.ExternalId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(import.ProviderNamespace)
                        && string.Equals(existing.ProviderNamespace, import.ProviderNamespace, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(import.CatalogItemId)
                        && string.Equals(existing.CatalogItemId, import.CatalogItemId, StringComparison.OrdinalIgnoreCase))))
                {
                    games.TryAdd(import.ExternalId, import);
                }
            }
        }

        return games.Values.ToArray();
    }

    internal sealed record PackageEntry(string Name, string FamilyName, string DisplayName, string InstalledPath);

    private static IReadOnlyList<PackageEntry> EnumerateUserPackages()
    {
        var list = new List<PackageEntry>();
        try
        {
            var manager = new PackageManager();
            foreach (var package in manager.FindPackagesForUser(string.Empty))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage || package.IsBundle || package.IsDevelopmentMode)
                        continue;
                    if (package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System)
                        continue;
                    var name = package.Id?.Name ?? "";
                    var familyName = package.Id?.FamilyName ?? "";
                    if (IsExcludedPackage(name) || IsExcludedPackage(familyName))
                        continue;

                    string installedPath;
                    try { installedPath = package.InstalledPath ?? ""; }
                    catch (Exception) { continue; }

                    string displayName;
                    try { displayName = package.DisplayName ?? ""; }
                    catch (Exception) { displayName = ""; }

                    list.Add(new PackageEntry(name, familyName, displayName, installedPath));
                }
                catch (Exception)
                {
                    // Skip unreadable or partially removed packages without aborting enumeration.
                }
            }
        }
        catch (Exception)
        {
            // PackageManager may be unavailable in restricted contexts; fall back to folder scanning.
        }
        return list;
    }

    internal static bool IsExcludedPackage(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return true;
        var trimmed = packageName.Trim();
        return ExcludedPackagePrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<InstalledGameImport> ScanGameRootDirectory(
        string rootDirectory,
        IReadOnlyDictionary<string, (string FamilyName, string DisplayName, string InstalledPath)>? registeredPackages = null,
        IReadOnlySet<string>? otherStoreInstallations = null)
    {
        var results = new List<InstalledGameImport>();
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return results;

        IEnumerable<string> directories;
        try { directories = Directory.EnumerateDirectories(rootDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return results; }

        foreach (var gameDir in directories)
        {
            try
            {
                var contentDir = Path.Combine(gameDir, "Content");
                var workingDir = Directory.Exists(contentDir) ? contentDir : gameDir;
                if (otherStoreInstallations is not null && InstalledStoreScanner.HasOtherStoreInstallation(workingDir, otherStoreInstallations))
                    continue;

                var config = TryReadMicrosoftGameConfig(workingDir) ?? TryReadMicrosoftGameConfig(gameDir);
                if (config is null) continue;

                string? matchedFamily = null;
                string? matchedDisplayName = null;
                if (!string.IsNullOrWhiteSpace(config.IdentityName)
                    && registeredPackages is not null
                    && registeredPackages.TryGetValue(config.IdentityName, out var registered))
                {
                    matchedFamily = registered.FamilyName;
                    matchedDisplayName = registered.DisplayName;
                }

                var title = ResolveDisplayTitle(config.DisplayName, matchedDisplayName, Path.GetFileName(gameDir));
                if (string.IsNullOrWhiteSpace(title)) continue;

                string? launchTarget = null;
                if (!string.IsNullOrWhiteSpace(matchedFamily))
                {
                    var appId = string.IsNullOrWhiteSpace(config.AppId) ? "App" : config.AppId;
                    launchTarget = $"{PackagedLaunchScheme}://{matchedFamily}!{appId}";
                }
                else if (!string.IsNullOrWhiteSpace(config.ExecutableName))
                {
                    var candidateExe = Path.GetFullPath(Path.Combine(workingDir, config.ExecutableName));
                    if (IsWithinDirectory(workingDir, candidateExe) && File.Exists(candidateExe))
                        launchTarget = candidateExe;
                }

                if (string.IsNullOrWhiteSpace(launchTarget)) continue;

                var fallbackId = matchedFamily ?? config.IdentityName ?? Path.GetFileName(gameDir);
                var externalId = BuildExternalId(config.TitleIdDecimal, config.StoreId, fallbackId);
                results.Add(new InstalledGameImport(
                    "Xbox",
                    externalId,
                    title,
                    launchTarget,
                    "",
                    workingDir,
                    ProviderNamespace: config.TitleIdDecimal,
                    CatalogItemId: config.StoreId ?? matchedFamily));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Ignore inaccessible game directories.
            }
        }

        return results;
    }

    internal static MicrosoftGameConfigInfo? TryReadMicrosoftGameConfig(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var configPath = Path.Combine(directory, "MicrosoftGame.config");
        try
        {
            var info = new FileInfo(configPath);
            if (!info.Exists || info.Length is 0 or > MaximumManifestBytes) return null;
            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ParseMicrosoftGameConfig(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    internal static MicrosoftGameConfigInfo? ParseMicrosoftGameConfig(Stream xmlStream)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024
            };
            using var reader = XmlReader.Create(xmlStream, settings);
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "Game", StringComparison.OrdinalIgnoreCase))
                return null;

            var identity = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Identity", StringComparison.OrdinalIgnoreCase));
            var identityName = identity?.Attribute("Name")?.Value?.Trim();

            var rawTitleId = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("TitleId", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            var titleIdDecimal = NormalizeTitleIdToDecimal(rawTitleId);

            var storeId = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("StoreId", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(storeId) || storeId.Length > 32 || !storeId.All(char.IsAsciiLetterOrDigit))
                storeId = null;

            var visuals = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("ShellVisuals", StringComparison.OrdinalIgnoreCase));
            var displayName = visuals?.Attribute("DefaultDisplayName")?.Value?.Trim();

            var executable = root.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("ExecutableList", StringComparison.OrdinalIgnoreCase))?
                .Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("Executable", StringComparison.OrdinalIgnoreCase));
            var executableName = executable?.Attribute("Name")?.Value?.Trim();
            var appId = executable?.Attribute("Id")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(appId)) appId = "Game";

            if (string.IsNullOrWhiteSpace(identityName) && string.IsNullOrWhiteSpace(executableName)
                && string.IsNullOrWhiteSpace(titleIdDecimal) && string.IsNullOrWhiteSpace(storeId))
                return null;

            return new MicrosoftGameConfigInfo(identityName, titleIdDecimal, storeId, displayName, executableName, appId);
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string? NormalizeTitleIdToDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean[2..];
        // MicrosoftGame.config stores TitleId as an 8-digit hexadecimal number (e.g. 1A2B3C4D or 6B3E2F10).
        if (clean.Length <= 8 && ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexValue) && hexValue > 0)
            return hexValue.ToString(CultureInfo.InvariantCulture);
        if (ulong.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decValue) && decValue > 0)
            return decValue.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    internal static string? ParseGamingRoot(byte[] data, string driveRoot)
    {
        // Windows Xbox app writes a .GamingRoot file: 4-byte magic "RGBX" + 4-byte version + UTF-16LE relative path.
        if (data is null || data.Length < 10 || data.Length > MaximumGamingRootBytes) return null;
        if (data[0] != (byte)'R' || data[1] != (byte)'G' || data[2] != (byte)'B' || data[3] != (byte)'X')
            return null;
        var textBytes = data.AsSpan(8);
        var evenLength = textBytes.Length - (textBytes.Length % 2);
        if (evenLength <= 0) return null;
        var relative = Encoding.Unicode.GetString(textBytes[..evenLength]).Trim('\0', ' ', '\t', '\r', '\n');
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains("..", StringComparison.Ordinal))
            return null;
        try
        {
            var full = Path.GetFullPath(Path.Combine(driveRoot, relative));
            return IsWithinDirectory(driveRoot, full) ? full : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> DiscoverXboxGameRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                    var driveRoot = drive.RootDirectory.FullName;

                    var gamingRootFile = Path.Combine(driveRoot, ".GamingRoot");
                    if (File.Exists(gamingRootFile))
                    {
                        var info = new FileInfo(gamingRootFile);
                        if (info.Length is > 8 and <= MaximumGamingRootBytes)
                        {
                            var bytes = File.ReadAllBytes(gamingRootFile);
                            if (ParseGamingRoot(bytes, driveRoot) is { } parsed && Directory.Exists(parsed))
                                roots.Add(parsed);
                        }
                    }

                    var defaultDir = Path.Combine(driveRoot, "XboxGames");
                    if (Directory.Exists(defaultDir)) roots.Add(defaultDir);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return roots.ToArray();
    }

    internal static string BuildExternalId(string? titleIdDecimal, string? storeId, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(titleIdDecimal))
            return "xbox:" + titleIdDecimal.Trim();
        if (!string.IsNullOrWhiteSpace(storeId))
            return "xbox-store:" + storeId.Trim().ToUpperInvariant();
        return "xbox-pfn:" + fallback.Trim();
    }

    internal static string ResolveDisplayTitle(string? manifestDisplayName, string? packageDisplayName, string? fallback)
    {
        foreach (var candidate in new[] { manifestDisplayName, packageDisplayName, fallback })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var trimmed = candidate.Trim();
            if (trimmed.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) continue;
            return trimmed;
        }
        return "";
    }

    public static bool IsValidAumid(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid) || aumid.Length > 256) return false;
        var bang = aumid.IndexOf('!');
        if (bang <= 0 || bang >= aumid.Length - 1 || aumid.IndexOf('!', bang + 1) >= 0) return false;
        foreach (var ch in aumid)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '!'))
                return false;
        }
        return true;
    }

    public static bool TryExtractAumid(string? launchTarget, out string aumid)
    {
        aumid = "";
        if (string.IsNullOrWhiteSpace(launchTarget)
            || !launchTarget.StartsWith(PackagedLaunchScheme + "://", StringComparison.OrdinalIgnoreCase))
            return false;
        var candidate = launchTarget[(PackagedLaunchScheme.Length + 3)..].Trim().TrimEnd('/');
        if (!IsValidAumid(candidate)) return false;
        aumid = candidate;
        return true;
    }

    public static bool IsXboxAppInstalled()
    {
        try
        {
            var manager = new PackageManager();
            return manager.FindPackagesForUser(string.Empty, "Microsoft.GamingApp_8wekyb3d8bbwe").Any();
        }
        catch (Exception)
        {
            return ExternalClientAvailability.IsProtocolClientInstalled("xbox");
        }
    }

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
