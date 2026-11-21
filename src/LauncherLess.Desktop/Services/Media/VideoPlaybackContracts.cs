using System.Text.Json;
using System.Globalization;

namespace LauncherLess.Desktop.Services.Media;

public enum VideoPlaybackState
{
    Idle,
    Preparing,
    Ready,
    Playing,
    Paused,
    Buffering,
    Ended,
    Failed,
    Disposed
}

public sealed record VideoPlaybackItem(
    string PlaybackId,
    MediaAsset Asset,
    string? LocalPath,
    string DisplayName,
    string MimeType,
    long? Length,
    Uri? StreamUri = null,
    Uri? FallbackUri = null);

public sealed record VideoPlaybackHostCommand(
    string Type,
    string PlaybackId,
    string? Title = null,
    double? PositionSeconds = null,
    double? Volume = null,
    bool? Muted = null,
    string? StreamUri = null,
    bool? Autoplay = null);

public sealed record VideoPlaybackPageEvent(
    string Type,
    string PlaybackId,
    string? State = null,
    double? PositionSeconds = null,
    double? DurationSeconds = null,
    double? Volume = null,
    bool? Muted = null,
    bool? Seekable = null,
    int? MediaErrorCode = null);

public static class VideoPlaybackMediaResolver
{
    public static IReadOnlyList<VideoPlaybackItem> CreateTrailerPlaylist(
        IReadOnlyList<MediaCandidate> candidates, out string error)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        error = string.Empty;
        var approved = new List<VideoPlaybackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (!TryApproveTrailer(candidate, out var item, out _) || item is null
                || !seen.Add(item.Asset.Id)) continue;
            approved.Add(item);
        }
        if (approved.Count == 0) error = "No playable Steam trailers are available for this game.";
        return approved;
    }

    public static bool TryApproveTrailer(MediaCandidate candidate, out VideoPlaybackItem? item, out string error)
    {
        item = null;
        error = "This Steam trailer link is no longer valid.";
        if (candidate.Kind != GameMediaKind.Trailer
            || !string.Equals(candidate.Provider, "Steam", StringComparison.Ordinal)
            || !uint.TryParse(candidate.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
            || appId == 0
            || !long.TryParse(candidate.ProviderMediaId, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId)
            || mediaId <= 0
            || candidate.SourceUri is not { } manifest
            || !SteamStoreTrailerProvider.IsApprovedManifestUri(manifest, candidate.ExternalProductId)) return false;

        var displayName = string.IsNullOrWhiteSpace(candidate.DisplayName)
            ? $"Steam trailer {candidate.SortOrder + 1}" : candidate.DisplayName.Trim();
        var asset = new MediaAsset($"steam-trailer-{appId}-{mediaId}", GameMediaKind.Trailer,
            MediaStorageKind.ExternalReference, null, manifest, null, "application/dash+xml", null,
            null, null, null, DateTimeOffset.UtcNow, MediaAvailability.RemoteOnly);
        item = new VideoPlaybackItem(Guid.NewGuid().ToString("N"), asset, null, displayName, "application/dash+xml", null,
            manifest, new Uri($"https://store.steampowered.com/app/{appId.ToString(CultureInfo.InvariantCulture)}/"));
        error = string.Empty;
        return true;
    }

    public static bool TryApprove(MediaAsset asset, out VideoPlaybackItem? item, out string error)
    {
        item = null;
        error = "The selected video is no longer available.";
        if (asset.Kind is not (GameMediaKind.PersonalClip or GameMediaKind.Trailer)
            || asset.Availability != MediaAvailability.LocalReady
            || string.IsNullOrWhiteSpace(asset.LocalPath)
            || !Path.IsPathFullyQualified(asset.LocalPath)) return false;

        var path = Path.GetFullPath(asset.LocalPath);
        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".lltrailer", StringComparison.OrdinalIgnoreCase))
        {
            if (asset.Kind != GameMediaKind.Trailer || asset.StorageKind != MediaStorageKind.Managed
                || !string.Equals(asset.MimeType, SteamDashTrailerCacheService.PackageMimeType, StringComparison.Ordinal)
                || !SteamDashTrailerCacheService.TryValidatePackage(path, asset.ContentHash, out var cacheInfo)
                || cacheInfo is null) return false;
            var playbackId = Guid.NewGuid().ToString("N");
            var packageUri = new Uri($"https://launcherless-media.local/offline/{playbackId}/manifest.mpd");
            item = new VideoPlaybackItem(playbackId, asset, path, cacheInfo.DisplayName, "application/dash+xml",
                new FileInfo(path).Length, packageUri);
            error = string.Empty;
            return true;
        }
        var mimeType = extension.ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" or ".mov" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            _ => null
        };
        if (mimeType is null)
        {
            error = "This video format is not supported by the built-in player.";
            return false;
        }

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length <= 0) return false;
            item = new VideoPlaybackItem(Guid.NewGuid().ToString("N"), asset, path,
                Path.GetFileName(path), mimeType, file.Length);
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static IReadOnlyList<VideoPlaybackItem> CreatePlaylist(
        MediaAsset selected,
        IReadOnlyList<MediaAsset> collection,
        out int selectedIndex,
        out string error)
    {
        selectedIndex = -1;
        error = string.Empty;
        if (!TryApprove(selected, out var selectedItem, out error) || selectedItem is null) return [];

        var items = new List<VideoPlaybackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in collection)
        {
            if (asset.Id == selected.Id)
            {
                if (selectedIndex < 0)
                {
                    selectedIndex = items.Count;
                    items.Add(selectedItem);
                }
                continue;
            }
            if (!seen.Add(asset.Id) || !TryApprove(asset, out var approved, out _) || approved is null) continue;
            items.Add(approved);
        }

        if (selectedIndex < 0)
        {
            selectedIndex = items.Count;
            items.Add(selectedItem);
        }
        return items;
    }
}

public static class VideoPlaybackProtocol
{
    private const int MaximumMessageLength = 16 * 1024;
    private static readonly JsonSerializerOptions HostCommandOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> EventTypes = new(StringComparer.Ordinal)
    { "ready", "state", "metadata", "time", "firstframe", "error", "cleared" };

    public static string SerializeCommand(VideoPlaybackHostCommand command) => JsonSerializer.Serialize(command, HostCommandOptions);

    public static bool TryReadEvent(string json, string activePlaybackId, out VideoPlaybackPageEvent? pageEvent)
    {
        pageEvent = null;
        if (json.Length is 0 or > MaximumMessageLength || !Guid.TryParseExact(activePlaybackId, "N", out _)) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryString(root, "type", out var type)
                || !EventTypes.Contains(type)
                || !TryString(root, "playbackId", out var playbackId)
                || !Guid.TryParseExact(playbackId, "N", out _)
                || !string.Equals(playbackId, activePlaybackId, StringComparison.Ordinal)) return false;

            var state = OptionalString(root, "state");
            if (type == "state" && state is not ("ready" or "playing" or "paused" or "buffering" or "ended" or "failed")) return false;
            var position = OptionalNumber(root, "positionSeconds");
            var duration = OptionalNumber(root, "durationSeconds");
            var volume = OptionalNumber(root, "volume");
            if (position is { } currentPosition && (!double.IsFinite(currentPosition) || currentPosition < 0)
                || duration is { } currentDuration && (!double.IsFinite(currentDuration) || currentDuration < 0)
                || volume is { } currentVolume && (!double.IsFinite(currentVolume) || currentVolume is < 0 or > 1)) return false;
            if (type == "time" && (position is null || duration is null)) return false;
            if (type == "metadata" && (duration is null || !TryBoolean(root, "seekable", out _))) return false;
            if (type == "error" && (!TryInteger(root, "mediaErrorCode", out var mediaCode) || mediaCode is < 1 or > 4)) return false;

            pageEvent = new VideoPlaybackPageEvent(type, playbackId, state, position, duration, volume,
                OptionalBoolean(root, "muted"), OptionalBoolean(root, "seekable"), OptionalInteger(root, "mediaErrorCode"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && (value = property.GetString() ?? string.Empty).Length <= 256;
    }

    private static string? OptionalString(JsonElement root, string name) => TryString(root, name, out var value) ? value : null;

    private static double? OptionalNumber(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property)) return null;
        return property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value) && double.IsFinite(value) ? value : double.NaN;
    }

    private static bool TryBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = property.GetBoolean();
        return true;
    }

    private static bool? OptionalBoolean(JsonElement root, string name) => TryBoolean(root, name, out var value) ? value : null;

    private static bool TryInteger(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

    private static int? OptionalInteger(JsonElement root, string name) => TryInteger(root, name, out var value) ? value : null;
}

public sealed class VideoPlaybackStateMachine
{
    public string? PlaybackId { get; private set; }
    public VideoPlaybackState State { get; private set; } = VideoPlaybackState.Idle;
    public bool HasFirstFrame { get; private set; }

    public bool Begin(string playbackId)
    {
        if (State == VideoPlaybackState.Disposed || !Guid.TryParseExact(playbackId, "N", out _)) return false;
        PlaybackId = playbackId;
        State = VideoPlaybackState.Preparing;
        HasFirstFrame = false;
        return true;
    }

    public bool MarkFirstFrame(string playbackId)
    {
        if (!IsCurrent(playbackId)) return false;
        HasFirstFrame = true;
        if (State == VideoPlaybackState.Preparing) State = VideoPlaybackState.Ready;
        return true;
    }

    public bool Move(string playbackId, VideoPlaybackState state)
    {
        if (!IsCurrent(playbackId) || state is VideoPlaybackState.Idle or VideoPlaybackState.Preparing or VideoPlaybackState.Disposed) return false;
        if (!CanTransition(State, state)) return false;
        State = state;
        return true;
    }

    public void Dispose()
    {
        PlaybackId = null;
        HasFirstFrame = false;
        State = VideoPlaybackState.Disposed;
    }

    private bool IsCurrent(string playbackId) => PlaybackId is not null
        && string.Equals(PlaybackId, playbackId, StringComparison.Ordinal)
        && State != VideoPlaybackState.Disposed;

    private static bool CanTransition(VideoPlaybackState from, VideoPlaybackState to) => from switch
    {
        VideoPlaybackState.Preparing => to is VideoPlaybackState.Ready or VideoPlaybackState.Playing or VideoPlaybackState.Buffering or VideoPlaybackState.Failed,
        VideoPlaybackState.Ready => to is VideoPlaybackState.Playing or VideoPlaybackState.Paused or VideoPlaybackState.Buffering or VideoPlaybackState.Ended or VideoPlaybackState.Failed,
        VideoPlaybackState.Playing => to is VideoPlaybackState.Paused or VideoPlaybackState.Buffering or VideoPlaybackState.Ended or VideoPlaybackState.Failed,
        VideoPlaybackState.Paused => to is VideoPlaybackState.Ready or VideoPlaybackState.Playing or VideoPlaybackState.Buffering or VideoPlaybackState.Ended or VideoPlaybackState.Failed,
        VideoPlaybackState.Buffering => to is VideoPlaybackState.Ready or VideoPlaybackState.Playing or VideoPlaybackState.Paused or VideoPlaybackState.Ended or VideoPlaybackState.Failed,
        VideoPlaybackState.Ended or VideoPlaybackState.Failed => to is VideoPlaybackState.Playing or VideoPlaybackState.Failed,
        _ => false
    };
}
