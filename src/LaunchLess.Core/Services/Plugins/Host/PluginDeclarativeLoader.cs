using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Models.Plugins;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record ResolvedPluginGameAction(
    string PluginId,
    string PluginName,
    string ActionId,
    string Label,
    Uri TargetUri);

internal sealed record DeclarativePluginContributionsSnapshot(
    IReadOnlyList<AppearanceTheme> Themes,
    IReadOnlyList<NewsFeedSource> NewsFeeds,
    IReadOnlyList<EmulationSystemDefinition> EmulationSystems,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Localizations,
    IReadOnlyList<(string PluginId, string PluginName, PluginDeclarativeAction Action)> GameActions);

internal static partial class PluginDeclarativeLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    public static DeclarativePluginContributionsSnapshot LoadEnabled(IEnumerable<InstalledPluginRecord> enabledPlugins)
    {
        var themes = new List<AppearanceTheme>();
        var feeds = new List<NewsFeedSource>();
        var systems = new List<EmulationSystemDefinition>();
        var localizations = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var actions = new List<(string, string, PluginDeclarativeAction)>();

        foreach (var plugin in enabledPlugins)
        {
            var contrib = plugin.Manifest.EffectiveContributions;

            if (contrib.Themes is not null)
                LoadThemes(plugin, contrib.Themes, themes);

            if (contrib.NewsFeeds is not null)
                LoadNewsFeeds(plugin, contrib.NewsFeeds, feeds);

            if (contrib.EmulationSystems is not null)
                LoadEmulationSystems(plugin, contrib.EmulationSystems, systems);

            if (contrib.Localizations is not null)
                LoadLocalizations(plugin, contrib.Localizations, localizations);

            if (contrib.GameActions is not null)
            {
                foreach (var action in contrib.GameActions)
                    actions.Add((plugin.Id, plugin.Manifest.Name, action));
            }
        }

        var readOnlyLoc = localizations.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, string>)pair.Value,
            StringComparer.OrdinalIgnoreCase);

        return new DeclarativePluginContributionsSnapshot(themes, feeds, systems, readOnlyLoc, actions);
    }

    public static IReadOnlyList<ResolvedPluginGameAction> ResolveGameActions(
        Game game,
        IEnumerable<(string PluginId, string PluginName, PluginDeclarativeAction Action)> actions)
    {
        var resolved = new List<ResolvedPluginGameAction>();
        var primaryCopy = game.SourceCopies.FirstOrDefault(c => c.IsInstalled) ?? game.SourceCopies.FirstOrDefault();
        var store = primaryCopy?.Store ?? "Equipo";
        var externalId = primaryCopy?.ExternalId ?? "";

        foreach (var (pluginId, pluginName, action) in actions)
        {
            if (action.OnlyInstalled && !game.IsInstalled) continue;
            if (action.Stores is { Count: > 0 }
                && !game.SourceCopies.Any(copy => action.Stores.Contains(copy.Store, StringComparer.OrdinalIgnoreCase)))
                continue;

            var url = action.UrlTemplate
                .Replace("{GameTitle}", Uri.EscapeDataString(game.Title), StringComparison.OrdinalIgnoreCase)
                .Replace("{Store}", Uri.EscapeDataString(store), StringComparison.OrdinalIgnoreCase)
                .Replace("{ExternalId}", Uri.EscapeDataString(externalId), StringComparison.OrdinalIgnoreCase);

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                resolved.Add(new ResolvedPluginGameAction(pluginId, pluginName, action.Id, action.Label, uri));
        }

        return resolved;
    }

    private static void LoadThemes(InstalledPluginRecord plugin, IReadOnlyList<string> relativeFiles, List<AppearanceTheme> target)
    {
        foreach (var relative in relativeFiles)
        {
            var path = PluginManifestValidator.ResolveContainedPath(plugin.InstallDirectory, relative);
            if (path is null || !File.Exists(path)) continue;
            try
            {
                var json = File.ReadAllText(path);
                var items = DeserializeListOrSingle<PluginThemeContribution>(json);
                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name)) continue;
                    if (item.Surface is null || item.Surface.Count != 9) continue;
                    if (item.Surface.Any(c => !HexColorRegex().IsMatch(c)) || !HexColorRegex().IsMatch(item.Accent)) continue;
                    // Ensure readable WCAG text contrast on canvas and surface panels.
                    if (AppearanceThemeCatalog.ContrastRatio(item.Surface[0], item.Surface[5]) < 4.5) continue;
                    if (AppearanceThemeCatalog.ContrastRatio(item.Surface[2], item.Surface[5]) < 4.5) continue;

                    var scopedId = $"plugin.{plugin.Id}.{item.Id.Trim()}";
                    target.Add(new AppearanceTheme(
                        scopedId,
                        item.Name.Trim(),
                        item.Surface.ToArray(),
                        item.Accent,
                        string.IsNullOrWhiteSpace(item.Backdrop) ? "black-stars" : item.Backdrop.Trim()));
                }
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", $"Failed loading theme contribution '{relative}' from {plugin.Id}", error);
            }
        }
    }

    private static void LoadNewsFeeds(InstalledPluginRecord plugin, IReadOnlyList<string> relativeFiles, List<NewsFeedSource> target)
    {
        foreach (var relative in relativeFiles)
        {
            var path = PluginManifestValidator.ResolveContainedPath(plugin.InstallDirectory, relative);
            if (path is null || !File.Exists(path)) continue;
            try
            {
                var json = File.ReadAllText(path);
                var items = DeserializeListOrSingle<PluginNewsFeedContribution>(json);
                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Name) || !NewsFeedService.TryValidateFeedUrl(item.Url, out _)) continue;
                    if (!Enum.TryParse<NewsFeedGroup>(item.Group, ignoreCase: true, out var group))
                        group = NewsFeedGroup.Media;
                    var lang = NewsFeedCatalog.LanguageOf(item.Language);
                    string? site = null;
                    if (!string.IsNullOrWhiteSpace(item.Site) && NewsFeedService.TryValidateFeedUrl(item.Site, out _))
                        site = item.Site.Trim();
                    target.Add(new NewsFeedSource(item.Name.Trim(), item.Url.Trim(), group, lang, IsDefault: false, Site: site));
                }
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", $"Failed loading news feeds '{relative}' from {plugin.Id}", error);
            }
        }
    }

    private static void LoadEmulationSystems(InstalledPluginRecord plugin, IReadOnlyList<string> relativeFiles, List<EmulationSystemDefinition> target)
    {
        foreach (var relative in relativeFiles)
        {
            var path = PluginManifestValidator.ResolveContainedPath(plugin.InstallDirectory, relative);
            if (path is null || !File.Exists(path)) continue;
            try
            {
                var json = File.ReadAllText(path);
                var items = DeserializeListOrSingle<PluginEmulationSystemContribution>(json);
                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.DisplayName)
                        || item.Extensions is null || item.Extensions.Count == 0) continue;
                    var normalizedExts = item.Extensions
                        .Where(ext => !string.IsNullOrWhiteSpace(ext))
                        .Select(ext => ext.Trim().StartsWith('.') ? ext.Trim().ToLowerInvariant() : "." + ext.Trim().ToLowerInvariant())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (normalizedExts.Length == 0) continue;
                    target.Add(new EmulationSystemDefinition(
                        item.Key.Trim().ToLowerInvariant(),
                        item.DisplayName.Trim(),
                        string.IsNullOrWhiteSpace(item.ShortName) ? item.DisplayName.Trim() : item.ShortName.Trim(),
                        Math.Max(0, item.RaConsoleId),
                        normalizedExts,
                        (item.PreferredCores ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToArray(),
                        item.SupportsOpticalDiscs,
                        SupportsPureCSharpHash: false,
                        HashNotes: item.HashNotes ?? $"Aportado por {plugin.Manifest.Name}"));
                }
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", $"Failed loading emulation systems '{relative}' from {plugin.Id}", error);
            }
        }
    }

    private static void LoadLocalizations(
        InstalledPluginRecord plugin,
        IReadOnlyDictionary<string, string> languageFiles,
        Dictionary<string, Dictionary<string, string>> target)
    {
        foreach (var (culture, relative) in languageFiles)
        {
            if (string.IsNullOrWhiteSpace(culture)) continue;
            var path = PluginManifestValidator.ResolveContainedPath(plugin.InstallDirectory, relative);
            if (path is null || !File.Exists(path)) continue;
            try
            {
                var json = File.ReadAllText(path);
                var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
                if (entries is null || entries.Count == 0) continue;
                if (!target.TryGetValue(culture.Trim(), out var bucket))
                {
                    bucket = new Dictionary<string, string>(StringComparer.Ordinal);
                    target[culture.Trim()] = bucket;
                }
                foreach (var (k, v) in entries)
                {
                    if (!string.IsNullOrWhiteSpace(k) && v is not null)
                        bucket[k] = v;
                }
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", $"Failed loading localization '{relative}' from {plugin.Id}", error);
            }
        }
    }

    private static IReadOnlyList<T> DeserializeListOrSingle<T>(string json)
    {
        var trimmed = json.TrimStart();
        if (trimmed.StartsWith('['))
            return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? [];
        var single = JsonSerializer.Deserialize<T>(json, JsonOptions);
        return single is null ? [] : [single];
    }
}
