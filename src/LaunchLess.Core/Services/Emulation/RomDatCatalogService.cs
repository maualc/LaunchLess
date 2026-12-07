using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record DatImportFilterOptions(
    bool ExcludeBios = true,
    bool ExcludeClones = true,
    bool ExcludeNotWorking = true,
    bool ExcludeMahjongCasino = true);

/// <summary>
/// Parses user-provided local Logiqx / No-Intro / Redump XML .dat files and local MAME -listxml output
/// completely offline (zero external downloads).
/// </summary>
public sealed class RomDatCatalogService(LibraryStore store)
{
    public async Task<UserDatSource> ImportDatFileAsync(
        string systemKey,
        string datFilePath,
        DatImportFilterOptions? filter = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(datFilePath) || !File.Exists(datFilePath))
            throw new FileNotFoundException("No se encontró el archivo DAT especificado.", datFilePath);

        filter ??= new DatImportFilterOptions();
        await using var stream = new FileStream(datFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var entries = ParseXmlCatalog(stream, systemKey, filter, ct);
        return await store.SaveUserDatCatalogAsync(systemKey, datFilePath, "LogiqxXml", entries, ct).ConfigureAwait(false);
    }

    public async Task<UserDatSource> ImportFromLocalMameExecutableAsync(
        string mameExecutablePath,
        string systemKey = "arcade",
        DatImportFilterOptions? filter = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mameExecutablePath) || !File.Exists(mameExecutablePath))
            throw new FileNotFoundException("No se encontró el ejecutable de MAME.", mameExecutablePath);

        filter ??= new DatImportFilterOptions();
        var psi = new ProcessStartInfo(mameExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-listxml");

        using var process = Process.Start(psi) ?? throw new IOException("No se pudo ejecutar MAME -listxml.");
        var errDrain = process.StandardError.ReadToEndAsync(ct);
        var entries = ParseXmlCatalog(process.StandardOutput.BaseStream, systemKey, filter, ct);
        await Task.WhenAll(errDrain, process.WaitForExitAsync(ct)).ConfigureAwait(false);
        return await store.SaveUserDatCatalogAsync(systemKey, mameExecutablePath + "#listxml", "MameListXml", entries, ct).ConfigureAwait(false);
    }

    public static IReadOnlyList<UserDatEntry> ParseXmlCatalog(
        Stream xmlStream,
        string systemKey,
        DatImportFilterOptions? filter = null,
        CancellationToken ct = default)
    {
        filter ??= new DatImportFilterOptions();
        var sys = systemKey.Trim().ToLowerInvariant();
        var entries = new List<UserDatEntry>();

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreWhitespace = true,
            IgnoreComments = true
        };

        using var reader = XmlReader.Create(xmlStream, settings);
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!reader.Name.Equals("game", StringComparison.OrdinalIgnoreCase)
                && !reader.Name.Equals("machine", StringComparison.OrdinalIgnoreCase))
                continue;

            var nameAttr = reader.GetAttribute("name") ?? "";
            var cloneOf = reader.GetAttribute("cloneof") ?? "";
            var isBios = string.Equals(reader.GetAttribute("isbios"), "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reader.GetAttribute("isdevice"), "yes", StringComparison.OrdinalIgnoreCase)
                || nameAttr.Contains("[BIOS]", StringComparison.OrdinalIgnoreCase);
            var isClone = !string.IsNullOrWhiteSpace(cloneOf);
            var isWorking = true;
            string description = nameAttr;
            string romName = nameAttr;
            string crc = "", md5 = "", sha1 = "";

            if (!reader.IsEmptyElement)
            {
                using var sub = reader.ReadSubtree();
                var elem = XElement.Load(sub);
                var descEl = elem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("description", StringComparison.OrdinalIgnoreCase));
                if (descEl is not null && !string.IsNullOrWhiteSpace(descEl.Value))
                    description = descEl.Value.Trim();

                var driverEl = elem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("driver", StringComparison.OrdinalIgnoreCase));
                var status = driverEl?.Attribute("status")?.Value ?? "";
                if (status.Equals("preliminary", StringComparison.OrdinalIgnoreCase))
                    isWorking = false;

                var romEl = elem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("rom", StringComparison.OrdinalIgnoreCase));
                if (romEl is not null)
                {
                    var rName = romEl.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(rName)) romName = rName;
                    crc = (romEl.Attribute("crc")?.Value ?? "").Trim().ToLowerInvariant();
                    md5 = (romEl.Attribute("md5")?.Value ?? "").Trim().ToLowerInvariant();
                    sha1 = (romEl.Attribute("sha1")?.Value ?? "").Trim().ToLowerInvariant();
                }
            }

            if (string.IsNullOrWhiteSpace(description)) continue;
            if (filter.ExcludeBios && isBios) continue;
            if (filter.ExcludeClones && isClone) continue;
            if (filter.ExcludeNotWorking && !isWorking) continue;
            if (filter.ExcludeMahjongCasino && IsMahjongOrCasino(nameAttr, description)) continue;

            entries.Add(new UserDatEntry(
                0,
                sys,
                string.IsNullOrWhiteSpace(nameAttr) ? romName : nameAttr,
                description,
                crc,
                md5,
                sha1,
                isBios,
                isClone,
                isWorking,
                cloneOf));
        }

        return entries;
    }

    private static readonly string[] MahjongCasinoKeywords =
    [
        "mahjong", "majong", "hanafuda", "pachinko", "pachislot",
        "casino", "poker", "blackjack", "roulette", "baccarat", "slot machine", "fruit machine"
    ];

    public static bool IsMahjongOrCasino(string? romName, string? description)
    {
        var combined = $"{romName} {description}";
        foreach (var kw in MahjongCasinoKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool MatchesAnyExclusion(string filePath, IReadOnlyList<RomFolderExclusion> exclusions)
    {
        if (exclusions.Count == 0) return false;
        var fileName = Path.GetFileName(filePath);
        foreach (var ex in exclusions)
        {
            if (!ex.IsEnabled || string.IsNullOrWhiteSpace(ex.Pattern)) continue;
            try
            {
                if (ex.IsRegex)
                {
                    if (Regex.IsMatch(filePath, ex.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)))
                        return true;
                }
                else
                {
                    var regexPattern = "^" + Regex.Escape(ex.Pattern.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    if (Regex.IsMatch(fileName, regexPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50))
                        || Regex.IsMatch(filePath, regexPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)))
                        return true;
                }
            }
            catch (ArgumentException error)
            {
                AppDiagnosticsLog.Warning("RomExclusions", $"Invalid exclusion pattern '{ex.Pattern}'", error);
            }
            catch (RegexMatchTimeoutException error)
            {
                AppDiagnosticsLog.Warning("RomExclusions", $"Exclusion regex timed out '{ex.Pattern}'", error);
            }
        }
        return false;
    }
}
