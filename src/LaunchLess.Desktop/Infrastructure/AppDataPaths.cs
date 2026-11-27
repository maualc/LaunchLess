using System.Diagnostics;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>
/// Where LaunchLess keeps its files. Everything a profile owns (its library, store sign-ins, caches and web sessions) lives in
/// the data folder of that profile; only the profile list, the machine settings and the logs live in the application folder.
/// </summary>
internal static class AppDataPaths
{
    public static string ApplicationRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess");

    public static string LegacyApplicationRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");

    private static string? _profileDataRoot;

    /// <summary>The data folder of the profile whose session is open. It changes when another profile's session opens.</summary>
    public static string ProfileDataRoot
    {
        get => _profileDataRoot ?? ApplicationRoot;
        set => _profileDataRoot = Path.GetFullPath(value);
    }

    /// <summary>The browser sessions (cookies and sign-ins) of the stores, which belong to the open profile.</summary>
    public static string WebProfilesRoot => Path.Combine(ProfileDataRoot, "WebProfiles");

    public static string LogsRoot => Path.Combine(ApplicationRoot, "Logs");

    /// <summary>
    /// Moves an existing pre-rename LauncherLess data folder to LaunchLess on first launch so existing libraries,
    /// profiles, media, and sessions carry over without data loss. Never overwrites existing LaunchLess data.
    /// </summary>
    public static bool MigrateLegacyDataIfNeeded(string? targetRoot = null, string? legacyRoot = null)
    {
        var target = Path.GetFullPath(targetRoot ?? ApplicationRoot);
        var legacy = Path.GetFullPath(legacyRoot ?? LegacyApplicationRoot);
        if (string.Equals(target, legacy, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Directory.Exists(legacy) || IsReparsePoint(legacy)) return false;

        try
        {
            if (!Directory.Exists(target))
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                Directory.Move(legacy, target);
                return true;
            }

            if (IsReparsePoint(target) || HasDatabase(target) || !HasDatabase(legacy)) return false;

            var movedAny = false;
            var allMoved = true;
            foreach (var entry in Directory.EnumerateFileSystemEntries(legacy))
            {
                var name = Path.GetFileName(entry);
                var destination = Path.Combine(target, name);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    allMoved = false;
                    continue;
                }
                try
                {
                    if (Directory.Exists(entry)) Directory.Move(entry, destination);
                    else File.Move(entry, destination);
                    movedAny = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    allMoved = false;
                    Trace.WriteLine($"Legacy data migration kept {name}: {error.GetType().Name}");
                }
            }
            if (allMoved && !Directory.EnumerateFileSystemEntries(legacy).Any())
            {
                try { Directory.Delete(legacy, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return movedAny;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Legacy data migration skipped: {error.GetType().Name}");
            return false;
        }
    }

    private static bool HasDatabase(string root) =>
        File.Exists(Path.Combine(root, ProfileDirectory.RegistryFileName))
        || File.Exists(Path.Combine(root, ProfileDirectory.DatabaseFileName));

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
