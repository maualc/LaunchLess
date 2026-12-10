using System.Diagnostics;

namespace LaunchLess.Desktop.Services.Emulation;

public enum EmulatorInstallMethod
{
    OfficialWebsite = 0,
    Winget = 1,
    Flathub = 2
}

public sealed record EmulatorInstallPlan(
    string PresetKey,
    string DisplayName,
    EmulatorInstallMethod Method,
    string CommandPreview,
    string? OfficialWebsiteUrl,
    string? PackageId,
    bool CanExecutePackageManager);

public sealed record EmulatorInstallExecutionResult(
    bool Succeeded,
    int ExitCode,
    string Summary,
    string OutputTail);

/// <summary>
/// Builds and optionally executes 100% official OS package manager commands (winget on Windows,
/// flatpak/Flathub on Linux) or opens the project's official HTTPS website.
/// Never hosts, mirrors, or redistributes third-party emulator binaries.
/// </summary>
public sealed class OfficialEmulatorInstallerService
{
    public static EmulatorInstallPlan BuildInstallPlan(EmulatorPresetDefinition preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var officialUrl = EmulationCompliancePolicy.IsSafeExternalUrl(preset.OfficialWebsiteUrl)
            ? preset.OfficialWebsiteUrl
            : null;

        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(preset.WingetId))
        {
            var wingetAvailable = LocateTool("winget.exe") is not null;
            var cmd = $"winget install --id {preset.WingetId} -e --accept-source-agreements --accept-package-agreements";
            return new EmulatorInstallPlan(
                preset.PresetKey,
                preset.DisplayName,
                wingetAvailable ? EmulatorInstallMethod.Winget : EmulatorInstallMethod.OfficialWebsite,
                wingetAvailable ? cmd : (officialUrl ?? ""),
                officialUrl,
                preset.WingetId,
                wingetAvailable);
        }

        if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(preset.FlathubAppId))
        {
            var flatpakAvailable = LocateTool("flatpak") is not null;
            var cmd = $"flatpak install -y flathub {preset.FlathubAppId}";
            return new EmulatorInstallPlan(
                preset.PresetKey,
                preset.DisplayName,
                flatpakAvailable ? EmulatorInstallMethod.Flathub : EmulatorInstallMethod.OfficialWebsite,
                flatpakAvailable ? cmd : (officialUrl ?? ""),
                officialUrl,
                preset.FlathubAppId,
                flatpakAvailable);
        }

        return new EmulatorInstallPlan(
            preset.PresetKey,
            preset.DisplayName,
            EmulatorInstallMethod.OfficialWebsite,
            officialUrl ?? "",
            officialUrl,
            null,
            false);
    }

    public static IReadOnlyList<EmulatorInstallPlan> GetAvailableInstallPlans() =>
        EmulatorPresetCatalog.Presets
            .Where(p => !string.Equals(p.PresetKey, "custom", StringComparison.OrdinalIgnoreCase))
            .Where(p => !string.IsNullOrWhiteSpace(p.OfficialWebsiteUrl) || !string.IsNullOrWhiteSpace(p.WingetId) || !string.IsNullOrWhiteSpace(p.FlathubAppId))
            .Select(BuildInstallPlan)
            .ToArray();

    public async Task<EmulatorInstallExecutionResult> ExecutePackageInstallAsync(
        EmulatorInstallPlan plan,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.CanExecutePackageManager || string.IsNullOrWhiteSpace(plan.PackageId))
            return new EmulatorInstallExecutionResult(false, -1, "Este emulador se instala desde su web oficial.", "");

        ProcessStartInfo psi;
        if (plan.Method == EmulatorInstallMethod.Winget)
        {
            var exe = LocateTool("winget.exe");
            if (exe is null)
                return new EmulatorInstallExecutionResult(false, -1, "winget no está disponible en este equipo.", "");
            psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "install", "--id", plan.PackageId, "-e", "--accept-source-agreements", "--accept-package-agreements" })
                psi.ArgumentList.Add(arg);
        }
        else if (plan.Method == EmulatorInstallMethod.Flathub)
        {
            var exe = LocateTool("flatpak");
            if (exe is null)
                return new EmulatorInstallExecutionResult(false, -1, "flatpak no está disponible en este equipo.", "");
            psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "install", "-y", "flathub", plan.PackageId })
                psi.ArgumentList.Add(arg);
        }
        else
        {
            return new EmulatorInstallExecutionResult(false, -1, "Instalación vía web oficial.", "");
        }

        progress?.Report($"Instalando {plan.DisplayName} mediante {plan.Method}…");
        using var process = Process.Start(psi);
        if (process is null)
            return new EmulatorInstallExecutionResult(false, -1, "No se pudo iniciar el gestor de paquetes oficial.", "");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct)).ConfigureAwait(false);
        var combined = ((await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false))).Trim();
        var tail = combined.Length > 800 ? combined[^800..] : combined;
        var ok = process.ExitCode == 0;
        return new EmulatorInstallExecutionResult(
            ok,
            process.ExitCode,
            ok ? $"{plan.DisplayName} instalado correctamente." : $"El gestor devolvió código {process.ExitCode}.",
            tail);
    }

    public static string? LocateTool(string executableName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), executableName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException ex)
            {
                AppDiagnosticsLog.Warning("OfficialEmulatorInstaller", $"Skipped invalid PATH entry '{dir}'", ex);
            }
        }
        return null;
    }
}
