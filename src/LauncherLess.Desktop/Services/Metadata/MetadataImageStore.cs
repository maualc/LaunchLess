using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Metadata;

public sealed class MetadataImageStore : IDisposable
{
    public const long MaximumFileBytes = 20L * 1024 * 1024;
    private const int MaximumDimension = 16_384;
    private const long MaximumPixels = 80_000_000;
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _mediaRoot;
    private readonly string _stagingRoot;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public MetadataImageStore(string dataRoot, HttpClient? httpClient = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _mediaRoot = Path.GetFullPath(Path.Combine(_dataRoot, "Media"));
        _root = Path.Combine(_mediaRoot, "Metadata");
        _stagingRoot = Path.Combine(_root, "Staging");
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<PreparedMetadataImage> PrepareAsync(MetadataImageRole role, MetadataImageEdit edit, CancellationToken cancellationToken = default)
    {
        if (edit.Action != MetadataChangeAction.Set) throw new ArgumentException("Solo se preparan medios que se van a asignar.", nameof(edit));
        var hasLocalPath = !string.IsNullOrWhiteSpace(edit.LocalPath);
        var hasProviderUrl = !string.IsNullOrWhiteSpace(edit.ProviderUrl);
        if (hasLocalPath == hasProviderUrl) throw new InvalidDataException("Elige exactamente un archivo local o una imagen del proveedor.");
        if ((edit.Source == MetadataFieldSource.Manual && hasProviderUrl) || (edit.Source == MetadataFieldSource.Igdb && hasLocalPath))
            throw new InvalidDataException("La procedencia de la imagen no coincide con el origen elegido.");
        EnsureDirectoryLayout();
        string stagingPath = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            if (!string.IsNullOrWhiteSpace(edit.ProviderUrl))
                await DownloadAsync(edit.ProviderUrl, stagingPath, cancellationToken);
            else if (!string.IsNullOrWhiteSpace(edit.LocalPath))
                await CopyLocalAsync(edit.LocalPath, stagingPath, cancellationToken);
            else
                throw new InvalidDataException("Elige una imagen local o una imagen del proveedor.");

            var format = await ValidateImageAsync(stagingPath, cancellationToken);
            var extension = format switch { "png" => ".png", "jpeg" => ".jpg", "bmp" => ".bmp", "gif" => ".gif", _ => throw new InvalidDataException("El formato de imagen no está permitido.") };
            string contentHash;
            await using (var staged = new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                contentHash = Convert.ToHexString(await SHA256.HashDataAsync(staged, cancellationToken)).ToLowerInvariant();
            var finalPath = Path.Combine(_root, contentHash + extension);
            if (File.Exists(finalPath)) TryDelete(stagingPath);
            else File.Move(stagingPath, finalPath, overwrite: false);
            return new PreparedMetadataImage(role, finalPath, edit.Source, edit.ProviderUrl, edit.Source == MetadataFieldSource.Manual);
        }
        finally
        {
            TryDelete(stagingPath);
        }
    }

    public async Task<BitmapSource> LoadPreviewAsync(string url, CancellationToken cancellationToken = default, bool allowSteamArtwork = false)
    {
        EnsureDirectoryLayout();
        var stagingPath = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N") + ".preview");
        try
        {
            await DownloadAsync(url, stagingPath, cancellationToken, allowSteamArtwork);
            await ValidateImageAsync(stagingPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 96;
            image.UriSource = new Uri(stagingPath, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        finally { TryDelete(stagingPath); }
    }

    public void DeletePrepared(PreparedMetadataImage? image)
    {
        if (image is null) return;
        var candidate = Path.GetFullPath(image.LocalPath);
        // Published files are content-addressed and may already be referenced by another game.
        // Leave those to the mark/sweep collector; only per-operation staging files are disposable.
        if (!IsWithin(_stagingRoot, candidate) || !IsSafeDirectory(_dataRoot) || !IsSafeDirectory(_mediaRoot)
            || !IsSafeDirectory(_root) || !IsSafeDirectory(_stagingRoot)) return;
        TryDelete(candidate);
    }

    public async Task CollectUnreferencedAsync(LibraryStore store, CancellationToken cancellationToken = default)
    {
        var references = await store.GetManagedMetadataImageReferencesAsync(cancellationToken);
        var normalizedReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference) || !Path.IsPathFullyQualified(reference)) continue;
            var fullPath = Path.GetFullPath(reference);
            if (IsWithin(_root, fullPath)) normalizedReferences.Add(fullPath);
        }

        if (!IsSafeDirectory(_dataRoot) || !IsSafeDirectory(_mediaRoot) || !IsSafeDirectory(_root)) return;
        var expiry = DateTime.UtcNow.AddDays(-30);
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!IsManagedImageName(name) || normalizedReferences.Contains(Path.GetFullPath(path))) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || File.GetLastWriteTimeUtc(path) > expiry) continue;
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not collect an unreferenced metadata image: {0}", error.Message);
            }
        }

        // Download/preview staging has no database references. A one-day grace period avoids
        // racing an active preview while still cleaning debris left by a process crash.
        if (!IsSafeDirectory(_stagingRoot)) return;
        var stagingExpiry = DateTime.UtcNow.AddDays(-1);
        foreach (var path in Directory.EnumerateFiles(_stagingRoot, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                    || Path.GetExtension(path) is not (".part" or ".preview")
                    || File.GetLastWriteTimeUtc(path) > stagingExpiry) continue;
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not collect abandoned metadata image staging file: {0}", error.Message);
            }
        }
    }

    public bool IsManagedMetadataPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        return IsWithin(_root, Path.GetFullPath(path));
    }

    private async Task DownloadAsync(string url, string destination, CancellationToken cancellationToken, bool allowSteamArtwork = false)
    {
        if (!TryValidateImageUrl(new Uri(url, UriKind.Absolute), out var current, allowSteamArtwork)) throw new InvalidDataException("La URL de imagen no pertenece a un servidor de imágenes seguro.");
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (IsRedirect(response.StatusCode))
            {
                if (redirects == 3 || response.Headers.Location is null) throw new InvalidDataException("El servidor de imágenes redirigió demasiadas veces.");
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(current, response.Headers.Location);
                if (!TryValidateImageUrl(next, out current, allowSteamArtwork)) throw new InvalidDataException("La redirección apunta a un destino de imagen no permitido.");
                continue;
            }
            if (!response.IsSuccessStatusCode) throw new IOException("No se pudo descargar la imagen seleccionada.");
            if (response.Content.Headers.ContentLength is > MaximumFileBytes) throw new InvalidDataException("La imagen supera el límite de 20 MB.");
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is not null && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && contentType != "application/octet-stream")
                throw new InvalidDataException("El servidor no ha devuelto un tipo de contenido de imagen.");
            await CopyBoundedAsync(await response.Content.ReadAsStreamAsync(cancellationToken), destination, cancellationToken);
            return;
        }
        throw new InvalidDataException("No se pudo seguir la redirección de la imagen.");
    }

    private static bool TryValidateImageUrl(Uri url, out Uri accepted, bool allowSteamArtwork = false)
    {
        accepted = url;
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(url.UserInfo)
            || !string.IsNullOrEmpty(url.Fragment) || url.Port != 443 || url.AbsolutePath.Length > 512) return false;
        if (string.Equals(url.IdnHost, "images.igdb.com", StringComparison.OrdinalIgnoreCase))
            return url.AbsolutePath.StartsWith("/igdb/image/upload/", StringComparison.Ordinal);
        return allowSteamArtwork
            && (string.Equals(url.IdnHost, "cdn.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                || string.Equals(url.IdnHost, "shared.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                || string.Equals(url.IdnHost, "cdn.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            && System.Text.RegularExpressions.Regex.IsMatch(url.AbsolutePath,
                @"^/(?:store_item_assets/)?steam/apps/[0-9]+/library_600x900\.jpg$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task CopyLocalAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(source);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("No se encuentra la imagen seleccionada.", fullPath);
        if (info.Length <= 0 || info.Length > MaximumFileBytes) throw new InvalidDataException("La imagen debe ocupar entre 1 byte y 20 MB.");
        await using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CopyBoundedAsync(input, destination, cancellationToken);
    }

    private static async Task CopyBoundedAsync(Stream input, string destination, CancellationToken cancellationToken)
    {
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024]; long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > MaximumFileBytes) throw new InvalidDataException("La imagen supera el límite de 20 MB.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (total == 0) throw new InvalidDataException("El archivo de imagen está vacío.");
    }

    private static async Task<string> ValidateImageAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        var frame = decoder.Frames.FirstOrDefault() ?? throw new InvalidDataException("El archivo no contiene una imagen válida.");
        if (frame.PixelWidth < 32 || frame.PixelHeight < 32 || frame.PixelWidth > MaximumDimension || frame.PixelHeight > MaximumDimension
            || (long)frame.PixelWidth * frame.PixelHeight > MaximumPixels)
            throw new InvalidDataException("Las dimensiones de la imagen no están permitidas.");
        var format = decoder.CodecInfo.FriendlyName.ToLowerInvariant();
        if (format.Contains("png", StringComparison.Ordinal)) return "png";
        if (format.Contains("jpeg", StringComparison.Ordinal) || format.Contains("jpg", StringComparison.Ordinal)) return "jpeg";
        if (format.Contains("bmp", StringComparison.Ordinal) || format.Contains("bitmap", StringComparison.Ordinal)) return "bmp";
        if (format.Contains("gif", StringComparison.Ordinal)) return "gif";
        throw new InvalidDataException("Usa una imagen PNG, JPEG, BMP o GIF.");
    }

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != "." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private void EnsureDirectoryLayout()
    {
        if (!IsSafeDirectory(_dataRoot)) throw new InvalidDataException("La carpeta de datos no puede ser un enlace de sistema de archivos.");
        Directory.CreateDirectory(_mediaRoot);
        if (!IsSafeDirectory(_mediaRoot)) throw new InvalidDataException("La carpeta de medios no puede ser un enlace de sistema de archivos.");
        Directory.CreateDirectory(_root);
        if (!IsSafeDirectory(_root)) throw new InvalidDataException("La carpeta de metadatos no puede ser un enlace de sistema de archivos.");
        Directory.CreateDirectory(_stagingRoot);
        if (!IsSafeDirectory(_stagingRoot)) throw new InvalidDataException("La carpeta temporal de imágenes no puede ser un enlace de sistema de archivos.");
    }

    private static bool IsSafeDirectory(string path)
    {
        try { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private static bool IsManagedImageName(string name)
    {
        var extension = Path.GetExtension(name);
        if (extension is not (".png" or ".jpg" or ".bmp" or ".gif")) return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        return (stem.Length is 32 or 64) && stem.All(Uri.IsHexDigit);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

public sealed record PreparedMetadataImage(MetadataImageRole Role, string LocalPath, MetadataFieldSource Source, string? ProviderUrl, bool IsManual);
