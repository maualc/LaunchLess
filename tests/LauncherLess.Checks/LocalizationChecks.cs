using LauncherLess.Desktop.Services;
using System.Collections;
using System.Globalization;
using System.Resources;

internal static partial class Program
{
    private static readonly string[] SupportedUiLanguages =
        ["en-US", "es-ES", "pt-PT", "fr-FR", "ru-RU", "de-DE", "it-IT", "zh-CN", "ja-JP"];

    private static void RunLocalizationChecks()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        var previousDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        var previousLanguage = LocalizationService.CurrentCode;
        var previousProviderCulture = LocalizationService.ProviderCulture;
        try
        {
            Check(LocalizationService.Languages.Select(language => language.Code).SequenceEqual(SupportedUiLanguages),
                "Idiomas admitidos y orden del selector");
            Check(LocalizationService.NormalizeCode("not-a-culture") == "en-US", "Idioma inválido vuelve a inglés");

            var resources = new ResourceManager("LauncherLess.Desktop.Resources.Strings", typeof(LocalizationService).Assembly);
            var neutral = resources.GetResourceSet(CultureInfo.GetCultureInfo("en-US"), true, true)
                ?? throw new InvalidOperationException("No se encontró el catálogo inglés base.");
            var neutralKeys = ResourceKeys(neutral);
            foreach (var code in SupportedUiLanguages.Skip(1))
            {
                var localized = resources.GetResourceSet(CultureInfo.GetCultureInfo(code), true, false);
                Check(localized is not null, $"Existe el satélite {code}");
                Check(ResourceKeys(localized!).SetEquals(neutralKeys), $"El catálogo {code} contiene las mismas claves que inglés");
            }

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
            LocalizationService.SetLanguage("fr-FR", CultureInfo.GetCultureInfo("de-DE"));
            Check(CultureInfo.CurrentUICulture.Name == "fr-FR", "La lengua de interfaz cambia al iniciar");
            Check(CultureInfo.CurrentCulture.Name == "es-ES", "La lengua de interfaz no cambia el formato regional");
            Check(LocalizationService.ProviderCulture.Name == "de-DE", "La lengua del proveedor se mantiene independiente");

            foreach (var code in SupportedUiLanguages)
            {
                LocalizationService.SetLanguage(code, CultureInfo.GetCultureInfo("en-US"));
                var result = LocalizationService.Translate("Consulta el estado de sincronización en Conexiones.");
                Check(!string.IsNullOrWhiteSpace(result) && !result.StartsWith("T_", StringComparison.Ordinal),
                    $"El catálogo {code} resuelve una etiqueta");
                if (code != "es-ES") Check(result != "Consulta el estado de sincronización en Conexiones.", $"La etiqueta está traducida a {code}");

                var dynamic = LocalizationService.Translate("Resultados para «Portal 2»");
                Check(dynamic.Contains("Portal 2", StringComparison.Ordinal), $"La plantilla dinámica conserva el valor en {code}");

                var duration = LauncherLess.Desktop.Models.Game.FormatDuration(3660);
                if (code == "ru-RU") Check(duration.Contains("ч", StringComparison.Ordinal), "Las horas usan la unidad rusa");
                if (code == "zh-CN") Check(duration.Contains("小时", StringComparison.Ordinal), "Las horas usan la unidad china");
                if (code == "ja-JP") Check(duration.Contains("時間", StringComparison.Ordinal), "Las horas usan la unidad japonesa");
            }

            LocalizationService.SetLanguage("en-US", CultureInfo.GetCultureInfo("fr-FR"));
            Check(LocalizationService.Translate("LauncherLess custom value") == "LauncherLess custom value", "Texto sin catálogo conserva el original");
            Check(LocalizationService.ProviderCulture.Name == "fr-FR", "La cultura del proveedor se conserva al cambiar la interfaz");
        }
        finally
        {
            LocalizationService.SetLanguage(previousLanguage, previousProviderCulture);
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUiCulture;
        }
    }

    private static HashSet<string> ResourceKeys(ResourceSet set)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var iterator = set.GetEnumerator();
        while (iterator.MoveNext())
            if (iterator.Key is string key) keys.Add(key);
        return keys;
    }
}
