using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxDesktopGameEntry(string Name, string Executable, string Arguments, string? WorkingDirectory, string? Icon, string DesktopFilePath);

[SupportedOSPlatform("linux")]
public static class LinuxDesktopEntryScanner
{
    public static IReadOnlyList<LinuxDesktopGameEntry> Scan(XdgPlatformPaths paths, IReadOnlyList<string>? extraDirectories = null)
    {
        var directories = extraDirectories ??
        [
            "/usr/share/applications",
            "/usr/local/share/applications",
            Path.Combine(paths.DataHome, "applications"),
            Path.Combine(paths.DataHome, "flatpak", "exports", "share", "applications"),
            "/var/lib/flatpak/exports/share/applications"
        ];

        var results = new List<LinuxDesktopGameEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.desktop"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                if (Path.GetFileName(file).Contains("launchless", StringComparison.OrdinalIgnoreCase)) continue;
                var entry = TryParseGameDesktopFile(file);
                if (entry is not null && seenNames.Add(entry.Name))
                    results.Add(entry);
            }
        }

        return results.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static LinuxDesktopGameEntry? TryParseGameDesktopFile(string filePath)
    {
        try
        {
            var inDesktopEntry = false;
            string? type = null, name = null, exec = null, workDir = null, icon = null, categories = null;
            var hidden = false;
            var noDisplay = false;

            foreach (var rawLine in File.ReadLines(filePath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[' && line[^1] == ']')
                {
                    inDesktopEntry = line.Equals("[Desktop Entry]", StringComparison.Ordinal);
                    continue;
                }
                if (!inDesktopEntry) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                switch (key)
                {
                    case "Type": type = value; break;
                    case "Name": name ??= value; break;
                    case "Exec": exec = value; break;
                    case "Path": workDir = value; break;
                    case "Icon": icon = value; break;
                    case "Categories": categories = value; break;
                    case "Hidden": hidden = value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    case "NoDisplay": noDisplay = value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                }
            }

            if (hidden || noDisplay || !string.Equals(type, "Application", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exec) || string.IsNullOrWhiteSpace(categories))
                return null;

            var categoryList = categories.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!categoryList.Any(c => c.Equals("Game", StringComparison.OrdinalIgnoreCase)))
                return null;

            var (binary, arguments) = ParseDesktopExec(exec);
            if (string.IsNullOrWhiteSpace(binary)) return null;
            return new LinuxDesktopGameEntry(name, binary, arguments, string.IsNullOrWhiteSpace(workDir) ? null : workDir, icon, filePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static (string Binary, string Arguments) ParseDesktopExec(string exec)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < exec.Length; i++)
        {
            var ch = exec[i];
            if (ch == '\\' && i + 1 < exec.Length) { current.Append(exec[++i]); continue; }
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) tokens.Add(current.ToString());

        // Drop env prefix and freedesktop field codes (%u, %U, %f, %F, %i, %c, %k)
        var cleaned = tokens
            .Where(t => t.Length != 2 || t[0] != '%' || "fFuUdDnNickvm".IndexOf(t[1]) < 0)
            .ToList();
        if (cleaned.Count == 0) return ("", "");
        var startIndex = 0;
        if (cleaned[0] == "env")
        {
            startIndex = 1;
            while (startIndex < cleaned.Count && cleaned[startIndex].Contains('=', StringComparison.Ordinal))
                startIndex++;
        }
        if (startIndex >= cleaned.Count) return ("", "");
        var binary = cleaned[startIndex];
        var args = string.Join(' ', cleaned.Skip(startIndex + 1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        return (binary, args);
    }
}
