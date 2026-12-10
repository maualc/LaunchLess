using System.IO;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Security.Cryptography;
using LaunchLess.Desktop.Infrastructure;
using SkiaSharp;

namespace LaunchLess.Desktop.Services.Media;

public sealed record MediaStorageOptions(string RootPath, long MaximumAssetBytes, long MaximumCacheBytes);

public sealed class MediaFileStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly MediaStorageOptions _options;
    private readonly string _root;
    private readonly string _originals;
    private readonly string _temporary;
    private readonly string _thumbnails;
    private readonly SemaphoreSlim _gate;
    private readonly Func<string, Stream> _openStaging;
    private readonly MediaWorkQueue? _jobs;

    public MediaFileStore(MediaStorageOptions options, MediaWorkQueue? jobs = null)
        : this(options, path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan), jobs) { }

    internal MediaFileStore(MediaStorageOptions options, Func<string, Stream> openStaging, MediaWorkQueue? jobs = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Path.IsPathFullyQualified(options.RootPath) || options.MaximumAssetBytes <= 0 || options.MaximumCacheBytes <= 0)
            throw new ArgumentException("La carpeta y los límites de medios deben ser válidos.", nameof(options));
        _options = options;
        _openStaging = openStaging ?? throw new ArgumentNullException(nameof(openStaging));
        _jobs = jobs;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        if (string.Equals(_root.TrimEnd(Path.DirectorySeparatorChar), Path.GetPathRoot(_root)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("La carpeta de medios no puede ser la raíz de una unidad.", nameof(options));
        _gate = GetGateForRoot(_root);
        _originals = Path.Combine(_root, "Originals");
        _temporary = Path.Combine(_root, "Temporary");
        _thumbnails = Path.Combine(_root, "Thumbnails");
    }

    public Task<MediaAsset> ImportLocalAsync(string path, GameMediaKind kind, MediaStorageKind storageKind, CancellationToken cancellationToken = default) =>
        Task.Run(() => ImportLocalCoreAsync(path, kind, storageKind, cancellationToken), cancellationToken);

    internal long MaximumAssetBytes => _options.MaximumAssetBytes;
    internal string StorageRoot => _root;
    internal static SemaphoreSlim GetGateForRoot(string root) => Gates.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), _ => new SemaphoreSlim(1, 1));
    internal static void ValidateStorageRoot(string path) => EnsureSafeDirectory(path);
    internal static bool IsSafeExistingStorageRoot(string path) => IsSafeExistingDirectory(path);
    internal string CreateTransferPath()
    {
        EnsureSafeDirectory(_root); EnsureSafeDirectory(_temporary);
        return Path.Combine(_temporary, Guid.NewGuid().ToString("N") + ".download.part");
    }

    public Task<string> GetThumbnailAsync(MediaAsset asset, int maximumDimension, CancellationToken cancellationToken = default) =>
        _jobs is null
            ? Task.Run(() => GetThumbnailCoreAsync(asset, maximumDimension, cancellationToken), cancellationToken)
            : EnqueueThumbnailAsync(asset, maximumDimension, cancellationToken);

    private async Task<string> EnqueueThumbnailAsync(MediaAsset asset, int maximumDimension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var ticket = await _jobs!.EnqueueAsync("Miniatura", asset.Kind, MediaNetworkOperation.LocalProcessing,
            MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia,
            (_, token) => GetThumbnailCoreAsync(asset, maximumDimension, token), cancellationToken);
        return await ticket.Completion;
    }

    public Task<int> CollectUnreferencedAsync(LibraryStore store, CancellationToken cancellationToken = default) =>
        Task.Run(() => CollectUnreferencedCoreAsync(store, cancellationToken), cancellationToken);

    private async Task<int> CollectUnreferencedCoreAsync(LibraryStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        await _gate.WaitAsync(ct);
        try
        {
            EnsureSafeDirectory(_root); EnsureSafeDirectory(_originals); EnsureSafeDirectory(_temporary); EnsureSafeDirectory(_thumbnails);
            var removed = await store.WithManagedMediaReferencesLockedAsync((references, token) =>
            {
                var deleted = new List<string>();
                foreach (var path in Directory.EnumerateFiles(_originals, "*", SearchOption.TopDirectoryOnly))
                {
                    if (token.IsCancellationRequested) break;
                    var name = Path.GetFileNameWithoutExtension(path);
                    var extension = Path.GetExtension(path);
                    if (name.Length != 64 || !name.All(Uri.IsHexDigit) || extension is not (".png" or ".jpg" or ".bmp" or ".gif" or ".mp4" or ".webm" or ".lltrailer")
                        || references.Contains(Path.GetFullPath(path))) continue;
                    try
                    {
                        var info = new FileInfo(path);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-30)) continue;
                        File.Delete(path); deleted.Add(path);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return deleted;
            }, ct);
            ct.ThrowIfCancellationRequested();
            removed += DeleteExpiredCacheFiles(_thumbnails, TimeSpan.FromDays(30), IsThumbnailName, ct);
            removed += DeleteExpiredCacheFiles(_temporary, TimeSpan.FromDays(1), IsTemporaryName, ct);
            return removed;
        }
        finally { _gate.Release(); }
    }

    private static int DeleteExpiredCacheFiles(string directory, TimeSpan age, Func<string, bool> isManagedName, CancellationToken ct)
    {
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if (!isManagedName(Path.GetFileName(path))) continue;
            try
            {
                var file = new FileInfo(path);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc > DateTime.UtcNow - age) continue;
                File.Delete(path); removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static bool IsThumbnailName(string name)
    {
        if (!name.EndsWith(".png", StringComparison.Ordinal) || name.Length < 70 || name[64] != '-' || !name.AsSpan(0, 64).ToString().All(Uri.IsHexDigit)) return false;
        return int.TryParse(name.AsSpan(65, name.Length - 69), out var size) && size is >= 16 and <= 1024;
    }

    private static bool IsTemporaryName(string name)
    {
        var suffix = name.EndsWith(".download.part", StringComparison.Ordinal) ? ".download.part" : ".part";
        return name.EndsWith(suffix, StringComparison.Ordinal) && name.Length == 32 + suffix.Length && name.AsSpan(0, 32).ToString().All(Uri.IsHexDigit);
    }

    private async Task<string> GetThumbnailCoreAsync(MediaAsset asset, int maximumDimension, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.Kind is not (GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
            || asset.Availability != MediaAvailability.LocalReady || string.IsNullOrWhiteSpace(asset.LocalPath)
            || !Path.IsPathFullyQualified(asset.LocalPath) || maximumDimension is < 16 or > 1024)
            throw new ArgumentException("No se puede generar una miniatura para este medio.");
        await _gate.WaitAsync(ct);
        string? staging = null;
        try
        {
            EnsureSafeDirectory(_root); EnsureSafeDirectory(_originals); EnsureSafeDirectory(_temporary); EnsureSafeDirectory(_thumbnails);
            if (asset.StorageKind == MediaStorageKind.Managed
                && asset.ContentHash is { Length: 64 } managedHash
                && managedHash.All(Uri.IsHexDigit)
                && File.Exists(asset.LocalPath)
                && (File.GetAttributes(asset.LocalPath) & FileAttributes.ReparsePoint) == 0)
            {
                var fastPath = Path.Combine(_thumbnails, managedHash.ToLowerInvariant() + "-" + maximumDimension + ".png");
                if (TryValidateCachedThumbnail(fastPath, maximumDimension)) return fastPath;
            }
            await using var source = new FileStream(asset.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var info = MediaImageValidator.Validate(source, ct);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, ct)).ToLowerInvariant();
            var final = Path.Combine(_thumbnails, hash + "-" + maximumDimension + ".png");
            if (TryValidateCachedThumbnail(final, maximumDimension)) return final;
            source.Position = 0;
            using var managed = new SKManagedStream(source, disposeManagedStream: false);
            using var decoded = SKBitmap.Decode(managed)
                ?? throw new InvalidDataException("No se pudo decodificar la imagen para la miniatura.");
            var targetWidth = info.Width >= info.Height
                ? maximumDimension
                : Math.Max(1, (int)Math.Round((double)info.Width * maximumDimension / info.Height));
            var targetHeight = info.Width >= info.Height
                ? Math.Max(1, (int)Math.Round((double)info.Height * maximumDimension / info.Width))
                : maximumDimension;
            using var resized = decoded.Resize(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                ?? throw new InvalidDataException("No se pudo escalar la imagen para la miniatura.");
            using var snapshot = SKImage.FromBitmap(resized);
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidDataException("No se pudo codificar la miniatura en PNG.");
            ct.ThrowIfCancellationRequested();
            staging = Path.Combine(_temporary, Guid.NewGuid().ToString("N") + ".part");
            await using (var output = _openStaging(staging))
            {
                encoded.SaveTo(output);
                await output.FlushAsync(ct);
            }
            var size = new FileInfo(staging).Length;
            if (size > _options.MaximumCacheBytes - CacheUsage(ct)) throw new IOException("No queda espacio en la cuota de medios configurada.");
            ct.ThrowIfCancellationRequested();
            File.Move(staging, final); staging = null;
            return final;
        }
        finally
        {
            if (staging is not null) { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            _gate.Release();
        }
    }

    private static bool TryValidateCachedThumbnail(string path, int maximumDimension)
    {
        if (!File.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("La miniatura no puede ser un enlace.");
        try
        {
            using var cached = File.OpenRead(path);
            using var managed = new SKManagedStream(cached, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed);
            if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0
                && codec.Info.Width <= maximumDimension && codec.Info.Height <= maximumDimension) return true;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidDataException) { }
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return false;
    }

    private async Task<MediaAsset> ImportLocalCoreAsync(string path, GameMediaKind kind, MediaStorageKind storageKind, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Selecciona una ruta absoluta.", nameof(path));
        var source = Path.GetFullPath(path);
        var file = new FileInfo(source);
        if (!file.Exists) throw new FileNotFoundException("No se encuentra el archivo seleccionado.", source);
        if (file.Length <= 0 || file.Length > _options.MaximumAssetBytes) throw new InvalidDataException("El archivo supera el límite permitido o está vacío.");
        if (storageKind == MediaStorageKind.ExternalReference)
        {
            var info = ValidateContent(source, kind, ct);
            return new MediaAsset(Guid.NewGuid().ToString("N"), kind, storageKind, source, null, null, info.Mime,
                file.Length, info.Width, info.Height, null, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
        }
        if (storageKind != MediaStorageKind.Managed) throw new ArgumentOutOfRangeException(nameof(storageKind));
        await _gate.WaitAsync(ct);
        string? staging = null;
        try
        {
            EnsureSafeDirectory(_root);
            EnsureSafeDirectory(_originals);
            EnsureSafeDirectory(_temporary);
            EnsureSafeDirectory(_thumbnails);
            staging = Path.Combine(_temporary, Guid.NewGuid().ToString("N") + ".part");
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = _openStaging(staging))
            {
                var buffer = new byte[65536]; long total = 0; int read;
                while ((read = await input.ReadAsync(buffer, ct)) != 0)
                {
                    total += read;
                    if (total > _options.MaximumAssetBytes) throw new InvalidDataException("El archivo supera el límite permitido.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                if (total == 0) throw new InvalidDataException("El archivo está vacío.");
            }
            var info = ValidateContent(staging, kind, ct);
            string hash;
            await using (var stream = new FileStream(staging, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            var final = Path.Combine(_originals, hash + info.Extension);
            var length = new FileInfo(staging).Length;
            if (File.Exists(final))
            {
                if ((File.GetAttributes(final) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("El archivo gestionado no puede ser un enlace.");
                await using (var existing = File.OpenRead(final))
                {
                    var existingHash = await SHA256.HashDataAsync(existing, ct);
                    if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), existingHash))
                        throw new InvalidDataException("El archivo gestionado existente no coincide con su identificador.");
                }
                File.SetLastWriteTimeUtc(final, DateTime.UtcNow);
                File.Delete(staging); staging = null;
            }
            else
            {
                var used = CacheUsage(ct);
                if (length > _options.MaximumCacheBytes - used) throw new IOException("No queda espacio en la cuota de medios configurada.");
                ct.ThrowIfCancellationRequested();
                File.Move(staging, final); staging = null;
            }
            return new MediaAsset(Guid.NewGuid().ToString("N"), kind, storageKind, final, null, hash, info.Mime,
                length, info.Width, info.Height, null, DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
        }
        finally
        {
            if (staging is not null) { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            _gate.Release();
        }
    }

    private long CacheUsage(CancellationToken ct)
    {
        long used = 0;
        foreach (var folder in new[] { _originals, _thumbnails })
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            var item = new FileInfo(path);
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("La carpeta de medios contiene un enlace inesperado.");
            used = checked(used + item.Length);
        }
        return used;
    }

    private static (string Extension, string Mime, int? Width, int? Height) ValidateContent(string path, GameMediaKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
        {
            var image = MediaImageValidator.Validate(path, ct);
            return (image.Extension, image.Mime, image.Width, image.Height);
        }
        if (kind is not (GameMediaKind.Trailer or GameMediaKind.PersonalClip)) throw new ArgumentOutOfRangeException(nameof(kind));
        using var video = File.OpenRead(path); Span<byte> header = stackalloc byte[12];
        if (video.Read(header) < header.Length) throw new InvalidDataException("El vídeo está incompleto.");
        video.Position = 0;
        if (header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            ValidateMp4(video, ct);
            return (".mp4", "video/mp4", null, null);
        }
        if (header[0] == 0x1a && header[1] == 0x45 && header[2] == 0xdf && header[3] == 0xa3)
        {
            ValidateWebM(video);
            return (".webm", "video/webm", null, null);
        }
        throw new InvalidDataException("El contenedor de vídeo no está permitido.");
    }

    private static void ValidateMp4(Stream stream, CancellationToken ct)
    {
        var foundType = false; var foundMetadata = false; var foundData = false; var first = true;
        Span<byte> box = stackalloc byte[16];
        while (stream.Position < stream.Length)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = stream.Length - stream.Position;
            if (remaining < 8) throw new InvalidDataException("El vídeo MP4 tiene una estructura incompleta.");
            stream.ReadExactly(box[..8]);
            var size = (ulong)BinaryPrimitives.ReadUInt32BigEndian(box[..4]);
            var headerSize = 8UL;
            if (size == 1)
            {
                if (remaining < 16) throw new InvalidDataException("El vídeo MP4 tiene una estructura incompleta.");
                stream.ReadExactly(box[8..16]); size = BinaryPrimitives.ReadUInt64BigEndian(box[8..16]); headerSize = 16;
            }
            else if (size == 0) size = (ulong)remaining;
            if (size < headerSize || size > (ulong)remaining) throw new InvalidDataException("El vídeo MP4 tiene una estructura incompleta.");
            var type = System.Text.Encoding.ASCII.GetString(box[4..8]);
            if (first && (type != "ftyp" || size < headerSize + 8)) throw new InvalidDataException("Falta la cabecera del vídeo MP4.");
            foundType |= type == "ftyp"; foundMetadata |= type == "moov" && size > headerSize;
            foundData |= type == "mdat" && size > headerSize;
            stream.Position += checked((long)(size - headerSize)); first = false;
        }
        if (!foundType || !foundMetadata || !foundData) throw new InvalidDataException("El vídeo MP4 no contiene datos completos.");
    }

    private static void ValidateWebM(Stream stream)
    {
        Span<byte> signature = stackalloc byte[4]; stream.ReadExactly(signature);
        var headerLength = ReadEbmlSize(stream);
        if (headerLength is < 1 or > 1048576 || headerLength > (ulong)(stream.Length - stream.Position))
            throw new InvalidDataException("La cabecera WebM está incompleta.");
        var header = new byte[(int)headerLength]; stream.ReadExactly(header);
        if (header.AsSpan().IndexOf("webm"u8) < 0) throw new InvalidDataException("El archivo no declara el formato WebM.");
        if (stream.Length - stream.Position < 6) throw new InvalidDataException("El vídeo WebM está incompleto.");
        stream.ReadExactly(signature);
        if (!signature.SequenceEqual(new byte[] { 0x18, 0x53, 0x80, 0x67 })) throw new InvalidDataException("Falta el segmento de vídeo WebM.");
        var segmentLength = ReadEbmlSize(stream);
        if (segmentLength == 0 || stream.Position >= stream.Length
            || (segmentLength != ulong.MaxValue && segmentLength > (ulong)(stream.Length - stream.Position)))
            throw new InvalidDataException("El segmento de vídeo WebM está incompleto.");
    }

    private static ulong ReadEbmlSize(Stream stream)
    {
        var first = stream.ReadByte();
        if (first <= 0) throw new InvalidDataException("El tamaño WebM no es válido.");
        var mask = 0x80; var length = 1;
        while ((first & mask) == 0 && length < 8) { mask >>= 1; length++; }
        if (mask == 0) throw new InvalidDataException("El tamaño WebM no es válido.");
        ulong value = (uint)(first & (mask - 1));
        for (var i = 1; i < length; i++)
        {
            var next = stream.ReadByte();
            if (next < 0) throw new InvalidDataException("El tamaño WebM está incompleto.");
            value = (value << 8) | (byte)next;
        }
        return value == ((1UL << (7 * length)) - 1) ? ulong.MaxValue : value;
    }

    private static void EnsureSafeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? throw new InvalidDataException("La carpeta de medios no es absoluta.");
        foreach (var segment in full[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) Directory.CreateDirectory(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("La carpeta de medios no puede atravesar enlaces de sistema de archivos.");
        }
    }

    private static bool IsSafeExistingDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var volumeRoot = Path.GetPathRoot(full);
            if (volumeRoot is null || string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), volumeRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return false;
            var current = volumeRoot;
            foreach (var segment in full[volumeRoot.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            return false;
        }
    }
}
