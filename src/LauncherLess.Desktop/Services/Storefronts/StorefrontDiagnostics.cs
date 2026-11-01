using System.Diagnostics;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Services.Storefronts;

internal static class StorefrontDiagnostics
{
    public static string Report(string provider, string stage, Exception error)
    {
        var failure = error.GetBaseException();
        var code = $"{failure.GetType().Name} 0x{failure.HResult:X8}";
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "Logs", "storefront-error.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Keep method names only: exception messages and URLs may contain authentication data.
            var frames = new StackTrace(failure).GetFrames().Select(frame => frame.GetMethod())
                .Where(method => method is not null).Select(method => method!.DeclaringType?.FullName + "." + method.Name);
            File.WriteAllText(path, $"{DateTimeOffset.UtcNow:O} {provider} {stage} {code}" + Environment.NewLine + string.Join(Environment.NewLine, frames));
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
        return LocalizationService.Format("No se pudo abrir {0} ({1}). Pulsa Inicio o Recargar para reintentar.", provider, code);
    }
}
