using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Media;

internal sealed class MusicShuffleQueue
{
    public const int MaximumMusicTracks = 250;
    private static readonly StringComparer Paths = LaunchLess.Core.Platform.FileSystemPaths.Comparer;
    private readonly HashSet<string> _members = new(Paths);
    private readonly List<string> _pending = [];
    private readonly List<string> _history = [];
    private int _position = -1;

    public void Reset()
    {
        _members.Clear();
        _pending.Clear();
        _history.Clear();
        _position = -1;
    }

    public string? Move(IReadOnlyList<LocalMusicTrack> tracks, string? current, int direction)
    {
        Synchronize(tracks, current);
        if (direction < 0) return _position > 0 ? _history[--_position] : null;
        if (_position + 1 < _history.Count) return _history[++_position];

        if (_pending.Count == 0) Refill(current, newCycle: true);
        var next = _pending[^1];
        Record(tracks, current, next);
        return next;
    }

    public void Record(IReadOnlyList<LocalMusicTrack> tracks, string? current, string next)
    {
        if (Paths.Equals(current, next)) return;
        // Move already advanced the history when navigating backwards or replaying it.
        if (_position >= 0 && Paths.Equals(_history[_position], next)) return;
        Synchronize(tracks, current);
        if (!_members.Contains(next)) return;

        _pending.RemoveAll(path => Paths.Equals(path, next));
        _history.RemoveRange(_position + 1, _history.Count - _position - 1);
        _history.Add(next);
        _position++;
        if (_history.Count > 2 * MaximumMusicTracks)
        {
            _history.RemoveAt(0);
            _position--;
        }
    }

    private void Synchronize(IReadOnlyList<LocalMusicTrack> tracks, string? current)
    {
        var paths = tracks.Select(track => track.Path).ToArray();
        if (_members.SetEquals(paths)
            && (_position < 0 ? current is null : Paths.Equals(current, _history[_position]))) return;

        Reset();
        _members.UnionWith(paths);
        if (current is not null && _members.Contains(current))
        {
            _history.Add(current);
            _position = 0;
        }
        Refill(current);
    }

    private void Refill(string? current, bool newCycle = false)
    {
        var paths = _members.Where(path => newCycle || !Paths.Equals(path, current)).ToArray();
        Random.Shared.Shuffle(paths);
        if (newCycle && paths.Length > 1 && Paths.Equals(paths[^1], current))
        {
            var swap = Random.Shared.Next(paths.Length - 1);
            (paths[swap], paths[^1]) = (paths[^1], paths[swap]);
        }
        _pending.AddRange(paths);
    }
}
