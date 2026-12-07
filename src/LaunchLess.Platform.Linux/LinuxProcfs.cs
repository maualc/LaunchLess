using System.Globalization;

namespace LaunchLess.Platform.Linux;

internal readonly record struct LinuxProcessIdentity(int Id, int Session, ulong StartTime, char State, int ParentId = 0, string CommandName = "");

internal static class LinuxProcfs
{
    public static IEnumerable<LinuxProcessIdentity> ReadSession(int session)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var directory in Directory.EnumerateDirectories("/proc", "*", options))
        {
            if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && ReadProcess(id) is { State: not ('Z' or 'X') } identity && identity.Session == session)
                yield return identity;
        }
    }

    public static IReadOnlyList<LinuxProcessIdentity> ReadProcessTree(int rootPid)
    {
        var all = new List<LinuxProcessIdentity>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var directory in Directory.EnumerateDirectories("/proc", "*", options))
        {
            if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && ReadProcess(id) is { State: not ('Z' or 'X') } identity)
                all.Add(identity);
        }

        var byId = all.ToDictionary(p => p.Id);
        if (!byId.TryGetValue(rootPid, out var root)) return [];
        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        var result = new List<LinuxProcessIdentity> { root };

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var proc in all)
            {
                if ((proc.ParentId == current || proc.Session == rootPid) && visited.Add(proc.Id))
                {
                    result.Add(proc);
                    queue.Enqueue(proc.Id);
                }
            }
        }
        return result;
    }

    public static string? TryFindCgroupDirectory(int pid, string procRoot = "/proc", string cgroupMount = "/sys/fs/cgroup")
    {
        try
        {
            var path = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "cgroup");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith("0::", StringComparison.Ordinal)) continue;
                var rel = line[3..].Trim();
                if (string.IsNullOrEmpty(rel) || rel == "/") return null;
                var full = Path.Combine(cgroupMount, rel.TrimStart('/'));
                return Directory.Exists(full) ? full : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public static IReadOnlyList<LinuxProcessIdentity> ReadCgroupProcesses(string cgroupDirectory)
    {
        var procsFile = Path.Combine(cgroupDirectory, "cgroup.procs");
        if (!File.Exists(procsFile)) return [];
        var list = new List<LinuxProcessIdentity>();
        try
        {
            foreach (var line in File.ReadLines(procsFile))
            {
                if (int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    && ReadProcess(pid) is { State: not ('Z' or 'X') } identity)
                    list.Add(identity);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return list;
    }

    public static LinuxProcessIdentity? ReadProcess(int id)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{id.ToString(CultureInfo.InvariantCulture)}/stat");
            return ParseProcStat(id, stat);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static LinuxProcessIdentity? ParseProcStat(int id, string stat)
    {
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        var comm = stat[(open + 1)..close];
        var values = stat.AsSpan(close + 1).TrimStart();
        Span<Range> fields = stackalloc Range[21];
        var count = values.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count < fields.Length || values[fields[0]].Length != 1
            || !int.TryParse(values[fields[1]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid)
            || !int.TryParse(values[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var session)
            || !ulong.TryParse(values[fields[19]], NumberStyles.None, CultureInfo.InvariantCulture, out var started)) return null;
        return new(id, session, started, values[fields[0]][0], ppid, comm);
    }
}
