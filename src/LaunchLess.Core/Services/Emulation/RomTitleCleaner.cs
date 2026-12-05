using System.Globalization;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

public static partial class RomTitleCleaner
{
    public static (string CleanTitle, string DiscGroupKey, int? DiscNumber) ParseFileName(string filePath)
    {
        var rawName = Path.GetFileNameWithoutExtension(filePath)?.Trim() ?? "";
        if (string.IsNullOrEmpty(rawName)) return ("Juego sin título", "", null);

        int? discNumber = null;
        var discMatch = DiscTagRegex().Match(rawName);
        if (discMatch.Success)
        {
            var rawDisc = discMatch.Groups[1].Success ? discMatch.Groups[1].Value : discMatch.Groups[2].Value;
            if (int.TryParse(rawDisc, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedDisc))
                discNumber = parsedDisc;
        }

        // Strip trailing parenthetical/bracketed No-Intro / Redump / TOSEC tags:
        // e.g. "(USA)", "(Europe)", "(En,Fr,De,Es)", "(Rev 1)", "(Disc 1)", "[!]", "[b1]"
        var cleaned = TrailingTagRegex().Replace(rawName, " ");
        cleaned = BracketTagRegex().Replace(cleaned, " ");
        cleaned = UnderscoreCleanupRegex().Replace(cleaned, " ");
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim(' ', '-', '_');

        // Reorder trailing article (", The", ", A", ", An") -> "The ..."
        var articleMatch = TrailingArticleRegex().Match(cleaned);
        if (articleMatch.Success)
        {
            var basePart = cleaned[..articleMatch.Index].Trim();
            var article = articleMatch.Groups[1].Value;
            if (basePart.Length > 0) cleaned = $"{article} {basePart}";
        }

        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = rawName;
        var discGroupKey = NormalizeGroupKey(cleaned);
        return (cleaned, discGroupKey, discNumber);
    }

    private static string NormalizeGroupKey(string title) =>
        NonAlnumRegex().Replace(title.ToLowerInvariant(), "");

    [GeneratedRegex(@"(?:\(\s*(?:Disc|Disk|CD)\s*(\d+)(?:\s*of\s*\d+)?\s*\)|(?:Disc|Disk|CD)\s*(\d+))", RegexOptions.IgnoreCase)]
    private static partial Regex DiscTagRegex();

    [GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial Regex TrailingTagRegex();

    [GeneratedRegex(@"\s*\[[^\]]*\]")]
    private static partial Regex BracketTagRegex();

    [GeneratedRegex(@"_+")]
    private static partial Regex UnderscoreCleanupRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@",\s*(The|A|An)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingArticleRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlnumRegex();
}
