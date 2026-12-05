using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxAudioState(double Volume, bool IsMuted);
public sealed record LinuxPowerProfileState(string Current, IReadOnlyList<string> Available);
public sealed record LinuxQuickControlState(LinuxAudioState? Audio, LinuxPowerProfileState? PowerProfile,
    double? BatteryPercentage, bool? WifiEnabled);

[SupportedOSPlatform("linux")]
public sealed class LinuxQuickControls(LinuxGameLauncher launcher)
{
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string NetworkManager = "org.freedesktop.NetworkManager";
    private const string NetworkManagerPath = "/org/freedesktop/NetworkManager";
    private const string BatteryInterface = "org.freedesktop.UPower.Device";
    private const string BatteryPath = "/org/freedesktop/UPower/devices/DisplayDevice";
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(3);

    private static readonly (string Name, string Path)[] ProfileServices =
    [
        ("org.freedesktop.UPower.PowerProfiles", "/org/freedesktop/UPower/PowerProfiles"),
        ("net.hadess.PowerProfiles", "/net/hadess/PowerProfiles")
    ];

    public async Task<LinuxQuickControlState> ReadStateAsync(CancellationToken ct)
    {
        var audio = ReadVolumeAsync(ct);
        var power = ReadPowerProfileAsync(ct);
        var battery = ReadBatteryAsync(ct);
        var wifi = TryReadPropertyAsync(NetworkManager, NetworkManagerPath, NetworkManager, "WirelessEnabled", ct);
        await Task.WhenAll(audio, power, battery, wifi).ConfigureAwait(false);
        var wireless = await wifi.ConfigureAwait(false);
        return new(await audio.ConfigureAwait(false), await power.ConfigureAwait(false), await battery.ConfigureAwait(false),
            wireless is { Type: VariantValueType.Bool } value ? value.GetBool() : null);
    }

    public async Task<LinuxAudioState?> ReadVolumeAsync(CancellationToken ct)
    {
        var output = await RunWpctlAsync(["get-volume", "@DEFAULT_AUDIO_SINK@"], ct).ConfigureAwait(false);
        if (output is null || !output.StartsWith("Volume: ", StringComparison.Ordinal)) return null;
        var parts = output[8..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 && double.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? new LinuxAudioState(value, parts.Contains("[MUTED]", StringComparer.Ordinal)) : null;
    }

    public Task<bool> SetMuteAsync(bool muted, CancellationToken ct) =>
        UpdateWpctlAsync(["set-mute", "@DEFAULT_AUDIO_SINK@", muted ? "1" : "0"], ct);

    public Task<bool> SetVolumeAsync(double level, CancellationToken ct)
    {
        if (!double.IsFinite(level) || level is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(level));
        return UpdateWpctlAsync(["set-volume", "@DEFAULT_AUDIO_SINK@", level.ToString("0.00", CultureInfo.InvariantCulture)], ct);
    }

    public Task SetWifiEnabledAsync(bool enabled, CancellationToken ct) =>
        SetPropertyAsync(NetworkManager, NetworkManagerPath, NetworkManager, "WirelessEnabled", enabled, ct);

    public async Task SetPowerProfileAsync(string profile, CancellationToken ct)
    {
        if (profile is not ("power-saver" or "balanced" or "performance")) throw new ArgumentException("Unknown power profile.");
        var service = await FindPowerProfilesAsync(ct).ConfigureAwait(false);
        if (service is not { } target || !target.Profiles.Available.Contains(profile, StringComparer.Ordinal))
            throw new InvalidOperationException("This power profile is unavailable.");
        await SetPropertyAsync(target.Service.Name, target.Service.Path, target.Service.Name, "ActiveProfile", profile, ct).ConfigureAwait(false);
    }

    private static async Task<double?> ReadBatteryAsync(CancellationToken ct)
    {
        const string service = "org.freedesktop.UPower";
        if (await TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "IsPresent", ct).ConfigureAwait(false)
            is not { Type: VariantValueType.Bool } present || !present.GetBool()) return null;
        if (await TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "Percentage", ct).ConfigureAwait(false)
            is not { Type: VariantValueType.Double } percentage) return null;
        return Math.Clamp(percentage.GetDouble(), 0, 100);
    }

    private static async Task<LinuxPowerProfileState?> ReadPowerProfileAsync(CancellationToken ct) =>
        (await FindPowerProfilesAsync(ct).ConfigureAwait(false))?.Profiles;

    private static async Task<((string Name, string Path) Service, LinuxPowerProfileState Profiles)?> FindPowerProfilesAsync(CancellationToken ct)
    {
        foreach (var service in ProfileServices)
        {
            if (await TryReadPropertyAsync(service.Name, service.Path, service.Name, "ActiveProfile", ct).ConfigureAwait(false)
                is not { Type: VariantValueType.String } active) continue;
            if (await TryReadPropertyAsync(service.Name, service.Path, service.Name, "Profiles", ct).ConfigureAwait(false)
                is not { Type: VariantValueType.Array } available) continue;

            var profiles = new List<string>();
            for (var index = 0; index < available.Count; index++)
            {
                var row = available.GetItem(index);
                if (row.Type == VariantValueType.Dictionary && row.GetDictionary<string, VariantValue>().TryGetValue("Profile", out var name)
                    && name.Type == VariantValueType.String) profiles.Add(name.GetString());
            }
            return (service, new LinuxPowerProfileState(active.GetString(), profiles));
        }
        return null;
    }

    private static async Task<VariantValue?> TryReadPropertyAsync(string service, string path, string name, string property, CancellationToken ct)
    {
        try
        {
            var bus = DBusConnection.System;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(destination: service, path: path, @interface: PropertiesInterface, member: "Get", signature: "ss");
                writer.WriteString(name);
                writer.WriteString(property);
                request = writer.CreateMessage();
            }
            return await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadVariantValue())
                .WaitAsync(CallLimit, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DBusErrorReplyException or DBusConnectionException or DBusConnectFailedException or IOException or TimeoutException)
        {
            return null;
        }
    }

    private static Task SetPropertyAsync(string service, string path, string name, string property, VariantValue value, CancellationToken ct)
    {
        var bus = DBusConnection.System;
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: service, path: path, @interface: PropertiesInterface, member: "Set", signature: "ssv");
        writer.WriteString(name);
        writer.WriteString(property);
        writer.WriteVariant(value);
        return bus.CallMethodAsync(writer.CreateMessage()).WaitAsync(CallLimit, ct);
    }

    private async Task<bool> UpdateWpctlAsync(string[] arguments, CancellationToken ct) =>
        await RunWpctlAsync(arguments, ct).ConfigureAwait(false) is not null;

    private async Task<string?> RunWpctlAsync(string[] arguments, CancellationToken ct)
    {
        var executable = launcher.LocateExecutable("wpctl");
        var runOnHost = executable is null && File.Exists("/.flatpak-info");
        if (runOnHost) executable = launcher.LocateExecutable("flatpak-spawn");
        if (executable is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallLimit);
        var command = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (runOnHost)
        {
            command.ArgumentList.Add("--host");
            command.ArgumentList.Add("wpctl");
        }
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        using var process = Process.Start(command);
        if (process is null) return null;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? (await output.ConfigureAwait(false)).Trim() : null;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
