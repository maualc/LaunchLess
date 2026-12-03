using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LaunchLess.Desktop.Services.Import;

/// <summary>
/// Pure C# strictly read-only LiteDB v4 (file version 7, 4096-byte pages) and BSON v1.0 reader.
/// Used to inspect Playnite 9/10/11 library database files passively without loading Playnite binaries
/// or adding third-party database dependencies.
/// </summary>
public static class LiteDbV4Reader
{
    public const int PageSize = 4096;
    private const int PageHeaderSize = 25;
    private const byte PageTypeHeader = 1;
    private const byte PageTypeData = 4;
    private const byte PageTypeExtend = 5;
    private const byte LiteDbV4FileVersion = 7;
    private const int MaxDocumentBytes = 16 * 1024 * 1024;
    private const int MaxExtendPagesPerDocument = 4096;

    private static readonly byte[] HeaderSignature = Encoding.ASCII.GetBytes("** This is a LiteDB file **");

    public static bool IsLiteDbV4File(string filePath)
    {
        if (!File.Exists(filePath)) return false;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return IsLiteDbV4Stream(stream);
    }

    public static bool IsLiteDbV4Stream(Stream stream)
    {
        if (stream.Length < PageSize) return false;
        stream.Position = 0;
        Span<byte> header = stackalloc byte[64];
        if (stream.Read(header) < 64) return false;
        if (header[4] != PageTypeHeader) return false;
        if (!header.Slice(PageHeaderSize, HeaderSignature.Length).SequenceEqual(HeaderSignature)) return false;
        return header[PageHeaderSize + HeaderSignature.Length] == LiteDbV4FileVersion;
    }

    public static List<Dictionary<string, object?>> ReadDocuments(string filePath, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadDocuments(stream, cancellationToken);
    }

    public static List<Dictionary<string, object?>> ReadDocuments(Stream stream, CancellationToken cancellationToken = default)
    {
        if (stream.Length < PageSize)
            throw new InvalidDataException("El archivo LiteDB está vacío o incompleto.");

        if (!IsLiteDbV4Stream(stream))
            throw new InvalidDataException("El archivo no es una base de datos LiteDB v4 compatible.");

        var totalPages = (uint)(stream.Length / PageSize);
        var pageBuffer = new byte[PageSize];
        var documents = new List<Dictionary<string, object?>>();

        for (uint pageId = 1; pageId < totalPages; pageId++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadPage(stream, pageId, pageBuffer)) break;

            var pageType = pageBuffer[4];
            if (pageType != PageTypeData) continue;

            var itemCount = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.AsSpan(13, 2));
            if (itemCount == 0) continue;

            var offset = PageHeaderSize;
            for (var item = 0; item < itemCount; item++)
            {
                if (offset + 8 > PageSize) break;
                // LiteDB v4 DataBlock layout: ushort Index, uint ExtendPageID, ushort DataLength, byte[DataLength]
                var extendPageId = BinaryPrimitives.ReadUInt32LittleEndian(pageBuffer.AsSpan(offset + 2, 4));
                var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.AsSpan(offset + 6, 2));
                offset += 8;

                if (dataLength == 0 && extendPageId == uint.MaxValue) continue;
                if (offset + dataLength > PageSize) break;

                byte[] bsonBytes;
                if (extendPageId == uint.MaxValue || extendPageId == 0)
                {
                    bsonBytes = pageBuffer.AsSpan(offset, dataLength).ToArray();
                }
                else
                {
                    bsonBytes = AssembleExtendedBlock(stream, totalPages, pageBuffer.AsSpan(offset, dataLength), extendPageId, cancellationToken);
                }

                offset += dataLength;

                if (bsonBytes.Length >= 5 && TryParseBsonDocument(bsonBytes, out var doc))
                    documents.Add(doc);
            }
        }

        return documents;
    }

    private static byte[] AssembleExtendedBlock(
        Stream stream,
        uint totalPages,
        ReadOnlySpan<byte> firstChunk,
        uint firstExtendPageId,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream(Math.Max(firstChunk.Length * 2, PageSize));
        memory.Write(firstChunk);

        var visited = new HashSet<uint>();
        var extendBuffer = new byte[PageSize];
        var nextId = firstExtendPageId;
        var steps = 0;

        while (nextId != uint.MaxValue && nextId != 0 && nextId < totalPages && steps < MaxExtendPagesPerDocument)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(nextId)) break;
            steps++;

            if (!TryReadPage(stream, nextId, extendBuffer)) break;
            if (extendBuffer[4] != PageTypeExtend) break;

            var chunkLen = BinaryPrimitives.ReadUInt16LittleEndian(extendBuffer.AsSpan(13, 2));
            var maxChunk = PageSize - PageHeaderSize;
            if (chunkLen > maxChunk) chunkLen = (ushort)maxChunk;

            if (memory.Length + chunkLen > MaxDocumentBytes)
                throw new InvalidDataException("Un documento LiteDB excede el límite seguro permitido.");

            memory.Write(extendBuffer, PageHeaderSize, chunkLen);
            nextId = BinaryPrimitives.ReadUInt32LittleEndian(extendBuffer.AsSpan(9, 4));
        }

        return memory.ToArray();
    }

    private static bool TryReadPage(Stream stream, uint pageId, byte[] buffer)
    {
        var position = (long)pageId * PageSize;
        if (position + PageSize > stream.Length) return false;
        stream.Position = position;
        var total = 0;
        while (total < PageSize)
        {
            var read = stream.Read(buffer, total, PageSize - total);
            if (read == 0) return false;
            total += read;
        }
        return true;
    }

    public static bool TryParseBsonDocument(ReadOnlySpan<byte> data, out Dictionary<string, object?> document)
    {
        document = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        return TryReadBsonDocumentCore(data, ref offset, out document, depth: 0);
    }

    private static bool TryReadBsonDocumentCore(
        ReadOnlySpan<byte> data,
        ref int offset,
        out Dictionary<string, object?> document,
        int depth)
    {
        document = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (depth > 32 || offset + 5 > data.Length) return false;

        var start = offset;
        var size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        if (size < 5 || start + size > data.Length) return false;

        var end = start + size - 1;
        if (data[end] != 0) return false;
        offset += 4;

        while (offset < end)
        {
            var type = data[offset++];
            if (type == 0) break;

            if (!TryReadCString(data, ref offset, end, out var name))
                return false;

            if (!TryReadBsonValue(data, type, ref offset, end, depth, out var value))
                return false;

            document[name] = value;
        }

        offset = start + size;
        return true;
    }

    private static bool TryReadBsonValue(
        ReadOnlySpan<byte> data,
        byte type,
        ref int offset,
        int end,
        int depth,
        out object? value)
    {
        value = null;
        switch (type)
        {
            case 0x01: // Double
                if (offset + 8 > end) return false;
                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8)));
                offset += 8;
                return true;
            case 0x02: // UTF-8 String
            case 0x0D: // JS Code
            case 0x0E: // Symbol
                if (offset + 4 > end) return false;
                var strLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
                offset += 4;
                if (strLen < 1 || offset + strLen > end) return false;
                value = Encoding.UTF8.GetString(data.Slice(offset, strLen - 1));
                offset += strLen;
                return true;
            case 0x03: // Embedded Document
                if (!TryReadBsonDocumentCore(data, ref offset, out var nested, depth + 1)) return false;
                value = nested;
                return true;
            case 0x04: // Array
                if (!TryReadBsonDocumentCore(data, ref offset, out var arrDoc, depth + 1)) return false;
                var list = new List<object?>(arrDoc.Count);
                for (var idx = 0; idx < arrDoc.Count; idx++)
                {
                    if (arrDoc.TryGetValue(idx.ToString(System.Globalization.CultureInfo.InvariantCulture), out var item))
                        list.Add(item);
                }
                if (list.Count == 0 && arrDoc.Count > 0) list.AddRange(arrDoc.Values);
                value = list;
                return true;
            case 0x05: // Binary
                if (offset + 5 > end) return false;
                var binLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
                var subtype = data[offset + 4];
                offset += 5;
                if (binLen < 0 || offset + binLen > end) return false;
                var bytes = data.Slice(offset, binLen);
                offset += binLen;
                if ((subtype is 0x03 or 0x04) && binLen == 16)
                {
                    value = new Guid(bytes);
                }
                else
                {
                    value = bytes.ToArray();
                }
                return true;
            case 0x06: // Undefined
            case 0x0A: // Null
            case 0xFF: // MinKey
            case 0x7F: // MaxKey
                value = null;
                return true;
            case 0x07: // ObjectId (12 bytes)
                if (offset + 12 > end) return false;
                value = Convert.ToHexString(data.Slice(offset, 12)).ToLowerInvariant();
                offset += 12;
                return true;
            case 0x08: // Boolean
                if (offset + 1 > end) return false;
                value = data[offset++] != 0;
                return true;
            case 0x09: // UTC Datetime (ms since Unix epoch)
                if (offset + 8 > end) return false;
                var ms = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
                offset += 8;
                value = ms is >= -62135596800000L and <= 253402300799999L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : null;
                return true;
            case 0x0B: // Regex (2 cstrings)
                if (!TryReadCString(data, ref offset, end, out var pattern)) return false;
                if (!TryReadCString(data, ref offset, end, out var opts)) return false;
                value = $"/{pattern}/{opts}";
                return true;
            case 0x10: // Int32
                if (offset + 4 > end) return false;
                value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
                offset += 4;
                return true;
            case 0x11: // Timestamp (uint64)
            case 0x12: // Int64
                if (offset + 8 > end) return false;
                value = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
                offset += 8;
                return true;
            case 0x13: // Decimal128 (16 bytes)
                if (offset + 16 > end) return false;
                offset += 16;
                value = null;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadCString(ReadOnlySpan<byte> data, ref int offset, int end, out string value)
    {
        value = string.Empty;
        var zero = data.Slice(offset, end - offset).IndexOf((byte)0);
        if (zero < 0) return false;
        value = Encoding.UTF8.GetString(data.Slice(offset, zero));
        offset += zero + 1;
        return true;
    }

    /// <summary>
    /// Minimal LiteDB v4 + BSON v1.0 writer used exclusively by automated tests to synthesize authentic
    /// LiteDB v4 Playnite library fixtures without third-party NuGet dependencies.
    /// </summary>
    internal static void WriteSyntheticLiteDbV4(string filePath, IEnumerable<Dictionary<string, object?>> documents)
    {
        var encodedDocs = documents.Select(EncodeBsonDocument).ToList();
        var pages = new List<byte[]>();

        // Page 0: Header Page
        var header = new byte[PageSize];
        header[4] = PageTypeHeader;
        HeaderSignature.CopyTo(header, PageHeaderSize);
        header[PageHeaderSize + HeaderSignature.Length] = LiteDbV4FileVersion;
        pages.Add(header);

        byte[]? currentDataPage = null;
        var currentOffset = PageHeaderSize;
        ushort currentItemCount = 0;

        void StartNewDataPage()
        {
            if (currentDataPage is not null)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(13, 2), currentItemCount);
                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(15, 2), (ushort)(PageSize - currentOffset));
            }
            currentDataPage = new byte[PageSize];
            BinaryPrimitives.WriteUInt32LittleEndian(currentDataPage.AsSpan(0, 4), (uint)pages.Count);
            currentDataPage[4] = PageTypeData;
            BinaryPrimitives.WriteUInt32LittleEndian(currentDataPage.AsSpan(5, 4), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(currentDataPage.AsSpan(9, 4), uint.MaxValue);
            pages.Add(currentDataPage);
            currentOffset = PageHeaderSize;
            currentItemCount = 0;
        }

        const int maxBody = PageSize - PageHeaderSize;
        foreach (var docBytes in encodedDocs)
        {
            if (docBytes.Length + 8 <= maxBody)
            {
                if (currentDataPage is null || currentOffset + 8 + docBytes.Length > PageSize)
                    StartNewDataPage();

                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage!.AsSpan(currentOffset, 2), currentItemCount);
                BinaryPrimitives.WriteUInt32LittleEndian(currentDataPage.AsSpan(currentOffset + 2, 4), uint.MaxValue);
                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(currentOffset + 6, 2), (ushort)docBytes.Length);
                docBytes.CopyTo(currentDataPage!, currentOffset + 8);
                currentOffset += 8 + docBytes.Length;
                currentItemCount++;
            }
            else
            {
                // Multi-page extended block
                StartNewDataPage();
                var firstLen = maxBody - 8;
                var firstExtendPageId = (uint)pages.Count;
                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage!.AsSpan(currentOffset, 2), currentItemCount);
                BinaryPrimitives.WriteUInt32LittleEndian(currentDataPage.AsSpan(currentOffset + 2, 4), firstExtendPageId);
                BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(currentOffset + 6, 2), (ushort)firstLen);
                docBytes.AsSpan(0, firstLen).CopyTo(currentDataPage.AsSpan(currentOffset + 8, firstLen));
                currentOffset += 8 + firstLen;
                currentItemCount++;

                var remainingOffset = firstLen;
                while (remainingOffset < docBytes.Length)
                {
                    var extPage = new byte[PageSize];
                    var extPageId = (uint)pages.Count;
                    var chunkLen = Math.Min(maxBody, docBytes.Length - remainingOffset);
                    var hasMore = remainingOffset + chunkLen < docBytes.Length;
                    BinaryPrimitives.WriteUInt32LittleEndian(extPage.AsSpan(0, 4), extPageId);
                    extPage[4] = PageTypeExtend;
                    BinaryPrimitives.WriteUInt32LittleEndian(extPage.AsSpan(5, 4), uint.MaxValue);
                    BinaryPrimitives.WriteUInt32LittleEndian(extPage.AsSpan(9, 4), hasMore ? extPageId + 1 : uint.MaxValue);
                    BinaryPrimitives.WriteUInt16LittleEndian(extPage.AsSpan(13, 2), (ushort)chunkLen);
                    docBytes.AsSpan(remainingOffset, chunkLen).CopyTo(extPage.AsSpan(PageHeaderSize, chunkLen));
                    pages.Add(extPage);
                    remainingOffset += chunkLen;
                }
            }
        }

        if (currentDataPage is not null)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(13, 2), currentItemCount);
            BinaryPrimitives.WriteUInt16LittleEndian(currentDataPage.AsSpan(15, 2), (ushort)(PageSize - currentOffset));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(61, 4), (uint)(pages.Count - 1));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (var page in pages) fs.Write(page, 0, PageSize);
    }

    private static byte[] EncodeBsonDocument(Dictionary<string, object?> doc)
    {
        using var ms = new MemoryStream(256);
        ms.Write(stackalloc byte[4]); // placeholder for length
        foreach (var (key, value) in doc)
        {
            WriteBsonElement(ms, key, value);
        }
        ms.WriteByte(0);
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), bytes.Length);
        return bytes;
    }

    private static void WriteBsonElement(MemoryStream ms, string key, object? value)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        switch (value)
        {
            case null:
                ms.WriteByte(0x0A);
                ms.Write(keyBytes); ms.WriteByte(0);
                break;
            case string s:
                ms.WriteByte(0x02);
                ms.Write(keyBytes); ms.WriteByte(0);
                var strBytes = Encoding.UTF8.GetBytes(s);
                Span<byte> lenBuf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, strBytes.Length + 1);
                ms.Write(lenBuf);
                ms.Write(strBytes);
                ms.WriteByte(0);
                break;
            case bool b:
                ms.WriteByte(0x08);
                ms.Write(keyBytes); ms.WriteByte(0);
                ms.WriteByte(b ? (byte)1 : (byte)0);
                break;
            case int i32:
                ms.WriteByte(0x10);
                ms.Write(keyBytes); ms.WriteByte(0);
                Span<byte> i32Buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(i32Buf, i32);
                ms.Write(i32Buf);
                break;
            case long i64:
                ms.WriteByte(0x12);
                ms.Write(keyBytes); ms.WriteByte(0);
                Span<byte> i64Buf = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(i64Buf, i64);
                ms.Write(i64Buf);
                break;
            case double d:
                ms.WriteByte(0x01);
                ms.Write(keyBytes); ms.WriteByte(0);
                Span<byte> dBuf = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(dBuf, BitConverter.DoubleToInt64Bits(d));
                ms.Write(dBuf);
                break;
            case Guid guid:
                ms.WriteByte(0x05);
                ms.Write(keyBytes); ms.WriteByte(0);
                Span<byte> gLen = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(gLen, 16);
                ms.Write(gLen);
                ms.WriteByte(0x03);
                ms.Write(guid.ToByteArray());
                break;
            case DateTimeOffset dto:
                ms.WriteByte(0x09);
                ms.Write(keyBytes); ms.WriteByte(0);
                Span<byte> dtBuf = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(dtBuf, dto.ToUnixTimeMilliseconds());
                ms.Write(dtBuf);
                break;
            case Dictionary<string, object?> nested:
                ms.WriteByte(0x03);
                ms.Write(keyBytes); ms.WriteByte(0);
                var nestedBytes = EncodeBsonDocument(nested);
                ms.Write(nestedBytes);
                break;
            case IEnumerable<object?> list:
                ms.WriteByte(0x04);
                ms.Write(keyBytes); ms.WriteByte(0);
                var arrDoc = new Dictionary<string, object?>();
                var idx = 0;
                foreach (var item in list) arrDoc[(idx++).ToString(System.Globalization.CultureInfo.InvariantCulture)] = item;
                ms.Write(EncodeBsonDocument(arrDoc));
                break;
        }
    }
}
