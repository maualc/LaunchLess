using System.Globalization;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed partial class LinuxQuickControls : ISystemDeviceControls, IPowerActions, ISystemAudioMixer
{
    private const string DeviceInterface = BluezService + ".Device1";
    private readonly object _connectivityGate = new();
    private CancellationTokenSource? _connectivityWatchCts;
    private string? _lastConnectivityState;
    private bool? _lastOnlineState;

    /// <summary>Raised when NetworkManager connectivity state or online status changes.</summary>
    public event Action<string, bool>? ConnectivityChanged;

    public bool IsConnectivityWatchRunning
    {
        get { lock (_connectivityGate) return _connectivityWatchCts is not null; }
    }

    public void StartConnectivityWatch(TimeSpan? pollInterval = null)
    {
        var interval = pollInterval is { TotalMilliseconds: >= 1000 } custom ? custom : TimeSpan.FromSeconds(5);
        CancellationTokenSource cts;
        lock (_connectivityGate)
        {
            if (_connectivityWatchCts is not null) return;
            cts = new CancellationTokenSource();
            _connectivityWatchCts = cts;
        }
        _ = Task.Run(() => RunConnectivityMonitorAsync(interval, cts.Token));
    }

    public void StopConnectivityWatch()
    {
        CancellationTokenSource? cts;
        lock (_connectivityGate)
        {
            cts = _connectivityWatchCts;
            _connectivityWatchCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private async Task RunConnectivityMonitorAsync(TimeSpan pollInterval, CancellationToken ct)
    {
        try
        {
            await CheckAndPublishConnectivityAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(pollInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await CheckAndPublishConnectivityAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("LinuxQuickControls", "Connectivity watcher stopped unexpectedly.", error);
        }
    }

    private async Task CheckAndPublishConnectivityAsync(CancellationToken ct)
    {
        var state = await GetConnectivityStateAsync(ct).ConfigureAwait(false);
        var online = state is "Full" or "Portal" or "Unknown";
        var changed = false;
        lock (_connectivityGate)
        {
            if (!string.Equals(_lastConnectivityState, state, StringComparison.Ordinal) || _lastOnlineState != online)
            {
                _lastConnectivityState = state;
                _lastOnlineState = online;
                changed = true;
            }
        }
        if (changed)
        {
            try { ConnectivityChanged?.Invoke(state, online); }
            catch (Exception error)
            {
                LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("LinuxQuickControls", "ConnectivityChanged handler failed.", error);
            }
        }
    }

    public async Task<bool> IsOnlineAsync(CancellationToken ct = default)
    {
        var state = await GetConnectivityStateAsync(ct).ConfigureAwait(false);
        return state is "Full" or "Portal" or "Unknown";
    }

    public async Task<string> GetConnectivityStateAsync(CancellationToken ct = default)
    {
        var value = await TryReadPropertyAsync(NetworkManager, NetworkManagerPath, NetworkManager, "Connectivity", ct).ConfigureAwait(false);
        if (value is not { Type: VariantValueType.UInt32 } code) return "Unknown";
        return code.GetUInt32() switch
        {
            1 => "None",
            2 => "Portal",
            3 => "Limited",
            4 => "Full",
            _ => "Unknown"
        };
    }

    public async Task<SystemBatteryInfo> GetBatteryAsync(CancellationToken ct = default)
    {
        const string service = "org.freedesktop.UPower";
        var present = await TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "IsPresent", ct).ConfigureAwait(false);
        if (present is not { Type: VariantValueType.Bool } isPresent || !isPresent.GetBool())
            return new SystemBatteryInfo(false, null, false, null, false);

        var percentageTask = TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "Percentage", ct);
        var stateTask = TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "State", ct);
        var timeToEmptyTask = TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "TimeToEmpty", ct);
        var timeToFullTask = TryReadPropertyAsync(service, BatteryPath, BatteryInterface, "TimeToFull", ct);
        await Task.WhenAll(percentageTask, stateTask, timeToEmptyTask, timeToFullTask).ConfigureAwait(false);

        double? percentage = await percentageTask.ConfigureAwait(false) is { Type: VariantValueType.Double } pct
            ? Math.Clamp(pct.GetDouble(), 0, 100) : null;
        uint state = await stateTask.ConfigureAwait(false) is { Type: VariantValueType.UInt32 } st ? st.GetUInt32() : 0;
        var isCharging = state is 1 or 4 or 5;
        long seconds = isCharging
            ? (await timeToFullTask.ConfigureAwait(false) is { Type: VariantValueType.Int64 } tf ? tf.GetInt64() : 0)
            : (await timeToEmptyTask.ConfigureAwait(false) is { Type: VariantValueType.Int64 } te ? te.GetInt64() : 0);
        TimeSpan? remaining = seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
        return new SystemBatteryInfo(true, percentage, isCharging, remaining, IsPortableDevice: true);
    }

    public async Task<int?> ReadControllerBatteryFallbackAsync(CancellationToken ct = default)
    {
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, "org.freedesktop.UPower", "/org/freedesktop/UPower", "org.freedesktop.UPower", "EnumerateDevices");
            var paths = await bus.CallMethodAsync(request, static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var arr = reader.ReadArrayStart(DBusType.ObjectPath);
                var items = new List<string>();
                while (reader.HasNext(arr)) items.Add(reader.ReadObjectPathAsString());
                return items;
            }).WaitAsync(CallLimit, ct).ConfigureAwait(false);

            foreach (var devicePath in paths)
            {
                if (!devicePath.Contains("gaming", StringComparison.OrdinalIgnoreCase)
                    && !devicePath.Contains("controller", StringComparison.OrdinalIgnoreCase)
                    && !devicePath.Contains("joystick", StringComparison.OrdinalIgnoreCase)
                    && !devicePath.Contains("sony", StringComparison.OrdinalIgnoreCase)
                    && !devicePath.Contains("xbox", StringComparison.OrdinalIgnoreCase))
                    continue;
                var pct = await TryReadPropertyAsync("org.freedesktop.UPower", devicePath, BatteryInterface, "Percentage", ct).ConfigureAwait(false);
                if (pct is { Type: VariantValueType.Double } value)
                    return (int)Math.Clamp(Math.Round(value.GetDouble()), 0, 100);
            }
        }
        catch (Exception error) when (IsUnavailable(error)) { }
        return null;
    }

    public async Task<int?> GetBrightnessPercentAsync(CancellationToken ct = default)
    {
        if (ReadBrightness() is { } internalBacklight)
            return (int)Math.Clamp(Math.Round(internalBacklight.Fraction * 100), 1, 100);
        return await ReadExternalBrightnessPercentAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> SetBrightnessPercentAsync(int percent, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(percent, 1, 100);
        if (ReadBrightness() is { } internalBacklight)
        {
            await SetBrightnessAsync(internalBacklight, clamped / 100d, ct).ConfigureAwait(false);
            return true;
        }
        return await SetExternalBrightnessPercentAsync(clamped, ct).ConfigureAwait(false);
    }

    public async Task<int?> ReadExternalBrightnessPercentAsync(CancellationToken ct = default)
    {
        var output = await RunAudioCommandAsync("ddcutil", ["--brief", "getvcp", "10"], ct).ConfigureAwait(false);
        return ParseDdcutilBrightness(output);
    }

    public async Task<bool> SetExternalBrightnessPercentAsync(int percent, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(percent, 1, 100).ToString(CultureInfo.InvariantCulture);
        return await RunAudioCommandAsync("ddcutil", ["setvcp", "10", clamped], ct).ConfigureAwait(false) is not null;
    }

    internal static int? ParseDdcutilBrightness(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        // Brief format: "VCP 10 C 65 100"
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 5 && parts[0] == "VCP" && parts[1] == "10"
                && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var current)
                && int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var max) && max > 0)
                return (int)Math.Clamp(Math.Round(100d * current / max), 0, 100);
        }
        return null;
    }

    public async Task<IReadOnlyList<WifiNetworkInfo>> ListWifiNetworksAsync(CancellationToken ct = default)
    {
        var output = await RunAudioCommandAsync("nmcli", ["-t", "-f", "IN-USE,SSID,SIGNAL,SECURITY", "dev", "wifi", "list"], ct).ConfigureAwait(false);
        return ParseNmcliWifiNetworks(output);
    }

    internal static IReadOnlyList<WifiNetworkInfo> ParseNmcliWifiNetworks(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var seen = new Dictionary<string, WifiNetworkInfo>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = SplitNmcliTerseLine(rawLine);
            if (fields.Count < 4) continue;
            var ssid = fields[1].Trim();
            if (string.IsNullOrEmpty(ssid)) continue;
            var connected = fields[0].Trim() == "*";
            _ = int.TryParse(fields[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var signal);
            var security = fields[3].Trim();
            var secured = !string.IsNullOrEmpty(security) && !security.Equals("--", StringComparison.Ordinal);
            var candidate = new WifiNetworkInfo(ssid, Math.Clamp(signal, 0, 100), secured, connected);
            if (!seen.TryGetValue(ssid, out var existing) || candidate.IsConnected || (!existing.IsConnected && candidate.SignalStrength > existing.SignalStrength))
                seen[ssid] = candidate;
        }
        return seen.Values.OrderByDescending(n => n.IsConnected).ThenByDescending(n => n.SignalStrength).ThenBy(n => n.Ssid, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static List<string> SplitNmcliTerseLine(string line)
    {
        var parts = new List<string>(4);
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] is ':' or '\\')
            {
                current.Append(line[++i]);
                continue;
            }
            if (line[i] == ':')
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(line[i]);
        }
        parts.Add(current.ToString());
        return parts;
    }

    public async Task<bool> ConnectWifiAsync(string ssid, string? password = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Any(char.IsControl))
            throw new ArgumentException("Invalid Wi-Fi SSID.", nameof(ssid));
        var args = new List<string> { "dev", "wifi", "connect", ssid };
        if (!string.IsNullOrEmpty(password))
        {
            args.Add("password");
            args.Add(password);
        }
        return await RunAudioCommandAsync("nmcli", args.ToArray(), ct).ConfigureAwait(false) is not null;
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> ListBluetoothDevicesAsync(CancellationToken ct = default)
    {
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, BluezService, "/", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects");
            return await bus.CallMethodAsync(request, static (message, _) => ReadBluetoothDevices(message.GetBodyReader()))
                .WaitAsync(CallLimit, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IsUnavailable(error)) { return []; }
    }

    public async Task<bool> SetBluetoothDeviceConnectedAsync(string objectPath, bool connect, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(objectPath) || !objectPath.StartsWith("/org/bluez/", StringComparison.Ordinal))
            throw new ArgumentException("Invalid BlueZ device path.", nameof(objectPath));
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, BluezService, objectPath, DeviceInterface, connect ? "Connect" : "Disconnect");
            await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return false;
        }
    }

    public async Task<bool> PairBluetoothDeviceAsync(string objectPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(objectPath) || !objectPath.StartsWith("/org/bluez/", StringComparison.Ordinal))
            throw new ArgumentException("Invalid BlueZ device path.", nameof(objectPath));
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, BluezService, objectPath, DeviceInterface, "Pair");
            await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return false;
        }
    }

    private static IReadOnlyList<BluetoothDeviceInfo> ReadBluetoothDevices(Reader reader)
    {
        var devices = new List<BluetoothDeviceInfo>();
        var objects = reader.ReadDictionaryStart();
        while (reader.HasNext(objects))
        {
            var path = reader.ReadObjectPathAsString();
            var interfaces = reader.ReadDictionaryStart();
            while (reader.HasNext(interfaces))
            {
                var name = reader.ReadString();
                var properties = reader.ReadDictionaryOfStringToVariantValue();
                if (name != DeviceInterface) continue;
                var address = properties.TryGetValue("Address", out var addr) && addr.Type == VariantValueType.String ? addr.GetString() : "";
                if (string.IsNullOrEmpty(address)) continue;
                var label = properties.TryGetValue("Alias", out var alias) && alias.Type == VariantValueType.String ? alias.GetString()
                    : (properties.TryGetValue("Name", out var devName) && devName.Type == VariantValueType.String ? devName.GetString() : address);
                var paired = properties.TryGetValue("Paired", out var p) && p.Type == VariantValueType.Bool && p.GetBool();
                var connected = properties.TryGetValue("Connected", out var c) && c.Type == VariantValueType.Bool && c.GetBool();
                var icon = properties.TryGetValue("Icon", out var ic) && ic.Type == VariantValueType.String ? ic.GetString() : null;
                devices.Add(new BluetoothDeviceInfo(address, label, paired, connected, icon, path));
            }
        }
        return devices.OrderByDescending(d => d.IsConnected).ThenByDescending(d => d.IsPaired).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Explicit ISystemDeviceControls / IPowerActions / ISystemAudioMixer interface bridges
    async Task<(string? ActiveProfile, IReadOnlyList<string> AvailableProfiles)> ISystemDeviceControls.GetPowerProfilesAsync(CancellationToken ct)
    {
        var state = await ReadPowerProfileAsync(ct).ConfigureAwait(false);
        return (state?.Current, state?.Available ?? []);
    }

    async Task<bool> ISystemDeviceControls.SetPowerProfileAsync(string profile, CancellationToken ct)
    {
        try { await SetPowerProfileAsync(profile, ct).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    async Task<bool?> ISystemDeviceControls.GetWifiEnabledAsync(CancellationToken ct)
    {
        var value = await TryReadPropertyAsync(NetworkManager, NetworkManagerPath, NetworkManager, "WirelessEnabled", ct).ConfigureAwait(false);
        return value is { Type: VariantValueType.Bool } enabled ? enabled.GetBool() : null;
    }

    async Task<bool> ISystemDeviceControls.SetWifiEnabledAsync(bool enabled, CancellationToken ct)
    {
        try { await SetWifiEnabledAsync(enabled, ct).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    async Task<(bool CanSuspend, bool CanReboot, bool CanPowerOff)> IPowerActions.GetCapabilitiesAsync(CancellationToken ct)
    {
        var actions = await ReadPowerActionsAsync(ct).ConfigureAwait(false);
        return (actions.Contains(LinuxPowerAction.Suspend), actions.Contains(LinuxPowerAction.Reboot), actions.Contains(LinuxPowerAction.PowerOff));
    }

    async Task<bool> IPowerActions.SuspendAsync(CancellationToken ct) { try { await PerformPowerActionAsync(LinuxPowerAction.Suspend, ct).ConfigureAwait(false); return true; } catch { return false; } }
    async Task<bool> IPowerActions.RebootAsync(CancellationToken ct) { try { await PerformPowerActionAsync(LinuxPowerAction.Reboot, ct).ConfigureAwait(false); return true; } catch { return false; } }
    async Task<bool> IPowerActions.PowerOffAsync(CancellationToken ct) { try { await PerformPowerActionAsync(LinuxPowerAction.PowerOff, ct).ConfigureAwait(false); return true; } catch { return false; } }

    async Task<(int? VolumePercent, bool? IsMuted)> ISystemAudioMixer.GetMasterVolumeAsync(CancellationToken ct)
    {
        var state = await ReadVolumeAsync(ct).ConfigureAwait(false);
        return state is null ? (null, null) : ((int)Math.Round(state.Volume * 100), state.IsMuted);
    }

    Task<bool> ISystemAudioMixer.SetMasterVolumeAsync(int volumePercent, CancellationToken ct) =>
        SetVolumeAsync(Math.Clamp(volumePercent, 0, 100) / 100d, ct);

    Task<bool> ISystemAudioMixer.SetMasterMuteAsync(bool muted, CancellationToken ct) => SetMuteAsync(muted, ct);

    async Task<IReadOnlyList<SystemAudioOutputDevice>> ISystemAudioMixer.ListOutputsAsync(CancellationToken ct) =>
        (await ReadAudioOutputsAsync(ct).ConfigureAwait(false)).Select(o => new SystemAudioOutputDevice(o.Id, o.Name, o.IsDefault)).ToArray();

    async Task<bool> ISystemAudioMixer.SetDefaultOutputAsync(string deviceId, CancellationToken ct)
    {
        try { await SetDefaultAudioOutputAsync(new LinuxAudioOutput(deviceId, deviceId, false, null), ct).ConfigureAwait(false); return true; }
        catch { return false; }
    }
}
