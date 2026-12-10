using System.Text.Json;
using System.Text.RegularExpressions;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Emulation;

public enum RetroScrapingReviewFilter
{
    All,
    NoMatch,
    MultipleEditions,
    MissingMedia,
    PendingRetry
}

public enum RetroArcadeRelation
{
    Standalone,
    Parent,
    Clone
}

public sealed record RetroRomEditionInfo(
    string CleanTitle,
    string? Region,
    string? Variant,
    string? DiscLabel,
    bool IsHackOrPatch,
    bool IsPrototypeOrBeta);

public sealed record RetroLocalMediaLink(
    string RomPath,
    string? LocalManualPdfPath,
    string? LocalSnapMediaPath);

public sealed record RetroScrapingReviewItem(
    long GameId,
    string RomPath,
    string SystemKey,
    RetroRomEditionInfo Edition,
    RetroArcadeRelation ArcadeRelation,
    string? ArcadeParentName,
    int CandidateCount,
    string? ConfirmedProviderId,
    string? ConfirmedExternalId,
    IReadOnlyList<MetadataImageRole> MissingMediaRoles,
    string? PendingRetryProvider,
    RetroLocalMediaLink? LocalMedia,
    bool HasManualOverride)
{
    public bool HasNoMatch => string.IsNullOrWhiteSpace(ConfirmedExternalId) && CandidateCount == 0;
    public bool HasMultipleEditions => string.IsNullOrWhiteSpace(ConfirmedExternalId) && CandidateCount > 1;
    public bool HasMissingMedia => MissingMediaRoles.Count > 0;
    public bool HasPendingRetry => !string.IsNullOrWhiteSpace(PendingRetryProvider);
}

/// <summary>
/// Cross-platform retro scraping review classifier, edition/region/variant parser, arcade parent/clone separator,
/// pending-retry filter, and local manual/snap linker shared by Windows and Linux.
/// </summary>
public static partial class RetroScrapingReviewService
{
    public const string LocalMediaLinksPreferenceKey = "emulation.localMediaLinks.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> KnownRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "USA", "Europe", "Japan", "World", "Spain", "France", "Germany", "Italy", "UK",
        "USA, Europe", "Japan, USA", "En,Fr,De,Es,It", "EU", "US", "JP"
    };

    public static RetroRomEditionInfo ParseEditionFromFileName(string romFilePath)
    {
        var raw = Path.GetFileNameWithoutExtension(romFilePath ?? "").Trim();
        string? region = null;
        var variants = new List<string>();
        string? disc = null;
        var isHack = false;
        var isProto = false;

        foreach (Match match in TagPattern().Matches(raw))
        {
            var token = match.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(token)) continue;

            if (DiscPattern().IsMatch(token))
            {
                disc ??= token;
            }
            else if (KnownRegions.Contains(token) || RegionTagPattern().IsMatch(token))
            {
                region ??= token;
            }
            else
            {
                if (token.Contains("hack", StringComparison.OrdinalIgnoreCase)
                    || token.Contains("patch", StringComparison.OrdinalIgnoreCase)
                    || token.Contains("translation", StringComparison.OrdinalIgnoreCase)
                    || token.StartsWith("T+", StringComparison.OrdinalIgnoreCase))
                {
                    isHack = true;
                }
                if (token.Contains("proto", StringComparison.OrdinalIgnoreCase)
                    || token.Contains("beta", StringComparison.OrdinalIgnoreCase)
                    || token.Contains("sample", StringComparison.OrdinalIgnoreCase))
                {
                    isProto = true;
                }
                variants.Add(token);
            }
        }

        var clean = TagPattern().Replace(raw, "").Trim();
        clean = MultiSpacePattern().Replace(clean, " ");
        if (string.IsNullOrWhiteSpace(clean)) clean = raw;

        return new RetroRomEditionInfo(
            clean,
            region,
            variants.Count == 0 ? null : string.Join(" · ", variants),
            disc,
            isHack,
            isProto);
    }

    /// <summary>
    /// Returns true when two retro entries represent distinct editions that must NOT be merged automatically
    /// (arcade parent vs clone, hack/patch vs original, prototype vs retail, or distinct regions/revisions).
    /// </summary>
    public static bool ShouldKeepSeparate(RetroScrapingReviewItem a, RetroScrapingReviewItem b)
    {
        if (!string.Equals(a.SystemKey, b.SystemKey, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.ArcadeRelation != b.ArcadeRelation) return true;
        if (a.ArcadeRelation == RetroArcadeRelation.Clone && b.ArcadeRelation == RetroArcadeRelation.Clone
            && !string.Equals(Path.GetFileNameWithoutExtension(a.RomPath), Path.GetFileNameWithoutExtension(b.RomPath), StringComparison.OrdinalIgnoreCase))
            return true;
        if (a.Edition.IsHackOrPatch != b.Edition.IsHackOrPatch) return true;
        if (a.Edition.IsPrototypeOrBeta != b.Edition.IsPrototypeOrBeta) return true;
        if (!string.Equals(a.Edition.Region, b.Edition.Region, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(a.Edition.Variant, b.Edition.Variant, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static IReadOnlyList<RetroScrapingReviewItem> FilterItems(
        IReadOnlyList<RetroScrapingReviewItem> items,
        RetroScrapingReviewFilter filter) => filter switch
    {
        RetroScrapingReviewFilter.NoMatch => items.Where(i => i.HasNoMatch).ToArray(),
        RetroScrapingReviewFilter.MultipleEditions => items.Where(i => i.HasMultipleEditions).ToArray(),
        RetroScrapingReviewFilter.MissingMedia => items.Where(i => i.HasMissingMedia).ToArray(),
        RetroScrapingReviewFilter.PendingRetry => items.Where(i => i.HasPendingRetry).ToArray(),
        _ => items
    };

    /// <summary>Respects Console's motion preferences before animating local video snaps.</summary>
    public static bool ShouldAnimateSnapPreview(string? snapPath, bool highContrast, bool reducedMotion)
    {
        if (highContrast || reducedMotion || string.IsNullOrWhiteSpace(snapPath) || !File.Exists(snapPath))
            return false;
        var ext = Path.GetExtension(snapPath);
        return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<Dictionary<string, RetroLocalMediaLink>> LoadLocalMediaLinksAsync(LibraryStore store, CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(LocalMediaLinksPreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return new Dictionary<string, RetroLocalMediaLink>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = JsonSerializer.Deserialize<List<RetroLocalMediaLink>>(raw, JsonOptions) ?? [];
            var map = new Dictionary<string, RetroLocalMediaLink>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in list)
            {
                if (!string.IsNullOrWhiteSpace(link.RomPath))
                    map[link.RomPath] = link;
            }
            return map;
        }
        catch (JsonException)
        {
            return new Dictionary<string, RetroLocalMediaLink>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static async Task SaveLocalMediaLinkAsync(
        LibraryStore store,
        string romPath,
        string? localManualPdfPath,
        string? localSnapMediaPath,
        CancellationToken ct = default)
    {
        var normalizedRom = Path.GetFullPath(romPath);
        var links = await LoadLocalMediaLinksAsync(store, ct).ConfigureAwait(false);
        var manual = string.IsNullOrWhiteSpace(localManualPdfPath) ? null : Path.GetFullPath(localManualPdfPath);
        var snap = string.IsNullOrWhiteSpace(localSnapMediaPath) ? null : Path.GetFullPath(localSnapMediaPath);

        if (manual is null && snap is null)
            links.Remove(normalizedRom);
        else
            links[normalizedRom] = new RetroLocalMediaLink(normalizedRom, manual, snap);

        await store.SetPreferenceAsync(
            LocalMediaLinksPreferenceKey,
            JsonSerializer.Serialize(links.Values.ToArray(), JsonOptions),
            ct).ConfigureAwait(false);
    }

    [GeneratedRegex(@"[\(\[]([^\)\]]+)[\)\]]")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^(?:Disc|Disk|CD|Side)\s*[A-Za-z0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscPattern();

    [GeneratedRegex(@"^(?:USA|Europe|Japan|World|Spain|France|Germany|Italy|Brazil|Korea|Australia)(?:,\s*(?:USA|Europe|Japan|World|Spain|France|Germany|Italy))*$", RegexOptions.IgnoreCase)]
    private static partial Regex RegionTagPattern();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpacePattern();
}
