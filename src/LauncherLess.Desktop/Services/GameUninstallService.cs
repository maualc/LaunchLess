using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LauncherLess.Desktop.Services.Downloads;

namespace LauncherLess.Desktop.Services;

public sealed record RegisteredGameUninstaller(string InstallDirectory, string Command);
public sealed record UninstallCapability(bool Available, string Reason, string Location, string? Executable = null, IReadOnlyList<string>? Arguments = null, bool IsProtocol = false, string? MissingClientStore = null);
public sealed record UninstallLaunchResult(bool Requested, int? ExitCode);
public interface IUninstallEnvironment
{
    IReadOnlyDictionary<string, string> SteamInstallations();
    IReadOnlyList<RegisteredGameUninstaller> RegisteredUninstallers();
    bool IsRunning(string directory);
    bool SteamProtocolAvailable();
    bool EpicInstallationMatches(GameCopy copy) => false;
}
public interface IUninstallRunner
{
    Task<UninstallLaunchResult> RunAsync(UninstallCapability capability, CancellationToken ct);
}

public sealed class GameUninstallService(LibraryStore store, IUninstallEnvironment? environment = null, IUninstallRunner? runner = null, DownloadQueueManager? downloads = null)
{
    private readonly IUninstallEnvironment _environment = environment ?? new WindowsUninstallEnvironment();
    private readonly IUninstallRunner _runner = runner ?? new WindowsUninstallRunner();
    public async Task<UninstallCapability> GetCapabilityAsync(GameCopy copy, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var location = copy.WorkingDirectory;
        UninstallCapability Unavailable(string reason, string? missingClientStore = null) => new(false, reason, location ?? "", MissingClientStore: missingClientStore);
        if (copy.IsRetired) return Unavailable("Restaura la copia antes de desinstalarla.");
        if (copy.Store == "Emulador") return Unavailable("Las ROM y los emuladores no tienen desinstalación automática.");
        if (copy.IsManagedInstallation)
        {
            if (downloads is null) return Unavailable("La gestión de esta instalación no está disponible.");
            if (string.IsNullOrWhiteSpace(copy.WorkingDirectory) || !Directory.Exists(copy.WorkingDirectory)) return Unavailable("No se encuentra la carpeta instalada.");
            if (await store.HasRunningSessionAsync(copy.GameId, ct) || _environment.IsRunning(copy.WorkingDirectory)) return Unavailable("Cierra el juego antes de desinstalarlo.");
            return new(true, "LauncherLess eliminará los archivos de esta carpeta y conservará la ficha y el historial.", copy.WorkingDirectory);
        }
        if (copy.Store == "Steam")
        {
            if (!_environment.SteamProtocolAvailable()) return Unavailable("No se encuentra el cliente Steam.", missingClientStore: "Steam");
            if (!_environment.SteamInstallations().TryGetValue(copy.ExternalId, out var detectedLocation)) return Unavailable("El juego no está instalado en una biblioteca de Steam detectada.");
            location = detectedLocation;
        }
        if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location)) return Unavailable("No se encuentra una instalación local verificable.");
        if (copy.Store == "Epic" && !_environment.EpicInstallationMatches(copy))
            return Unavailable("No se encuentra un manifiesto de Epic que identifique esta instalación.");
        if (copy.Store is not ("Steam" or "Epic"))
        {
            var prefix = Path.GetFullPath(location).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (!File.Exists(copy.LaunchTarget) || !Path.GetFullPath(copy.LaunchTarget).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Unavailable("El ejecutable no identifica esta ubicación de instalación.");
        }
        if (await store.HasRunningSessionAsync(copy.GameId, ct) || _environment.IsRunning(location)) return Unavailable("Cierra el juego antes de desinstalarlo.");
        if (copy.Store == "Steam") return new(true, "Steam solicitará confirmar la desinstalación.", location, "steam://uninstall/" + copy.ExternalId, [], true);
        var matches = _environment.RegisteredUninstallers().Where(entry => SameDirectory(entry.InstallDirectory, location)).DistinctBy(entry => entry.Command).ToArray();
        if (matches.Length != 1) return Unavailable("Esta instalación no expone un desinstalador único y verificable.");
        var arguments = WindowsUninstallEnvironment.SplitCommand(matches[0].Command);
        if (arguments.Length > 1 && string.Equals(Path.GetFileName(arguments[0]), "msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            var product = arguments.Skip(1).FirstOrDefault(argument => (argument.StartsWith("/i", StringComparison.OrdinalIgnoreCase) || argument.StartsWith("/x", StringComparison.OrdinalIgnoreCase)) && argument.Length > 2);
            var productId = product?[2..];
            if (productId is null && arguments.Length > 2 && arguments[1] is "/I" or "/i" or "/X" or "/x") productId = arguments[2];
            if (!Guid.TryParse(productId, out var parsedProduct)) return Unavailable("No se puede verificar el producto de Windows Installer.");
            arguments = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), "/x", parsedProduct.ToString("B")];
        }
        if (arguments.Length == 0 || !Path.IsPathFullyQualified(arguments[0]) || !File.Exists(arguments[0]) || !string.Equals(Path.GetExtension(arguments[0]), ".exe", StringComparison.OrdinalIgnoreCase))
            return Unavailable("El ejecutable registrado para desinstalar no es válido.");
        if (new[] { "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta" }.Contains(Path.GetFileNameWithoutExtension(arguments[0]), StringComparer.OrdinalIgnoreCase))
            return Unavailable("El comando registrado requiere un intérprete y no se puede ejecutar directamente.");
        return new(true, "Se abrirá el desinstalador registrado del juego.", location, arguments[0], arguments.Skip(1).ToArray());
    }
    public async Task<UninstallLaunchResult> UninstallAsync(GameCopy copy, CancellationToken ct = default)
    {
        var capability = await GetCapabilityAsync(copy, ct);
        if (!capability.Available) throw new InvalidOperationException(capability.Reason);
        if (copy.IsManagedInstallation && downloads is not null)
        {
            await downloads.UninstallAsync(copy, ct);
            return new(true, 0);
        }
        var result = await _runner.RunAsync(capability, ct);
        if (copy.Store == "Steam") SteamInstallationScanner.InvalidateCache();
        return result;
    }
    private static bool SameDirectory(string left, string right)
    {
        try { return !string.IsNullOrWhiteSpace(left) && string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}

internal sealed class WindowsUninstallEnvironment : IUninstallEnvironment
{
    public bool EpicInstallationMatches(GameCopy copy) => new Epic.EpicInstalledGameScanner().Scan().Games.Any(installed =>
        installed.ExternalId == copy.ExternalId && string.Equals(Path.GetFullPath(installed.WorkingDirectory).TrimEnd('\\'), Path.GetFullPath(copy.WorkingDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    public IReadOnlyDictionary<string, string> SteamInstallations() => SteamInstallationScanner.Scan();
    public bool SteamProtocolAvailable() => ExternalClientAvailability.IsProtocolClientInstalled("steam");
    public IReadOnlyList<RegisteredGameUninstaller> RegisteredUninstallers()
    {
        var entries = new List<RegisteredGameUninstaller>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(name);
                        if (entry?.GetValue("InstallLocation") is string location && !string.IsNullOrWhiteSpace(location)
                            && entry.GetValue("UninstallString") is string command)
                            entries.Add(new(location, Environment.ExpandEnvironmentVariables(command)));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return entries;
    }
    public bool IsRunning(string directory)
    {
        var prefix = Path.GetFullPath(directory).TrimEnd('\\') + "\\";
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try { if (process.MainModule?.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true) return true; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return false;
    }
    internal static string[] SplitCommand(string command)
    {
        var pointer = CommandLineToArgvW(command, out var count);
        if (pointer == IntPtr.Zero) return [];
        try { return Enumerable.Range(0, count).Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size)) ?? "").ToArray(); }
        finally { LocalFree(pointer); }
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
}
internal sealed class WindowsUninstallRunner : IUninstallRunner
{
    public async Task<UninstallLaunchResult> RunAsync(UninstallCapability capability, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(capability.Executable!) { UseShellExecute = true };
        if (!capability.IsProtocol) start.WorkingDirectory = Path.GetDirectoryName(capability.Executable!)!;
        if (!capability.IsProtocol) foreach (var argument in capability.Arguments ?? []) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        if (process is null || capability.IsProtocol) return new(true, null);
        await process.WaitForExitAsync(ct);
        return new(true, process.ExitCode);
    }
}
