using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Core.Services.Media;

public readonly record struct CoreAudioTrackTags(string? Artist, string? Title, string? Album = null)
{
    public bool HasAny =>
        !string.IsNullOrWhiteSpace(Artist)
        || !string.IsNullOrWhiteSpace(Title)
        || !string.IsNullOrWhiteSpace(Album);
}

public sealed class CoreAudioArtworkTags
{
    public CoreAudioTrackTags Track { get; set; }
    public string? Album { get; set; }
    public byte[]? Picture { get; set; }
    public string? PictureMimeType { get; set; }
    public bool HasFrontCover { get; set; }
}

/// <summary>
/// Cross-platform audio metadata and embedded cover art reader supporting ID3v2 (v2.2/v2.3/v2.4),
/// ID3v1, FLAC Vorbis comments + METADATA_BLOCK_PICTURE, MP4/M4A iTunes atoms (ilst),
/// WAV RIFF INFO, and WMA ASF headers with zero UI framework dependencies.
/// </summary>
public static partial class CoreAudioTagReader
{
    public const int MaximumArtworkBytes = 4 * 1024 * 1024;

    private const int MaximumTextFrameBytes = 8 * 1024;
    private const int MaximumVorbisCommentBytes = 512 * 1024;
    private const int MaximumVorbisCommentCount = 256;
    private const int MaximumMp4AtomsVisited = 256;
    private const int MaximumWavChunksVisited = 256;
    private const int MaximumAsfObjectsVisited = 128;

    private static readonly byte[] AsfHeaderGuid =
        [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] AsfContentDescriptionGuid =
        [0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly Guid AsfExtendedContentDescription = new("D2D0A440-E307-11D2-97F0-00A0C95EA850");

    public static CoreAudioTrackTags Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return default;
        try
        {
            if (!File.Exists(path)) return default;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return default;
        }
    }

    public static CoreAudioTrackTags Read(Stream stream) => ReadInternal(stream, artwork: null);

    public static CoreAudioArtworkTags ReadArtwork(string? path)
    {
        var artwork = new CoreAudioArtworkTags();
        if (string.IsNullOrWhiteSpace(path)) return artwork;
        try
        {
            if (!File.Exists(path)) return artwork;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadArtwork(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return artwork;
        }
    }

    public static CoreAudioArtworkTags ReadArtwork(Stream stream)
    {
        var artwork = new CoreAudioArtworkTags();
        try
        {
            var tags = ReadInternal(stream, artwork);
            var album = !string.IsNullOrWhiteSpace(artwork.Album) ? artwork.Album : tags.Album;
            artwork.Album = album;
            artwork.Track = tags with { Album = album };
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or NotSupportedException or ArgumentException)
        {
        }
        return artwork;
    }

    public static string GetFileNameTitle(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var normalized = path.Trim().Replace('\\', '/');
        try
        {
            return Path.GetFileNameWithoutExtension(normalized);
        }
        catch (ArgumentException)
        {
            return normalized;
        }
    }

    /// <summary>
    /// Cleans a raw track title or filename by stripping file extensions, replacing underscores,
    /// removing leading track/disc numbers, and removing common soundtrack/rip noise tags.
    /// </summary>
    public static string CleanTrackTitle(string? raw, string? fallbackFilePath = null)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? GetFileNameTitle(fallbackFilePath) : raw.Trim();
        if (string.IsNullOrWhiteSpace(source)) return string.Empty;

        var originalFallback = source;

        // Strip trailing audio file extension if present
        source = AudioExtensionSuffixRegex().Replace(source, string.Empty);

        // Replace underscores and non-breaking spaces with regular spaces
        source = source.Replace('_', ' ').Replace('\u00A0', ' ');

        // Strip leading disc/track number patterns (e.g. "01 - ", "1-02. ", "[03] ", "CD1 - 04 - ")
        source = LeadingTrackNumberRegex().Replace(source, string.Empty);

        // Strip common soundtrack/rip bracketed noise tags (e.g. "(Official Audio)", "[FLAC]", "(320kbps)")
        source = SoundtrackNoiseBracketsRegex().Replace(source, " ");

        // Strip trailing unbracketed noise suffixes (e.g. " - Official Audio", " Official Soundtrack")
        source = TrailingSoundtrackNoiseRegex().Replace(source, string.Empty);

        // Collapse whitespace and trim stray separators
        source = MultiWhitespaceRegex().Replace(source, " ").Trim(' ', '-', '·', '|', '.');

        if (string.IsNullOrWhiteSpace(source))
        {
            var fallback = MultiWhitespaceRegex().Replace(originalFallback.Replace('_', ' '), " ").Trim();
            return fallback;
        }

        return source;
    }

    private static CoreAudioTrackTags ReadInternal(Stream stream, CoreAudioArtworkTags? artwork)
    {
        if (!stream.CanRead || !stream.CanSeek || stream.Length < 12) return default;
        try
        {
            Span<byte> header = stackalloc byte[16];
            stream.Position = 0;
            var read = ReadExactOrLess(stream, header);
            if (read < 12) return default;

            if (header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
            {
                var id3v2 = ReadId3v2(stream, 0, artwork);
                if (!string.IsNullOrWhiteSpace(id3v2.Title)
                    && !string.IsNullOrWhiteSpace(id3v2.Artist)
                    && !string.IsNullOrWhiteSpace(id3v2.Album))
                    return id3v2;
                var id3v1 = ReadId3v1(stream);
                var merged = Merge(id3v2, id3v1);
                if (artwork is not null && string.IsNullOrWhiteSpace(artwork.Album))
                    artwork.Album = merged.Album;
                return merged;
            }

            if (header[0] == (byte)'f' && header[1] == (byte)'L' && header[2] == (byte)'a' && header[3] == (byte)'C')
                return ReadFlac(stream, artwork);

            if (header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
                return ReadMp4(stream, artwork);

            if (header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
                && header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E')
                return ReadWav(stream, artwork);

            if (read >= 16 && header.SequenceEqual(AsfHeaderGuid))
                return ReadAsf(stream, artwork);

            var v1 = ReadId3v1(stream);
            if (artwork is not null && string.IsNullOrWhiteSpace(artwork.Album))
                artwork.Album = v1.Album;
            return v1;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or NotSupportedException or ArgumentException)
        {
            return default;
        }
    }

    private static CoreAudioTrackTags Merge(CoreAudioTrackTags primary, CoreAudioTrackTags fallback) =>
        new(
            !string.IsNullOrWhiteSpace(primary.Artist) ? primary.Artist : fallback.Artist,
            !string.IsNullOrWhiteSpace(primary.Title) ? primary.Title : fallback.Title,
            !string.IsNullOrWhiteSpace(primary.Album) ? primary.Album : fallback.Album);

    private static CoreAudioTrackTags ReadId3v2(Stream stream, long tagStart, CoreAudioArtworkTags? artwork, long? containerEnd = null)
    {
        var end = containerEnd ?? stream.Length;
        if (tagStart < 0 || tagStart + 10 > end) return default;
        stream.Position = tagStart;
        Span<byte> header = stackalloc byte[10];
        if (!TryReadExact(stream, header)) return default;
        if (header[0] != (byte)'I' || header[1] != (byte)'D' || header[2] != (byte)'3') return default;

        var majorVersion = header[3];
        if (majorVersion is < 2 or > 4) return default;
        var flags = header[5];
        var tagUnsynchronised = (flags & 0x80) != 0;
        var hasExtendedHeader = (flags & 0x40) != 0;
        var tagSize = ReadSynchsafeUInt32(header.Slice(6, 4));
        if (tagSize == 0) return default;

        var tagEnd = Math.Min(end, tagStart + 10L + tagSize);
        if (hasExtendedHeader && majorVersion >= 3)
        {
            if (stream.Position + 4 > tagEnd) return default;
            Span<byte> extSizeBytes = stackalloc byte[4];
            if (!TryReadExact(stream, extSizeBytes)) return default;
            long extSize = majorVersion == 4
                ? ReadSynchsafeUInt32(extSizeBytes)
                : BinaryPrimitives.ReadUInt32BigEndian(extSizeBytes);
            var skip = majorVersion == 4 ? Math.Max(0, extSize - 4) : extSize;
            if (skip < 0 || stream.Position + skip > tagEnd) return default;
            stream.Position += skip;
        }

        string? title = null;
        string? artist = null;
        string? albumArtist = null;
        string? album = null;

        var frameHeaderSize = majorVersion == 2 ? 6 : 10;
        Span<byte> frameHeader = stackalloc byte[10];

        var guard = 0;
        while (stream.Position + frameHeaderSize <= tagEnd && guard++ < 512)
        {
            if (!TryReadExact(stream, frameHeader[..frameHeaderSize])) break;
            if (frameHeader[0] == 0) break; // padding

            string frameId;
            uint frameSize;
            ushort frameFlags = 0;
            if (majorVersion == 2)
            {
                frameId = Encoding.ASCII.GetString(frameHeader[..3]);
                frameSize = ((uint)frameHeader[3] << 16) | ((uint)frameHeader[4] << 8) | frameHeader[5];
            }
            else
            {
                frameId = Encoding.ASCII.GetString(frameHeader[..4]);
                frameSize = majorVersion == 4
                    ? ReadSynchsafeUInt32(frameHeader.Slice(4, 4))
                    : BinaryPrimitives.ReadUInt32BigEndian(frameHeader.Slice(4, 4));
                frameFlags = BinaryPrimitives.ReadUInt16BigEndian(frameHeader.Slice(8, 2));
            }

            if (frameSize == 0) break;
            var frameDataStart = stream.Position;
            var nextFrame = frameDataStart + frameSize;
            if (nextFrame > tagEnd || nextFrame < frameDataStart) break;

            var isTitle = frameId is "TIT2" or "TT2";
            var isArtist = frameId is "TPE1" or "TP1";
            var isAlbumArtist = frameId is "TPE2" or "TP2";
            var isAlbum = frameId is "TALB" or "TAL";
            var isPicture = artwork is { HasFrontCover: false } && frameId is ("APIC" or "PIC");

            if (((isTitle || isArtist || isAlbumArtist || isAlbum) && frameSize <= MaximumTextFrameBytes)
                || (isPicture && frameSize <= MaximumArtworkBytes))
            {
                var payload = new byte[frameSize];
                if (TryReadExact(stream, payload))
                {
                    var isCompressed = majorVersion == 3 ? (frameFlags & 0x0080) != 0 : majorVersion == 4 && (frameFlags & 0x0008) != 0;
                    var isEncrypted = majorVersion == 3 ? (frameFlags & 0x0040) != 0 : majorVersion == 4 && (frameFlags & 0x0004) != 0;
                    if (!isCompressed && !isEncrypted)
                    {
                        var frameUnsync = tagUnsynchronised || (majorVersion == 4 && (frameFlags & 0x0002) != 0);
                        var hasDataLength = majorVersion == 4 && (frameFlags & 0x0001) != 0;
                        ReadOnlySpan<byte> slice = payload;
                        var grouped = majorVersion == 3 ? (frameFlags & 0x0020) != 0 : majorVersion == 4 && (frameFlags & 0x0040) != 0;
                        if (grouped && !slice.IsEmpty) slice = slice[1..];
                        if (hasDataLength) slice = slice.Length >= 4 ? slice[4..] : [];
                        if (frameUnsync) slice = RemoveUnsynchronisation(slice);
                        if (isPicture)
                        {
                            ReadId3Picture(slice, majorVersion == 2, artwork!);
                            stream.Position = nextFrame;
                            continue;
                        }
                        var value = DecodeId3TextFrame(slice);
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isTitle && title is null) title = value;
                            else if (isArtist && artist is null) artist = value;
                            else if (isAlbumArtist && albumArtist is null) albumArtist = value;
                            else if (isAlbum && album is null)
                            {
                                album = value;
                                if (artwork is not null) artwork.Album ??= value;
                            }
                        }
                    }
                }
            }

            stream.Position = nextFrame;
            if (artwork is null && title is not null && artist is not null && album is not null) break;
        }

        return new CoreAudioTrackTags(artist ?? albumArtist, title, album);
    }

    private static CoreAudioTrackTags ReadId3v1(Stream stream)
    {
        if (stream.Length < 128) return default;
        stream.Position = stream.Length - 128;
        Span<byte> buffer = stackalloc byte[128];
        if (!TryReadExact(stream, buffer)) return default;
        if (buffer[0] != (byte)'T' || buffer[1] != (byte)'A' || buffer[2] != (byte)'G') return default;

        var title = DecodeTrimmedLatin1(buffer.Slice(3, 30));
        var artist = DecodeTrimmedLatin1(buffer.Slice(33, 30));
        var album = DecodeTrimmedLatin1(buffer.Slice(63, 30));
        return new CoreAudioTrackTags(artist, title, album);
    }

    private static CoreAudioTrackTags ReadFlac(Stream stream, CoreAudioArtworkTags? artwork)
    {
        CoreAudioTrackTags tags = default;
        stream.Position = 4;
        Span<byte> blockHeader = stackalloc byte[4];
        var guard = 0;
        while (stream.Position + 4 <= stream.Length && guard++ < 64)
        {
            if (!TryReadExact(stream, blockHeader)) break;
            var isLast = (blockHeader[0] & 0x80) != 0;
            var blockType = blockHeader[0] & 0x7F;
            var length = ((int)blockHeader[1] << 16) | ((int)blockHeader[2] << 8) | blockHeader[3];
            var nextBlock = stream.Position + length;
            if (length < 0 || nextBlock > stream.Length) break;

            if (blockType == 4 && length <= MaximumVorbisCommentBytes)
            {
                var buffer = new byte[length];
                if (!TryReadExact(stream, buffer)) break;
                tags = ParseVorbisComments(buffer, artwork);
                if (artwork is null) return tags;
            }
            else if (blockType == 6 && artwork is { HasFrontCover: false } && length <= MaximumArtworkBytes)
            {
                var buffer = new byte[length];
                if (TryReadExact(stream, buffer)) ReadFlacPicture(buffer, artwork);
            }

            stream.Position = nextBlock;
            if (isLast) break;
        }
        return tags;
    }

    private static CoreAudioTrackTags ParseVorbisComments(ReadOnlySpan<byte> data, CoreAudioArtworkTags? artwork)
    {
        var offset = 0;
        if (offset + 4 > data.Length) return default;
        var vendorLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        if (vendorLen > (uint)(data.Length - offset)) return default;
        offset += (int)vendorLen;

        if (offset + 4 > data.Length) return default;
        var count = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)), (uint)MaximumVorbisCommentCount);
        offset += 4;

        string? title = null;
        string? artist = null;
        string? albumArtist = null;
        string? album = null;

        for (uint i = 0; i < count; i++)
        {
            if (offset + 4 > data.Length) break;
            var commentLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            if (commentLen > (uint)(data.Length - offset)) break;
            var comment = Encoding.UTF8.GetString(data.Slice(offset, (int)commentLen));
            offset += (int)commentLen;

            var separator = comment.IndexOf('=');
            if (separator <= 0 || separator >= comment.Length - 1) continue;
            var key = comment[..separator].Trim();
            var value = CleanNulls(comment[(separator + 1)..]);
            if (string.IsNullOrWhiteSpace(value)) continue;

            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase) && title is null) title = value;
            else if (key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase) && artist is null) artist = value;
            else if (key.Equals("ALBUMARTIST", StringComparison.OrdinalIgnoreCase) && albumArtist is null) albumArtist = value;
            else if (key.Equals("ALBUM", StringComparison.OrdinalIgnoreCase) && album is null)
            {
                album = value;
                if (artwork is not null) artwork.Album ??= value;
            }
        }

        return new CoreAudioTrackTags(artist ?? albumArtist, title, album);
    }

    private static CoreAudioTrackTags ReadMp4(Stream stream, CoreAudioArtworkTags? artwork)
    {
        string? title = null;
        string? artist = null;
        string? albumArtist = null;
        string? album = null;
        var visited = 0;
        ScanMp4Container(stream, 0, stream.Length, ref title, ref artist, ref albumArtist, ref album, ref visited, artwork, depth: 0);
        return new CoreAudioTrackTags(artist ?? albumArtist, title, album);
    }

    private static void ScanMp4Container(Stream stream, long start, long end,
        ref string? title, ref string? artist, ref string? albumArtist, ref string? album,
        ref int visited, CoreAudioArtworkTags? artwork, int depth)
    {
        if (depth > 6 || start < 0 || end > stream.Length || start >= end) return;
        var position = start;
        Span<byte> atomHeader = stackalloc byte[8];
        Span<byte> extendedSize = stackalloc byte[8];

        while (position + 8 <= end && visited < MaximumMp4AtomsVisited)
        {
            visited++;
            stream.Position = position;
            if (!TryReadExact(stream, atomHeader)) break;

            long size = BinaryPrimitives.ReadUInt32BigEndian(atomHeader[..4]);
            long headerLength = 8;
            if (size == 1)
            {
                if (position + 16 > end || !TryReadExact(stream, extendedSize)) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(extendedSize);
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerLength || size > end - position) break;
            var payloadStart = position + headerLength;
            var atomEnd = position + size;

            var b0 = atomHeader[4];
            var b1 = atomHeader[5];
            var b2 = atomHeader[6];
            var b3 = atomHeader[7];

            if (IsFourCc(b0, b1, b2, b3, 'm', 'o', 'o', 'v')
                || IsFourCc(b0, b1, b2, b3, 'u', 'd', 't', 'a')
                || IsFourCc(b0, b1, b2, b3, 'i', 'l', 's', 't'))
            {
                ScanMp4Container(stream, payloadStart, atomEnd, ref title, ref artist, ref albumArtist, ref album, ref visited, artwork, depth + 1);
            }
            else if (IsFourCc(b0, b1, b2, b3, 'm', 'e', 't', 'a'))
            {
                if (payloadStart + 4 < atomEnd)
                    ScanMp4Container(stream, payloadStart + 4, atomEnd, ref title, ref artist, ref albumArtist, ref album, ref visited, artwork, depth + 1);
            }
            else if (b0 == 0xA9 && b1 == (byte)'n' && b2 == (byte)'a' && b3 == (byte)'m')
            {
                title ??= ReadMp4DataAtom(stream, payloadStart, atomEnd);
            }
            else if (b0 == 0xA9 && b1 == (byte)'A' && b2 == (byte)'R' && b3 == (byte)'T')
            {
                artist ??= ReadMp4DataAtom(stream, payloadStart, atomEnd);
            }
            else if (IsFourCc(b0, b1, b2, b3, 'a', 'A', 'R', 'T'))
            {
                albumArtist ??= ReadMp4DataAtom(stream, payloadStart, atomEnd);
            }
            else if (b0 == 0xA9 && b1 == (byte)'a' && b2 == (byte)'l' && b3 == (byte)'b')
            {
                album ??= ReadMp4DataAtom(stream, payloadStart, atomEnd);
                if (artwork is not null && album is not null) artwork.Album ??= album;
            }
            else if (artwork is { Picture: null } && IsFourCc(b0, b1, b2, b3, 'c', 'o', 'v', 'r'))
            {
                var cover = ReadMp4Payload(stream, payloadStart, atomEnd, MaximumArtworkBytes, out _);
                if (cover is not null) SetPicture(cover, front: true, artwork);
            }

            if (artwork is null && title is not null && artist is not null && album is not null) return;
            position = atomEnd;
        }
    }

    private static string? ReadMp4DataAtom(Stream stream, long start, long end)
    {
        var payload = ReadMp4Payload(stream, start, end, MaximumTextFrameBytes, out var type);
        if (payload is null) return null;
        return CleanNulls(type == 2 ? Encoding.BigEndianUnicode.GetString(payload) : Encoding.UTF8.GetString(payload));
    }

    private static byte[]? ReadMp4Payload(Stream stream, long start, long end, int maximumBytes, out uint type)
    {
        type = 0;
        var position = start;
        Span<byte> header = stackalloc byte[8];
        Span<byte> dataMeta = stackalloc byte[8];
        var guard = 0;
        while (position + 8 <= end && guard++ < 16)
        {
            stream.Position = position;
            if (!TryReadExact(stream, header)) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (size < 8 || position + size > end) break;
            if (IsFourCc(header[4], header[5], header[6], header[7], 'd', 'a', 't', 'a') && size >= 16)
            {
                if (!TryReadExact(stream, dataMeta)) return null;
                type = BinaryPrimitives.ReadUInt32BigEndian(dataMeta[..4]);
                var payloadLen = size - 16;
                if (payloadLen <= 0 || payloadLen > maximumBytes) return null;
                var payload = new byte[payloadLen];
                if (!TryReadExact(stream, payload)) return null;
                return payload;
            }
            position += size;
        }
        return null;
    }

    private static CoreAudioTrackTags ReadWav(Stream stream, CoreAudioArtworkTags? artwork)
    {
        stream.Position = 12;
        Span<byte> chunkHeader = stackalloc byte[8];
        string? title = null;
        string? artist = null;
        string? album = null;
        CoreAudioTrackTags id3Fallback = default;

        Span<byte> listType = stackalloc byte[4];
        var guard = 0;
        while (stream.Position + 8 <= stream.Length && guard++ < MaximumWavChunksVisited)
        {
            if (!TryReadExact(stream, chunkHeader)) break;
            var chunkId = Encoding.ASCII.GetString(chunkHeader[..4]);
            long chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
            var chunkStart = stream.Position;
            var nextChunk = chunkStart + chunkSize + (chunkSize & 1);
            if (chunkSize < 0 || chunkStart + chunkSize > stream.Length) break;

            if (chunkId == "LIST" && chunkSize >= 4)
            {
                if (TryReadExact(stream, listType) && Encoding.ASCII.GetString(listType) == "INFO")
                {
                    var listEnd = chunkStart + chunkSize;
                    var subGuard = 0;
                    while (stream.Position + 8 <= listEnd && subGuard++ < 64)
                    {
                        if (!TryReadExact(stream, chunkHeader)) break;
                        var subId = Encoding.ASCII.GetString(chunkHeader[..4]);
                        long subSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
                        var subStart = stream.Position;
                        var nextSub = subStart + subSize + (subSize & 1);
                        if (subSize < 0 || subStart + subSize > listEnd) break;
                        if ((subId is "INAM" or "IART" or "IPRD") && subSize > 0 && subSize <= MaximumTextFrameBytes)
                        {
                            var buffer = new byte[subSize];
                            if (TryReadExact(stream, buffer))
                            {
                                var value = CleanNulls(Encoding.UTF8.GetString(buffer));
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    if (subId == "INAM" && title is null) title = value;
                                    else if (subId == "IART" && artist is null) artist = value;
                                    else if (subId == "IPRD" && album is null) album = value;
                                }
                            }
                        }
                        stream.Position = Math.Min(nextSub, listEnd);
                    }
                }
            }
            else if ((chunkId is "id3 " or "ID3 ") && (!id3Fallback.HasAny || artwork is { HasFrontCover: false }))
            {
                id3Fallback = ReadId3v2(stream, chunkStart, artwork, chunkStart + chunkSize);
            }

            stream.Position = Math.Min(nextChunk, stream.Length);
            if (artwork is null && title is not null && artist is not null && album is not null) break;
        }

        return Merge(new CoreAudioTrackTags(artist, title, album), id3Fallback);
    }

    private static CoreAudioTrackTags ReadAsf(Stream stream, CoreAudioArtworkTags? artwork)
    {
        if (stream.Length < 30) return default;
        stream.Position = 0;
        Span<byte> header = stackalloc byte[30];
        if (!TryReadExact(stream, header)) return default;
        if (!header[..16].SequenceEqual(AsfHeaderGuid)) return default;

        var headerSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(16, 8));
        var objectCount = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4)), (uint)MaximumAsfObjectsVisited);
        var headerEnd = Math.Min(stream.Length, headerSize);

        CoreAudioTrackTags tags = default;
        Span<byte> objHeader = stackalloc byte[24];
        Span<byte> lengths = stackalloc byte[10];
        for (uint i = 0; i < objectCount && stream.Position + 24 <= headerEnd; i++)
        {
            var objStart = stream.Position;
            if (!TryReadExact(stream, objHeader)) break;
            var objSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(objHeader.Slice(16, 8));
            if (objSize < 24 || objSize > headerEnd - objStart) break;

            if (objHeader[..16].SequenceEqual(AsfContentDescriptionGuid) && objSize >= 34)
            {
                if (!TryReadExact(stream, lengths)) break;
                var titleLen = BinaryPrimitives.ReadUInt16LittleEndian(lengths[..2]);
                var authorLen = BinaryPrimitives.ReadUInt16LittleEndian(lengths.Slice(2, 2));
                if (titleLen <= MaximumTextFrameBytes && authorLen <= MaximumTextFrameBytes
                    && stream.Position + titleLen + authorLen <= objStart + objSize)
                {
                    string? title = null;
                    string? author = null;
                    if (titleLen > 0)
                    {
                        var titleBytes = new byte[titleLen];
                        if (TryReadExact(stream, titleBytes))
                            title = CleanNulls(Encoding.Unicode.GetString(titleBytes));
                    }
                    if (authorLen > 0)
                    {
                        var authorBytes = new byte[authorLen];
                        if (TryReadExact(stream, authorBytes))
                            author = CleanNulls(Encoding.Unicode.GetString(authorBytes));
                    }
                    tags = new CoreAudioTrackTags(author, title, tags.Album);
                    if (artwork is null) return tags;
                }
            }

            if (artwork is not null && new Guid(objHeader[..16]) == AsfExtendedContentDescription)
            {
                ReadAsfArtwork(stream, objStart + objSize, artwork);
                if (artwork.Album is not null) tags = tags with { Album = artwork.Album };
            }

            stream.Position = objStart + objSize;
        }

        return tags;
    }

    private static void ReadAsfArtwork(Stream stream, long end, CoreAudioArtworkTags artwork)
    {
        Span<byte> field = stackalloc byte[4];
        if (end - stream.Position < 2 || !TryReadExact(stream, field[..2])) return;
        var count = Math.Min(256, (int)BinaryPrimitives.ReadUInt16LittleEndian(field));
        for (var i = 0; i < count && end - stream.Position >= 6; i++)
        {
            if (!TryReadExact(stream, field[..2])) return;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(field);
            if (end - stream.Position < nameLength + 4) return;
            string? name = null;
            if (nameLength <= 128)
            {
                var nameBytes = new byte[nameLength];
                if (!TryReadExact(stream, nameBytes)) return;
                name = Encoding.Unicode.GetString(nameBytes).TrimEnd('\0');
            }
            else stream.Position += nameLength;

            if (!TryReadExact(stream, field)) return;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(field);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(field[2..]);
            if (length > end - stream.Position) return;
            if (name == "WM/AlbumTitle" && type == 0 && artwork.Album is null && length <= MaximumTextFrameBytes)
            {
                var data = new byte[length];
                if (!TryReadExact(stream, data)) return;
                artwork.Album = CleanNulls(Encoding.Unicode.GetString(data));
            }
            else if (name == "WM/Picture" && type == 1 && !artwork.HasFrontCover && length >= 9)
            {
                var data = new byte[length];
                if (!TryReadExact(stream, data)) return;
                var pictureLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4));
                var offset = SkipUtf16String(data, 5);
                if (offset < 0) continue;
                offset = SkipUtf16String(data, offset);
                if (offset >= 0 && pictureLength <= data.Length - offset)
                    SetPicture(data.AsSpan(offset, (int)pictureLength), data[0] == 3, artwork);
            }
            else stream.Position += length;
        }
    }

    private static int SkipUtf16String(ReadOnlySpan<byte> data, int offset)
    {
        for (var index = offset; index + 1 < data.Length; index += 2)
            if (data[index] == 0 && data[index + 1] == 0) return index + 2;
        return -1;
    }

    private static void ReadId3Picture(ReadOnlySpan<byte> data, bool legacy, CoreAudioArtworkTags artwork)
    {
        if (data.Length < 6 || data[0] > 3) return;
        var mimeEnd = legacy ? 2 : data[1..].IndexOf((byte)0);
        if (mimeEnd < 0 || mimeEnd + 2 >= data.Length) return;
        var typeIndex = legacy ? 4 : mimeEnd + 2;
        if (typeIndex + 1 >= data.Length) return;
        var description = data[(typeIndex + 1)..];
        if (data[0] is 1 or 2)
        {
            var offset = SkipUtf16String(description, 0);
            if (offset >= 0) SetPicture(description[offset..], data[typeIndex] == 3, artwork);
            return;
        }
        var terminator = description.IndexOf((byte)0);
        if (terminator >= 0) SetPicture(description[(terminator + 1)..], data[typeIndex] == 3, artwork);
    }

    private static void ReadFlacPicture(ReadOnlySpan<byte> data, CoreAudioArtworkTags artwork)
    {
        if (data.Length < 4) return;
        var front = BinaryPrimitives.ReadUInt32BigEndian(data) == 3;
        data = data[4..];
        if (!SkipFlacPictureField(ref data) || !SkipFlacPictureField(ref data) || data.Length < 20) return;
        var length = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        if (length <= data.Length - 20) SetPicture(data.Slice(20, (int)length), front, artwork);
    }

    private static bool SkipFlacPictureField(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return false;
        var length = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (length > data.Length - 4) return false;
        data = data[(4 + (int)length)..];
        return true;
    }

    private static void SetPicture(ReadOnlySpan<byte> bytes, bool front, CoreAudioArtworkTags artwork)
    {
        if (artwork.HasFrontCover || (artwork.Picture is not null && !front)) return;
        string? mime = null;
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
            mime = "image/jpeg";
        else if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            mime = "image/png";
        else
            return;

        artwork.Picture = bytes.ToArray();
        artwork.PictureMimeType = mime;
        artwork.HasFrontCover = front;
    }

    private static string? DecodeId3TextFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2) return null;
        var encodingByte = payload[0];
        var content = payload[1..];
        string decoded;
        switch (encodingByte)
        {
            case 0:
                decoded = Encoding.Latin1.GetString(content);
                break;
            case 1:
                decoded = DecodeUtf16WithBom(content);
                break;
            case 2:
                decoded = Encoding.BigEndianUnicode.GetString(content);
                break;
            case 3:
                decoded = Encoding.UTF8.GetString(content);
                break;
            default:
                return null;
        }
        return JoinNullSeparatedParts(decoded);
    }

    private static string DecodeUtf16WithBom(ReadOnlySpan<byte> content)
    {
        if (content.Length >= 2)
        {
            if (content[0] == 0xFF && content[1] == 0xFE)
                return Encoding.Unicode.GetString(content[2..]);
            if (content[0] == 0xFE && content[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(content[2..]);
        }
        return Encoding.Unicode.GetString(content);
    }

    private static string? JoinNullSeparatedParts(string value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var parts = value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : string.Join(", ", parts);
    }

    private static string? CleanNulls(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var nullIndex = value.IndexOf('\0');
        var trimmed = (nullIndex >= 0 ? value[..nullIndex] : value).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? DecodeTrimmedLatin1(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        var value = Encoding.Latin1.GetString(bytes).Trim();
        return value.Length == 0 ? null : value;
    }

    private static ReadOnlySpan<byte> RemoveUnsynchronisation(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length];
        var length = 0;
        for (var i = 0; i < data.Length; i++)
        {
            result[length++] = data[i];
            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00)
                i++;
        }
        return result.AsSpan(0, length);
    }

    private static uint ReadSynchsafeUInt32(ReadOnlySpan<byte> bytes) =>
        ((uint)(bytes[0] & 0x7F) << 21)
        | ((uint)(bytes[1] & 0x7F) << 14)
        | ((uint)(bytes[2] & 0x7F) << 7)
        | (uint)(bytes[3] & 0x7F);

    private static bool IsFourCc(byte b0, byte b1, byte b2, byte b3, char c0, char c1, char c2, char c3) =>
        b0 == (byte)c0 && b1 == (byte)c1 && b2 == (byte)c2 && b3 == (byte)c3;

    private static bool TryReadExact(Stream stream, Span<byte> buffer) => ReadExactOrLess(stream, buffer) == buffer.Length;

    private static int ReadExactOrLess(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    [GeneratedRegex(@"\.(?:mp3|flac|m4a|ogg|opus|wav|wma|aac)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AudioExtensionSuffixRegex();

    [GeneratedRegex(@"^\s*(?:(?:disc|cd)\s*\d+\s*[-._\s]+)?(?:\[\s*\d{1,3}\s*\]|\d{1,2}\s*[-.]\s*\d{1,3}|\d{1,3})\s*(?:[-.)\]]+\s*|\s+)(?=\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTrackNumberRegex();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:official\s+(?:audio|video|music\s+video|lyric\s+video|soundtrack|ost)|audio\s+only|lyric\s+video|lyrics|hq|hd|4k|flac|mp3|320\s*kbps|256\s*kbps|128\s*kbps|ost|original\s+(?:game\s+)?soundtrack|gamerip|game\s*rip)\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SoundtrackNoiseBracketsRegex();

    [GeneratedRegex(@"\s*(?:[-–—|·]\s*)?\b(?:official\s+(?:audio|video|music\s+video|soundtrack)|original\s+(?:game\s+)?soundtrack|ost)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSoundtrackNoiseRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();
}
