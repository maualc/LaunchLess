using LaunchLess.Desktop.Infrastructure;
using LaunchLess.PluginSdk;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record ResolvedPluginEmulatorSystem(string Key, string DisplayName, string ShortName);

public sealed record ResolvedPluginEmulatorEntry(
    string PluginId,
    string PluginName,
    string Name,
    Uri DownloadPage,
    IReadOnlyList<ResolvedPluginEmulatorSystem> Systems,
    string Kind,
    string? AccentColorHex,
    string? LogoUrl,
    string? ConsoleLogoPath)
{
    public string SystemsLabel => string.Join(" · ", Systems.Select(system => system.ShortName));
}

public sealed record ResolvedPluginEmulatorCatalog(
    string PluginId,
    string PluginName,
    string? SectionTitle,
    IReadOnlyList<ResolvedPluginEmulatorSystem> Systems,
    IReadOnlyList<ResolvedPluginEmulatorEntry> Emulators);

public sealed record ResolvedPluginRomProvider(
    string PluginId,
    string PluginName,
    string Title,
    string? Description,
    IReadOnlyList<ResolvedPluginEmulatorSystem> Systems,
    string? SourceLabel);

public sealed record ResolvedPluginRomEntry(
    string PluginId,
    string Id,
    string Title,
    string SystemKey,
    string SystemName,
    string FileName,
    string Details,
    string? ScreenshotUrl,
    Uri? SourceUri,
    string? DownloadToken);

public sealed record ResolvedPluginRomSearchPage(
    bool Succeeded,
    IReadOnlyList<ResolvedPluginRomEntry> Items,
    int CurrentPage,
    int TotalPages,
    string? ErrorMessage = null);

public sealed partial class PluginRuntimeCoordinator
{
    private const long MaximumPluginRomBytes = 64L * 1024 * 1024;

    public bool HasEmulatorCatalogProviders =>
        _host.LoadedPlugins.Any(p => p.Interfaces.Contains("emulation.directory"));

    public bool HasRomCatalogProviders =>
        _host.LoadedPlugins.Any(p => p.Interfaces.Contains("emulation.roms"));

    public async Task<IReadOnlyList<ResolvedPluginEmulatorCatalog>> GetEmulatorCatalogsAsync(CancellationToken ct = default)
    {
        var results = new List<ResolvedPluginEmulatorCatalog>();
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("emulation.directory")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.IsEnabled) continue;

            var raw = await _host.InvokePluginAsync<PluginEmulatorCatalog>(
                loaded.PluginId, "emulation.catalog", null, isProviderCall: true, ct).ConfigureAwait(false);
            if (raw is null || raw.Emulators is null || raw.Emulators.Count == 0) continue;

            var systems = (raw.Systems ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s.Key) && !string.IsNullOrWhiteSpace(s.DisplayName))
                .DistinctBy(s => s.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(s => new ResolvedPluginEmulatorSystem(
                    s.Key.Trim().ToLowerInvariant(),
                    s.DisplayName.Trim(),
                    string.IsNullOrWhiteSpace(s.ShortName) ? s.DisplayName.Trim() : s.ShortName.Trim()))
                .ToArray();
            var systemsByKey = systems.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

            var entries = new List<ResolvedPluginEmulatorEntry>();
            foreach (var emu in raw.Emulators)
            {
                if (string.IsNullOrWhiteSpace(emu.Name)) continue;
                if (!Uri.TryCreate(emu.DownloadUrl, UriKind.Absolute, out var downloadUri)
                    || downloadUri.Scheme != Uri.UriSchemeHttps)
                    continue;

                var mappedSystems = (emu.SystemKeys ?? [])
                    .Select(k => systemsByKey.GetValueOrDefault(k.Trim()))
                    .OfType<ResolvedPluginEmulatorSystem>()
                    .ToArray();
                if (mappedSystems.Length == 0) continue;

                string? logoUrl = null;
                if (!string.IsNullOrWhiteSpace(emu.LogoUrl)
                    && Uri.TryCreate(emu.LogoUrl, UriKind.Absolute, out var logoUri)
                    && logoUri.Scheme == Uri.UriSchemeHttps)
                {
                    logoUrl = logoUri.AbsoluteUri;
                }

                string? consoleLogoPath = null;
                if (!string.IsNullOrWhiteSpace(emu.ConsoleLogoRelativePath))
                {
                    var candidatePath = PluginManifestValidator.ResolveContainedPath(
                        record.InstallDirectory, emu.ConsoleLogoRelativePath);
                    if (candidatePath is not null && File.Exists(candidatePath))
                        consoleLogoPath = candidatePath;
                }

                var kind = emu.Kind is "CoreFrontend" or "Experimental" or "ExperimentalCompatibilityLayer"
                    ? emu.Kind : "Standalone";

                entries.Add(new ResolvedPluginEmulatorEntry(
                    loaded.PluginId,
                    loaded.EmulatorCatalogProviderName ?? loaded.PluginName,
                    emu.Name.Trim(),
                    downloadUri,
                    mappedSystems,
                    kind,
                    emu.AccentColorHex,
                    logoUrl,
                    consoleLogoPath));
            }

            if (entries.Count > 0)
            {
                results.Add(new ResolvedPluginEmulatorCatalog(
                    loaded.PluginId,
                    loaded.EmulatorCatalogProviderName ?? loaded.PluginName,
                    string.IsNullOrWhiteSpace(raw.SectionTitle) ? null : raw.SectionTitle.Trim(),
                    systems,
                    entries));
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<ResolvedPluginRomProvider>> GetRomCatalogProvidersAsync(CancellationToken ct = default)
    {
        var results = new List<ResolvedPluginRomProvider>();
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("emulation.roms")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.IsEnabled) continue;

            var info = await _host.InvokePluginAsync<PluginRomCatalogInfo>(
                loaded.PluginId, "roms.info", null, isProviderCall: true, ct).ConfigureAwait(false);
            if (info is null) continue;

            var systems = (info.Systems ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s.Key) && !string.IsNullOrWhiteSpace(s.DisplayName))
                .DistinctBy(s => s.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(s => new ResolvedPluginEmulatorSystem(
                    s.Key.Trim().ToLowerInvariant(),
                    s.DisplayName.Trim(),
                    string.IsNullOrWhiteSpace(s.ShortName) ? s.DisplayName.Trim() : s.ShortName.Trim()))
                .ToArray();

            results.Add(new ResolvedPluginRomProvider(
                loaded.PluginId,
                loaded.RomCatalogProviderName ?? loaded.PluginName,
                string.IsNullOrWhiteSpace(info.Title) ? (loaded.RomCatalogProviderName ?? loaded.PluginName) : info.Title.Trim(),
                string.IsNullOrWhiteSpace(info.Description) ? null : info.Description.Trim(),
                systems,
                string.IsNullOrWhiteSpace(info.SourceLabel) ? null : info.SourceLabel.Trim()));
        }

        return results;
    }

    public async Task<ResolvedPluginRomSearchPage> SearchPluginRomsAsync(
        string pluginId,
        string query,
        string? systemKey,
        int page,
        CancellationToken ct = default)
    {
        var raw = await _host.InvokePluginAsync<PluginRomSearchPage>(
            pluginId,
            "roms.search",
            new PluginRomSearchQuery(query ?? "", string.IsNullOrWhiteSpace(systemKey) ? null : systemKey.Trim(), Math.Max(1, page)),
            isProviderCall: true,
            ct).ConfigureAwait(false);

        if (raw is null || !raw.Succeeded)
        {
            return new ResolvedPluginRomSearchPage(
                false, [], 1, 1,
                raw?.ErrorMessage ?? LocalizationService.TranslateKey("DesktopPluginRomSearchFailed"));
        }

        var items = new List<ResolvedPluginRomEntry>();
        foreach (var entry in raw.Items ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Title)
                || string.IsNullOrWhiteSpace(entry.FileName) || string.IsNullOrWhiteSpace(entry.SystemKey))
                continue;

            var safeFileName = Path.GetFileName(entry.FileName.Trim());
            if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || string.IsNullOrWhiteSpace(Path.GetExtension(safeFileName)))
                continue;

            string? screenshotUrl = null;
            if (!string.IsNullOrWhiteSpace(entry.ScreenshotUrl)
                && Uri.TryCreate(entry.ScreenshotUrl, UriKind.Absolute, out var shotUri)
                && shotUri.Scheme == Uri.UriSchemeHttps)
            {
                screenshotUrl = shotUri.AbsoluteUri;
            }

            Uri? sourceUri = null;
            if (!string.IsNullOrWhiteSpace(entry.SourceUrl)
                && Uri.TryCreate(entry.SourceUrl, UriKind.Absolute, out var srcUri)
                && srcUri.Scheme == Uri.UriSchemeHttps)
            {
                sourceUri = srcUri;
            }

            var details = !string.IsNullOrWhiteSpace(entry.Details)
                ? entry.Details.Trim()
                : string.Join(" · ", new[] { entry.SystemName, entry.Developer, entry.License }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));

            items.Add(new ResolvedPluginRomEntry(
                pluginId,
                entry.Id.Trim(),
                entry.Title.Trim(),
                entry.SystemKey.Trim().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(entry.SystemName) ? entry.SystemKey.Trim() : entry.SystemName.Trim(),
                safeFileName,
                details,
                screenshotUrl,
                sourceUri,
                entry.DownloadToken));
        }

        return new ResolvedPluginRomSearchPage(
            true,
            items,
            Math.Max(1, raw.CurrentPage),
            Math.Max(1, raw.TotalPages));
    }

    public async Task DownloadPluginRomAsync(
        ResolvedPluginRomEntry entry,
        string destinationPath,
        bool overwrite,
        CancellationToken ct = default)
    {
        destinationPath = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destinationPath), Path.GetExtension(entry.FileName), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomWrongExtension"));
        if (!overwrite && File.Exists(destinationPath))
            throw new IOException(LocalizationService.TranslateKey("DesktopPluginRomFileExists"));

        var result = await _host.InvokePluginAsync<PluginRomDownloadResult>(
            entry.PluginId,
            "roms.download",
            new PluginRomDownloadRequest(entry.Id, entry.FileName, entry.DownloadToken),
            isProviderCall: true,
            ct,
            timeoutOverride: TimeSpan.FromSeconds(60)).ConfigureAwait(false);

        if (result is null || !result.Succeeded || string.IsNullOrWhiteSpace(result.StagedRelativePath))
            throw new IOException(result?.ErrorMessage ?? LocalizationService.TranslateKey("DesktopPluginRomDownloadFailed"));

        var dataRoot = AppDataPaths.PluginDataRootFor(_profileDataRoot, entry.PluginId);
        var stagedPath = PluginManifestValidator.ResolveContainedPath(dataRoot, result.StagedRelativePath);
        if (stagedPath is null || !File.Exists(stagedPath) || (File.GetAttributes(stagedPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomInvalidFile"));

        try
        {
            var info = new FileInfo(stagedPath);
            if (info.Length is <= 0 or > MaximumPluginRomBytes)
                throw new InvalidDataException(LocalizationService.TranslateKey("DesktopPluginRomInvalidFile"));

            ct.ThrowIfCancellationRequested();
            var targetDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
                Directory.CreateDirectory(targetDir);

            File.Move(stagedPath, destinationPath, overwrite);
        }
        finally
        {
            try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
            catch (Exception cleanupError) { AppDiagnosticsLog.Warning("Plugins", "Failed cleaning staged plugin ROM", cleanupError); }
        }
    }
}
