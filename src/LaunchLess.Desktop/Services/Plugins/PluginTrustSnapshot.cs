using LaunchLess.Desktop.Models.Plugins;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record PluginPermissionDiff(
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Retained,
    IReadOnlyList<string> Removed,
    bool HasPreviousGrant)
{
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0;
}

public sealed record PluginTrustSnapshot(
    string PackageHashSha256,
    long TotalPackageBytes,
    int FileCount,
    string TrustTierKey,
    string TrustExplanationKey,
    PluginPermissionDiff PermissionDiff);

public static class PluginTrustInspector
{
    private const int MaxHashedFiles = 500;
    private const long MaxHashedBytes = 64L * 1024 * 1024;

    public static PluginTrustSnapshot Inspect(InstalledPluginRecord plugin)
    {
        var (hash, totalBytes, fileCount) = ComputeFullPackageHash(plugin.InstallDirectory, plugin.PackageHashSha256);
        var diff = ComputePermissionDiff(plugin.Manifest, plugin.State?.GrantedPermissionsJson);
        var isDotNet = plugin.Manifest.Kind == PluginKind.DotNet;
        return new PluginTrustSnapshot(
            PackageHashSha256: hash,
            TotalPackageBytes: totalBytes,
            FileCount: fileCount,
            TrustTierKey: isDotNet ? "PluginsTrustTierDotNet" : "PluginsTrustTierDeclarative",
            TrustExplanationKey: isDotNet ? "PluginsTrustExplainDotNet" : "PluginsTrustExplainDeclarative",
            PermissionDiff: diff);
    }

    public static PluginPermissionDiff ComputePermissionDiff(PluginManifest manifest, string? previousGrantedJson)
    {
        var currentEntries = BuildPermissionEntries(manifest.EffectivePermissions, manifest.Kind);
        if (string.IsNullOrWhiteSpace(previousGrantedJson) || previousGrantedJson.Trim() == "{}")
        {
            return new PluginPermissionDiff(
                Added: [],
                Retained: currentEntries.Values.ToArray(),
                Removed: [],
                HasPreviousGrant: false);
        }

        var previousEntries = ParsePreviousPermissionEntries(previousGrantedJson);
        if (previousEntries is null)
        {
            return new PluginPermissionDiff(
                Added: [],
                Retained: currentEntries.Values.ToArray(),
                Removed: [],
                HasPreviousGrant: false);
        }

        var added = new List<string>();
        var retained = new List<string>();
        var removed = new List<string>();

        foreach (var (key, label) in currentEntries)
        {
            if (previousEntries.ContainsKey(key)) retained.Add(label);
            else added.Add(label);
        }

        foreach (var (key, label) in previousEntries)
        {
            if (!currentEntries.ContainsKey(key)) removed.Add(label);
        }

        return new PluginPermissionDiff(added, retained, removed, HasPreviousGrant: true);
    }

    internal static (string Hash, long TotalBytes, int FileCount) ComputeFullPackageHash(string installDirectory, string fallbackHash)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
            return (fallbackHash, 0, 0);

        try
        {
            var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
                .Select(full => (Full: full, Relative: full[(root.Length + 1)..].Replace('\\', '/')))
                .OrderBy(entry => entry.Relative, StringComparer.Ordinal)
                .ToArray();

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalBytes = 0;
            var count = 0;
            var buffer = new byte[16384];

            foreach (var entry in files)
            {
                if (count >= MaxHashedFiles) break;
                var info = new FileInfo(entry.Full);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                count++;
                totalBytes += info.Length;

                var pathBytes = Encoding.UTF8.GetBytes(entry.Relative + "\n");
                sha.AppendData(pathBytes);

                if (totalBytes <= MaxHashedBytes)
                {
                    using var fs = new FileStream(entry.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    int read;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                        sha.AppendData(buffer, 0, read);
                }
                else
                {
                    var lenBytes = Encoding.UTF8.GetBytes($"size:{info.Length}\n");
                    sha.AppendData(lenBytes);
                }
            }

            if (count == 0) return (fallbackHash, 0, 0);
            return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), totalBytes, count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (fallbackHash, 0, 0);
        }
    }

    private static Dictionary<string, string> BuildPermissionEntries(PluginPermissions permissions, PluginKind kind) =>
        BuildPermissionEntries(
            kind,
            permissions.Library,
            permissions.LaunchHooks,
            permissions.AllowedNetworkHosts,
            permissions.Notifications,
            permissions.Secrets,
            permissions.ExternalProcess);

    private static Dictionary<string, string> BuildPermissionEntries(
        PluginKind kind,
        string? library,
        IEnumerable<string> launchHooks,
        IEnumerable<string> allowedNetworkHosts,
        bool notifications,
        bool secrets,
        bool externalProcess)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kind == PluginKind.DotNet)
            map["kind:dotnet"] = LocalizationService.TranslateKey("PluginsPermDotNet");

        if (library == "read")
            map["library:read"] = LocalizationService.TranslateKey("PluginsPermLibraryRead");
        else if (library == "writeMetadata")
            map["library:writeMetadata"] = LocalizationService.TranslateKey("PluginsPermLibraryMetadata");
        else if (library == "writeCopies")
            map["library:writeCopies"] = LocalizationService.TranslateKey("PluginsPermLibraryCopies");

        foreach (var hook in launchHooks.OrderBy(h => h, StringComparer.Ordinal).Distinct(StringComparer.Ordinal))
        {
            if (hook == "observe") map["launch:observe"] = LocalizationService.TranslateKey("PluginsPermLaunchObserve");
            else if (hook == "preLaunch") map["launch:preLaunch"] = LocalizationService.TranslateKey("PluginsPermLaunchPre");
            else if (hook == "postSession") map["launch:postSession"] = LocalizationService.TranslateKey("PluginsPermLaunchPost");
        }

        foreach (var host in allowedNetworkHosts.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).OrderBy(h => h, StringComparer.Ordinal).Distinct(StringComparer.Ordinal))
            map["net:" + host] = LocalizationService.FormatKey("PluginsPermNetwork", host);

        if (notifications)
            map["notifications"] = LocalizationService.TranslateKey("PluginsPermNotifications");
        if (secrets)
            map["secrets"] = LocalizationService.TranslateKey("PluginsPermSecrets");
        if (externalProcess)
            map["externalProcess"] = LocalizationService.TranslateKey("PluginsPermExternalProcess");

        return map;
    }

    private static Dictionary<string, string>? ParsePreviousPermissionEntries(string grantedJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(grantedJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var kindRaw = root.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
            var kind = string.Equals(kindRaw, nameof(PluginKind.DotNet), StringComparison.OrdinalIgnoreCase)
                ? PluginKind.DotNet
                : PluginKind.Declarative;
            var library = root.TryGetProperty("library", out var libEl) && libEl.ValueKind == JsonValueKind.String
                ? libEl.GetString() ?? "none"
                : "none";
            var launch = root.TryGetProperty("launch", out var launchEl) && launchEl.ValueKind == JsonValueKind.Array
                ? launchEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToArray()
                : [];
            var hosts = root.TryGetProperty("networkHosts", out var hostsEl) && hostsEl.ValueKind == JsonValueKind.Array
                ? hostsEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToArray()
                : [];
            var notifications = root.TryGetProperty("notifications", out var notifEl) && notifEl.ValueKind == JsonValueKind.True;
            var secrets = root.TryGetProperty("secrets", out var secEl) && secEl.ValueKind == JsonValueKind.True;
            var extProc = root.TryGetProperty("externalProcess", out var extEl) && extEl.ValueKind == JsonValueKind.True;

            return BuildPermissionEntries(kind, library, launch, hosts, notifications, secrets, extProc);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
