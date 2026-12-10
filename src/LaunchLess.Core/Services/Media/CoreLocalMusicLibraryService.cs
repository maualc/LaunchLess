using System.IO;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Core.Services.Media;

public enum MusicRepeatMode
{
    Off = 0,
    All = 1,
    One = 2
}

public sealed record CoreMusicTrack(
    string Path,
    string Title,
    string? Artist = null,
    string? Album = null,
    string? ArtworkPath = null,
    bool IsAmbient = false,
    MusicTrackDisplayNameMode DisplayNameMode = MusicTrackDisplayNameMode.Clean,
    string? CustomTitle = null,
    string? CleanTitle = null,
    string? FileNameTitle = null,
    long? GameId = null)
{
    public string ResolvedCleanTitle => string.IsNullOrWhiteSpace(CleanTitle) ? Title : CleanTitle;
    public string ResolvedFileNameTitle => string.IsNullOrWhiteSpace(FileNameTitle) ? Title : FileNameTitle;
    public bool IsAvailable => File.Exists(Path);

    public LocalMusicTrack ToLocalMusicTrack() => new(
        Path,
        Title,
        IsAmbient,
        DisplayNameMode,
        CustomTitle,
        CleanTitle,
        FileNameTitle);
}

public sealed record SavedTrackTitleOverride(MusicTrackDisplayNameMode Mode, string? CustomTitle);

/// <summary>
/// Cross-platform local music library, per-game soundtrack mapping, custom track title overrides,
/// and playback queue controller (with shuffle history and Off/All/One repeat modes).
/// </summary>
public sealed class CoreLocalMusicLibraryService
{
    public const string FoldersPreferenceKey = "audio.local.folders";
    public const string GameSoundtracksPreferenceKey = "audio.local.gameSoundtracks";
    public const string CustomTitlesPreferenceKey = "audio.local.customTitles";
    public const string ShufflePreferenceKey = "audio.local.shuffle";
    public const string RepeatPreferenceKey = "audio.local.repeat";
    public const int MaximumTracksPerScan = 500;

    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".ogg", ".opus", ".wav"
    };

    private static readonly StringComparer PathComparer = FileSystemPaths.Comparer;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly LibraryStore? _store;
    private readonly CoreMusicArtworkService? _artworkService;
    private readonly Random _random;

    private readonly List<string> _musicFolders = [];
    private readonly Dictionary<long, string> _gameSoundtracks = [];
    private readonly Dictionary<string, SavedTrackTitleOverride> _titleOverrides = new(PathComparer);
    private readonly List<CoreMusicTrack> _libraryTracks = [];

    // Queue / Shuffle / Repeat state
    private readonly List<CoreMusicTrack> _queue = [];
    private readonly List<string> _shuffleHistory = [];
    private readonly List<string> _shufflePending = [];
    private int _shuffleHistoryIndex = -1;
    private int _currentIndex = -1;
    private bool _shuffleEnabled;
    private MusicRepeatMode _repeatMode = MusicRepeatMode.All;

    public IReadOnlyList<string> MusicFolders => _musicFolders;
    public IReadOnlyDictionary<long, string> GameSoundtracks => _gameSoundtracks;
    public IReadOnlyList<CoreMusicTrack> LibraryTracks => _libraryTracks;
    public IReadOnlyList<CoreMusicTrack> Queue => _queue;
    public int CurrentIndex => _currentIndex;
    public CoreMusicTrack? CurrentTrack => _currentIndex >= 0 && _currentIndex < _queue.Count ? _queue[_currentIndex] : null;
    public bool ShuffleEnabled => _shuffleEnabled;
    public MusicRepeatMode RepeatMode => _repeatMode;

    public CoreLocalMusicLibraryService(
        LibraryStore? store = null,
        CoreMusicArtworkService? artworkService = null,
        Random? random = null)
    {
        _store = store;
        _artworkService = artworkService;
        _random = random ?? Random.Shared;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null) return;

        var prefs = await _store.GetAllPreferencesAsync(cancellationToken).ConfigureAwait(false);

        _musicFolders.Clear();
        var hasFoldersPref = prefs.TryGetValue(FoldersPreferenceKey, out var foldersJson) && !string.IsNullOrWhiteSpace(foldersJson);
        if (hasFoldersPref)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(foldersJson!, JsonOptions);
                if (parsed is not null)
                {
                    foreach (var folder in parsed)
                    {
                        var normalized = NormalizeFolderPath(folder);
                        if (normalized is not null && !_musicFolders.Contains(normalized, PathComparer))
                            _musicFolders.Add(normalized);
                    }
                }
            }
            catch (JsonException) { }
        }
        else if (ResolveDefaultMusicFolder() is { } defaultMusic)
        {
            _musicFolders.Add(defaultMusic);
        }

        _gameSoundtracks.Clear();
        if (prefs.TryGetValue(GameSoundtracksPreferenceKey, out var gsJson) && !string.IsNullOrWhiteSpace(gsJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<long, string>>(gsJson, JsonOptions);
                if (parsed is not null)
                {
                    foreach (var (gameId, folder) in parsed)
                    {
                        var normalized = NormalizeFolderPath(folder);
                        if (gameId > 0 && normalized is not null)
                            _gameSoundtracks[gameId] = normalized;
                    }
                }
            }
            catch (JsonException) { }
        }

        _titleOverrides.Clear();
        if (prefs.TryGetValue(CustomTitlesPreferenceKey, out var titlesJson) && !string.IsNullOrWhiteSpace(titlesJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, SavedTrackTitleOverride>>(titlesJson, JsonOptions);
                if (parsed is not null)
                {
                    foreach (var (path, entry) in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(path))
                            _titleOverrides[path] = entry;
                    }
                }
            }
            catch (JsonException) { }
        }

        _shuffleEnabled = string.Equals(prefs.GetValueOrDefault(ShufflePreferenceKey), "true", StringComparison.OrdinalIgnoreCase);
        if (Enum.TryParse<MusicRepeatMode>(prefs.GetValueOrDefault(RepeatPreferenceKey), ignoreCase: true, out var parsedRepeat))
            _repeatMode = parsedRepeat;
    }

    public async Task<bool> AddMusicFolderAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeFolderPath(folderPath);
        if (normalized is null || _musicFolders.Contains(normalized, PathComparer))
            return false;

        _musicFolders.Add(normalized);
        await PersistFoldersAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RemoveMusicFolderAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeFolderPath(folderPath);
        if (normalized is null) return false;
        var removed = _musicFolders.RemoveAll(f => PathComparer.Equals(f, normalized)) > 0;
        if (removed)
            await PersistFoldersAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task AssignGameSoundtrackAsync(long gameId, string folderPath, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        var normalized = NormalizeFolderPath(folderPath)
            ?? throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
        _gameSoundtracks[gameId] = normalized;
        await PersistGameSoundtracksAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveGameSoundtrackAsync(long gameId, CancellationToken cancellationToken = default)
    {
        if (!_gameSoundtracks.Remove(gameId)) return false;
        await PersistGameSoundtracksAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public string? GetGameSoundtrackFolder(long gameId) =>
        _gameSoundtracks.TryGetValue(gameId, out var folder) ? folder : null;

    public async Task<IReadOnlyList<CoreMusicTrack>> ScanLibraryAsync(CancellationToken cancellationToken = default)
    {
        var scanned = await Task.Run(() =>
        {
            var results = new List<CoreMusicTrack>();
            var seen = new HashSet<string>(PathComparer);
            foreach (var folder in _musicFolders.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var track in ScanFolder(folder, gameId: null))
                {
                    if (seen.Add(track.Path))
                    {
                        results.Add(track);
                        if (results.Count >= MaximumTracksPerScan) break;
                    }
                }
                if (results.Count >= MaximumTracksPerScan) break;
            }
            return results;
        }, cancellationToken).ConfigureAwait(false);

        _libraryTracks.Clear();
        _libraryTracks.AddRange(scanned);
        return _libraryTracks.ToArray();
    }

    public async Task<IReadOnlyList<CoreMusicTrack>> GetGameSoundtrackTracksAsync(long gameId, CancellationToken cancellationToken = default)
    {
        if (!_gameSoundtracks.TryGetValue(gameId, out var folder) || !Directory.Exists(folder))
            return [];

        return await Task.Run(() => ScanFolder(folder, gameId), cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<CoreMusicTrack> ScanFolder(string folderPath, long? gameId = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return [];

        var tracks = new List<CoreMusicTrack>();
        try
        {
            var files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(f => SupportedExtensions.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(MaximumTracksPerScan);

            foreach (var file in files)
                tracks.Add(BuildTrack(file, gameId));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return tracks;
    }

    public static string? ResolveDefaultMusicFolder()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_MUSIC_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(xdg) && Directory.Exists(xdg))
            return Path.GetFullPath(xdg);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var userDirsFile = Path.Combine(home, ".config", "user-dirs.dirs");
            if (File.Exists(userDirsFile))
            {
                try
                {
                    foreach (var rawLine in File.ReadLines(userDirsFile))
                    {
                        var line = rawLine.Trim();
                        if (!line.StartsWith("XDG_MUSIC_DIR=", StringComparison.Ordinal)) continue;
                        var value = line["XDG_MUSIC_DIR=".Length..].Trim().Trim('"');
                        if (value.StartsWith("$HOME/", StringComparison.Ordinal))
                            value = Path.Combine(home, value["$HOME/".Length..]);
                        else if (value == "$HOME")
                            value = home;
                        if (Directory.Exists(value))
                            return Path.GetFullPath(value);
                    }
                }
                catch { }
            }
        }

        var special = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (!string.IsNullOrWhiteSpace(special) && Directory.Exists(special))
            return Path.GetFullPath(special);

        if (!string.IsNullOrWhiteSpace(home))
        {
            foreach (var candidate in new[] { "Music", "Música" })
            {
                var path = Path.Combine(home, candidate);
                if (Directory.Exists(path)) return Path.GetFullPath(path);
            }
        }
        return null;
    }

    public void EnsureDefaultMusicFolder()
    {
        if (_musicFolders.Count == 0 && ResolveDefaultMusicFolder() is { } defaultMusic)
            _musicFolders.Add(defaultMusic);
    }

    public CoreMusicTrack BuildTrack(string filePath, long? gameId = null)
    {
        var fullPath = Path.GetFullPath(filePath);
        var tags = CoreAudioTagReader.Read(fullPath);
        var fileNameTitle = MusicTrackTitleCleaner.GetFileNameTitle(fullPath);
        var rawClean = MusicTrackTitleCleaner.ResolveCleanTitle(fullPath, new AudioTrackTags(tags.Artist, tags.Title));
        rawClean = System.Text.RegularExpressions.Regex.Replace(rawClean, @"^\d{1,3}\s*[-.]\s+", "").Trim();
        if (string.IsNullOrWhiteSpace(rawClean))
            rawClean = fileNameTitle;

        var artworkPath = _artworkService?.ResolveArtworkPath(fullPath);

        var mode = MusicTrackDisplayNameMode.Clean;
        string? customTitle = null;
        if (_titleOverrides.TryGetValue(fullPath, out var saved))
        {
            mode = saved.Mode;
            customTitle = MusicTrackTitleCleaner.NormalizeCustomTitle(saved.CustomTitle);
        }

        var displayTitle = MusicTrackTitleCleaner.ResolveDisplayTitle(mode, rawClean, fileNameTitle, customTitle);

        return new CoreMusicTrack(
            Path: fullPath,
            Title: displayTitle,
            Artist: string.IsNullOrWhiteSpace(tags.Artist) ? null : tags.Artist.Trim(),
            Album: string.IsNullOrWhiteSpace(tags.Album) ? null : tags.Album.Trim(),
            ArtworkPath: artworkPath,
            IsAmbient: false,
            DisplayNameMode: mode,
            CustomTitle: customTitle,
            CleanTitle: rawClean,
            FileNameTitle: fileNameTitle,
            GameId: gameId);
    }

    public async Task<CoreMusicTrack?> SetCustomTitleAsync(
        string trackPath,
        string? customTitle,
        MusicTrackDisplayNameMode mode = MusicTrackDisplayNameMode.Custom,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(trackPath)) return null;
        var fullPath = Path.GetFullPath(trackPath);
        var trimmed = string.IsNullOrWhiteSpace(customTitle) ? null : customTitle.Trim();

        if (mode == MusicTrackDisplayNameMode.Custom && trimmed is null)
            mode = MusicTrackDisplayNameMode.Clean;

        if (mode == MusicTrackDisplayNameMode.Clean && trimmed is null)
            _titleOverrides.Remove(fullPath);
        else
            _titleOverrides[fullPath] = new SavedTrackTitleOverride(mode, trimmed);

        await PersistTitleOverridesAsync(cancellationToken).ConfigureAwait(false);

        CoreMusicTrack? updated = null;
        for (var i = 0; i < _libraryTracks.Count; i++)
        {
            if (PathComparer.Equals(_libraryTracks[i].Path, fullPath))
            {
                _libraryTracks[i] = ApplyTitleOverride(_libraryTracks[i], mode, trimmed);
                updated = _libraryTracks[i];
            }
        }
        for (var i = 0; i < _queue.Count; i++)
        {
            if (PathComparer.Equals(_queue[i].Path, fullPath))
            {
                _queue[i] = ApplyTitleOverride(_queue[i], mode, trimmed);
                updated ??= _queue[i];
            }
        }

        return updated;
    }

    public Task<CoreMusicTrack?> ResetTrackTitleAsync(string trackPath, CancellationToken cancellationToken = default) =>
        SetCustomTitleAsync(trackPath, customTitle: null, MusicTrackDisplayNameMode.Clean, cancellationToken);

    // ---- Queue / Shuffle / Repeat Controller ----

    public void SetQueue(IEnumerable<CoreMusicTrack> tracks, string? startAtPath = null)
    {
        _queue.Clear();
        _queue.AddRange(tracks);
        ResetShuffleState();

        if (_queue.Count == 0)
        {
            _currentIndex = -1;
            return;
        }

        if (!string.IsNullOrWhiteSpace(startAtPath))
        {
            var idx = _queue.FindIndex(t => PathComparer.Equals(t.Path, startAtPath));
            _currentIndex = idx >= 0 ? idx : 0;
        }
        else
        {
            _currentIndex = 0;
        }

        if (_shuffleEnabled && CurrentTrack is { } current)
            SeedShuffleFrom(current.Path);
    }

    public CoreMusicTrack? SelectTrack(string trackPath)
    {
        if (string.IsNullOrWhiteSpace(trackPath)) return null;
        var idx = _queue.FindIndex(t => PathComparer.Equals(t.Path, trackPath));
        return idx >= 0 ? SelectIndex(idx) : null;
    }

    public CoreMusicTrack? SelectIndex(int index)
    {
        if (index < 0 || index >= _queue.Count) return null;
        _currentIndex = index;
        var track = _queue[index];
        if (_shuffleEnabled)
            RecordShuffleSelection(track.Path);
        return track;
    }

    public async Task SetShuffleEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        SetShuffleEnabled(enabled);
        if (_store is not null)
            await _store.SetPreferenceAsync(ShufflePreferenceKey, enabled ? "true" : "false", cancellationToken).ConfigureAwait(false);
    }

    public void SetShuffleEnabled(bool enabled)
    {
        if (_shuffleEnabled == enabled) return;
        _shuffleEnabled = enabled;
        ResetShuffleState();
        if (enabled && CurrentTrack is { } current)
            SeedShuffleFrom(current.Path);
    }

    public async Task SetRepeatModeAsync(MusicRepeatMode mode, CancellationToken cancellationToken = default)
    {
        _repeatMode = mode;
        if (_store is not null)
            await _store.SetPreferenceAsync(RepeatPreferenceKey, mode.ToString(), cancellationToken).ConfigureAwait(false);
    }

    public void SetRepeatMode(MusicRepeatMode mode) => _repeatMode = mode;

    public MusicRepeatMode CycleRepeatMode()
    {
        _repeatMode = _repeatMode switch
        {
            MusicRepeatMode.Off => MusicRepeatMode.All,
            MusicRepeatMode.All => MusicRepeatMode.One,
            _ => MusicRepeatMode.Off
        };
        return _repeatMode;
    }

    public CoreMusicTrack? Next(bool userInitiated = false)
    {
        if (_queue.Count == 0) return null;

        if (_currentIndex < 0)
            return SelectIndex(0);

        if (_repeatMode == MusicRepeatMode.One && !userInitiated)
            return CurrentTrack;

        if (_shuffleEnabled)
        {
            if (_queue.Count == 1)
                return _repeatMode == MusicRepeatMode.Off && !userInitiated ? null : _queue[0];

            EnsureShuffleInitialized();
            if (_shuffleHistoryIndex + 1 < _shuffleHistory.Count)
            {
                var replayPath = _shuffleHistory[++_shuffleHistoryIndex];
                var replayIdx = _queue.FindIndex(t => PathComparer.Equals(t.Path, replayPath));
                if (replayIdx >= 0)
                {
                    _currentIndex = replayIdx;
                    return _queue[replayIdx];
                }
            }

            if (_shufflePending.Count == 0)
            {
                if (_repeatMode == MusicRepeatMode.Off && !userInitiated)
                    return null;
                RefillShufflePending(CurrentTrack?.Path);
            }

            if (_shufflePending.Count == 0) return null;

            var nextPath = _shufflePending[^1];
            _shufflePending.RemoveAt(_shufflePending.Count - 1);
            var nextIdx = _queue.FindIndex(t => PathComparer.Equals(t.Path, nextPath));
            if (nextIdx < 0) return null;

            _shuffleHistory.Add(nextPath);
            _shuffleHistoryIndex = _shuffleHistory.Count - 1;
            _currentIndex = nextIdx;
            return _queue[nextIdx];
        }

        if (_currentIndex + 1 < _queue.Count)
        {
            _currentIndex++;
            return _queue[_currentIndex];
        }

        if (_repeatMode == MusicRepeatMode.All || (_repeatMode == MusicRepeatMode.One && userInitiated))
        {
            _currentIndex = 0;
            return _queue[0];
        }

        return null;
    }

    public CoreMusicTrack? Previous()
    {
        if (_queue.Count == 0) return null;

        if (_currentIndex < 0)
            return SelectIndex(0);

        if (_shuffleEnabled)
        {
            EnsureShuffleInitialized();
            if (_shuffleHistoryIndex > 0)
            {
                var prevPath = _shuffleHistory[--_shuffleHistoryIndex];
                var prevIdx = _queue.FindIndex(t => PathComparer.Equals(t.Path, prevPath));
                if (prevIdx >= 0)
                {
                    _currentIndex = prevIdx;
                    return _queue[prevIdx];
                }
            }
            return CurrentTrack;
        }

        if (_currentIndex > 0)
        {
            _currentIndex--;
            return _queue[_currentIndex];
        }

        if (_repeatMode == MusicRepeatMode.All)
        {
            _currentIndex = _queue.Count - 1;
            return _queue[_currentIndex];
        }

        return _queue[0];
    }

    private void ResetShuffleState()
    {
        _shuffleHistory.Clear();
        _shufflePending.Clear();
        _shuffleHistoryIndex = -1;
    }

    private void EnsureShuffleInitialized()
    {
        if (_shuffleHistoryIndex >= 0 || _shufflePending.Count > 0) return;
        if (CurrentTrack is { } current)
            SeedShuffleFrom(current.Path);
        else
            RefillShufflePending(excludeCurrent: null);
    }

    private void SeedShuffleFrom(string currentPath)
    {
        ResetShuffleState();
        _shuffleHistory.Add(currentPath);
        _shuffleHistoryIndex = 0;
        RefillShufflePending(currentPath);
    }

    private void RecordShuffleSelection(string selectedPath)
    {
        if (_shuffleHistoryIndex >= 0 && _shuffleHistoryIndex < _shuffleHistory.Count
            && PathComparer.Equals(_shuffleHistory[_shuffleHistoryIndex], selectedPath))
            return;

        if (_shuffleHistoryIndex + 1 < _shuffleHistory.Count)
            _shuffleHistory.RemoveRange(_shuffleHistoryIndex + 1, _shuffleHistory.Count - _shuffleHistoryIndex - 1);

        _shufflePending.RemoveAll(p => PathComparer.Equals(p, selectedPath));
        _shuffleHistory.Add(selectedPath);
        _shuffleHistoryIndex = _shuffleHistory.Count - 1;
    }

    private void RefillShufflePending(string? excludeCurrent)
    {
        var paths = _queue.Select(t => t.Path)
            .Where(p => excludeCurrent is null || _queue.Count <= 1 || !PathComparer.Equals(p, excludeCurrent))
            .ToArray();

        for (var i = paths.Length - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (paths[i], paths[j]) = (paths[j], paths[i]);
        }

        _shufflePending.Clear();
        _shufflePending.AddRange(paths);
    }

    private static CoreMusicTrack ApplyTitleOverride(CoreMusicTrack track, MusicTrackDisplayNameMode mode, string? customTitle)
    {
        var display = ResolveDisplayTitle(mode, customTitle, track.ResolvedCleanTitle, track.ResolvedFileNameTitle);
        return track with
        {
            Title = display,
            DisplayNameMode = mode,
            CustomTitle = customTitle
        };
    }

    private static string ResolveDisplayTitle(
        MusicTrackDisplayNameMode mode,
        string? customTitle,
        string cleanTitle,
        string fileNameTitle) => mode switch
    {
        MusicTrackDisplayNameMode.Custom when !string.IsNullOrWhiteSpace(customTitle) => customTitle.Trim(),
        MusicTrackDisplayNameMode.FileName when !string.IsNullOrWhiteSpace(fileNameTitle) => fileNameTitle,
        _ => !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : fileNameTitle
    };

    private static string? NormalizeFolderPath(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return null;
        try
        {
            return Path.GetFullPath(folderPath.Trim());
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private Task PersistFoldersAsync(CancellationToken ct) =>
        _store is null
            ? Task.CompletedTask
            : _store.SetPreferenceAsync(FoldersPreferenceKey, JsonSerializer.Serialize(_musicFolders), ct);

    private Task PersistGameSoundtracksAsync(CancellationToken ct) =>
        _store is null
            ? Task.CompletedTask
            : _store.SetPreferenceAsync(GameSoundtracksPreferenceKey, JsonSerializer.Serialize(_gameSoundtracks), ct);

    private Task PersistTitleOverridesAsync(CancellationToken ct) =>
        _store is null
            ? Task.CompletedTask
            : _store.SetPreferenceAsync(CustomTitlesPreferenceKey, JsonSerializer.Serialize(_titleOverrides), ct);
}
