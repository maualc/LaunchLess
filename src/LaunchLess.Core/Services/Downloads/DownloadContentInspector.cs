using LaunchLess.Desktop.Models;
using System.IO;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Downloads;

/// <summary>Parses downloadable content metadata and builds DLC-aware CLI arguments for gogdl and legendary.</summary>
public static class DownloadContentInspector
{
    public static DownloadContentInspection ParseGogContentInspection(
        string jsonOutput,
        string externalId,
        string language,
        IReadOnlySet<string>? installedDlcIds = null)
    {
        try
        {
            using var document = JsonDocument.Parse(jsonOutput);
            var root = document.RootElement;
            if (!root.TryGetProperty("size", out var size))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("gogdl did not return the expected size schema."));

            var supportedLanguages = root.TryGetProperty("languages", out var languages)
                && languages.ValueKind == JsonValueKind.Array
                ? languages.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (supportedLanguages.Count == 0 || !supportedLanguages.Contains(language))
                return DownloadContentInspection.FromBaseOnly(new DownloadSizeEstimate(null, null, null, null, null, false, false,
                    "This game does not offer the selected content language according to the GOG manifest."));

            var baseEstimate = ExtractGogProductEstimate(size, externalId, language, allowRootDirectFallback: true)
                ?? DownloadSizeEstimate.Unknown("gogdl did not find sizes for the selected language.");

            var dlcs = new List<DownloadableContentItem>();
            if (root.TryGetProperty("dlcs", out var dlcsElement))
            {
                if (dlcsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in dlcsElement.EnumerateArray())
                        TryAddGogDlcEntry(entry, null, size, language, installedDlcIds, dlcs);
                }
                else if (dlcsElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in dlcsElement.EnumerateObject())
                        TryAddGogDlcEntry(property.Value, property.Name, size, language, installedDlcIds, dlcs);
                }
            }

            var deduped = dlcs
                .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            return new DownloadContentInspection(baseEstimate, deduped, SupportsSelectiveDlc: true, Note: baseEstimate.Note);
        }
        catch (JsonException)
        {
            return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("gogdl returned an unreadable estimate response."));
        }
        catch (OverflowException)
        {
            return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("The size reported by gogdl exceeds the supported limit."));
        }
    }

    public static DownloadContentInspection ParseLegendaryContentInspection(
        string? infoJsonOutput,
        string? listJsonOutput,
        string baseAppName,
        IReadOnlySet<string>? installedDlcIds = null)
    {
        var baseEstimate = string.IsNullOrWhiteSpace(infoJsonOutput)
            ? DownloadSizeEstimate.Unknown()
            : ParseLegendaryEstimate(infoJsonOutput);

        var dlcs = ParseLegendaryOwnedDlcs(listJsonOutput, infoJsonOutput, baseAppName, installedDlcIds);
        return new DownloadContentInspection(baseEstimate, dlcs, SupportsSelectiveDlc: true, Note: baseEstimate.Note);
    }

    public static DownloadSizeEstimate ParseLegendaryEstimate(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("manifest", out var manifest)
                || !TryReadSizePair(manifest, out var transfer, out var installed))
                return DownloadSizeEstimate.Unknown();
            return new(transfer, installed, null, null, null, false, null,
                "Manifest sizes include the full base game. Updates and temporary space are checked by Legendary before installation.");
        }
        catch (JsonException) { return DownloadSizeEstimate.Unknown(); }
    }

    public static IReadOnlyList<DownloadableContentItem> ParseLegendaryOwnedDlcs(
        string? listJsonOutput,
        string? infoJsonOutput,
        string baseAppName,
        IReadOnlySet<string>? installedDlcIds = null)
    {
        var results = new Dictionary<string, DownloadableContentItem>(StringComparer.OrdinalIgnoreCase);

        void Register(string id, string title, long? downloadBytes, long? installedBytes)
        {
            if (string.IsNullOrWhiteSpace(id) || string.Equals(id, baseAppName, StringComparison.OrdinalIgnoreCase))
                return;
            var cleanTitle = string.IsNullOrWhiteSpace(title) ? id : title.Trim();
            var isInstalled = installedDlcIds?.Contains(id) == true;
            if (results.TryGetValue(id, out var existing))
            {
                results[id] = existing with
                {
                    Title = existing.Title == existing.Id && cleanTitle != id ? cleanTitle : existing.Title,
                    DownloadBytes = existing.DownloadBytes ?? downloadBytes,
                    InstalledBytes = existing.InstalledBytes ?? installedBytes,
                    IsInstalled = existing.IsInstalled || isInstalled
                };
            }
            else
            {
                results[id] = new DownloadableContentItem(id, cleanTitle, downloadBytes, installedBytes, isInstalled);
            }
        }

        if (!string.IsNullOrWhiteSpace(listJsonOutput))
        {
            try
            {
                using var doc = JsonDocument.Parse(listJsonOutput);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    string? baseCatalogId = null;
                    var items = doc.RootElement.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToArray();

                    foreach (var item in items)
                    {
                        var appName = ReadString(item, "app_name");
                        if (!string.Equals(appName, baseAppName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                            baseCatalogId = ReadString(metadata, "id");

                        // legendary list --json embeds owned, platform-available DLCs inside the base game's "dlcs" array.
                        if (item.TryGetProperty("dlcs", out var ownedDlcs) && ownedDlcs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dlc in ownedDlcs.EnumerateArray())
                            {
                                if (dlc.ValueKind != JsonValueKind.Object) continue;
                                var dlcAppName = ReadString(dlc, "app_name");
                                if (string.IsNullOrWhiteSpace(dlcAppName)) continue;
                                var dlcTitle = ReadString(dlc, "app_title") ?? ReadString(dlc, "title") ?? dlcAppName;
                                TryReadOptionalSizes(dlc, out var dlBytes, out var diskBytes);
                                Register(dlcAppName, dlcTitle, dlBytes, diskBytes);
                            }
                        }
                    }

                    // Fallback for flat list shapes where owned DLCs appear as top-level objects.
                    foreach (var item in items)
                    {
                        var appName = ReadString(item, "app_name");
                        if (string.IsNullOrWhiteSpace(appName) || string.Equals(appName, baseAppName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var isDlc = item.TryGetProperty("is_dlc", out var flag) && flag.ValueKind == JsonValueKind.True;
                        var baseMatch = string.Equals(ReadString(item, "base_app_name"), baseAppName, StringComparison.OrdinalIgnoreCase);
                        string? mainGameId = null;
                        if (item.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                        {
                            if (meta.TryGetProperty("mainGameItem", out var main) && main.ValueKind == JsonValueKind.Object)
                                mainGameId = ReadString(main, "id");
                        }
                        var belongsToBase = baseMatch
                            || (!string.IsNullOrWhiteSpace(baseCatalogId) && string.Equals(mainGameId, baseCatalogId, StringComparison.OrdinalIgnoreCase));
                        if (!belongsToBase || !isDlc) continue;

                        var title = ReadString(item, "app_title") ?? ReadString(item, "title") ?? appName;
                        TryReadOptionalSizes(item, out var dlBytes, out var diskBytes);
                        Register(appName, title, dlBytes, diskBytes);
                    }
                }
            }
            catch (JsonException) { }
        }

        if (!string.IsNullOrWhiteSpace(infoJsonOutput))
        {
            try
            {
                using var doc = JsonDocument.Parse(infoJsonOutput);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("game", out var gameEl) && gameEl.ValueKind == JsonValueKind.Object
                    && gameEl.TryGetProperty("owned_dlc", out var ownedDlc) && ownedDlc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var dlc in ownedDlc.EnumerateArray())
                    {
                        if (dlc.ValueKind != JsonValueKind.Object) continue;
                        // Only include installable DLCs that have an actual app_name (entitlement-only unlocks have app_name=null and installable=null).
                        var appName = ReadString(dlc, "app_name") ?? TryReadInstallableAppId(dlc);
                        if (string.IsNullOrWhiteSpace(appName)) continue;
                        var title = ReadString(dlc, "title") ?? ReadString(dlc, "app_title") ?? appName;
                        TryReadOptionalSizes(dlc, out var dlBytes, out var diskBytes);
                        Register(appName, title, dlBytes, diskBytes);
                    }
                }
            }
            catch (JsonException) { }
        }

        return results.Values
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> BuildGogdlArguments(DownloadJob job, bool nativeLinux = false, string? contentDirectory = null)
    {
        var command = job.Operation switch
        {
            "Install" => "download",
            "Update" => "update",
            "Repair" => "repair",
            _ => throw new InvalidOperationException("gogdl no admite esta operación de descarga.")
        };

        var args = new List<string>
        {
            command,
            job.ExternalId,
            "--platform", nativeLinux ? "linux" : "windows",
            "--path", contentDirectory ?? job.InstallPath,
            "--support", Path.Combine(job.InstallPath, "__support"),
            "--lang", job.Language
        };

        switch (job.DlcSelectionMode)
        {
            case DownloadDlcSelectionMode.AllOwned:
                args.Add("--with-dlcs");
                break;
            case DownloadDlcSelectionMode.SelectedOnly when job.SelectedDlcIds.Count > 0:
                // gogdl checks args.dlcs (--with-dlcs) before honoring --dlcs <list>.
                args.Add("--with-dlcs");
                args.Add("--dlcs");
                args.Add(string.Join(",", job.SelectedDlcIds));
                break;
            default:
                args.Add("--skip-dlcs");
                break;
        }

        return args;
    }

    public static bool ShouldInstallLegendaryDlcsSeparately(DownloadJob job) =>
        job.SelectedDlcIds.Count > 0
        && (job.DlcSelectionMode == DownloadDlcSelectionMode.SelectedOnly
            || (job.DlcSelectionMode == DownloadDlcSelectionMode.AllOwned && job.Operation is "Update" or "Repair"));

    public static IReadOnlyList<string> BuildLegendaryArguments(DownloadJob job)
    {
        var args = new List<string>
        {
            "-y",
            "install",
            job.ExternalId,
            "--base-path", job.InstallRoot,
            "--game-folder", Path.GetFileName(job.InstallPath),
            "--platform", "Windows"
        };

        if (job.DlcSelectionMode == DownloadDlcSelectionMode.AllOwned && !ShouldInstallLegendaryDlcsSeparately(job))
            args.Add("--with-dlcs");
        else
            args.Add("--skip-dlcs");

        args.Add("--skip-sdl");

        if (job.Operation == "Update") args.Add("--update-only");
        if (job.Operation == "Repair") args.Add("--repair");

        return args;
    }

    public static IReadOnlyList<string> BuildLegendarySelectedDlcArguments(DownloadJob job, string dlcAppName)
    {
        // Omit --update-only and --repair here so selecting a new DLC during Update/Repair installs it cleanly
        // (and updates it if already present) instead of failing when the DLC is not installed yet.
        var args = new List<string>
        {
            "-y",
            "install",
            dlcAppName,
            "--base-path", job.InstallRoot,
            "--game-folder", Path.GetFileName(job.InstallPath),
            "--platform", "Windows",
            "--skip-sdl"
        };
        return args;
    }

    private static void TryAddGogDlcEntry(
        JsonElement entry,
        string? fallbackId,
        JsonElement sizeRoot,
        string language,
        IReadOnlySet<string>? installedDlcIds,
        List<DownloadableContentItem> output)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            var id = entry.GetString();
            if (string.IsNullOrWhiteSpace(id)) return;
            var est = ExtractGogProductEstimate(sizeRoot, id, language, allowRootDirectFallback: false);
            output.Add(new DownloadableContentItem(id, id, est?.DownloadBytes, est?.InstalledBytes,
                installedDlcIds?.Contains(id) == true));
            return;
        }
        if (entry.ValueKind != JsonValueKind.Object) return;
        var dlcId = ReadString(entry, "id") ?? ReadString(entry, "product_id") ?? fallbackId;
        if (string.IsNullOrWhiteSpace(dlcId)) return;
        var title = ReadString(entry, "title") ?? ReadString(entry, "name") ?? dlcId;
        // gogdl 1.3.0 embeds each DLC's size dictionary under entry["size"]; fall back to sizeRoot[dlcId] only if keyed explicitly.
        DownloadSizeEstimate? estimate = null;
        if (entry.TryGetProperty("size", out var nestedSize) && nestedSize.ValueKind == JsonValueKind.Object)
            estimate = ExtractGogProductEstimate(nestedSize, dlcId, language, allowRootDirectFallback: true);
        estimate ??= ExtractGogProductEstimate(sizeRoot, dlcId, language, allowRootDirectFallback: false);
        long? downloadBytes = estimate?.DownloadBytes;
        long? installedBytes = estimate?.InstalledBytes;
        if (downloadBytes is null || installedBytes is null)
        {
            TryReadOptionalSizes(entry, out var directDl, out var directDisk);
            downloadBytes ??= directDl;
            installedBytes ??= directDisk;
        }
        output.Add(new DownloadableContentItem(dlcId, title, downloadBytes, installedBytes,
            installedDlcIds?.Contains(dlcId) == true));
    }

    private static DownloadSizeEstimate? ExtractGogProductEstimate(
        JsonElement sizeRoot,
        string productId,
        string language,
        bool allowRootDirectFallback)
    {
        if (sizeRoot.ValueKind != JsonValueKind.Object) return null;
        JsonElement productSizes;
        if (sizeRoot.TryGetProperty(productId, out var specific))
        {
            productSizes = specific;
        }
        else if (allowRootDirectFallback)
        {
            if (!TryReadSizePair(sizeRoot, out _, out _)
                && !sizeRoot.TryGetProperty("*", out _) && !sizeRoot.TryGetProperty(language, out _))
                return null;
            productSizes = sizeRoot;
        }
        else
        {
            return null;
        }

        if (productSizes.ValueKind != JsonValueKind.Object) return null;
        if (TryReadSizePair(productSizes, out var directDownload, out var directInstalled))
            return new DownloadSizeEstimate(directDownload, directInstalled, null, null, null, false, true,
                "gogdl reports manifest sizes; exact temporary space depends on files already present.");

        long downloadBytes = 0;
        long installedBytes = 0;
        var found = false;
        foreach (var component in new[] { "*", language }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!productSizes.TryGetProperty(component, out var componentSize)
                || !TryReadSizePair(componentSize, out var componentDownload, out var componentInstalled))
                continue;
            downloadBytes = checked(downloadBytes + componentDownload);
            installedBytes = checked(installedBytes + componentInstalled);
            found = true;
        }
        return found
            ? new DownloadSizeEstimate(downloadBytes, installedBytes, null, null, null, false, true,
                "This includes neutral content and the selected language; exact temporary space depends on files already present.")
            : null;
    }

    private static string? TryReadInstallableAppId(JsonElement dlc)
    {
        if (!dlc.TryGetProperty("installable", out var installable) || installable.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var release in installable.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (release.TryGetProperty("platform", out var platforms) && platforms.ValueKind == JsonValueKind.Array)
            {
                var supportsWindows = platforms.EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.String)
                    .Select(p => p.GetString())
                    .Any(p => string.Equals(p, "Windows", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p, "Win32", StringComparison.OrdinalIgnoreCase));
                if (!supportsWindows) continue;
            }
            var appId = ReadString(release, "appId");
            if (!string.IsNullOrWhiteSpace(appId)) return appId;
        }
        return null;
    }

    private static void TryReadOptionalSizes(JsonElement element, out long? downloadBytes, out long? installedBytes)
    {
        downloadBytes = null;
        installedBytes = null;
        if (element.TryGetProperty("download_size", out var dl) && dl.ValueKind == JsonValueKind.Number && dl.TryGetInt64(out var dlVal) && dlVal >= 0)
            downloadBytes = dlVal;
        if (element.TryGetProperty("disk_size", out var disk) && disk.ValueKind == JsonValueKind.Number && disk.TryGetInt64(out var diskVal) && diskVal >= 0)
            installedBytes = diskVal;
    }

    private static bool TryReadSizePair(JsonElement element, out long downloadBytes, out long installedBytes)
    {
        downloadBytes = 0;
        installedBytes = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("download_size", out var dl) && dl.ValueKind == JsonValueKind.Number && dl.TryGetInt64(out downloadBytes) && downloadBytes >= 0
            && element.TryGetProperty("disk_size", out var disk) && disk.ValueKind == JsonValueKind.Number && disk.TryGetInt64(out installedBytes) && installedBytes >= 0;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
