using System.IO;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Media;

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

    public MediaFileStore(MediaStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Path.IsPathFullyQualified(options.RootPath) || options.MaximumAssetBytes <= 0 || options.MaximumCacheBytes <= 0)
            throw new ArgumentException("La carpeta y los límites de medios deben ser válidos.", nameof(options));
        _options = options;
        _root = Path.GetFullPath(options.RootPath);
        if (string.Equals(_root.TrimEnd(Path.DirectorySeparatorChar), Path.GetPathRoot(_root)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("La carpeta de medios no puede ser la raíz de una unidad.", nameof(options));
        _gate = Gates.GetOrAdd(_root, _ => new SemaphoreSlim(1, 1));
        _originals = Path.Combine(_root, "Originals");
        _temporary = Path.Combine(_root, "Temporary");
        _thumbnails = Path.Combine(_root, "Thumbnails");
    }

    public Task<MediaAsset> ImportLocalAsync(string path, GameMediaKind kind, MediaStorageKind storageKind, CancellationToken cancellationToken = default) =>
        Task.Run(() => ImportLocalCoreAsync(path, kind, storageKind, cancellationToken), cancellationToken);

    internal long MaximumAssetBytes => _options.MaximumAssetBytes;
    internal string StorageRoot => _root;
    internal string CreateTransferPath()
    {
        EnsureSafeDirectory(_root); EnsureSafeDirectory(_temporary);
        return Path.Combine(_temporary, Guid.NewGuid().ToString("N") + ".download.part");
    }

    public Task<string> GetThumbnailAsync(MediaAsset asset, int maximumDimension, CancellationToken cancellationToken = default) =>
        Task.Run(() => GetThumbnailCoreAsync(asset, maximumDimension, cancellationToken), cancellationToken);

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
            var info = ValidateContent(asset.LocalPath, asset.Kind, ct);
            await using var source = new FileStream(asset.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, ct)).ToLowerInvariant();
            var final = Path.Combine(_thumbnails, hash + "-" + maximumDimension + ".png");
            if (File.Exists(final))
            {
                if ((File.GetAttributes(final) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("La miniatura no puede ser un enlace.");
                return final;
            }
            source.Position = 0;
            var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
            if (info.Width >= info.Height) image.DecodePixelWidth = maximumDimension; else image.DecodePixelHeight = maximumDimension;
            image.StreamSource = source; image.EndInit(); image.Freeze();
            ct.ThrowIfCancellationRequested();
            staging = Path.Combine(_temporary, Guid.NewGuid().ToString("N") + ".part");
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); encoder.Save(output);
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
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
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
                await using var existing = File.OpenRead(final);
                var existingHash = await SHA256.HashDataAsync(existing, ct);
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), existingHash))
                    throw new InvalidDataException("El archivo gestionado existente no coincide con su identificador.");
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
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault() ?? throw new InvalidDataException("El archivo no contiene una imagen válida.");
            if (frame.PixelWidth < 32 || frame.PixelHeight < 32 || frame.PixelWidth > 16384 || frame.PixelHeight > 16384 || (long)frame.PixelWidth * frame.PixelHeight > 80000000)
                throw new InvalidDataException("Las dimensiones de la imagen no están permitidas.");
            var format = decoder.CodecInfo.FriendlyName.ToLowerInvariant();
            var (ext, mime) = format.Contains("png") ? (".png", "image/png") : format.Contains("jpeg") || format.Contains("jpg") ? (".jpg", "image/jpeg")
                : format.Contains("bmp") || format.Contains("bitmap") ? (".bmp", "image/bmp") : format.Contains("gif") ? (".gif", "image/gif")
                : throw new InvalidDataException("El formato de imagen no está permitido.");
            return (ext, mime, frame.PixelWidth, frame.PixelHeight);
        }
        if (kind is not (GameMediaKind.Trailer or GameMediaKind.PersonalClip)) throw new ArgumentOutOfRangeException(nameof(kind));
        using var video = File.OpenRead(path); Span<byte> header = stackalloc byte[12];
        if (video.Read(header) < header.Length) throw new InvalidDataException("El vídeo está incompleto.");
        if (header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p') return (".mp4", "video/mp4", null, null);
        if (header[0] == 0x1a && header[1] == 0x45 && header[2] == 0xdf && header[3] == 0xa3) return (".webm", "video/webm", null, null);
        throw new InvalidDataException("El contenedor de vídeo no está permitido.");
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
}
