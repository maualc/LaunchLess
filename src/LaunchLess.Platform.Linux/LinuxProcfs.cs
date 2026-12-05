using System.Globalization;

namespace LaunchLess.Platform.Linux;

internal readonly record struct LinuxProcessIdentity(int Id, int Session, ulong StartTime, char State);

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

    public static LinuxProcessIdentity? ReadProcess(int id)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{id.ToString(CultureInfo.InvariantCulture)}/stat");
            var start = stat.LastIndexOf(')') + 1;
            if (start == 0) return null;
            var values = stat.AsSpan(start).TrimStart();
            Span<Range> fields = stackalloc Range[21];
            var count = values.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
            if (count < fields.Length || values[fields[0]].Length != 1
                || !int.TryParse(values[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var session)
                || !ulong.TryParse(values[fields[19]], NumberStyles.None, CultureInfo.InvariantCulture, out var started)) return null;
            return new(id, session, started, values[fields[0]][0]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}
