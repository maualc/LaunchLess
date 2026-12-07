using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = "";
    public string? Fallback { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        Loc.T(Key, Fallback);
}

public static class Loc
{
    public static string T(string key, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return fallback ?? "";
        var translated = LocalizationService.TranslateKey(key);
        if (!string.IsNullOrWhiteSpace(translated) && !string.Equals(translated, key, StringComparison.Ordinal))
            return translated;
        return fallback ?? key;
    }

    public static void SetLanguage(string? languageCode)
    {
        _ = LocalizationService.SetLanguage(languageCode);
    }
}
