using System.ComponentModel;
using System.Diagnostics;

namespace LauncherLess.Desktop.Services;

// Store clients predate the launch and may reparent the game. Match new processes to
// the selected installation, never to an arbitrary new foreground application.
internal sealed class GameInstallationProcessObserver(string directory, long requestedAtUtcTicks)
{
    private readonly string _directory = Path.GetFullPath(directory);

    public IReadOnlyList<GameProcessEvidence> Scan()
    {
        var result = new List<GameProcessEvidence>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.HasExited) continue;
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
                    result.Add(new(process.Id, created, path, window, LocalProcessTree.IsElevated(id)));
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
                { /* The next bounded scan retries processes that are still starting. */ }
            }
        }
        return result;
    }
}
