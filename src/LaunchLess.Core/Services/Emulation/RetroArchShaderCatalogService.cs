using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RetroArchShaderPreset(
    string DisplayName,
    string Category,
    string FullPath);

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

    public static async Task<string> WriteGameOverrideAsync(
        string retroArchExePath,
        string coreFolderName,
        string romFileStem,
        string? shaderPresetPath = null,
        string? bezelOverlayPath = null,
        CancellationToken ct = default)
    {
        var raDir = Path.GetDirectoryName(Path.GetFullPath(retroArchExePath))
            ?? throw new InvalidOperationException("Ruta de RetroArch no válida.");
        var safeCore = SanitizeSegment(coreFolderName);
        var safeRom = SanitizeSegment(romFileStem);
        var overrideDir = Path.Combine(raDir, "config", safeCore);
        Directory.CreateDirectory(overrideDir);

        var cfgPath = Path.Combine(overrideDir, safeRom + ".cfg");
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
        var original = exists ? await File.ReadAllTextAsync(cfgPath, ct).ConfigureAwait(false) : null;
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
                if (!string.Equals(await File.ReadAllTextAsync(cfgPath, ct).ConfigureAwait(false), original, StringComparison.Ordinal))
                    throw new InvalidOperationException("El archivo de configuración cambió. Vuelve a revisar el ajuste.");
                File.Replace(tempPath, cfgPath, cfgPath + ".launchless.bak");
            }
            else
                File.Move(tempPath, cfgPath);
        }
        finally { File.Delete(tempPath); }
        return cfgPath;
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
