using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services.Media;

/// <summary>
/// Resolves and cleans display titles for local music tracks from embedded audio tags or file names,
/// removing download separators, converter/site advertising, video IDs, quality badges, and subtitle/lyrics boilerplate
/// while preserving artist/title text, numbers, accents, and legitimate musical version markers.
/// </summary>
public static partial class MusicTrackTitleCleaner
{
    public const int MaximumTitleLength = 180;

    private static readonly HashSet<string> KnownDownloaderBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "y2mate", "y2meta", "ytmp3", "ytmp4", "yt1s", "yt2mp3", "yt5s", "ytdlp", "yt-dlp", "youtube-dl",
        "mp3juices", "mp3juice", "mp3paw", "mp3quack", "mp3fy", "mp3skull", "mp3clan", "mp3xd", "mp3pm",
        "mp3download", "mp3downloader", "mp3converter", "mp3snow", "mp3cut", "mp3tag", "onlymp3",
        "savemp3", "getmp3", "tomp3", "freemp3", "myfreemp3", "descargarmp3", "bajarmp3", "savefrom",
        "sfrom", "ssyoutube", "snaptube", "tubemate", "vidmate", "videoder", "flvto", "2conv",
        "x2download", "x2convert", "onlinevideoconverter", "convert2mp3", "clipconverter", "listentoyoutube",
        "vidtomp3", "keepvid", "genyoutube", "notube", "ezmp3", "cnvmp3", "dirpy", "loader",
        "spotidown", "spotifydown", "spotifydownloader", "spotdl", "soundcloudmp3", "tubidy",
        "freemusicdownloads", "freemp3downloads", "ytconverter", "ytdownloader", "bigconverter",
        "byclick", "freemake", "jdownloader", "9xbuddy", "pagalworld", "djpunjab", "musicpleer", "zedge",
        "cobalt"
    };

    private static readonly HashSet<string> CoreNoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        // Subtitles & lyrics
        "sub", "subs", "subtitulado", "subtitulada", "subtitulados", "subtituladas",
        "subtítulos", "subtitulos", "subtitled", "lyrics", "lyric", "letra", "letras",
        "traducida", "traducido", "traducción", "traduccion", "cc",
        // Video / audio boilerplate
        "official", "oficial", "video", "vídeo", "videoclip", "audio", "visualizer", "visualiser",
        "mv", "vevo", "topic", "premiere", "estreno",
        // Quality / bitrate / format
        "hd", "hq", "uhd", "4k", "8k", "1080p", "720p", "480p", "360p", "60fps", "hires", "hi-res",
        "lossless", "kbps", "vbr", "cbr", "mp3", "mp4", "flac", "wav", "m4a", "aac", "ogg", "opus", "wma", "alac",
        "16bit", "24bit", "44.1khz", "48khz", "96khz", "320k", "256k", "192k", "128k", "64k",
        // Converter / downloader
        "converter", "convertidor", "conversor", "downloader", "descargador", "download", "downloads",
        "downloaded", "descarga", "descargas", "descargado", "descargar", "bajar", "bajado",
        "converted", "convertido", "ripped", "rip", "ripper", "youtube", "yt", "promo", "gratis", "free"
    };

    private static readonly HashSet<string> SecondaryNoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        // Languages and modifiers only stripped when paired with a core noise token
        "español", "espanol", "spanish", "inglés", "ingles", "english", "esp", "eng", "es", "en",
        "portugués", "portugues", "portuguese", "français", "francais", "french", "latino", "castellano",
        "music", "música", "musica", "musical", "song", "canción", "cancion", "track", "clip",
        "full", "high", "quality", "alta", "calidad", "auto", "generated", "provided", "gratis", "gratuita",
        "new", "nuevo", "nueva", "online", "web", "site", "page", "página", "pagina",
        // Connectors
        "and", "y", "e", "o", "or", "with", "con", "in", "en", "al", "del", "de", "la", "el", "los", "las",
        "para", "for", "by", "por", "to", "from", "desde", "via", "vía", "on", "at", "the", "a", "sin"
    };

    private static readonly HashSet<string> PreservedDotAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "st", "jr", "sr", "ft", "feat", "vs", "vol", "pt", "no", "prof", "inc", "ltd"
    };

    public static string GetFileNameTitle(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(path);
        return Truncate(NormalizeSingleLine(name));
    }

    public static string? NormalizeCustomTitle(string? customTitle)
    {
        var normalized = NormalizeSingleLine(customTitle);
        return string.IsNullOrEmpty(normalized) ? null : Truncate(normalized);
    }

    public static string ResolveDisplayTitle(
        MusicTrackDisplayNameMode mode,
        string cleanTitle,
        string fileNameTitle,
        string? customTitle)
    {
        var fallback = !string.IsNullOrWhiteSpace(fileNameTitle) ? Truncate(fileNameTitle) : Truncate(cleanTitle);
        var resolvedClean = !string.IsNullOrWhiteSpace(cleanTitle) ? Truncate(cleanTitle) : fallback;
        return mode switch
        {
            MusicTrackDisplayNameMode.FileName => fallback,
            MusicTrackDisplayNameMode.Custom => NormalizeCustomTitle(customTitle) ?? resolvedClean,
            _ => resolvedClean
        };
    }

    public static string ResolveCleanTitle(string path, AudioTrackTags? tags = null)
    {
        var fileNameTitle = GetFileNameTitle(path);
        var resolvedTags = tags ?? AudioTagReader.Read(path);
        var fromTags = ResolveFromTags(resolvedTags);
        if (!string.IsNullOrWhiteSpace(fromTags)) return Truncate(fromTags);

        var cleanedFileName = Clean(fileNameTitle);
        return !string.IsNullOrWhiteSpace(cleanedFileName) ? Truncate(cleanedFileName) : fileNameTitle;
    }

    public static string ResolveFromTags(AudioTrackTags tags)
    {
        var cleanTitle = Clean(tags.Title);
        return string.IsNullOrWhiteSpace(cleanTitle) ? string.Empty : Truncate(cleanTitle);
    }

    public static string Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var text = NormalizeSingleLine(raw);
        if (text.Length == 0) return string.Empty;

        // 1. Decode valid UTF-8 percent-encoded sequences (%20, %C3%B1, etc.) while keeping literal % intact.
        if (text.Contains('%')) text = DecodePercentSequences(text);

        // 2. Strip leftover media file extensions (e.g. "Song.mp3" inside tag or double extension).
        text = StripTrailingMediaExtensions(text);

        // 3. Normalize fullwidth punctuation to standard ASCII equivalents.
        text = NormalizeFullwidthAndDashes(text);

        // 4. Strip bracketed and trailing video IDs before altering underscores/pluses.
        text = StripVideoIds(text);

        // 5. Strip URLs and known/unambiguous website domains.
        text = StripUrlsAndDomains(text);

        // 6. Normalize download separators (_, url-encoded +, scene-style .).
        text = text.Replace('_', ' ');
        text = NormalizePlusSeparators(text);
        text = NormalizeDotSeparators(text);

        // 7. Process bracketed blocks: remove noise/ads/subtitles/lyrics/quality, unwrap decorative brackets.
        text = CleanBracketedBlocks(text);

        // 8. Strip unbracketed downloader/converter ad phrases and noisy leading/trailing segments.
        text = StripInlineDownloaderAds(text);
        text = TrimNoiseSegments(text);

        // 9. Remove emojis, decorative symbols, and non-letter junk while keeping valid title punctuation.
        text = StripDecorativeAndJunkSymbols(text);

        // 10. Second pass in case removing decorative symbols exposed empty brackets or trailing ads/separators.
        text = CleanBracketedBlocks(text);
        text = TrimNoiseSegments(text);
        text = FinalizeSpacingAndPunctuation(text);

        return Truncate(text);
    }

    private static string NormalizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\t' or '\0' or '\u00A0' or '\u200B' or '\uFEFF')
                builder.Append(' ');
            else if (!char.IsControl(ch))
                builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    private static string DecodePercentSequences(string input)
    {
        var builder = new StringBuilder(input.Length);
        var bytes = new List<byte>(16);
        var i = 0;
        while (i < input.Length)
        {
            if (input[i] == '%' && i + 2 < input.Length
                && TryHexValue(input[i + 1], out var hi) && TryHexValue(input[i + 2], out var lo))
            {
                bytes.Clear();
                var start = i;
                while (i + 2 < input.Length && input[i] == '%'
                    && TryHexValue(input[i + 1], out hi) && TryHexValue(input[i + 2], out lo))
                {
                    bytes.Add((byte)((hi << 4) | lo));
                    i += 3;
                }
                try
                {
                    var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    builder.Append(utf8Strict.GetString(bytes.ToArray()));
                }
                catch (DecoderFallbackException)
                {
                    builder.Append(input, start, i - start);
                }
            }
            else
            {
                builder.Append(input[i++]);
            }
        }
        return builder.ToString();
    }

    private static bool TryHexValue(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        value = 0;
        return false;
    }

    private static string StripTrailingMediaExtensions(string text)
    {
        var previous = string.Empty;
        while (!string.Equals(previous, text, StringComparison.Ordinal))
        {
            previous = text;
            text = TrailingMediaExtensionRegex().Replace(text, string.Empty).Trim();
        }
        return text;
    }

    private static string NormalizeFullwidthAndDashes(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '｜' or '¦': builder.Append(" | "); break;
                case '：' or '∶': builder.Append(": "); break;
                case '／': builder.Append('/'); break;
                case '＊': builder.Append(' '); break;
                case '（': builder.Append('('); break;
                case '）': builder.Append(')'); break;
                case '［': builder.Append('['); break;
                case '］': builder.Append(']'); break;
                case '＋': builder.Append('+'); break;
                case '＿': builder.Append('_'); break;
                case '—' or '–' or '―' or '−' or '‐' or '‑': builder.Append('-'); break;
                case '’' or '‘': builder.Append('\''); break;
                default: builder.Append(ch); break;
            }
        }
        return builder.ToString();
    }

    private static string StripVideoIds(string text)
    {
        text = BracketedVideoIdRegex().Replace(text, match =>
        {
            var prefix = match.Groups[1].Value;
            var candidate = match.Groups[2].Value;
            if (!string.IsNullOrEmpty(prefix) || LooksLikeVideoId(candidate))
                return " ";
            return match.Value;
        });

        text = TrailingDashVideoIdRegex().Replace(text, match =>
        {
            var candidate = match.Groups[1].Value;
            return LooksLikeStrictTrailingVideoId(candidate) ? string.Empty : match.Value;
        });

        return text;
    }

    private static bool LooksLikeVideoId(string value)
    {
        if (value.Length != 11) return false;
        var hasDigit = false;
        var hasUpper = false;
        var hasLower = false;
        var hasSymbol = false;
        var caseTransitions = 0;
        var previousCase = 0; // 1 = upper, -1 = lower

        foreach (var ch in value)
        {
            if (ch is >= '0' and <= '9') { hasDigit = true; previousCase = 0; }
            else if (ch is >= 'A' and <= 'Z')
            {
                hasUpper = true;
                if (previousCase == -1) caseTransitions++;
                previousCase = 1;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                hasLower = true;
                if (previousCase == 1) caseTransitions++;
                previousCase = -1;
            }
            else if (ch is '_' or '-') { hasSymbol = true; previousCase = 0; }
            else return false;
        }

        // All digits (e.g. a phone/date) or plain single-case / TitleCase words like "Soundtrack" are not video IDs.
        if (!hasUpper && !hasLower) return false;
        if (hasDigit || hasSymbol) return true;
        return caseTransitions >= 2;
    }

    private static bool LooksLikeStrictTrailingVideoId(string value)
    {
        if (!LooksLikeVideoId(value)) return false;
        var hasDigit = false;
        var hasUpper = false;
        var hasLower = false;
        foreach (var ch in value)
        {
            if (ch is >= '0' and <= '9') hasDigit = true;
            else if (ch is >= 'A' and <= 'Z') hasUpper = true;
            else if (ch is >= 'a' and <= 'z') hasLower = true;
        }
        return hasDigit && hasUpper && hasLower;
    }

    private static string StripUrlsAndDomains(string text)
    {
        text = UrlRegex().Replace(text, " ");
        text = KnownDownloaderDomainRegex().Replace(text, " ");
        text = GenericDomainRegex().Replace(text, " ");
        return text;
    }

    private static string NormalizePlusSeparators(string text)
    {
        if (!text.Contains('+')) return text;

        var plusCount = 0;
        var spaceCount = 0;
        foreach (var ch in text)
        {
            if (ch == '+') plusCount++;
            else if (ch == ' ') spaceCount++;
        }

        var hasStructuralPlus = text.Contains("+-+", StringComparison.Ordinal)
            || text.Contains("+(", StringComparison.Ordinal)
            || text.Contains(")+", StringComparison.Ordinal)
            || text.Contains("+[", StringComparison.Ordinal)
            || text.Contains("]+", StringComparison.Ordinal)
            || text.Contains("+++", StringComparison.Ordinal);

        var urlEncoded = hasStructuralPlus
            || (plusCount >= 3 && spaceCount <= plusCount)
            || (plusCount >= 2 && spaceCount == 0);

        if (urlEncoded)
        {
            const string acDcSentinel = "\uE001ACDC\uE001";
            text = AcPlusDcRegex().Replace(text, acDcSentinel);
            // Keep triple-plus as spaced '+' inside brackets so "(Sub+español+++Lyrics)" tokenizes cleanly,
            // and replace all separator pluses with spaces.
            text = text.Replace("+++", " + ", StringComparison.Ordinal);
            text = text.Replace("++", " ", StringComparison.Ordinal);
            text = text.Replace('+', ' ');
            return text.Replace(acDcSentinel, "AC+DC", StringComparison.Ordinal);
        }

        // Single '+' with no spaces anywhere in the string: convert only if joining regular words,
        // preserving short uppercase tokens like "AC+DC", "C++", "A+", "2+2".
        if (plusCount == 1 && spaceCount == 0)
        {
            var idx = text.IndexOf('+');
            if (idx > 0 && idx < text.Length - 1)
            {
                var left = text[..idx];
                var right = text[(idx + 1)..];
                if (left.Length >= 3 && right.Length >= 3 && left.Any(char.IsLower) && right.Any(char.IsLower))
                    return left + " " + right;
            }
        }

        return text;
    }

    private static string NormalizeDotSeparators(string text)
    {
        if (!text.Contains('.')) return text;
        var trimmed = text.Trim();
        var spaces = trimmed.Count(ch => ch == ' ');
        var interWordDots = InterWordDotRegex().Matches(trimmed).Count;

        // Only treat dots as spaces in scene-style names that don't use spaces (e.g. "Tove.Lo.-.Blood.In.Your.Eyes").
        if (spaces > 0 || interWordDots < 2) return text;

        // Preserve ellipsis ("...") and common abbreviations ("Mr.", "Ft.", "R.E.M.").
        var parts = trimmed.Split('.');
        if (parts.Length < 3) return text;

        var builder = new StringBuilder(trimmed.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i > 0)
            {
                var prev = parts[i - 1];
                var keepDot = (prev.Length == 1 && part.Length == 1 && char.IsLetter(prev[0]) && char.IsLetter(part[0]))
                    || PreservedDotAbbreviations.Contains(prev);
                builder.Append(keepDot ? ". " : " ");
            }
            builder.Append(part);
        }
        return builder.ToString();
    }

    private static string CleanBracketedBlocks(string text)
    {
        // Decorative brackets (【...】, 《...》, 「...」, 『...』, {...}): remove if noise, otherwise unwrap to plain text.
        text = DecorativeBracketRegex().Replace(text, match =>
        {
            var inner = match.Groups[1].Value;
            return IsNoiseBracketContent(inner) ? " " : " " + inner.Trim() + " ";
        });

        // Standard parentheses and square brackets: remove if noise, otherwise keep.
        var previous = string.Empty;
        var passes = 0;
        while (!string.Equals(previous, text, StringComparison.Ordinal) && passes++ < 4)
        {
            previous = text;
            text = StandardBracketRegex().Replace(text, match =>
            {
                var open = match.Groups[1].Value;
                var inner = match.Groups[2].Value;
                var close = match.Groups[3].Value;
                if (IsNoiseBracketContent(inner)) return " ";

                var cleanedInner = StripInlineDownloaderAds(inner).Trim();
                if (IsNoiseBracketContent(cleanedInner)) return " ";
                return open + cleanedInner + close;
            });
        }

        return text;
    }

    private static bool IsNoiseBracketContent(string inner)
    {
        var normalized = StripDecorativeAndJunkSymbols(inner).Trim();
        if (normalized.Length == 0) return true;
        if (LooksLikeVideoId(normalized)) return true;
        if (ContainsDownloaderOrSiteAd(normalized)) return true;

        var tokens = TokenizeForNoiseCheck(normalized);
        if (tokens.Count == 0) return true;

        var hasCoreNoise = false;
        foreach (var token in tokens)
        {
            if (IsBitrateOrQualityToken(token) || CoreNoiseTokens.Contains(token) || KnownDownloaderBrands.Contains(token))
            {
                hasCoreNoise = true;
                continue;
            }
            if (SecondaryNoiseTokens.Contains(token))
                continue;

            // Found a meaningful non-noise word (e.g. "Live", "Acoustic", "Remix", "Soundtrack", "Feat", artist name).
            return false;
        }

        return hasCoreNoise;
    }

    private static bool ContainsDownloaderOrSiteAd(string text)
    {
        if (DownloaderPhraseRegex().IsMatch(text)) return true;
        if (KnownDownloaderDomainRegex().IsMatch(text)) return true;
        if (GenericDomainRegex().IsMatch(text)) return true;

        var tokens = TokenizeForNoiseCheck(text);
        foreach (var token in tokens)
        {
            if (KnownDownloaderBrands.Contains(token)) return true;
        }
        return false;
    }

    private static bool IsBitrateOrQualityToken(string token) =>
        BitrateTokenRegex().IsMatch(token);

    private static List<string> TokenizeForNoiseCheck(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '.')
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                AddNormalizedToken(tokens, current);
                current.Clear();
            }
        }
        if (current.Length > 0) AddNormalizedToken(tokens, current);
        return tokens;
    }

    private static void AddNormalizedToken(List<string> tokens, StringBuilder current)
    {
        var token = current.ToString().Trim('.', '-');
        if (token.Length > 0) tokens.Add(token);
    }

    private static string StripInlineDownloaderAds(string text)
    {
        text = DownloadedFromPhraseRegex().Replace(text, " ");
        text = DownloaderPhraseRegex().Replace(text, " ");
        text = KnownDownloaderBrandWordRegex().Replace(text, " ");
        text = StandaloneBitrateRegex().Replace(text, " ");
        return text;
    }

    private static string TrimNoiseSegments(string text)
    {
        // Repeatedly strip leading or trailing delimiter-separated segments that are pure noise/ads
        // (e.g. "y2mate.com - Artist - Song | Free Download | 320kbps").
        var changed = true;
        var guard = 0;
        while (changed && guard++ < 8)
        {
            changed = false;
            var leading = LeadingNoiseSegmentRegex().Match(text);
            if (leading.Success)
            {
                var candidate = leading.Groups[1].Value.Trim();
                var remainder = text[leading.Length..].Trim();
                if (remainder.Length > 0 && IsSegmentNoise(candidate))
                {
                    text = remainder;
                    changed = true;
                    continue;
                }
            }

            var trailing = TrailingNoiseSegmentRegex().Match(text);
            if (trailing.Success)
            {
                var candidate = trailing.Groups[1].Value.Trim();
                var remainder = text[..trailing.Index].Trim();
                if (remainder.Length > 0 && IsSegmentNoise(candidate))
                {
                    text = remainder;
                    changed = true;
                }
            }
        }
        return text;
    }

    private static bool IsSegmentNoise(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return true;
        if (ContainsDownloaderOrSiteAd(segment)) return true;
        return IsNoiseBracketContent(segment);
    }

    private static string StripDecorativeAndJunkSymbols(string text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch))
            {
                // Skip surrogate pairs (emojis, musical symbols in SMP, etc.)
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
                builder.Append(' ');
                continue;
            }
            if (ch is '\uFE0E' or '\uFE0F' or '\u200D') continue;

            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (char.IsLetterOrDigit(ch) || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                builder.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                builder.Append(' ');
                continue;
            }

            // Keep legitimate title punctuation; turn decorative/junk symbols into spaces.
            switch (ch)
            {
                case '-' or '\'' or '&' or '(' or ')' or '[' or ']' or ',' or '.' or '!' or '?' or ':' or '/' or '+':
                    builder.Append(ch);
                    break;
                case '%' when i > 0 && char.IsDigit(text[i - 1]):
                    builder.Append(ch);
                    break;
                default:
                    builder.Append(' ');
                    break;
            }
        }
        return builder.ToString();
    }

    private static string FinalizeSpacingAndPunctuation(string text)
    {
        // Space-padded slashes (" / ") and repeated slashes become spaces, preserving compact tokens like "AC/DC" and "24/7".
        text = SpacedSlashRegex().Replace(text, " ");
        text = RepeatedSlashRegex().Replace(text, " ");

        // Remove orphan/empty brackets.
        text = EmptyBracketsRegex().Replace(text, " ");

        // Collapse spaced colon or repeated colons (" : ", "::"), keeping "Title: Subtitle".
        text = SpacedColonRegex().Replace(text, " ");

        // Collapse multiple hyphens and awkward hyphen chains ("--", "- -", " - - ") into a clean " - ".
        text = RepeatedHyphenRegex().Replace(text, " - ");

        // Normalize spaces immediately inside brackets: "( Live )" -> "(Live)".
        text = text.Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal)
                   .Replace("[ ", "[", StringComparison.Ordinal).Replace(" ]", "]", StringComparison.Ordinal);

        // Collapse whitespace.
        text = MultiWhitespaceRegex().Replace(text, " ").Trim();

        // Trim leading/trailing stray separator characters without harming valid endings like '!', '?', ')', ']'.
        text = TrimStrayEdgePunctuation(text);

        // Collapse whitespace again in case edge trimming exposed spaces.
        text = MultiWhitespaceRegex().Replace(text, " ").Trim();
        return text;
    }

    private static string TrimStrayEdgePunctuation(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsLeadingJunk(text[start])) start++;
        while (end > start && IsTrailingJunk(text, end - 1)) end--;
        return text[start..end].Trim();
    }

    private static bool IsLeadingJunk(char ch) =>
        ch is '-' or '+' or '/' or ':' or ',' or '.' or ';' or ' ' or ')' or ']';

    private static bool IsTrailingJunk(string text, int index)
    {
        var ch = text[index];
        if (ch is '-' or '/' or ':' or ',' or ';' or ' ' or '(' or '[') return true;
        if (ch == '+')
        {
            // Keep "A+" or "C++" or "18+", strip orphan " +"
            return index == 0 || text[index - 1] == ' ';
        }
        if (ch == '.')
        {
            // Keep ellipsis "..." and abbreviations like "Jr." or "Inc."
            if (index >= 2 && text[index - 1] == '.' && text[index - 2] == '.') return false;
            var wordStart = index;
            while (wordStart > 0 && char.IsLetter(text[wordStart - 1])) wordStart--;
            var word = text[wordStart..index];
            return !PreservedDotAbbreviations.Contains(word);
        }
        return false;
    }

    private static string Truncate(string value) =>
        value.Length > MaximumTitleLength ? value[..MaximumTitleLength].TrimEnd() : value;

    [GeneratedRegex(@"\.(?:mp3|flac|m4a|aac|wav|wma|ogg|opus|mp4|webm|mkv|avi|mov)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingMediaExtensionRegex();

    [GeneratedRegex(@"[\[\(]\s*((?:youtube|yt|id)[\s:_-]*)?([A-Za-z0-9_-]{11})\s*[\]\)]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketedVideoIdRegex();

    [GeneratedRegex(@"(?:\s*[-_]\s*)([A-Za-z0-9_-]{11})$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingDashVideoIdRegex();

    [GeneratedRegex(@"(?:https?://[^\s\]\)\}]+|(?<![A-Za-z0-9-])www\.[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+(?:/[^\s\]\)\}_]*)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?:y2mate|y2meta|ytmp3|ytmp4|yt1s|yt2mp3|yt5s|mp3juices|mp3juice|mp3paw|mp3quack|mp3fy|mp3skull|mp3download|mp3converter|savefrom|sfrom|ssyoutube|snaptube|tubemate|vidmate|flvto|2conv|x2download|x2convert|onlinevideoconverter|convert2mp3|clipconverter|listentoyoutube|vidtomp3|keepvid|genyoutube|notube|ezmp3|cnvmp3|dirpy|loader|spotidown|spotifydown|spotifydownloader|soundcloudmp3|myfreemp3|descargarmp3|bajarmp3|tubidy|cobalt|savemp3|getmp3|tomp3|onlymp3|bigconverter|pagalworld|djpunjab|musicpleer|zedge|9xbuddy)\.[a-z]{2,10}(?:/[^\s\]\)\}_]*)?(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownDownloaderDomainRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])[A-Za-z0-9][A-Za-z0-9-]{1,61}\.(?:com|net|org|cc|io|gg|biz|info|xyz|site|online|vip|top|club|app|pro|tools|download|pw|ws|sc|lat|ru|uk|de|fr|br|mx|ar)(?![A-Za-z0-9])(?:/[^\s\]\)\}_]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericDomainRegex();

    [GeneratedRegex(@"(?<=\p{L}|\p{Nd})\.(?=\p{L}|\p{Nd})", RegexOptions.CultureInvariant)]
    private static partial Regex InterWordDotRegex();

    [GeneratedRegex(@"[【《「『\{]([^】》」』\}]*)[】》」』\}]", RegexOptions.CultureInvariant)]
    private static partial Regex DecorativeBracketRegex();

    [GeneratedRegex(@"([\(\[])([^\(\)\[\]]*)([\)\]])", RegexOptions.CultureInvariant)]
    private static partial Regex StandardBracketRegex();

    [GeneratedRegex(@"\b(?:downloaded|converted|ripped|descargado|convertido|bajado|grabado)\s+(?:from|with|by|via|vía|on|using|at|de|desde|con|por|en)\s+[^\|\-\(\)\[\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DownloadedFromPhraseRegex();

    [GeneratedRegex(@"\b(?:(?:free\s+)?(?:youtube|yt|video|audio|music|música|musica|song|canción|cancion|spotify|tiktok|soundcloud)\s+(?:to\s+)?(?:mp3|mp4|wav|flac|m4a|aac)\s*(?:converter|convertidor|conversor|downloader|descargador|download|descarga|rip|ripper)?|(?:mp3|mp4|audio|video|youtube|yt)\s*(?:converter|convertidor|conversor|downloader|descargador)|free\s+(?:mp3\s+)?download|download\s+free|descarga\s+grat(?:is|uita)|bajar\s+(?:mp3\s+)?gratis|descargar\s+mp3|bajar\s+mp3|mp3\s+gratis|official\s+mp3\s+download)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DownloaderPhraseRegex();

    [GeneratedRegex(@"\bAC\+DC\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AcPlusDcRegex();

    [GeneratedRegex(@"\b(?:y2mate|y2meta|ytmp3|ytmp4|yt1s|yt2mp3|yt5s|yt-dlp|ytdlp|youtube-dl|mp3juices|mp3juice|mp3paw|mp3quack|mp3fy|mp3skull|mp3download|mp3downloader|mp3converter|savefrom|ssyoutube|snaptube|tubemate|vidmate|videoder|flvto|2conv|x2download|x2convert|onlinevideoconverter|convert2mp3|clipconverter|listentoyoutube|vidtomp3|keepvid|genyoutube|notube|ezmp3|cnvmp3|dirpy|spotidown|spotifydown|spotifydownloader|spotdl|soundcloudmp3|myfreemp3|descargarmp3|bajarmp3|tubidy|savemp3|getmp3|tomp3|onlymp3|bigconverter|freemake|jdownloader|9xbuddy)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownDownloaderBrandWordRegex();

    [GeneratedRegex(@"\b(?:320|256|192|128|96|64)\s*kbps\b|\b(?:320|256|192|128)k\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneBitrateRegex();

    [GeneratedRegex(@"^(?:(?:320|256|192|128|96|64)(?:kbps|k)|(?:1080|720|480|360)p|[48]k|60fps|(?:16|24)bit|(?:44\.1|48|96)khz)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BitrateTokenRegex();

    [GeneratedRegex(@"^([^|\-]{1,80}?)\s*(?:\||(?:\s+-\s+))\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNoiseSegmentRegex();

    [GeneratedRegex(@"\s*(?:\||(?:\s+-\s+))\s*([^|\-]{1,80}?)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNoiseSegmentRegex();

    [GeneratedRegex(@"\s+/\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedSlashRegex();

    [GeneratedRegex(@"/{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedSlashRegex();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\s+:\s+|:{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedColonRegex();

    [GeneratedRegex(@"(?:\s*-\s*){2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedHyphenRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();
}
