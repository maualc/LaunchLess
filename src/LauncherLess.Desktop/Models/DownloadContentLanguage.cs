namespace LauncherLess.Desktop.Models;

/// <summary>Content-language codes accepted by the bundled gogdl 1.3.0 language catalog.</summary>
public static class DownloadContentLanguage
{
    private static readonly IReadOnlyDictionary<string, string> Codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["en-US"] = "en-US",
        ["es-ES"] = "es-ES",
        ["pt-PT"] = "pt-PT",
        ["fr-FR"] = "fr-FR",
        ["ru-RU"] = "ru-RU",
        ["de-DE"] = "de-DE",
        ["it-IT"] = "it-IT",
        ["zh-Hans"] = "zh-Hans",
        ["ja-JP"] = "ja-JP"
    };

    public static string DefaultCode => "en-US";
    public static IReadOnlyCollection<string> SupportedCodes => Codes.Values.ToArray();
    public static bool IsSupported(string? code) => code is not null && Codes.ContainsKey(code);

    public static string RequireSupported(string? code) => code is not null && Codes.TryGetValue(code, out var canonical)
        ? canonical
        : throw new InvalidOperationException("El motor de descargas no admite el idioma de contenido seleccionado.");
}
