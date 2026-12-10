using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

public enum LinuxPowerAction { Suspend, Reboot, PowerOff }
public sealed record LinuxBrightnessState(string Device, uint Current, uint Maximum)
{
    public double Fraction => (double)Current / Maximum;
}

public sealed record LinuxBluetoothAdapter(string Path, string Name, bool Powered)
{
    public override string ToString() => Name;
}

[SupportedOSPlatform("linux")]
public sealed partial class LinuxQuickControls
{
    private const string LoginService = "org.freedesktop.login1";
    private const string LoginPath = "/org/freedesktop/login1";
    private const string LoginManager = LoginService + ".Manager";
    private const string BluezService = "org.bluez";
    private const string AdapterInterface = BluezService + ".Adapter1";

    public async Task PerformPowerActionAsync(LinuxPowerAction action, CancellationToken ct)
    {
        var method = PowerMethod(action);
        if (!await CanPerformPowerActionAsync(action, ct).ConfigureAwait(false))
            throw new InvalidOperationException("This power action is unavailable.");
        var bus = DBusConnection.System;
        MessageBuffer request;
        using (var writer = bus.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(destination: LoginService, path: LoginPath, @interface: LoginManager,
                member: method, signature: "b");
            writer.WriteBool(true);
            request = writer.CreateMessage();
        }
        // logind can present an interactive authorization prompt.
        await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
    }

    public async Task SetBrightnessAsync(LinuxBrightnessState brightness, double fraction, CancellationToken ct)
    {
        if (!double.IsFinite(fraction) || fraction is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(fraction));
        if (ReadBrightness() is not { } current || current.Device != brightness.Device)
            throw new InvalidOperationException("The backlight device is unavailable.");
        var level = (uint)Math.Clamp(Math.Round(fraction * current.Maximum), 1, current.Maximum);
        var bus = DBusConnection.System;
        MessageBuffer request;
        using (var writer = bus.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(destination: LoginService, path: LoginPath + "/session/auto",
                @interface: LoginService + ".Session", member: "SetBrightness", signature: "ssu");
            writer.WriteString("backlight");
            writer.WriteString(current.Device);
            writer.WriteUInt32(level);
            request = writer.CreateMessage();
        }
        await bus.CallMethodAsync(request).WaitAsync(CallLimit, ct).ConfigureAwait(false);
    }

    public Task SetBluetoothPoweredAsync(LinuxBluetoothAdapter adapter, bool powered, CancellationToken ct) =>
        SetPropertyAsync(BluezService, adapter.Path, AdapterInterface, "Powered", powered, ct);

    internal static LinuxBrightnessState? ReadBrightness(string backlightRoot = "/sys/class/backlight")
    {
        try
        {
            if (!Directory.Exists(backlightRoot)) return null;
            foreach (var device in Directory.EnumerateDirectories(backlightRoot).Order(StringComparer.Ordinal))
            {
                try
                {
                    if (uint.TryParse(File.ReadAllText(Path.Combine(device, "max_brightness")).Trim(), out var maximum)
                        && maximum > 0 && uint.TryParse(File.ReadAllText(Path.Combine(device, "brightness")).Trim(), out var current))
                        return new LinuxBrightnessState(Path.GetFileName(device), Math.Min(current, maximum), maximum);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static async Task<IReadOnlySet<LinuxPowerAction>> ReadPowerActionsAsync(CancellationToken ct)
    {
        var actions = Enum.GetValues<LinuxPowerAction>();
        var allowed = await Task.WhenAll(actions.Select(action => CanPerformPowerActionAsync(action, ct))).ConfigureAwait(false);
        return actions.Where((_, index) => allowed[index]).ToHashSet();
    }

    private static async Task<bool> CanPerformPowerActionAsync(LinuxPowerAction action, CancellationToken ct)
    {
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, LoginService, LoginPath, LoginManager, "Can" + PowerMethod(action));
            var result = await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadString())
                .WaitAsync(CallLimit, ct).ConfigureAwait(false);
            return result is "yes" or "challenge";
        }
        catch (Exception error) when (IsUnavailable(error)) { return false; }
    }

    private static string PowerMethod(LinuxPowerAction action) => action switch
    {
        LinuxPowerAction.Suspend => "Suspend",
        LinuxPowerAction.Reboot => "Reboot",
        LinuxPowerAction.PowerOff => "PowerOff",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static async Task<IReadOnlyList<LinuxBluetoothAdapter>> ReadBluetoothAsync(CancellationToken ct)
    {
        try
        {
            var bus = DBusConnection.System;
            var request = PrepareDeviceQuery(bus, BluezService, "/", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects");
            return await bus.CallMethodAsync(request, static (message, _) => ReadBluetoothAdapters(message.GetBodyReader()))
                .WaitAsync(CallLimit, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IsUnavailable(error)) { return []; }
    }

    private static MessageBuffer PrepareDeviceQuery(DBusConnection bus, string service, string path, string name, string method)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: service, path: path, @interface: name, member: method);
        return writer.CreateMessage();
    }

    private static IReadOnlyList<LinuxBluetoothAdapter> ReadBluetoothAdapters(Reader reader)
    {
        var adapters = new List<LinuxBluetoothAdapter>();
        var objects = reader.ReadDictionaryStart();
        while (reader.HasNext(objects))
        {
            var path = reader.ReadObjectPathAsString();
            var interfaces = reader.ReadDictionaryStart();
            while (reader.HasNext(interfaces))
            {
                var name = reader.ReadString();
                var properties = reader.ReadDictionaryOfStringToVariantValue();
                if (name != AdapterInterface || !properties.TryGetValue("Powered", out var powered)
                    || powered.Type != VariantValueType.Bool) continue;
                var label = properties.TryGetValue("Alias", out var alias) && alias.Type == VariantValueType.String ? alias.GetString() : path;
                adapters.Add(new LinuxBluetoothAdapter(path, label, powered.GetBool()));
            }
        }
        return adapters;
    }

    private static bool IsUnavailable(Exception error) => error is DBusErrorReplyException or DBusConnectionException
        or DBusConnectFailedException or IOException or TimeoutException;
}
