using System.ComponentModel;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services;

// Store clients predate the launch and may reparent the game. Match new processes to
// the selected installation, never to an arbitrary new foreground application.
internal sealed class GameInstallationProcessObserver(string directory, long requestedAtUtcTicks)
{
    private const long FullScanThrottleMilliseconds = 3000;
    private readonly string _directory = Path.GetFullPath(directory);
    private readonly Dictionary<int, (long CreatedTicks, string Path, bool IsElevated)> _known = [];
    private long _lastFullScanMs = long.MinValue;

    public IReadOnlyList<GameProcessEvidence> Scan()
    {
        var cached = new List<GameProcessEvidence>(_known.Count);
        var hasReadyWindow = false;
        if (_known.Count > 0)
        {
            foreach (var (pid, info) in _known.ToArray())
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != info.CreatedTicks)
                    {
                        _known.Remove(pid);
                        continue;
                    }
                    var id = checked((uint)pid);
                    var window = GameWindowReadiness.FindWindow(id, mainOnly: true);
                    if (window == 0) window = GameWindowReadiness.FindWindow(id);
                    if (window != 0) hasReadyWindow = true;
                    cached.Add(new(pid, info.CreatedTicks, info.Path, window, info.IsElevated));
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    _known.Remove(pid);
                }
            }
            if (cached.Count > 0 && (hasReadyWindow || Environment.TickCount64 - _lastFullScanMs < FullScanThrottleMilliseconds))
                return cached;
        }

        _lastFullScanMs = Environment.TickCount64;
        var result = new List<GameProcessEvidence>(cached);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || _known.ContainsKey(process.Id) || process.HasExited) continue;
                    var created = process.StartTime.ToUniversalTime().Ticks;
                    if (created < requestedAtUtcTicks) continue;
                    var path = LocalProcessTree.ReadExecutablePath(checked((uint)process.Id));
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    var relative = Path.GetRelativePath(_directory, path);
                    if (Path.IsPathRooted(relative) || relative == ".."
                        || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
                    var id = checked((uint)process.Id);
                    var window = GameWindowReadiness.FindWindow(id, mainOnly: true);
                    if (window == 0) window = GameWindowReadiness.FindWindow(id);
                    var elevated = LocalProcessTree.IsElevated(id);
                    _known[process.Id] = (created, path, elevated);
                    result.Add(new(process.Id, created, path, window, elevated));
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
                { /* The next bounded scan retries processes that are still starting. */ }
            }
        }
        return result;
    }
}
