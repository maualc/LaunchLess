using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RetroArchShaderPreset(
    string DisplayName,
    string Category,
    string FullPath);

public sealed record RetroArchBezelOption(
    string DisplayName,
    string SourceLabel,
    string FullPath,
    bool IsBuiltInCc0);

public sealed record RetroArchShaderOverrideSnapshot(
    string ConfigPath,
    string? ShaderPresetPath,
    string? BezelOverlayPath,
    string? FileFingerprint,
    bool Exists,
    bool HasBackup);

/// <summary>
/// Discovers open-source shader presets already installed inside the user's own RetroArch directory
/// and writes non-destructive per-core / per-game .cfg overrides.
/// </summary>
public static class RetroArchShaderCatalogService
{
    public static IReadOnlyList<RetroArchShaderPreset> DiscoverInstalledShaders(string retroArchExePath, int maxResults = 120)
    {
        if (string.IsNullOrWhiteSpace(retroArchExePath)) return [];
        var dir = Path.GetDirectoryName(retroArchExePath);
        if (string.IsNullOrWhiteSpace(dir)) return [];

        string[] roots =
        [
            Path.Combine(dir, "shaders", "shaders_slang"),
            Path.Combine(dir, "shaders", "shaders_glsl")
        ];

        var list = new List<RetroArchShaderPreset>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.*p", SearchOption.AllDirectories))
                {
                    if (list.Count >= maxResults) break;
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".slangp", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".glslp", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rel = Path.GetRelativePath(root, file);
                    var category = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "General";
                    var name = Path.GetFileNameWithoutExtension(file);
                    list.Add(new RetroArchShaderPreset(name, category, Path.GetFullPath(file)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("RetroArchShaders", $"Could not enumerate shaders in '{root}'", ex);
            }
        }

        return list
            .OrderBy(s => s.Category.Contains("crt", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => s.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string ResolveGameOverridePath(string retroArchExePath, string coreFolderName, string romFileStem)
    {
        var raDir = Path.GetDirectoryName(Path.GetFullPath(retroArchExePath))
            ?? throw new InvalidOperationException("Ruta de RetroArch no válida.");
        var safeCore = SanitizeSegment(coreFolderName);
        var safeRom = SanitizeSegment(romFileStem);
        return Path.Combine(raDir, "config", safeCore, safeRom + ".cfg");
    }

    public static string ResolveSystemOverridePath(string retroArchExePath, string coreFolderName)
    {
        var raDir = Path.GetDirectoryName(Path.GetFullPath(retroArchExePath))
            ?? throw new InvalidOperationException("Ruta de RetroArch no válida.");
        var safeCore = SanitizeSegment(coreFolderName);
        return Path.Combine(raDir, "config", safeCore, safeCore + ".cfg");
    }

    public static RetroArchShaderOverrideSnapshot ReadSystemOverride(string retroArchExePath, string coreFolderName) =>
        ReadOverrideFile(ResolveSystemOverridePath(retroArchExePath, coreFolderName));

    public static Task<string> WriteSystemOverrideAsync(
        string retroArchExePath,
        string coreFolderName,
        string? shaderPresetPath = null,
        string? bezelOverlayPath = null,
        CancellationToken ct = default,
        string? expectedFingerprint = null) =>
        WriteOverrideFileAsync(ResolveSystemOverridePath(retroArchExePath, coreFolderName), shaderPresetPath, bezelOverlayPath, ct, expectedFingerprint);

    public static Task<bool> RevertSystemOverrideAsync(
        string retroArchExePath,
        string coreFolderName,
        string? expectedFingerprint = null,
        CancellationToken ct = default) =>
        RevertOverrideFileAsync(ResolveSystemOverridePath(retroArchExePath, coreFolderName), expectedFingerprint, ct);

    public static IReadOnlyList<RetroArchBezelOption> DiscoverAvailableBezels(string? appBaseDir = null, string? userBezelsDir = null)
    {
        var list = new List<RetroArchBezelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? dir, string sourceLabel, bool builtIn)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.ChangeExtension(file, ".cfg")))
                        continue;
                    var full = Path.GetFullPath(file);
                    if (!seen.Add(full)) continue;
                    var name = Path.GetFileNameWithoutExtension(file).Replace('-', ' ').Replace('_', ' ');
                    list.Add(new RetroArchBezelOption(name, sourceLabel, full, builtIn));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("RetroArchBezels", $"Could not scan bezels in '{dir}'", ex);
            }
        }

        var root = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
        Scan(Path.Combine(root, "Assets", "Bezels"), "LaunchLess CC0", builtIn: true);
        Scan(userBezelsDir, "Local", builtIn: false);
        return list.OrderByDescending(b => b.IsBuiltInCc0).ThenBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Ensures a RetroArch overlay .cfg exists for a plain local PNG bezel (non-destructive wrapper in cacheDir).</summary>
    public static async Task<string> EnsureBezelOverlayCfgAsync(string pngOrCfgPath, string cacheDir, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(pngOrCfgPath);
        if (!File.Exists(full)) throw new FileNotFoundException("No se encontró el archivo de marco/bezel.", full);
        if (full.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) return full;

        Directory.CreateDirectory(cacheDir);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..12].ToLowerInvariant();
        var cfgPath = Path.Combine(cacheDir, $"bezel-{key}.cfg");
        var content = $"overlays = 1\noverlay0_overlay = \"{full.Replace('\\', '/')}\"\noverlay0_full_screen = true\noverlay0_descs = 0\n";
        await File.WriteAllTextAsync(cfgPath, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return cfgPath;
    }

    public static RetroArchShaderOverrideSnapshot ReadGameOverride(string retroArchExePath, string coreFolderName, string romFileStem) =>
        ReadOverrideFile(ResolveGameOverridePath(retroArchExePath, coreFolderName, romFileStem));

    private static RetroArchShaderOverrideSnapshot ReadOverrideFile(string cfgPath)
    {
        var hasBackup = File.Exists(cfgPath + ".launchless.bak");
        if (!File.Exists(cfgPath))
            return new RetroArchShaderOverrideSnapshot(cfgPath, null, null, null, false, hasBackup);

        var bytes = File.ReadAllBytes(cfgPath);
        var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
        var lines = Encoding.UTF8.GetString(bytes).Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var shaderEnabled = string.Equals(EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "video_shader_enable"), "true", StringComparison.OrdinalIgnoreCase);
        var shader = shaderEnabled ? EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "video_shader") : null;
        var bezelEnabled = string.Equals(EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "input_overlay_enable"), "true", StringComparison.OrdinalIgnoreCase);
        var bezel = bezelEnabled ? EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "input_overlay") : null;
        return new RetroArchShaderOverrideSnapshot(cfgPath, shader, bezel, fingerprint, true, hasBackup);
    }

    public static Task<string> WriteGameOverrideAsync(
        string retroArchExePath,
        string coreFolderName,
        string romFileStem,
        string? shaderPresetPath = null,
        string? bezelOverlayPath = null,
        CancellationToken ct = default,
        string? expectedFingerprint = null) =>
        WriteOverrideFileAsync(ResolveGameOverridePath(retroArchExePath, coreFolderName, romFileStem), shaderPresetPath, bezelOverlayPath, ct, expectedFingerprint);

    private static async Task<string> WriteOverrideFileAsync(
        string cfgPath,
        string? shaderPresetPath = null,
        string? bezelOverlayPath = null,
        CancellationToken ct = default,
        string? expectedFingerprint = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(shaderPresetPath) && File.Exists(shaderPresetPath))
        {
            lines.Add("video_shader_enable = \"true\"");
            lines.Add($"video_shader = \"{shaderPresetPath}\"");
        }
        if (!string.IsNullOrWhiteSpace(bezelOverlayPath) && File.Exists(bezelOverlayPath))
        {
            lines.Add("input_overlay_enable = \"true\"");
            lines.Add($"input_overlay = \"{bezelOverlayPath}\"");
        }

        if (lines.Count == 0) throw new InvalidOperationException("Selecciona un shader o un marco local disponible.");
        var exists = File.Exists(cfgPath);
        var originalBytes = exists ? await File.ReadAllBytesAsync(cfgPath, ct).ConfigureAwait(false) : null;
        var currentFingerprint = originalBytes is null ? null : Convert.ToHexString(SHA256.HashData(originalBytes));
        if (expectedFingerprint is not null && !string.Equals(currentFingerprint, expectedFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("El archivo de configuración cambió desde la vista previa. Vuelve a revisar el ajuste.");

        var original = originalBytes is null ? null : Encoding.UTF8.GetString(originalBytes);
        var keys = lines.Select(line => line[..line.IndexOf('=')].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var preserved = (original ?? "").Split('\n').Select(line => line.TrimEnd('\r')).Where(line =>
        {
            var separator = line.IndexOf('=');
            return separator < 0 || !keys.Contains(line[..separator].Trim());
        });
        var tempPath = cfgPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(tempPath, preserved.Concat(lines), new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (exists)
            {
                var latestBytes = await File.ReadAllBytesAsync(cfgPath, ct).ConfigureAwait(false);
                if (!latestBytes.AsSpan().SequenceEqual(originalBytes))
                    throw new InvalidOperationException("El archivo de configuración cambió. Vuelve a revisar el ajuste.");
                File.Replace(tempPath, cfgPath, cfgPath + ".launchless.bak");
            }
            else
                File.Move(tempPath, cfgPath);
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
        return cfgPath;
    }

    /// <summary>
    /// Reverts LaunchLess shader/bezel changes for a core+ROM override: restores <c>.launchless.bak</c> when present,
    /// otherwise strips only the shader/bezel keys while keeping all unrelated user settings intact.
    /// </summary>
    public static Task<bool> RevertGameOverrideAsync(
        string retroArchExePath,
        string coreFolderName,
        string romFileStem,
        string? expectedFingerprint = null,
        CancellationToken ct = default) =>
        RevertOverrideFileAsync(ResolveGameOverridePath(retroArchExePath, coreFolderName, romFileStem), expectedFingerprint, ct);

    private static async Task<bool> RevertOverrideFileAsync(
        string cfgPath,
        string? expectedFingerprint = null,
        CancellationToken ct = default)
    {
        var backupPath = cfgPath + ".launchless.bak";
        if (expectedFingerprint is not null)
        {
            var currentFp = File.Exists(cfgPath)
                ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(cfgPath, ct).ConfigureAwait(false)))
                : null;
            if (!string.Equals(currentFp, expectedFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("El archivo de configuración cambió externamente. Revisa el archivo antes de revertir.");
        }

        if (File.Exists(backupPath))
        {
            File.Copy(backupPath, cfgPath, overwrite: true);
            File.Delete(backupPath);
            return true;
        }

        if (!File.Exists(cfgPath)) return false;

        var managedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "video_shader_enable", "video_shader", "input_overlay_enable", "input_overlay"
        };
        var existingLines = await File.ReadAllLinesAsync(cfgPath, ct).ConfigureAwait(false);
        var remaining = existingLines.Where(line =>
        {
            var sep = line.IndexOf('=');
            return sep < 0 || !managedKeys.Contains(line[..sep].Trim());
        }).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();

        if (remaining.Length == 0)
        {
            File.Delete(cfgPath);
            return true;
        }

        var tmp = cfgPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(tmp, remaining, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, cfgPath, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        return true;
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.ToString() is { Length: > 0 } segment && segment is not ("." or "..")
            ? segment : throw new ArgumentException("El nombre del core o del juego no es válido.", nameof(value));
    }
}
