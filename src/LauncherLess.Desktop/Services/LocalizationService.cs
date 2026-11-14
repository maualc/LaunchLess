using System.Globalization;
using System.Collections.Concurrent;
using System.Reflection;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

public sealed record LanguageOption(string Code, string NativeName);
public sealed class LocalizedOption(string id, string label) : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; } = id;
    public string Label { get; private set; } = label;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void RefreshLabel(string label)
    {
        if (Label == label) return;
        Label = label;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Label)));
    }
}

public static class LocalizationService
{
    public const string PreferenceKey = "ui.language";
    private const string ResourceBaseName = "LauncherLess.Desktop.Resources.Strings";
    private static readonly ResourceManager Resources = new(ResourceBaseName, typeof(LocalizationService).Assembly);
    private static readonly IReadOnlyList<CompiledTemplate> Templates = LoadTemplates();
    private static readonly ConcurrentDictionary<(string Culture, string Source), string> TranslationCache = new();
    private const int MaximumCachedTranslations = 8192;
    private static readonly IReadOnlyDictionary<string, string> Cultures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["en-US"] = "English",
        ["es-ES"] = "Español"
    };

    private static readonly IReadOnlyList<LanguageOption> Supported = Cultures
        .Select(pair => new LanguageOption(pair.Key, pair.Value))
        .ToArray();
    private static CultureInfo _providerCulture = CultureInfo.CurrentCulture;
    private static RegionInfo _providerRegion = ResolveRegion(CultureInfo.CurrentCulture);

    public static event EventHandler? LanguageChanged;

    public static IReadOnlyList<LanguageOption> Languages => Supported;
    public static string CurrentCode { get; private set; } = "en-US";
    public static string SteamLanguage => CurrentCode == "es-ES" ? "spanish" : "english";
    public static CultureInfo ProviderCulture => _providerCulture;
    public static RegionInfo ProviderRegion => _providerRegion;

    public static string NormalizeCode(string? code) => Cultures.ContainsKey(code ?? "") ? code! : "en-US";

    public static string SetLanguage(string? code, CultureInfo? providerCulture = null)
    {
        if (providerCulture is not null)
        {
            _providerCulture = providerCulture;
            _providerRegion = ResolveRegion(providerCulture);
        }
        var previous = CurrentCode;
        CurrentCode = NormalizeCode(code);
        var uiCulture = CultureInfo.GetCultureInfo(CurrentCode);
        CultureInfo.CurrentCulture = ProviderCulture;
        CultureInfo.CurrentUICulture = uiCulture;
        CultureInfo.DefaultThreadCurrentCulture = ProviderCulture;
        CultureInfo.DefaultThreadCurrentUICulture = uiCulture;
        if (!string.Equals(previous, CurrentCode, StringComparison.OrdinalIgnoreCase)) LanguageChanged?.Invoke(null, EventArgs.Empty);
        return CurrentCode;
    }

    public static string Translate(string source)
    {
        if (string.IsNullOrEmpty(source)) return source;
        // Async work can resume under a culture captured before the user changed
        // languages. CurrentCode is the authoritative UI selection.
        var culture = CultureInfo.GetCultureInfo(CurrentCode);
        var cacheKey = (culture.Name, source);
        if (TranslationCache.TryGetValue(cacheKey, out var cached)) return cached;
        var translated = TranslateCore(source, culture);
        // Bound memory use even when user titles or server messages contain unique text.
        if (source.Length <= 1024 && TranslationCache.Count < MaximumCachedTranslations)
            TranslationCache.TryAdd(cacheKey, translated);
        return translated;
    }

    public static string TranslateKey(string key) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(CurrentCode)) ?? key;

    public static string FormatKey(string key, params object?[] arguments) =>
        string.Format(CultureInfo.GetCultureInfo(CurrentCode), TranslateKey(key), arguments);

    private static string TranslateCore(string source, CultureInfo culture)
    {
        var key = ResourceKey(source);
        if (Resources.GetString(key, culture) is { } exact) return exact;
        if (Resources.GetString(source, culture) is { } named) return named;
        foreach (var template in Templates)
        {
            var match = template.Pattern.Match(source);
            if (!match.Success) continue;
            var format = Resources.GetString(template.Key, culture);
            if (format is null) continue;
            var arguments = template.ArgumentNames.Select(name => (object?)match.Groups[name].Value).ToArray();
            try { return string.Format(culture, format, arguments); }
            catch (FormatException) { return source; }
        }
        return source;
    }

    public static string Format(string sourceTemplate, params object?[] arguments)
    {
        var translated = Translate(sourceTemplate);
        return string.Format(CultureInfo.GetCultureInfo(CurrentCode), translated, arguments);
    }

    public static string ResourceKey(string source) =>
        "T_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant()[..20];

    private static RegionInfo ResolveRegion(CultureInfo culture)
    {
        try { return new RegionInfo(culture.Name); }
        catch (ArgumentException) { return RegionInfo.CurrentRegion; }
    }

    private static IReadOnlyList<CompiledTemplate> LoadTemplates()
    {
        using var stream = typeof(LocalizationService).Assembly.GetManifestResourceStream("LauncherLess.Desktop.Resources.LocalizationTemplates.json");
        if (stream is null) return [];
        var templates = JsonSerializer.Deserialize<string[]>(stream) ?? [];
        return templates
            .Select(CompileTemplate)
            .Where(template => template is not null)
            .Select(template => template!)
            .OrderByDescending(template => template.LiteralLength)
            .ToArray();
    }

    private static CompiledTemplate? CompileTemplate(string source)
    {
        var pattern = new StringBuilder("^");
        var argumentNames = new List<string>();
        var literalLength = 0;
        var offset = 0;
        foreach (Match match in Regex.Matches(source, @"\{(\d+)\}"))
        {
            var literal = source[offset..match.Index];
            pattern.Append(Regex.Escape(literal));
            literalLength += literal.Length;
            var argumentName = "arg" + match.Groups[1].Value;
            pattern.Append("(?<").Append(argumentName).Append(">.*?)");
            argumentNames.Add(argumentName);
            offset = match.Index + match.Length;
        }
        if (argumentNames.Count == 0) return null;
        var trailing = source[offset..];
        pattern.Append(Regex.Escape(trailing)).Append('$');
        literalLength += trailing.Length;
        return new CompiledTemplate(source, ResourceKey(source), new Regex(pattern.ToString(), RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline), argumentNames, literalLength);
    }

    private sealed record CompiledTemplate(string Source, string Key, Regex Pattern, IReadOnlyList<string> ArgumentNames, int LiteralLength);
}
