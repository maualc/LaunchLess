using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// Discovers user-provided local PDF manuals alongside ROM folders (Manuals/ subfolder or matching filename).
/// Never scrapes or downloads copyrighted manual repositories.
/// </summary>
public static class RomManualService
{
    public static string? FindLocalManualPdf(string romPath, string? gameTitle = null, string? explicitManualPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitManualPath) && File.Exists(explicitManualPath))
            return Path.GetFullPath(explicitManualPath);

        if (string.IsNullOrWhiteSpace(romPath)) return null;
        var romDir = Path.GetDirectoryName(romPath);
        if (string.IsNullOrWhiteSpace(romDir) || !Directory.Exists(romDir)) return null;

        var romStem = Path.GetFileNameWithoutExtension(romPath) ?? "";
        var (cleanTitle, _, _) = RomTitleCleaner.ParseFileName(romPath);
        var candidateNames = new[] { romStem, gameTitle ?? "", cleanTitle }
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] searchDirs =
        [
            romDir,
            Path.Combine(romDir, "Manuals"),
            Path.Combine(romDir, "manuals"),
            Path.Combine(Directory.GetParent(romDir)?.FullName ?? romDir, "Manuals")
        ];

        foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var stem in candidateNames)
            {
                var exact = Path.Combine(dir, stem + ".pdf");
                if (File.Exists(exact)) return Path.GetFullPath(exact);
            }

            try
            {
                var pdfs = Directory.EnumerateFiles(dir, "*.pdf", SearchOption.TopDirectoryOnly).ToArray();
                foreach (var pdf in pdfs)
                {
                    var pdfClean = RomTitleCleaner.ParseFileName(pdf).CleanTitle;
                    if (candidateNames.Any(c => string.Equals(c, pdfClean, StringComparison.OrdinalIgnoreCase)))
                        return Path.GetFullPath(pdf);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("RomManualService", $"Could not scan manuals directory '{dir}'", ex);
            }
        }

        return null;
    }
}
