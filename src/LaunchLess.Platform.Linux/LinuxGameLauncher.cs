using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public enum LinuxGraphicsOffload { Default, MesaPrime, NvidiaPrime }

public sealed record LinuxLaunchOptions(bool Gamescope = false, bool GameMode = false, bool MangoHud = false,
    LinuxGraphicsOffload GraphicsOffload = LinuxGraphicsOffload.Default, IReadOnlyList<string>? GamescopeArguments = null,
    PerformanceHudSettings? HudSettings = null);

public sealed record UmuRuntime(string PrefixDirectory, string? ProtonDirectory = null, string? GameId = null, string? Store = null);

[SupportedOSPlatform("linux")]
public sealed class LinuxGameLauncher
{
    private readonly string[] _searchDirectories;
    private readonly bool _insideFlatpak;

    public LinuxGameLauncher() : this(
        Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin",
        File.Exists("/.flatpak-info"),
        ResolveDefaultExtraSearchDirectories(null)) { }

    public static LinuxGameLauncher CreateFor(XdgPlatformPaths paths) => new(
        Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin",
        File.Exists("/.flatpak-info"),
        ResolveDefaultExtraSearchDirectories(paths));

    private static IReadOnlyList<string> ResolveDefaultExtraSearchDirectories(XdgPlatformPaths? paths)
    {
        var list = new List<string>(3);
        try
        {
            var resolved = paths ?? XdgPlatformPaths.Resolve();
            list.Add(Path.Combine(resolved.DataDirectory, "Runtimes", "umu"));
        }
        catch { }
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            list.Add(AppContext.BaseDirectory);
        return list;
    }

    public LinuxGameLauncher(string path, bool insideFlatpak = false, IReadOnlyList<string>? extraSearchDirectories = null)
    {
        _insideFlatpak = insideFlatpak;
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified).ToList();
        if (extraSearchDirectories is not null)
        {
            foreach (var extra in extraSearchDirectories)
            {
                if (!string.IsNullOrWhiteSpace(extra) && Path.IsPathFullyQualified(extra))
                    dirs.Add(extra);
            }
        }
        _searchDirectories = dirs.ToArray();
    }

    public ProcessStartInfo PrepareSteamLaunch(SteamDistribution distribution, string appId)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value == 0)
            throw new ArgumentException("Steam requires a valid application ID.", nameof(appId));

        var id = value.ToString(CultureInfo.InvariantCulture);
        return distribution switch
        {
            SteamDistribution.Native => PrepareSteamClient("steam", ["-applaunch", id]),
            SteamDistribution.Flatpak => PrepareSteamClient("flatpak", ["run", LinuxSteamInstallation.FlatpakAppId, "-applaunch", id]),
            SteamDistribution.Snap => PrepareSteamClient("snap", ["run", "steam", "-applaunch", id]),
            _ => throw new ArgumentOutOfRangeException(nameof(distribution))
        };
    }

    private ProcessStartInfo PrepareSteamClient(string application, IReadOnlyList<string> arguments) => _insideFlatpak
        ? Compose(FindExecutable("flatpak-spawn"), ["--host", application, .. arguments])
        : Compose(FindExecutable(application), arguments);

    public ProcessStartInfo PrepareNativeLaunch(string executable, IReadOnlyList<string> arguments,
        string? workingDirectory = null, LinuxLaunchOptions? options = null)
    {
        var target = RequireFile(executable);
        if (!IsExecutable(target))
            throw new InvalidOperationException("The selected game file is missing executable permissions.");

        return Compose(target, arguments, WorkingDirectory(target, workingDirectory), options);
    }

    public ProcessStartInfo PrepareProtonLaunch(string executable, IReadOnlyList<string> arguments, UmuRuntime runtime,
        string? workingDirectory = null, LinuxLaunchOptions? options = null)
    {
        var target = RequireFile(executable);
        if (!Path.IsPathFullyQualified(runtime.PrefixDirectory))
            throw new ArgumentException("The Wine prefix needs an absolute path.", nameof(runtime));

        var proton = runtime.ProtonDirectory;
        if (proton is not null)
        {
            if (!Path.IsPathFullyQualified(proton))
                throw new ArgumentException("The Proton installation needs an absolute path.", nameof(runtime));
            RequireFile(Path.Combine(proton, "proton"));
        }

        var command = Compose(FindExecutable("umu-run"), [target, .. arguments], WorkingDirectory(target, workingDirectory), options);
        command.Environment["WINEPREFIX"] = Path.GetFullPath(runtime.PrefixDirectory);
        SetOrClear(command, "PROTONPATH", proton);
        SetOrClear(command, "GAMEID", runtime.GameId);
        SetOrClear(command, "STORE", runtime.Store);
        return command;
    }

    private ProcessStartInfo Compose(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null,
        LinuxLaunchOptions? options = null)
    {
        var command = new List<string>();
        if (options?.Gamescope == true)
        {
            var argumentsForGamescope = options.GamescopeArguments ?? [];
            if (argumentsForGamescope.Contains("--", StringComparer.Ordinal))
                throw new ArgumentException("Gamescope options cannot set a separate command.");
            command.AddRange([FindExecutable("gamescope"), "-f", .. argumentsForGamescope, "--"]);
        }
        if (options?.GameMode == true) command.Add(FindExecutable("gamemoderun"));
        if (options?.MangoHud == true) command.Add(FindExecutable("mangohud"));
        command.Add(executable);
        command.AddRange(arguments);

        var startInfo = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? ""
        };
        foreach (var argument in command.Skip(1))
            startInfo.ArgumentList.Add(argument);
        if (options?.MangoHud == true)
            startInfo.Environment["MANGOHUD_CONFIG"] = LinuxPerformanceTelemetry.MangoHudConfiguration(options.HudSettings ?? PerformanceHudSettings.Default);

        switch (options?.GraphicsOffload)
        {
            case LinuxGraphicsOffload.MesaPrime:
                startInfo.Environment["DRI_PRIME"] = "1";
                break;
            case LinuxGraphicsOffload.NvidiaPrime:
                startInfo.Environment["__NV_PRIME_RENDER_OFFLOAD"] = "1";
                startInfo.Environment["__GLX_VENDOR_LIBRARY_NAME"] = "nvidia";
                startInfo.Environment["__VK_LAYER_NV_optimus"] = "NVIDIA_only";
                break;
        }
        return startInfo;
    }

    private string FindExecutable(string name) => LocateExecutable(name)
        ?? throw new FileNotFoundException($"The executable '{name}' is unavailable on PATH.", name);

    public string? LocateExecutable(string name)
    {
        foreach (var directory in _searchDirectories)
        {
            var candidate = Path.Combine(directory, name);
            if (IsExecutable(candidate)) return candidate;
        }
        return null;
    }

    private static bool IsExecutable(string path)
    {
        try
        {
            return File.Exists(path) && FileSystemPaths.HasExecuteBits(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string RequireFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new FileNotFoundException("The selected game file is unavailable.", path);
        return Path.GetFullPath(path);
    }

    private static string WorkingDirectory(string target, string? configuredDirectory)
    {
        if (string.IsNullOrEmpty(configuredDirectory)) return Path.GetDirectoryName(target)!;
        if (!Path.IsPathFullyQualified(configuredDirectory) || !Directory.Exists(configuredDirectory))
            throw new DirectoryNotFoundException("The selected working directory is unavailable.");
        return Path.GetFullPath(configuredDirectory);
    }

    private static void SetOrClear(ProcessStartInfo command, string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) command.Environment.Remove(name);
        else command.Environment[name] = value;
    }
}
