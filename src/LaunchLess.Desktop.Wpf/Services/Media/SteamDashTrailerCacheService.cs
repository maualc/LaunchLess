using LaunchLess.Desktop.Infrastructure;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LaunchLess.Desktop.Services.Media;

internal sealed record SteamDashTrailerCacheInfo(string AppId, string MediaId, string DisplayName,
    int Width, int Height, long DurationMilliseconds);

public sealed class SteamDashTrailerCacheService : IDisposable
{
    public const string PackageMimeType = "application/vnd.launchless.dash-cache+zip";
    private const string LegacyPackageMimeType = "application/vnd.launcherless.dash-cache+zip";

    public static bool IsPackageMimeType(string? mimeType) =>
        string.Equals(mimeType, PackageMimeType, StringComparison.Ordinal)
        || string.Equals(mimeType, LegacyPackageMimeType, StringComparison.Ordinal);
    private const long MaximumPackageBytes = 96L * 1024 * 1024;
    private const int MaximumManifestBytes = 4 * 1024 * 1024;
    private const int MaximumSegmentBytes = 16 * 1024 * 1024;
    private const int MaximumSegmentsPerTrack = 60;
    private const int MaximumTracks = 2;
    private static readonly TimeSpan MaximumPlayableDuration = TimeSpan.FromMinutes(1);
    private static readonly XNamespace DashNamespace = "urn:mpeg:dash:schema:mpd:2011";
    private static readonly Regex NumberPlaceholder = new(@"\$Number(?:%0(?<width>\d{1,2})d)?\$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CacheEntryPath = new(@"^(?:manifest\.mpd|cache\.json|(?:video|audio)/(?:init\.m4s|segment-\d{5}\.m4s))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PlaybackEntryPath = new(@"^(?:manifest\.mpd|(?:video|audio)/(?:init\.m4s|segment-\d{5}\.m4s))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly LibraryStore _store;
    private readonly MediaCatalogService _catalog;
    private readonly MediaPolicyService _policy;
    private readonly MediaWorkQueue _jobs;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamDashTrailerCacheService(LibraryStore store, MediaCatalogService catalog, MediaPolicyService policy,
        MediaWorkQueue jobs, HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromMinutes(3);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LaunchLess/1.0 (+https://github.com/maualc/LaunchLess)");
    }

    public async Task<MediaAsset> DownloadAsync(MediaQueryContext context, MediaCandidate candidate,
        MediaRequestTrigger trigger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(candidate);
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.PersistentDownload,
            trigger, cancellationToken);
        if (candidate.Kind != GameMediaKind.Trailer || candidate.Provider != "Steam"
            || candidate.ExternalProductId != context.ExternalProductId
            || !SteamStoreTrailerProvider.IsApprovedManifestUri(candidate.SourceUri ?? new Uri("https://invalid.example/"), context.ExternalProductId))
            throw new InvalidDataException("El manifiesto del trailer no corresponde a una fuente Steam aprobada.");

        var ticket = await _jobs.EnqueueAsync($"{candidate.DisplayName ?? "Steam trailer"} · caché", GameMediaKind.Trailer,
            MediaNetworkOperation.PersistentDownload, trigger, MediaWorkClass.HeavyMedia,
            (progress, token) => DownloadCoreAsync(context, candidate, progress, token), cancellationToken);
        return await ticket.Completion;
    }

    private async Task<MediaAsset> DownloadCoreAsync(MediaQueryContext context, MediaCandidate candidate,
        IProgress<MediaWorkProgress> progress, CancellationToken cancellationToken)
    {
        var manifestUri = candidate.SourceUri!;
        var appId = context.ExternalProductId;
        var manifestBytes = await FetchBoundedAsync(manifestUri, MaximumManifestBytes, cancellationToken);
        var plan = ParseRemoteManifest(manifestBytes, manifestUri, appId);
        cancellationToken.ThrowIfCancellationRequested();

        var storage = await MediaStorageSettings.CreateStoreAsync(_store, cancellationToken);
        var stagingPath = storage.CreateTransferPath();
        var downloadedBytes = 0L;
        try
        {
            await using (var output = new FileStream(stagingPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var videoInit = await DownloadEntryAsync(archive, "video/init.m4s", plan.Video.InitializationUri,
                        downloadedBytes, progress, cancellationToken);
                    downloadedBytes = checked(downloadedBytes + videoInit);
                    var audioInit = await DownloadEntryAsync(archive, "audio/init.m4s", plan.Audio.InitializationUri,
                        downloadedBytes, progress, cancellationToken);
                    downloadedBytes = checked(downloadedBytes + audioInit);

                    for (var index = 0; index < plan.Video.Segments.Count; index++)
                    {
                        var name = $"video/segment-{index + 1:00000}.m4s";
                        var bytes = await DownloadEntryAsync(archive, name, plan.Video.Segments[index],
                            downloadedBytes, progress, cancellationToken);
                        downloadedBytes = checked(downloadedBytes + bytes);
                    }
                    for (var index = 0; index < plan.Audio.Segments.Count; index++)
                    {
                        var name = $"audio/segment-{index + 1:00000}.m4s";
                        var bytes = await DownloadEntryAsync(archive, name, plan.Audio.Segments[index],
                            downloadedBytes, progress, cancellationToken);
                        downloadedBytes = checked(downloadedBytes + bytes);
                    }

                    WriteEntry(archive, "manifest.mpd", BuildOfflineManifest(plan));
                    var metadata = new CacheMetadata(1, "Steam", appId, candidate.ProviderMediaId ?? "",
                        string.IsNullOrWhiteSpace(candidate.DisplayName) ? "Steam trailer" : candidate.DisplayName,
                        plan.Width, plan.Height, checked((long)(plan.Duration.TotalMilliseconds)));
                    WriteEntry(archive, "cache.json", JsonSerializer.SerializeToUtf8Bytes(metadata));
                }
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var packageInfo = new FileInfo(stagingPath);
            var maximumAssetBytes = Math.Min(MaximumPackageBytes, MediaStorageSettings.DefaultMaximumAssetBytes);
            if (!packageInfo.Exists || packageInfo.Length <= 0 || packageInfo.Length > maximumAssetBytes)
                throw new InvalidDataException("La caché del trailer supera el límite permitido.");
            var hash = await ComputeSha256Async(stagingPath, cancellationToken);
            var finalPath = Path.Combine(storage.StorageRoot, "Originals", hash + ".lltrailer");
            var managedRootGate = MediaFileStore.GetGateForRoot(storage.StorageRoot);
            await managedRootGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                MediaFileStore.ValidateStorageRoot(Path.Combine(storage.StorageRoot, "Originals"));
                if (File.Exists(finalPath))
                {
                    if (!TryValidatePackage(finalPath, hash, out _))
                        throw new InvalidDataException("La caché existente no coincide con su hash de contenido.");
                    File.Delete(stagingPath);
                }
                else
                {
                    var usedBytes = GetCacheUsage(storage.StorageRoot, cancellationToken);
                    if (packageInfo.Length > MediaStorageSettings.DefaultMaximumCacheBytes - usedBytes)
                        throw new IOException("No queda espacio en la cuota de medios configurada.");
                    File.Move(stagingPath, finalPath);
                }

                var asset = new MediaAsset("steam-trailer-cache-" + Guid.NewGuid().ToString("N"), GameMediaKind.Trailer,
                    MediaStorageKind.Managed, finalPath, null, hash, PackageMimeType, new FileInfo(finalPath).Length,
                    plan.Width, plan.Height, checked((long)plan.Duration.TotalMilliseconds),
                    DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
                await _catalog.SaveAsync(context, asset, candidate, pinned: false, cancellationToken);
                progress.Report(new MediaWorkProgress(downloadedBytes, downloadedBytes, "MediaJobStageReady"));
                return asset;
            }
            finally { managedRootGate.Release(); }
        }
        finally
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<long> DownloadEntryAsync(ZipArchive archive, string entryName, Uri uri,
        long alreadyDownloaded, IProgress<MediaWorkProgress> progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RejectRedirect(response.StatusCode);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumSegmentBytes)
            throw new InvalidDataException("Un segmento del trailer supera el límite permitido.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
        await using var output = entry.Open();
        var buffer = new byte[64 * 1024];
        var entryBytes = 0L;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            entryBytes = checked(entryBytes + read);
            if (entryBytes > MaximumSegmentBytes || alreadyDownloaded + entryBytes > MaximumPackageBytes)
                throw new InvalidDataException("La caché del trailer supera el límite permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            progress.Report(new MediaWorkProgress(alreadyDownloaded + entryBytes, null, "MediaTrailerCacheDownloading"));
        }
        if (entryBytes == 0) throw new InvalidDataException("Steam devolvió un segmento vacío.");
        return entryBytes;
    }

    private async Task<byte[]> FetchBoundedAsync(Uri uri, int maximumBytes, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RejectRedirect(response.StatusCode);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length > maximumBytes)
            throw new InvalidDataException("El manifiesto DASH supera el tamaño permitido.");
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new InvalidDataException("El manifiesto DASH supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    private static RemoteCachePlan ParseRemoteManifest(byte[] bytes, Uri manifestUri, string appId)
    {
        XDocument document;
        using (var input = new MemoryStream(bytes))
        using (var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumManifestBytes,
            IgnoreComments = true, IgnoreProcessingInstructions = true
        })) document = XDocument.Load(reader, LoadOptions.None);

        var root = document.Root;
        if (root?.Name != DashNamespace + "MPD" || (string?)root.Attribute("type") != "static")
            throw new InvalidDataException("Steam no devolvió un manifiesto DASH estático compatible.");
        var durationText = (string?)root.Attribute("mediaPresentationDuration");
        TimeSpan duration;
        try { duration = durationText is null ? TimeSpan.Zero : XmlConvert.ToTimeSpan(durationText); }
        catch (FormatException exception) { throw new InvalidDataException("La duración DASH no es válida.", exception); }
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(4))
            throw new InvalidDataException("La duración DASH está fuera del rango permitido.");

        var periods = root.Elements(DashNamespace + "Period").ToArray();
        if (periods.Length != 1) throw new InvalidDataException("Solo se admite un periodo DASH por trailer.");
        var adaptations = periods[0].Elements(DashNamespace + "AdaptationSet").ToArray();
        var videoSet = adaptations.SingleOrDefault(set => (string?)set.Attribute("contentType") == "video"
            || ((string?)set.Attribute("mimeType"))?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true);
        var audioSet = adaptations.SingleOrDefault(set => (string?)set.Attribute("contentType") == "audio"
            || ((string?)set.Attribute("mimeType"))?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true);
        if (videoSet is null || audioSet is null) throw new InvalidDataException("El trailer debe incluir pistas de vídeo y audio.");

        var video = videoSet.Elements(DashNamespace + "Representation")
            .Select(representation => ReadRepresentation(videoSet, representation, "video"))
            .Where(track => track.Height is > 0 and <= 720 && track.Width is > 0 and <= 2560
                && track.Codecs.StartsWith("avc1.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(track => track.Height).ThenByDescending(track => track.Bandwidth).FirstOrDefault()
            ?? throw new InvalidDataException("Steam no ofrece una pista H.264 de 720p o menos para este trailer.");
        var audio = audioSet.Elements(DashNamespace + "Representation")
            .Select(representation => ReadRepresentation(audioSet, representation, "audio"))
            .Where(track => track.Codecs.StartsWith("mp4a.40.2", StringComparison.OrdinalIgnoreCase)
                && track.Bandwidth is > 0 and <= 512_000).OrderByDescending(track => track.Bandwidth).FirstOrDefault()
            ?? throw new InvalidDataException("Steam no ofrece una pista AAC compatible para este trailer.");

        var targetDuration = duration < MaximumPlayableDuration ? duration : MaximumPlayableDuration;
        var videoCount = SegmentCount(targetDuration, video);
        var audioCount = SegmentCount(targetDuration, audio);
        var playableDuration = TimeSpan.FromTicks(Math.Min(targetDuration.Ticks,
            Math.Min(TimeSpan.FromSeconds(videoCount * video.SecondsPerSegment).Ticks,
                TimeSpan.FromSeconds(audioCount * audio.SecondsPerSegment).Ticks)));
        if (videoCount <= 0 || audioCount <= 0 || playableDuration <= TimeSpan.Zero || playableDuration > MaximumPlayableDuration)
            throw new InvalidDataException("No se pudo preparar un fragmento de trailer de hasta un minuto.");

        var videoTrack = BuildRemoteTrack(manifestUri, appId, video, videoCount);
        var audioTrack = BuildRemoteTrack(manifestUri, appId, audio, audioCount);
        return new RemoteCachePlan(videoTrack, audioTrack, video.Width, video.Height, video.Codecs,
            audio.Codecs, video.Bandwidth, audio.Bandwidth, video.DurationUnits, video.Timescale,
            audio.DurationUnits, audio.Timescale, playableDuration);
    }

    private static TrackRepresentation ReadRepresentation(XElement adaptationSet, XElement representation, string kind)
    {
        var template = representation.Element(DashNamespace + "SegmentTemplate")
            ?? adaptationSet.Element(DashNamespace + "SegmentTemplate");
        if (template is null || template.Element(DashNamespace + "SegmentTimeline") is not null)
            throw new InvalidDataException("El trailer usa una plantilla de segmentos DASH no compatible.");
        var initialization = (string?)template.Attribute("initialization");
        var media = (string?)template.Attribute("media");
        var id = (string?)representation.Attribute("id");
        var durationUnits = ReadLongAttribute(template, "duration", required: true);
        var timescale = ReadLongAttribute(template, "timescale", required: false, fallback: 1);
        var startNumber = ReadLongAttribute(template, "startNumber", required: false, fallback: 1);
        if (string.IsNullOrEmpty(initialization) || string.IsNullOrEmpty(media) || string.IsNullOrEmpty(id)
            || id.Length > 32 || durationUnits <= 0 || timescale <= 0 || startNumber <= 0
            || !IsSafeTemplatePath(initialization) || !IsSafeTemplatePath(media))
            throw new InvalidDataException("La plantilla de segmentos DASH contiene referencias no válidas.");
        if (!Regex.IsMatch(media, @"\$Number(?:%0\d{1,2}d)?\$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("La plantilla DASH no enumera segmentos de forma compatible.");
        var codecs = (string?)representation.Attribute("codecs") ?? (string?)adaptationSet.Attribute("codecs") ?? "";
        var mime = (string?)representation.Attribute("mimeType") ?? (string?)adaptationSet.Attribute("mimeType") ?? "";
        if (!mime.Equals(kind + "/mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("El trailer usa un tipo de pista DASH no compatible.");
        var width = ReadIntAttribute(representation, "width", 0);
        var height = ReadIntAttribute(representation, "height", 0);
        var bandwidth = ReadIntAttribute(representation, "bandwidth", 0);
        var secondsPerSegment = (double)durationUnits / timescale;
        if (!double.IsFinite(secondsPerSegment) || secondsPerSegment <= 0 || secondsPerSegment > 60)
            throw new InvalidDataException("La duración de los segmentos DASH no es compatible con la caché.");
        return new TrackRepresentation(id, initialization, media, startNumber, durationUnits, timescale,
            secondsPerSegment, codecs, width, height, bandwidth);
    }

    private static int SegmentCount(TimeSpan targetDuration, TrackRepresentation track)
    {
        var count = (int)Math.Ceiling(targetDuration.TotalSeconds / track.SecondsPerSegment);
        if (count is < 1 or > MaximumSegmentsPerTrack)
            throw new InvalidDataException("El trailer contiene demasiados segmentos para una caché de un minuto.");
        return count;
    }

    private static RemoteTrack BuildRemoteTrack(Uri manifestUri, string appId, TrackRepresentation representation, int count)
    {
        Uri Resolve(string template, long number)
        {
            var value = template.Replace("$RepresentationID$", representation.Id, StringComparison.Ordinal);
            value = NumberPlaceholder.Replace(value, match =>
            {
                var width = match.Groups["width"].Success
                    ? int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture) : 0;
                return number.ToString(width > 0 ? "D" + width.ToString(CultureInfo.InvariantCulture) : "D", CultureInfo.InvariantCulture);
            });
            if (value.Contains('$') || !IsSafeTemplatePath(value))
                throw new InvalidDataException("La plantilla DASH contiene un parámetro desconocido.");
            var uri = new Uri(manifestUri, value);
            if (!SteamStoreTrailerProvider.IsApprovedSegmentUri(uri, manifestUri, appId))
                throw new InvalidDataException("Steam devolvió un segmento fuera del directorio del trailer aprobado.");
            return uri;
        }

        var initialization = Resolve(representation.InitializationTemplate, representation.StartNumber);
        var segments = Enumerable.Range(0, count).Select(index => Resolve(representation.MediaTemplate,
            checked(representation.StartNumber + index))).ToArray();
        return new RemoteTrack(initialization, segments);
    }

    private static byte[] BuildOfflineManifest(RemoteCachePlan plan)
    {
        static XElement BuildTrack(XNamespace ns, string kind, string codecs, int? width, int? height,
            int bandwidth, long segmentDuration, long timescale, IReadOnlyList<Uri> segments)
        {
            var representation = new XElement(ns + "Representation", new XAttribute("id", kind),
                new XAttribute("mimeType", kind == "video" ? "video/mp4" : "audio/mp4"),
                new XAttribute("codecs", codecs), new XAttribute("bandwidth", Math.Max(1, bandwidth)));
            if (width is { } w && height is { } h)
            {
                representation.Add(new XAttribute("width", w));
                representation.Add(new XAttribute("height", h));
            }
            representation.Add(new XElement(ns + "SegmentList", new XAttribute("timescale", timescale),
                new XAttribute("duration", segmentDuration), new XAttribute("startNumber", 1),
                new XElement(ns + "Initialization", new XAttribute("sourceURL", kind + "/init.m4s")),
                segments.Select((_, index) => new XElement(ns + "SegmentURL",
                    new XAttribute("media", $"{kind}/segment-{index + 1:00000}.m4s")))));
            return representation;
        }

        var ns = DashNamespace;
        var period = new XElement(ns + "Period", new XAttribute("id", "0"),
            new XAttribute("duration", XmlConvert.ToString(plan.Duration)),
            new XElement(ns + "AdaptationSet", new XAttribute("id", "0"), new XAttribute("contentType", "video"),
                new XAttribute("mimeType", "video/mp4"), new XAttribute("segmentAlignment", "true"), new XAttribute("startWithSAP", "1"),
                BuildTrack(ns, "video", plan.VideoCodecs, plan.Width, plan.Height, plan.VideoBandwidth,
                    plan.VideoSegmentDuration, plan.VideoTimescale, plan.Video.Segments)),
            new XElement(ns + "AdaptationSet", new XAttribute("id", "1"), new XAttribute("contentType", "audio"),
                new XAttribute("mimeType", "audio/mp4"), new XAttribute("segmentAlignment", "true"), new XAttribute("startWithSAP", "1"),
                BuildTrack(ns, "audio", plan.AudioCodecs, null, null, plan.AudioBandwidth,
                    plan.AudioSegmentDuration, plan.AudioTimescale, plan.Audio.Segments)));
        var document = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "MPD", new XAttribute("type", "static"),
                new XAttribute("profiles", "urn:mpeg:dash:profile:isoff-live:2011"),
                new XAttribute("minBufferTime", "PT1S"),
                new XAttribute("mediaPresentationDuration", XmlConvert.ToString(plan.Duration)), period));
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false }))
            document.Save(writer);
        return output.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static bool IsSafeTemplatePath(string value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 240 && !value.StartsWith("/", StringComparison.Ordinal)
        && !value.Contains('\\') && !value.Contains(':') && !value.Contains('?') && !value.Contains('#')
        && value.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    private static long ReadLongAttribute(XElement element, string name, bool required, long fallback = 0)
    {
        var text = (string?)element.Attribute(name);
        if (text is null) return required ? 0 : fallback;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static int ReadIntAttribute(XElement element, string name, int fallback) =>
        int.TryParse((string?)element.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static void RejectRedirect(HttpStatusCode statusCode)
    {
        if (statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Steam redirigió una parte del trailer; se canceló la descarga segura.");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static long GetCacheUsage(string root, CancellationToken cancellationToken)
    {
        long used = 0;
        foreach (var directory in new[] { Path.Combine(root, "Originals"), Path.Combine(root, "Thumbnails") })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("La carpeta de medios contiene un enlace inesperado.");
                used = checked(used + file.Length);
            }
        }
        return used;
    }

    internal static bool TryValidatePackage(string path, string? expectedHash, out SteamDashTrailerCacheInfo? info)
    {
        info = null;
        try
        {
            var full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            var stem = Path.GetFileNameWithoutExtension(full);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0
                || !string.Equals(file.Extension, ".lltrailer", StringComparison.OrdinalIgnoreCase)
                || stem.Length != 64 || !stem.All(Uri.IsHexDigit)
                || expectedHash is not null && !string.Equals(expectedHash, stem, StringComparison.OrdinalIgnoreCase)
                || file.Length is <= 0 or > MaximumPackageBytes) return false;

            using (var hashStream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var actualHash = Convert.ToHexString(SHA256.HashData(hashStream)).ToLowerInvariant();
                if (!string.Equals(actualHash, stem, StringComparison.OrdinalIgnoreCase)) return false;
            }

            using var archive = ZipFile.OpenRead(full);
            if (archive.Entries.Count is < 6 or > 2 + 2 * (MaximumSegmentsPerTrack + 1)) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (!names.Add(entry.FullName) || !CacheEntryPath.IsMatch(entry.FullName)
                    || entry.FullName.Contains("..", StringComparison.Ordinal)
                    || entry.Length > MaximumSegmentBytes) return false;
            }
            var manifestEntry = archive.GetEntry("manifest.mpd");
            var cacheEntry = archive.GetEntry("cache.json");
            if (manifestEntry is null || cacheEntry is null || manifestEntry.Length > 256 * 1024 || cacheEntry.Length > 16 * 1024) return false;
            using var manifestStream = manifestEntry.Open();
            using var manifestBuffer = new MemoryStream();
            manifestStream.CopyTo(manifestBuffer);
            using var cacheStream = cacheEntry.Open();
            var metadata = JsonSerializer.Deserialize<CacheMetadata>(cacheStream);
            if (metadata is not { Version: 1, Provider: "Steam" } || metadata.Width is < 1 or > 16384
                || metadata.Height is < 1 or > 720 || metadata.DurationMilliseconds is <= 0 or > 60_000
                || string.IsNullOrWhiteSpace(metadata.AppId) || !metadata.AppId.All(char.IsAsciiDigit)
                || string.IsNullOrWhiteSpace(metadata.MediaId) || !metadata.MediaId.All(char.IsAsciiDigit)
                || string.IsNullOrWhiteSpace(metadata.DisplayName) || metadata.DisplayName.Length > 160) return false;

            var manifest = ParseOfflineManifest(manifestBuffer.ToArray(), names);
            if (manifest.Width != metadata.Width || manifest.Height != metadata.Height
                || Math.Abs(manifest.Duration.TotalMilliseconds - metadata.DurationMilliseconds) > 1000) return false;
            info = new SteamDashTrailerCacheInfo(metadata.AppId, metadata.MediaId, metadata.DisplayName, metadata.Width, metadata.Height,
                metadata.DurationMilliseconds);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or XmlException or FormatException or ArgumentException or NotSupportedException
            or OverflowException or InvalidOperationException or System.Security.SecurityException)
        { return false; }
    }

    internal static bool TryOpenPackageEntry(string path, string entryName, out Stream? stream,
        out ZipArchive? archive, out FileStream? fileStream, out string contentType, out long length)
    {
        stream = null; archive = null; fileStream = null; contentType = "application/octet-stream"; length = 0;
        if (!PlaybackEntryPath.IsMatch(entryName)) return false;
        try
        {
            fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
            archive = new ZipArchive(fileStream, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.GetEntry(entryName);
            if (entry is null || entry.Length > MaximumSegmentBytes) { archive.Dispose(); fileStream.Dispose(); archive = null; fileStream = null; return false; }
            stream = entry.Open();
            length = entry.Length;
            contentType = entryName.EndsWith(".mpd", StringComparison.Ordinal) ? "application/dash+xml"
                : entryName.StartsWith("audio/", StringComparison.Ordinal) ? "audio/mp4" : "video/mp4";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            try { archive?.Dispose(); } catch (IOException) { }
            try { fileStream?.Dispose(); } catch (IOException) { }
            stream = null; archive = null; fileStream = null;
            return false;
        }
    }

    private static (int Width, int Height, TimeSpan Duration) ParseOfflineManifest(byte[] bytes, HashSet<string> entries)
    {
        XDocument document;
        using (var input = new MemoryStream(bytes))
        using (var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024 }))
            document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root;
        if (root?.Name != DashNamespace + "MPD" || (string?)root.Attribute("type") != "static")
            throw new InvalidDataException("El manifiesto almacenado no es DASH estático.");
        var duration = XmlConvert.ToTimeSpan((string)root.Attribute("mediaPresentationDuration")!);
        if (duration <= TimeSpan.Zero || duration > MaximumPlayableDuration || root.Elements(DashNamespace + "Period").Count() != 1)
            throw new InvalidDataException("El manifiesto almacenado tiene una duración no válida.");
        var adaptations = root.Element(DashNamespace + "Period")!.Elements(DashNamespace + "AdaptationSet").ToArray();
        var video = adaptations.SingleOrDefault(item => (string?)item.Attribute("contentType") == "video");
        var audio = adaptations.SingleOrDefault(item => (string?)item.Attribute("contentType") == "audio");
        if (video is null || audio is null) throw new InvalidDataException("Falta una pista del trailer almacenado.");
        var videoRepresentation = video.Elements(DashNamespace + "Representation").Single();
        var audioRepresentation = audio.Elements(DashNamespace + "Representation").Single();
        if (((string?)videoRepresentation.Attribute("codecs"))?.StartsWith("avc1.", StringComparison.OrdinalIgnoreCase) != true
            || ((string?)audioRepresentation.Attribute("codecs"))?.StartsWith("mp4a.40.2", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("El trailer almacenado usa códecs no admitidos.");
        var width = ReadIntAttribute(videoRepresentation, "width", 0);
        var height = ReadIntAttribute(videoRepresentation, "height", 0);
        if (width is <= 0 or > 2560 || height is <= 0 or > 720) throw new InvalidDataException("La resolución del trailer supera el límite offline.");

        var referenced = new HashSet<string>(StringComparer.Ordinal) { "manifest.mpd", "cache.json" };
        ValidateSegmentList(videoRepresentation, "video", entries, referenced);
        ValidateSegmentList(audioRepresentation, "audio", entries, referenced);
        if (!referenced.SetEquals(entries)) throw new InvalidDataException("El paquete contiene datos sin declarar en su manifiesto.");
        return (width, height, duration);
    }

    private static void ValidateSegmentList(XElement representation, string kind, HashSet<string> entries,
        HashSet<string> referenced)
    {
        var list = representation.Element(DashNamespace + "SegmentList")
            ?? throw new InvalidDataException("El manifiesto almacenado no contiene una lista de segmentos.");
        if (ReadLongAttribute(list, "duration", true) <= 0 || ReadLongAttribute(list, "timescale", false, 1) <= 0)
            throw new InvalidDataException("La lista de segmentos del trailer no es válida.");
        var initialization = (string?)list.Element(DashNamespace + "Initialization")?.Attribute("sourceURL");
        var expectedInit = kind + "/init.m4s";
        if (initialization != expectedInit || !entries.Contains(expectedInit))
            throw new InvalidDataException("Falta el segmento inicial del trailer.");
        referenced.Add(expectedInit);
        var segments = list.Elements(DashNamespace + "SegmentURL").Select(item => (string?)item.Attribute("media")).ToArray();
        if (segments.Length is < 1 or > MaximumSegmentsPerTrack) throw new InvalidDataException("El trailer tiene un número de segmentos no válido.");
        for (var index = 0; index < segments.Length; index++)
        {
            var expected = $"{kind}/segment-{index + 1:00000}.m4s";
            if (segments[index] != expected || !entries.Contains(expected))
                throw new InvalidDataException("El manifiesto del trailer contiene una ruta de segmento no permitida.");
            referenced.Add(expected);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed record CacheMetadata(int Version, string Provider, string AppId, string MediaId,
        string DisplayName, int Width, int Height, long DurationMilliseconds);
    private sealed record TrackRepresentation(string Id, string InitializationTemplate, string MediaTemplate,
        long StartNumber, long DurationUnits, long Timescale, double SecondsPerSegment, string Codecs,
        int Width, int Height, int Bandwidth);
    private sealed record RemoteTrack(Uri InitializationUri, IReadOnlyList<Uri> Segments);
    private sealed record RemoteCachePlan(RemoteTrack Video, RemoteTrack Audio, int Width, int Height,
        string VideoCodecs, string AudioCodecs, int VideoBandwidth, int AudioBandwidth,
        long VideoSegmentDuration, long VideoTimescale, long AudioSegmentDuration, long AudioTimescale,
        TimeSpan Duration);
}
