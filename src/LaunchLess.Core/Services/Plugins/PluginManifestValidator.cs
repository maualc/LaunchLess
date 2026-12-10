using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.PluginSdk;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record PluginManifestValidationResult(
    bool IsValid,
    PluginManifest? Manifest,
    bool IsApiCompatible,
    string? ErrorMessage);

public static partial class PluginManifestValidator
{
    public const string ManifestFileName = "plugin.json";

    private static readonly HashSet<string> ReservedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "launchless", "steam", "epic", "epicgames", "gog", "xbox", "ea", "ubisoft",
        "rockstar", "battlenet", "amazon", "itch", "retroachievements", "local", "equipo", "emulador"
    };

    private static readonly HashSet<string> AllowedCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "appearance.theme",
        "news.feeds",
        "emulation.systems",
        "emulation.directory",
        "emulation.roms",
        "localization.pack",
        "game.actions",
        "lifecycle.hooks",
        "metadata.provider",
        "offers.provider",
        "achievements.provider",
        "friends.source",
        "library.provider",
        "notifications.publish"
    };

    private static readonly HashSet<string> AllowedLibraryPermissions = new(StringComparer.Ordinal)
    {
        "none", "read", "writeMetadata", "writeCopies"
    };

    private static readonly HashSet<string> AllowedLaunchHooks = new(StringComparer.Ordinal)
    {
        "observe", "preLaunch", "postSession"
    };

    private static readonly HashSet<string> AllowedSettingTypes = new(StringComparer.Ordinal)
    {
        "bool", "text", "secret", "number", "select", "path", "folder"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex PluginIdRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ApiVersionRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    public static PluginManifestValidationResult ParseAndValidate(string json, string? pluginRootDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Invalid("El archivo plugin.json está vacío.");

        PluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json, JsonOptions);
        }
        catch (JsonException error)
        {
            return Invalid($"plugin.json no tiene un formato JSON válido: {error.Message}");
        }

        if (manifest is null)
            return Invalid("No se pudo leer plugin.json.");

        if (manifest.SchemaVersion != 1)
            return Invalid($"schemaVersion {manifest.SchemaVersion} no es compatible (se esperaba 1).");

        if (string.IsNullOrWhiteSpace(manifest.Id) || !PluginIdRegex().IsMatch(manifest.Id))
            return Invalid("El identificador del plugin debe tener entre 3 y 64 caracteres en minúsculas (a-z, 0-9, '.', '_', '-').");

        if (IsReservedId(manifest.Id))
            return Invalid($"El identificador '{manifest.Id}' está reservado para proveedores integrados de LaunchLess.");

        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Trim().Length > 80)
            return Invalid("El nombre del plugin es obligatorio y no puede superar 80 caracteres.");

        if (string.IsNullOrWhiteSpace(manifest.Version) || !SemVerRegex().IsMatch(manifest.Version.Trim()))
            return Invalid("La versión del plugin debe usar formato semántico (por ejemplo, 1.0.0).");

        if (string.IsNullOrWhiteSpace(manifest.Author) || manifest.Author.Trim().Length > 80)
            return Invalid("El autor del plugin es obligatorio.");

        if (string.IsNullOrWhiteSpace(manifest.Description) || manifest.Description.Trim().Length > 500)
            return Invalid("La descripción del plugin es obligatoria (máximo 500 caracteres).");

        if (string.IsNullOrWhiteSpace(manifest.ApiVersion) || !ApiVersionRegex().IsMatch(manifest.ApiVersion.Trim()))
            return Invalid("apiVersion debe tener formato major.minor (por ejemplo, 1.0).");

        var apiMatch = ApiVersionRegex().Match(manifest.ApiVersion.Trim());
        var major = int.Parse(apiMatch.Groups["major"].Value);
        var isApiCompatible = major == PluginSdkConstants.ApiMajorVersion;
        string? compatibilityError = isApiCompatible
            ? null
            : $"Este plugin requiere API v{manifest.ApiVersion}, pero LaunchLess soporta API v{PluginSdkConstants.ApiVersion}.";

        if (!string.IsNullOrWhiteSpace(manifest.Homepage)
            && (!Uri.TryCreate(manifest.Homepage, UriKind.Absolute, out var homepageUri) || homepageUri.Scheme != Uri.UriSchemeHttps))
            return Invalid("homepage debe ser una URL HTTPS válida.");

        foreach (var capability in manifest.DeclaredCapabilities)
        {
            if (!AllowedCapabilities.Contains(capability))
                return Invalid($"La capacidad '{capability}' no es reconocida por esta versión de LaunchLess.");
        }

        var permissions = manifest.EffectivePermissions;
        if (!AllowedLibraryPermissions.Contains(permissions.Library))
            return Invalid($"Permiso de biblioteca no válido: '{permissions.Library}'.");

        foreach (var hook in permissions.LaunchHooks)
        {
            if (!AllowedLaunchHooks.Contains(hook))
                return Invalid($"Permiso de lanzamiento no válido: '{hook}'.");
        }

        foreach (var host in permissions.AllowedNetworkHosts)
        {
            if (!IsValidNetworkHost(host))
                return Invalid($"Host de red no válido en permisos: '{host}'. Usa dominios concretos sin comodines.");
        }

        if (manifest.Kind == PluginKind.DotNet)
        {
            if (string.IsNullOrWhiteSpace(manifest.EntryAssembly) || !manifest.EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return Invalid("Un plugin .NET debe declarar un entryAssembly terminado en .dll.");
            if (string.IsNullOrWhiteSpace(manifest.EntryType))
                return Invalid("Un plugin .NET debe declarar entryType.");
            if (!IsSafeRelativePath(manifest.EntryAssembly))
                return Invalid("entryAssembly debe ser una ruta relativa dentro de la carpeta del plugin.");
            if (pluginRootDirectory is not null)
            {
                var assemblyPath = ResolveContainedPath(pluginRootDirectory, manifest.EntryAssembly);
                if (assemblyPath is null || !File.Exists(assemblyPath))
                    return Invalid($"No se encontró el ensamblado declarado: '{manifest.EntryAssembly}'.");
            }
        }

        var contributions = manifest.EffectiveContributions;
        if (contributions.SettingsSchema is not null)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in contributions.SettingsSchema)
            {
                if (string.IsNullOrWhiteSpace(field.Key) || !KeyRegex().IsMatch(field.Key))
                    return Invalid($"Clave de ajuste no válida: '{field.Key}'.");
                if (!seenKeys.Add(field.Key))
                    return Invalid($"Clave de ajuste duplicada: '{field.Key}'.");
                if (string.IsNullOrWhiteSpace(field.Label))
                    return Invalid($"El ajuste '{field.Key}' requiere una etiqueta.");
                if (!AllowedSettingTypes.Contains(field.Type))
                    return Invalid($"Tipo de ajuste no válido '{field.Type}' en '{field.Key}'.");
            }
        }

        if (contributions.GameActions is not null)
        {
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var action in contributions.GameActions)
            {
                if (string.IsNullOrWhiteSpace(action.Id) || !KeyRegex().IsMatch(action.Id))
                    return Invalid($"Identificador de acción no válido: '{action.Id}'.");
                if (!seenIds.Add(action.Id))
                    return Invalid($"Identificador de acción duplicado: '{action.Id}'.");
                if (string.IsNullOrWhiteSpace(action.Label))
                    return Invalid($"La acción '{action.Id}' requiere una etiqueta.");
                if (string.IsNullOrWhiteSpace(action.UrlTemplate)
                    || !action.UrlTemplate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return Invalid($"La acción '{action.Id}' debe usar una plantilla URL https://.");
            }
        }

        foreach (var relative in (contributions.Themes ?? [])
            .Concat(contributions.NewsFeeds ?? [])
            .Concat(contributions.EmulationSystems ?? [])
            .Concat(contributions.Localizations?.Values ?? []))
        {
            if (!IsSafeRelativePath(relative))
                return Invalid($"Ruta de recurso fuera del paquete del plugin: '{relative}'.");
        }

        return new PluginManifestValidationResult(true, manifest, isApiCompatible, compatibilityError);
    }

    public static bool IsReservedId(string id) =>
        ReservedIds.Contains(id) || id.StartsWith("launchless.", StringComparison.OrdinalIgnoreCase);

    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var trimmed = relativePath.Trim();
        if (Path.IsPathRooted(trimmed) || trimmed.Contains(':') || trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
            return false;
        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && segments.All(segment => segment is not "." and not "..");
    }

    public static string? ResolveContainedPath(string rootDirectory, string relativePath)
    {
        if (!IsSafeRelativePath(relativePath)) return null;
        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = relativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison)) return null;
        if (!OperatingSystem.IsLinux()) return full;

        var current = root;
        if (new DirectoryInfo(current).LinkTarget is not null) return null;
        foreach (var segment in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (new FileInfo(current).LinkTarget is not null) return null;
        }
        return full;
    }

    public static bool IsValidNetworkHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var trimmed = host.Trim();
        if (trimmed.Contains('*') || trimmed.Contains('/') || trimmed.Contains(':') || trimmed.Contains(' '))
            return false;
        if (Uri.CheckHostName(trimmed) != UriHostNameType.Dns) return false;
        return !string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('.');
    }

    public static string SerializePermissionsFingerprint(PluginPermissions permissions, PluginKind kind)
    {
        var normalized = new
        {
            kind = kind.ToString(),
            library = permissions.Library,
            launch = permissions.LaunchHooks.OrderBy(item => item, StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray(),
            networkHosts = permissions.AllowedNetworkHosts.Select(h => h.Trim().ToLowerInvariant()).OrderBy(h => h, StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray(),
            notifications = permissions.Notifications,
            secrets = permissions.Secrets,
            externalProcess = permissions.ExternalProcess
        };
        return JsonSerializer.Serialize(normalized);
    }

    public static IReadOnlyList<string> DescribePermissions(PluginManifest manifest)
    {
        var lines = new List<string>();
        var p = manifest.EffectivePermissions;
        if (manifest.Kind == PluginKind.DotNet)
            lines.Add(LocalizationService.TranslateKey("PluginsPermDotNet"));
        if (p.Library == "read")
            lines.Add(LocalizationService.TranslateKey("PluginsPermLibraryRead"));
        else if (p.Library == "writeMetadata")
            lines.Add(LocalizationService.TranslateKey("PluginsPermLibraryMetadata"));
        else if (p.Library == "writeCopies")
            lines.Add(LocalizationService.TranslateKey("PluginsPermLibraryCopies"));
        if (p.LaunchHooks.Contains("observe", StringComparer.Ordinal))
            lines.Add(LocalizationService.TranslateKey("PluginsPermLaunchObserve"));
        if (p.LaunchHooks.Contains("preLaunch", StringComparer.Ordinal))
            lines.Add(LocalizationService.TranslateKey("PluginsPermLaunchPre"));
        if (p.LaunchHooks.Contains("postSession", StringComparer.Ordinal))
            lines.Add(LocalizationService.TranslateKey("PluginsPermLaunchPost"));
        if (p.AllowedNetworkHosts.Count > 0)
            lines.Add(LocalizationService.FormatKey("PluginsPermNetwork", string.Join(", ", p.AllowedNetworkHosts)));
        if (p.Notifications)
            lines.Add(LocalizationService.TranslateKey("PluginsPermNotifications"));
        if (p.Secrets)
            lines.Add(LocalizationService.TranslateKey("PluginsPermSecrets"));
        if (p.ExternalProcess)
            lines.Add(LocalizationService.TranslateKey("PluginsPermExternalProcess"));
        if (lines.Count == 0)
            lines.Add(LocalizationService.TranslateKey("PluginsPermNone"));
        return lines;
    }

    private static PluginManifestValidationResult Invalid(string message) =>
        new(false, null, false, message);
}
