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

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
