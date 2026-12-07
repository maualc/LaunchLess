using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public enum EmulatorConfigLayerScope
{
    Default,
    Profile,
    System,
    Game
}

/// <summary>A single setting slice stored at Profile, System, or Game level.</summary>
public sealed record EmulatorLayerValues(
    string? CorePath = null,
    string? AspectRatioMode = null,
    bool? EnableFullscreen = null,
    string? ControllerMappingProfile = null,
    string? ShaderPresetPath = null)
{
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(CorePath)
        && string.IsNullOrWhiteSpace(AspectRatioMode)
        && EnableFullscreen is null
        && string.IsNullOrWhiteSpace(ControllerMappingProfile)
        && string.IsNullOrWhiteSpace(ShaderPresetPath);
}

public sealed record ResolvedLayeredSetting(
    string Key,
    string DisplayName,
    string? EffectiveValue,
    EmulatorConfigLayerScope EffectiveScope,
    EmulatorConfigLayerScope? InheritedFromScope,
    string? InheritedValue)
{
    public bool IsOverriddenAt(EmulatorConfigLayerScope scope) => EffectiveScope == scope && EffectiveValue is not null;

    public string InheritanceLabel => EffectiveScope switch
    {
        EmulatorConfigLayerScope.Game => "Sobrescrito en juego",
        EmulatorConfigLayerScope.System => "Sobrescrito en sistema",
        EmulatorConfigLayerScope.Profile => "Heredado del perfil",
        _ => "Predeterminado del emulador"
    };
}

public sealed record ResolvedEmulatorLayerConfiguration(
    EmulatorLayerValues Effective,
    IReadOnlyList<ResolvedLayeredSetting> Settings);

public sealed record EmulatorLayeredConfigDocument(
    Dictionary<string, EmulatorLayerValues> Profiles,
    Dictionary<string, EmulatorLayerValues> Systems,
    Dictionary<string, EmulatorLayerValues> Games)
{
    public static EmulatorLayeredConfigDocument Empty() => new(
        new Dictionary<string, EmulatorLayerValues>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, EmulatorLayerValues>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, EmulatorLayerValues>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Cross-platform reversible layered configuration (<c>Profile -&gt; System -&gt; Game</c>) for emulators.
/// More specific scopes override less specific scopes while preserving inheritance metadata and one-click revert per scope.
/// </summary>
public static class EmulatorLayeredConfigService
{
    public const string PreferenceKey = "emulation.config.layers.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<EmulatorLayeredConfigDocument> LoadAsync(LibraryStore store, CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        return Parse(raw);
    }

    public static Task SaveAsync(LibraryStore store, EmulatorLayeredConfigDocument document, CancellationToken ct = default) =>
        store.SetPreferenceAsync(PreferenceKey, Serialize(document), ct);

    public static EmulatorLayeredConfigDocument Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return EmulatorLayeredConfigDocument.Empty();
        try
        {
            var doc = JsonSerializer.Deserialize<EmulatorLayeredConfigDocument>(json, JsonOptions);
            if (doc is null) return EmulatorLayeredConfigDocument.Empty();
            return new EmulatorLayeredConfigDocument(
                new Dictionary<string, EmulatorLayerValues>(doc.Profiles ?? [], StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, EmulatorLayerValues>(doc.Systems ?? [], StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, EmulatorLayerValues>(doc.Games ?? [], StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return EmulatorLayeredConfigDocument.Empty();
        }
    }

    public static string Serialize(EmulatorLayeredConfigDocument document) =>
        JsonSerializer.Serialize(document, JsonOptions);

    public static EmulatorLayeredConfigDocument SetLayer(
        EmulatorLayeredConfigDocument document,
        EmulatorConfigLayerScope scope,
        string scopeKey,
        EmulatorLayerValues values)
    {
        var next = new EmulatorLayeredConfigDocument(
            new Dictionary<string, EmulatorLayerValues>(document.Profiles, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, EmulatorLayerValues>(document.Systems, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, EmulatorLayerValues>(document.Games, StringComparer.OrdinalIgnoreCase));

        var bucket = scope switch
        {
            EmulatorConfigLayerScope.Profile => next.Profiles,
            EmulatorConfigLayerScope.System => next.Systems,
            EmulatorConfigLayerScope.Game => next.Games,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };

        if (values.IsEmpty) bucket.Remove(scopeKey);
        else bucket[scopeKey] = values;
        return next;
    }

    public static EmulatorLayeredConfigDocument RevertLayer(
        EmulatorLayeredConfigDocument document,
        EmulatorConfigLayerScope scope,
        string scopeKey) =>
        SetLayer(document, scope, scopeKey, new EmulatorLayerValues());

    public static ResolvedEmulatorLayerConfiguration Resolve(
        EmulatorLayeredConfigDocument document,
        string? profileKey,
        string? systemKey,
        string? gameKey)
    {
        document.Profiles.TryGetValue(profileKey ?? "", out var prof);
        document.Systems.TryGetValue(systemKey ?? "", out var sys);
        document.Games.TryGetValue(gameKey ?? "", out var game);

        ResolvedLayeredSetting ResolveString(string key, string display, Func<EmulatorLayerValues?, string?> selector)
        {
            var p = Clean(selector(prof));
            var s = Clean(selector(sys));
            var g = Clean(selector(game));
            if (g is not null)
                return new(key, display, g, EmulatorConfigLayerScope.Game,
                    s is not null ? EmulatorConfigLayerScope.System : p is not null ? EmulatorConfigLayerScope.Profile : EmulatorConfigLayerScope.Default,
                    s ?? p);
            if (s is not null)
                return new(key, display, s, EmulatorConfigLayerScope.System,
                    p is not null ? EmulatorConfigLayerScope.Profile : EmulatorConfigLayerScope.Default,
                    p);
            if (p is not null)
                return new(key, display, p, EmulatorConfigLayerScope.Profile, EmulatorConfigLayerScope.Default, null);
            return new(key, display, null, EmulatorConfigLayerScope.Default, null, null);
        }

        ResolvedLayeredSetting ResolveBool(string key, string display, Func<EmulatorLayerValues?, bool?> selector)
        {
            static string? Fmt(bool? v) => v is null ? null : v.Value ? "true" : "false";
            return ResolveString(key, display, l => Fmt(selector(l)));
        }

        var core = ResolveString("core", "Core", l => l?.CorePath);
        var aspect = ResolveString("aspect", "Relación de aspecto", l => l?.AspectRatioMode);
        var fullscreen = ResolveBool("fullscreen", "Pantalla completa", l => l?.EnableFullscreen);
        var controller = ResolveString("controller", "Perfil de mando", l => l?.ControllerMappingProfile);
        var shader = ResolveString("shader", "Shader", l => l?.ShaderPresetPath);

        var effective = new EmulatorLayerValues(
            core.EffectiveValue,
            aspect.EffectiveValue,
            fullscreen.EffectiveValue is null ? null : string.Equals(fullscreen.EffectiveValue, "true", StringComparison.OrdinalIgnoreCase),
            controller.EffectiveValue,
            shader.EffectiveValue);

        return new ResolvedEmulatorLayerConfiguration(effective, [core, aspect, fullscreen, controller, shader]);
    }

    public static EmulatorConfigSyncOptions ToSyncOptions(
        ResolvedEmulatorLayerConfiguration resolved,
        EmulatorConfigSyncOptions? baseOptions = null)
    {
        var opts = baseOptions ?? new EmulatorConfigSyncOptions();
        return opts with
        {
            AspectRatioMode = resolved.Effective.AspectRatioMode ?? opts.AspectRatioMode,
            EnableFullscreen = resolved.Effective.EnableFullscreen ?? opts.EnableFullscreen
        };
    }

    /// <summary>
    /// Applies resolved layered overrides (<c>Profile -&gt; System -&gt; Game</c>) to a launch argument vector
    /// non-destructively (using temporary <c>--appendconfig</c> files for RetroArch and safe CLI flags for standalones).
    /// </summary>
    public static IReadOnlyList<string> ApplyToLaunchArguments(
        EmulatorProfile profile,
        ResolvedEmulatorLayerConfiguration resolved,
        string tempConfigDirectory,
        IReadOnlyList<string> baseArgs,
        string? bezelOverlayCfgPath = null)
    {
        var args = new List<string>(baseArgs);
        var key = (profile.PresetKey ?? "").ToLowerInvariant();
        var eff = resolved.Effective;

        if (key == "retroarch")
        {
            // Core override: replace existing -L <core> or insert before ROM argument
            if (!string.IsNullOrWhiteSpace(eff.CorePath))
            {
                var idx = args.FindIndex(a => string.Equals(a, "-L", StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && idx + 1 < args.Count)
                    args[idx + 1] = eff.CorePath;
                else
                {
                    var insertAt = Math.Max(0, args.Count - 1);
                    args.Insert(insertAt, "-L");
                    args.Insert(insertAt + 1, eff.CorePath);
                }
            }

            if (eff.EnableFullscreen == true && !args.Any(a => a is "-f" or "--fullscreen"))
                args.Insert(0, "-f");
            else if (eff.EnableFullscreen == false)
                args.RemoveAll(a => a is "-f" or "--fullscreen");

            var appendLines = new List<string>();
            if (!string.IsNullOrWhiteSpace(eff.AspectRatioMode))
            {
                var ratioIndex = eff.AspectRatioMode.ToLowerInvariant() switch
                {
                    "4:3" => "0",
                    "16:9" => "1",
                    "integer" => "22",
                    _ => "22"
                };
                appendLines.Add($"aspect_ratio_index = \"{ratioIndex}\"");
            }
            if (!string.IsNullOrWhiteSpace(eff.ShaderPresetPath))
            {
                appendLines.Add("video_shader_enable = \"true\"");
                appendLines.Add($"video_shader = \"{eff.ShaderPresetPath.Replace('\\', '/')}\"");
            }
            if (!string.IsNullOrWhiteSpace(bezelOverlayCfgPath))
            {
                appendLines.Add("input_overlay_enable = \"true\"");
                appendLines.Add($"input_overlay = \"{bezelOverlayCfgPath.Replace('\\', '/')}\"");
                appendLines.Add("input_overlay_opacity = \"1.000000\"");
            }

            if (appendLines.Count > 0)
            {
                Directory.CreateDirectory(tempConfigDirectory);
                var appendFile = Path.Combine(tempConfigDirectory, $"layered-{Guid.NewGuid():N}.cfg");
                File.WriteAllLines(appendFile, appendLines, new System.Text.UTF8Encoding(false));
                var insertAt = Math.Max(0, args.Count - 1);
                args.Insert(insertAt, "--appendconfig");
                args.Insert(insertAt + 1, appendFile);
            }

            return args;
        }

        if (eff.EnableFullscreen == true)
        {
            var flag = key switch
            {
                "duckstation" or "pcsx2" => "-fullscreen",
                "ppsspp" => "--fullscreen",
                _ => null
            };
            if (flag is not null && !args.Contains(flag, StringComparer.OrdinalIgnoreCase))
                args.Insert(0, flag);
        }
        else if (eff.EnableFullscreen == false)
        {
            args.RemoveAll(a => a.Equals("-fullscreen", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--fullscreen", StringComparison.OrdinalIgnoreCase));
        }

        return args;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
