using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record MultiDiscGroup(
    RomScanCandidate PrimaryCandidate,
    IReadOnlyList<RomScanCandidate> AllDiscs);

/// <summary>
/// Groups multi-disc ROM candidates into single logical games and generates non-destructive .m3u playlists
/// without renaming or moving the user's original ROM files.
/// </summary>
public static class RomMultiDiscService
{
    public static IReadOnlyList<MultiDiscGroup> GroupMultiDiscCandidates(IReadOnlyList<RomScanCandidate> candidates)
    {
        var result = new List<MultiDiscGroup>();
        var grouped = new Dictionary<(string Dir, string SystemKey, string GroupKey), List<RomScanCandidate>>();
        var singles = new List<RomScanCandidate>();

        foreach (var candidate in candidates)
        {
            if (candidate.DiscNumber is null || string.IsNullOrWhiteSpace(candidate.DiscGroupKey)
                || candidate.RomPath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
            {
                singles.Add(candidate);
                continue;
            }

            var dir = Path.GetDirectoryName(candidate.RomPathNormalized) ?? "";
            var key = (dir, candidate.SystemKey.ToLowerInvariant(), candidate.DiscGroupKey.ToLowerInvariant());
            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
            }
            list.Add(candidate);
        }

        foreach (var single in singles)
            result.Add(new MultiDiscGroup(single, [single]));

        foreach (var discs in grouped.Values)
        {
            var ordered = discs.OrderBy(d => d.DiscNumber ?? int.MaxValue)
                .ThenBy(d => d.OriginalFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var primary = ordered.FirstOrDefault(d => !d.IsRetired) ?? ordered[0];
            result.Add(new MultiDiscGroup(primary, ordered));
        }

        return result;
    }

    /// <summary>
    /// Generates a non-destructive .m3u playlist alongside the disc images using relative paths.
    /// Does not modify, rename, or move any original ROM file.
    /// </summary>
    public static async Task<string> GenerateM3uPlaylistAsync(
        string gameTitle,
        IReadOnlyList<RomDiscEntry> discs,
        bool overwrite = false,
        CancellationToken ct = default)
    {
        if (discs.Count < 2)
            throw new InvalidOperationException("Se necesitan al menos 2 discos para generar una lista .m3u.");

        var ordered = discs.OrderBy(d => d.DiscNumber).ToArray();
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(ordered[0].DiscPath))
            ?? throw new InvalidOperationException("No se pudo resolver la carpeta de los discos.");

        var safeTitle = SanitizeFileName(string.IsNullOrWhiteSpace(gameTitle) ? "MultiDiscGame" : gameTitle);
        var m3uPath = Path.Combine(baseDir, safeTitle + ".m3u");

        if (!overwrite && File.Exists(m3uPath))
            return m3uPath;

        var lines = new List<string>(ordered.Length);
        foreach (var disc in ordered)
        {
            var fullDisc = Path.GetFullPath(disc.DiscPath);
            var relative = Path.GetRelativePath(baseDir, fullDisc);
            lines.Add(relative);
        }

        await File.WriteAllLinesAsync(m3uPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        return m3uPath;
    }

    public static string ResolveDiscLaunchPath(string defaultRomPath, IReadOnlyList<RomDiscEntry> discs, int? preferredDiscNumber)
    {
        if (discs.Count == 0) return defaultRomPath;
        var existingM3u = discs.Select(d => d.M3uPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (preferredDiscNumber is null && !string.IsNullOrWhiteSpace(existingM3u))
            return existingM3u;

        if (preferredDiscNumber is { } discNum)
        {
            var exact = discs.FirstOrDefault(d => d.DiscNumber == discNum && File.Exists(d.DiscPath));
            if (exact is not null) return exact.DiscPath;
        }

        var first = discs.OrderBy(d => d.DiscNumber).FirstOrDefault(d => File.Exists(d.DiscPath));
        return first?.DiscPath ?? defaultRomPath;
    }

    public static IReadOnlyList<RomDiscEntry> ToDiscEntries(long gameCopyId, IReadOnlyList<RomScanCandidate> discs, string m3uPath = "") =>
        discs.OrderBy(d => d.DiscNumber ?? 1)
            .Select((d, idx) => new RomDiscEntry(
                0,
                gameCopyId,
                d.DiscNumber ?? (idx + 1),
                d.RomPath,
                LibraryStore.NormalizeRomPath(d.RomPath),
                $"Disc {d.DiscNumber ?? (idx + 1)}",
                m3uPath))
            .ToArray();

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        var result = sb.ToString().Trim(' ', '.');
        return string.IsNullOrWhiteSpace(result) ? "MultiDiscGame" : result;
    }
}
