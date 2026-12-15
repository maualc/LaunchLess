using System.Globalization;
using System.Text;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxProcessInfo(
    int Pid,
    int ParentId,
    int Session,
    ulong StartTime,
    char State,
    string CommandName,
    string? ExecutablePath = null,
    string? CommandLine = null,
    string? WorkingDirectory = null);

internal readonly record struct LinuxProcessIdentity(int Id, int Session, ulong StartTime, char State, int ParentId = 0, string CommandName = "");

internal static class LinuxProcfs
{
    private const int MaxEnvironBytes = 256 * 1024;
    private const int MaxCmdlineBytes = 32 * 1024;

    private static readonly HashSet<string> SteamPlumbingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "steam-runtime-l", "reaper", "pressure-vessel",
        "pv-adverb", "bwrap", "srt-bwrap", "wineserver", "services.exe", "winedevice.exe",
        "plugplay.exe", "svchost.exe", "rpcss.exe", "explorer.exe", "conhost.exe",
        "tabtip.exe", "fossilize_replay", "gamemoded", "xdg-desktop-por"
    };

    public static IEnumerable<LinuxProcessIdentity> ReadSession(int session, string procRoot = "/proc")
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        if (!Directory.Exists(procRoot)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(procRoot, "*", options))
        {
            if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && ReadProcess(id, procRoot) is { State: not ('Z' or 'X') } identity && identity.Session == session)
                yield return identity;
        }
    }

    public static IReadOnlyList<LinuxProcessIdentity> ReadProcessTree(int rootPid, string procRoot = "/proc")
    {
        var all = new List<LinuxProcessIdentity>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        if (!Directory.Exists(procRoot)) return [];
        foreach (var directory in Directory.EnumerateDirectories(procRoot, "*", options))
        {
            if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && ReadProcess(id, procRoot) is { State: not ('Z' or 'X') } identity)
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

    public static IReadOnlyList<LinuxProcessInfo> EnumerateProcessTreeInfo(int rootPid, string procRoot = "/proc")
    {
        var tree = ReadProcessTree(rootPid, procRoot);
        if (tree.Count == 0) return [];
        var list = new List<LinuxProcessInfo>(tree.Count);
        foreach (var identity in tree)
            list.Add(EnrichIdentity(identity, procRoot));
        return list;
    }

    public static IReadOnlyList<LinuxProcessInfo> EnrichIdentities(IEnumerable<LinuxProcessIdentity> identities, string procRoot = "/proc")
    {
        var list = new List<LinuxProcessInfo>();
        foreach (var identity in identities)
            list.Add(EnrichIdentity(identity, procRoot));
        return list;
    }

    public static LinuxProcessInfo? ReadProcessInfo(int pid, string procRoot = "/proc")
    {
        var identity = ReadProcess(pid, procRoot);
        return identity is { } found ? EnrichIdentity(found, procRoot) : null;
    }

    public static string? ReadProcessEnvironmentVariable(int pid, string variableName, string procRoot = "/proc")
    {
        if (pid < 1 || string.IsNullOrEmpty(variableName)) return null;
        var path = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "environ");
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[MaxEnvironBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
                total += read;
            if (total == 0) return null;

            var prefix = variableName + "=";
            var start = 0;
            for (var i = 0; i <= total; i++)
            {
                if (i < total && buffer[i] != 0) continue;
                var len = i - start;
                if (len > prefix.Length)
                {
                    var entry = Encoding.UTF8.GetString(buffer, start, len);
                    if (entry.StartsWith(prefix, StringComparison.Ordinal))
                        return entry[prefix.Length..];
                }
                start = i + 1;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public static IReadOnlyList<LinuxProcessInfo> FindProcessesMatchingSteamGame(
        string? steamAppId,
        string? installDirectory,
        string procRoot = "/proc")
    {
        var cleanAppId = string.IsNullOrWhiteSpace(steamAppId) ? null : steamAppId.Trim();
        string? normalizedInstallDir = null;
        if (!string.IsNullOrWhiteSpace(installDirectory))
        {
            try
            {
                normalizedInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        }

        if (cleanAppId is null && normalizedInstallDir is null) return [];
        if (!Directory.Exists(procRoot)) return [];

        var myPid = Environment.ProcessId;
        var primary = new List<LinuxProcessInfo>();
        var secondary = new List<LinuxProcessInfo>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };

        foreach (var directory in Directory.EnumerateDirectories(procRoot, "*", options))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || pid <= 1 || pid == myPid)
                continue;
            var identity = ReadProcess(pid, procRoot);
            if (identity is not { State: not ('Z' or 'X') } found) continue;

            var info = EnrichIdentity(found, procRoot);
            var matchedByPath = normalizedInstallDir is not null && MatchesInstallDirectory(info, normalizedInstallDir);
            var matchedByEnv = false;
            if (!matchedByPath && cleanAppId is not null)
            {
                var envAppId = ReadProcessEnvironmentVariable(pid, "SteamAppId", procRoot)
                    ?? ReadProcessEnvironmentVariable(pid, "SteamGameId", procRoot);
                matchedByEnv = string.Equals(envAppId, cleanAppId, StringComparison.Ordinal);
            }

            if (!matchedByPath && !matchedByEnv) continue;

            if (IsSteamPlumbingProcess(info))
                secondary.Add(info);
            else
                primary.Add(info);
        }

        return primary.Count > 0 ? primary : secondary;
    }

    private static bool MatchesInstallDirectory(LinuxProcessInfo info, string normalizedInstallDir)
    {
        var prefix = normalizedInstallDir + Path.DirectorySeparatorChar;
        if (IsPathWithin(info.ExecutablePath, normalizedInstallDir, prefix)) return true;
        if (IsPathWithin(info.WorkingDirectory, normalizedInstallDir, prefix)) return true;
        if (!string.IsNullOrWhiteSpace(info.CommandLine))
        {
            // Also handles Proton / Wine command lines referencing Z:\...\steamapps\common\<Game>\game.exe or Unix paths.
            if (info.CommandLine.Contains(normalizedInstallDir, StringComparison.OrdinalIgnoreCase))
                return true;
            var folderName = Path.GetFileName(normalizedInstallDir);
            if (folderName.Length >= 3)
            {
                var unixSegment = $"/steamapps/common/{folderName}/";
                var winSegment = $"\\steamapps\\common\\{folderName}\\";
                if (info.CommandLine.Contains(unixSegment, StringComparison.OrdinalIgnoreCase)
                    || info.CommandLine.Contains(winSegment, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static bool IsPathWithin(string? candidate, string exactDir, string prefix)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        return candidate.Equals(exactDir, StringComparison.Ordinal)
            || candidate.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool IsSteamPlumbingProcess(LinuxProcessInfo info)
    {
        if (SteamPlumbingCommands.Contains(info.CommandName)) return true;
        if (!string.IsNullOrWhiteSpace(info.ExecutablePath))
        {
            var exeName = Path.GetFileName(info.ExecutablePath);
            if (SteamPlumbingCommands.Contains(exeName)) return true;
        }
        return false;
    }

    private static LinuxProcessInfo EnrichIdentity(LinuxProcessIdentity identity, string procRoot)
    {
        var pidDir = Path.Combine(procRoot, identity.Id.ToString(CultureInfo.InvariantCulture));
        string? exe = null;
        string? cwd = null;
        string? cmdline = null;
        try { exe = new FileInfo(Path.Combine(pidDir, "exe")).LinkTarget; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        try { cwd = new DirectoryInfo(Path.Combine(pidDir, "cwd")).LinkTarget; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        try
        {
            var cmdPath = Path.Combine(pidDir, "cmdline");
            if (File.Exists(cmdPath))
            {
                using var stream = File.OpenRead(cmdPath);
                var buf = new byte[MaxCmdlineBytes];
                var read = stream.Read(buf, 0, buf.Length);
                if (read > 0)
                {
                    for (var i = 0; i < read; i++)
                        if (buf[i] == 0) buf[i] = (byte)' ';
                    cmdline = Encoding.UTF8.GetString(buf, 0, read).Trim();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new LinuxProcessInfo(identity.Id, identity.ParentId, identity.Session, identity.StartTime,
            identity.State, identity.CommandName, exe, cmdline, cwd);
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

    public static string? TryFindScopeCgroupDirectory(string scopeUnit, string? ownCgroup = null, string cgroupMount = "/sys/fs/cgroup")
    {
        if (string.IsNullOrWhiteSpace(scopeUnit)) return null;
        try
        {
            if (!string.IsNullOrWhiteSpace(ownCgroup))
            {
                var parent = Path.GetDirectoryName(ownCgroup.TrimEnd('/'));
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    var sibling = Path.Combine(parent, scopeUnit);
                    if (!string.Equals(sibling, ownCgroup, StringComparison.Ordinal) && Directory.Exists(sibling))
                        return sibling;
                }
            }
            var uid = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } runtime
                && runtime.StartsWith("/run/user/", StringComparison.Ordinal)
                ? runtime["/run/user/".Length..].Trim('/')
                : null;
            if (!string.IsNullOrWhiteSpace(uid) && uid.All(char.IsAsciiDigit))
            {
                var userService = Path.Combine(cgroupMount, "user.slice", $"user-{uid}.slice", $"user@{uid}.service");
                foreach (var candidate in new[] { Path.Combine(userService, "app.slice", scopeUnit), Path.Combine(userService, scopeUnit) })
                {
                    if (!string.Equals(candidate, ownCgroup, StringComparison.Ordinal) && Directory.Exists(candidate))
                        return candidate;
                }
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

    public static LinuxProcessIdentity? ReadProcess(int id, string procRoot = "/proc")
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(procRoot, id.ToString(CultureInfo.InvariantCulture), "stat"));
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
