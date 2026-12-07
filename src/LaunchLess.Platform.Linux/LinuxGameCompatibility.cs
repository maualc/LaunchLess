using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record ProtonInstallation(string Id, string Directory);

[SupportedOSPlatform("linux")]
public sealed class LinuxGameCompatibility(string dataRoot, LinuxSteamInstallation steam, LinuxGameLauncher launcher)
{
    public const string DefaultProtonPreference = "linux.proton.default";

    public IReadOnlyList<ProtonInstallation> FindProtonInstallations()
    {
        var installations = new Dictionary<string, ProtonInstallation>(StringComparer.Ordinal);
        AddProtonDirectories(Path.Combine(dataRoot, "Runtimes", "Proton"), installations);
        foreach (var client in steam.FindClients())
        {
            AddProtonDirectories(Path.Combine(client.Root, "compatibilitytools.d"), installations);
            foreach (var library in SteamInstallationScanner.ReadLibraryRoots(client.Root))
                AddProtonDirectories(Path.Combine(library, "steamapps", "common"), installations);
        }
        return installations.Values.OrderBy(installation => installation.Id, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public ProcessStartInfo PrepareLaunch(GameCopy copy, LinuxGameRuntime configuration,
        string? defaultProtonId = null, LinuxGameRuntime? defaults = null, PerformanceHudSettings? hud = null)
    {
        var arguments = LaunchArguments.Tokenize(copy.Arguments);
        if (copy.Store == "Emulador")
        {
            if (!Path.IsPathFullyQualified(copy.ExternalId) || !File.Exists(copy.ExternalId))
                throw new FileNotFoundException("The selected ROM is unavailable.", copy.ExternalId);
            arguments = LaunchArguments.ForRom(copy.Arguments, copy.ExternalId);
        }
        var kind = configuration.Kind == LinuxRuntimeKind.Auto ? DetectRuntime(copy.LaunchTarget) : configuration.Kind;
        var useGamescope = configuration.UseGamescope ?? defaults?.UseGamescope ?? false;
        var options = new LinuxLaunchOptions(useGamescope,
            configuration.UseGameMode ?? defaults?.UseGameMode ?? false,
            configuration.UseMangoHud ?? defaults?.UseMangoHud ?? hud?.Enabled ?? false,
            (configuration.PreferDedicatedGpu ?? defaults?.PreferDedicatedGpu) == true ? DedicatedGpu() : LinuxGraphicsOffload.Default,
            LaunchArguments.Tokenize(string.IsNullOrWhiteSpace(configuration.GamescopeArgs)
                ? defaults?.GamescopeArgs : configuration.GamescopeArgs), hud);
        var command = kind switch
        {
            LinuxRuntimeKind.Native => launcher.PrepareNativeLaunch(copy.LaunchTarget, arguments, copy.WorkingDirectory, options),
            LinuxRuntimeKind.Proton => launcher.PrepareProtonLaunch(copy.LaunchTarget, arguments,
                ResolveProton(copy, configuration, defaultProtonId), copy.WorkingDirectory, options),
            _ => throw new InvalidOperationException("This launch type is unavailable for a local executable.")
        };

        foreach (var entry in configuration.GetValidatedEnvironment()) command.Environment[entry.Key] = entry.Value;
        return command;
    }

    public static LinuxRuntimeKind DetectRuntime(string path) =>
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? LinuxRuntimeKind.Proton : LinuxRuntimeKind.Native;

    public string ResolvePrefix(GameCopy copy, string? configuredPrefix)
    {
        if (string.IsNullOrWhiteSpace(configuredPrefix))
        {
            var identity = string.IsNullOrWhiteSpace(copy.StableId) ? copy.LaunchTarget : copy.StableId;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            return Path.Combine(dataRoot, "Prefixes", key);
        }

        var prefix = Path.GetFullPath(configuredPrefix, dataRoot);
        if (!Path.IsPathFullyQualified(configuredPrefix) && FileSystemPaths.IsOutsideRoot(Path.GetRelativePath(dataRoot, prefix)))
            throw new ArgumentException("A relative Wine prefix must stay within the LaunchLess data directory.");
        return prefix;
    }

    private UmuRuntime ResolveProton(GameCopy copy, LinuxGameRuntime configuration, string? defaultProtonId)
    {
        var id = configuration.ProtonRuntimeId ?? defaultProtonId;
        string? proton = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            proton = FindProtonInstallations().FirstOrDefault(candidate => candidate.Id == id)?.Directory
                ?? throw new FileNotFoundException($"The selected Proton installation '{id}' is unavailable.");
        }
        var (store, gameId) = ResolveUmuMetadata(copy);
        return new UmuRuntime(ResolvePrefix(copy, configuration.WinePrefixPath), proton, gameId, store);
    }

    internal static (string? Store, string? GameId) ResolveUmuMetadata(GameCopy copy)
    {
        var store = copy.Store switch
        {
            "Epic" => "egs",
            "GOG" => "gog",
            "Amazon" => "amazon",
            "itch.io" => "itch",
            "EA" => "ea",
            "Ubisoft" => "ubisoft",
            "Battle.net" => "battlenet",
            "Rockstar" => "rockstar",
            _ => null
        };
        string? gameId = null;
        if (!string.IsNullOrWhiteSpace(copy.ExternalId))
        {
            gameId = copy.Store == "Steam"
                ? $"umu-{copy.ExternalId.Trim()}"
                : (store is not null ? copy.ExternalId.Trim() : null);
        }
        return (store, gameId);
    }

    private static void AddProtonDirectories(string parent, Dictionary<string, ProtonInstallation> installations)
    {
        if (!Directory.Exists(parent)) return;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                if (!File.Exists(Path.Combine(directory, "proton"))) continue;
                var name = Path.GetFileName(directory);
                installations.TryAdd(name, new(name, directory));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static LinuxGraphicsOffload DedicatedGpu()
    {
        const string drm = "/sys/class/drm";
        if (Directory.Exists(drm))
        {
            try
            {
                foreach (var card in Directory.EnumerateDirectories(drm, "card*"))
                {
                    var vendor = Path.Combine(card, "device", "vendor");
                    if (File.Exists(vendor) && File.ReadAllText(vendor).Trim() == "0x10de") return LinuxGraphicsOffload.NvidiaPrime;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return LinuxGraphicsOffload.MesaPrime;
    }
}
