namespace LauncherLess.Desktop.Services.Media;

public readonly record struct VideoByteRange(long Start, long End)
{
    public long Length => End - Start + 1;
    public string ToContentRange(long totalLength) => $"bytes {Start}-{End}/{totalLength}";
}

public static class VideoByteRangeParser
{
    public static bool TryParse(string? header, long totalLength, out VideoByteRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(header) || totalLength <= 0) return false;
        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var specification = value[6..].Trim();
        if (specification.Length == 0 || specification.Contains(',')) return false;
        var separator = specification.IndexOf('-');
        if (separator < 0 || specification.IndexOf('-', separator + 1) >= 0) return false;
        var startText = specification[..separator].Trim();
        var endText = specification[(separator + 1)..].Trim();
        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var suffixLength)
                || suffixLength <= 0) return false;
            var start = Math.Max(0, totalLength - suffixLength);
            range = new VideoByteRange(start, totalLength - 1);
            return true;
        }

        if (!long.TryParse(startText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var first)
            || first < 0 || first >= totalLength) return false;
        var last = totalLength - 1;
        if (endText.Length > 0
            && (!long.TryParse(endText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out last) || last < first)) return false;
        range = new VideoByteRange(first, Math.Min(last, totalLength - 1));
        return true;
    }
}

public sealed class VideoMediaResponse : IDisposable
{
    private VideoMediaResponse(Stream? content, int statusCode, string reasonPhrase, string headers)
    {
        Content = content;
        StatusCode = statusCode;
        ReasonPhrase = reasonPhrase;
        Headers = headers;
    }

    public Stream? Content { get; }
    public int StatusCode { get; }
    public string ReasonPhrase { get; }
    public string Headers { get; }

    public static VideoMediaResponse Create(string path, string mimeType, string method, string? rangeHeader, Action<Stream>? opened = null, Action<Stream>? closed = null)
    {
        if (method is not ("GET" or "HEAD"))
            return new VideoMediaResponse(null, 405, "Method Not Allowed", "Allow: GET, HEAD\r\nCache-Control: no-store\r\nContent-Length: 0\r\n");

        var file = new FileInfo(path);
        if (!file.Exists || file.Length <= 0)
            return new VideoMediaResponse(null, 404, "Not Found", "Cache-Control: no-store\r\nContent-Length: 0\r\n");

        var totalLength = file.Length;
        var isRangeRequest = !string.IsNullOrWhiteSpace(rangeHeader);
        if (isRangeRequest && !VideoByteRangeParser.TryParse(rangeHeader, totalLength, out _))
            return new VideoMediaResponse(null, 416, "Range Not Satisfiable",
                $"Accept-Ranges: bytes\r\nContent-Range: bytes */{totalLength}\r\nCache-Control: no-store\r\nContent-Length: 0\r\n");

        var selectedRange = isRangeRequest ? ParseKnownValidRange(rangeHeader!, totalLength) : new VideoByteRange(0, totalLength - 1);
        var statusCode = isRangeRequest ? 206 : 200;
        var headers = new System.Text.StringBuilder()
            .Append("Content-Type: ").Append(mimeType).Append("\r\n")
            .Append("Accept-Ranges: bytes\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Content-Length: ").Append(selectedRange.Length).Append("\r\n");
        if (isRangeRequest) headers.Append("Content-Range: ").Append(selectedRange.ToContentRange(totalLength)).Append("\r\n");

        if (method == "HEAD") return new VideoMediaResponse(null, statusCode, statusCode == 206 ? "Partial Content" : "OK", headers.ToString());
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        var limited = new VideoRangeReadStream(source, selectedRange.Start, selectedRange.Length, closed);
        opened?.Invoke(limited);
        return new VideoMediaResponse(limited, statusCode, statusCode == 206 ? "Partial Content" : "OK", headers.ToString());
    }

    public void Dispose() => Content?.Dispose();

    private static VideoByteRange ParseKnownValidRange(string header, long totalLength)
    {
        if (!VideoByteRangeParser.TryParse(header, totalLength, out var range))
            throw new InvalidDataException("The video byte range is not valid.");
        return range;
    }
}

internal sealed class VideoRangeReadStream : Stream
{
    private readonly Stream _source;
    private readonly long _start;
    private readonly long _length;
    private readonly Action<Stream>? _closed;
    private long _position;
    private bool _disposed;

    public VideoRangeReadStream(Stream source, long start, long length, Action<Stream>? closed = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _start = start;
        _length = length;
        _closed = closed;
    }

    public override bool CanRead => !_disposed && _source.CanRead;
    public override bool CanSeek => !_disposed && _source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count) throw new ArgumentException("The offset and count exceed the buffer.");
        var allowed = (int)Math.Min(count, _length - _position);
        if (allowed <= 0) return 0;
        _source.Position = _start + _position;
        var read = _source.Read(buffer, offset, allowed);
        _position += read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var allowed = (int)Math.Min(buffer.Length, _length - _position);
        if (allowed <= 0) return 0;
        _source.Position = _start + _position;
        var read = _source.Read(buffer[..allowed]);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var allowed = (int)Math.Min(buffer.Length, _length - _position);
        if (allowed <= 0) return 0;
        _source.Position = _start + _position;
        var read = await _source.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > _length) throw new IOException("The requested seek is outside the video byte range.");
        _position = target;
        return target;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _source.Dispose();
            _closed?.Invoke(this);
        }
        else
        {
            _disposed = true;
        }
        base.Dispose(disposing);
    }
}
