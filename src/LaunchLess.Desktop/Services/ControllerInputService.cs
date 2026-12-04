using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Services;

public enum ControllerAction { Up, Down, Left, Right, Confirm, Back, Context, Search, Previous, Next, Menu, LeftTrigger, RightTrigger, LeftStickClick, RightStickClick, View, Guide }
public readonly record struct ControllerSample(HashSet<ControllerAction> Actions, short LeftX, short LeftY, short RightX, short RightY, short LeftTrigger, short RightTrigger)
{
    public static ControllerSample Empty => new([], 0, 0, 0, 0, 0, 0);
    public bool AnalogInUse => Math.Abs((int)LeftX) > 6_000 || Math.Abs((int)LeftY) > 6_000
        || Math.Abs((int)RightX) > 6_000 || Math.Abs((int)RightY) > 6_000
        || LeftTrigger > 16_000 || RightTrigger > 16_000;
    public bool HasInput => Actions.Count > 0 || AnalogInUse;
}
public enum GamepadPowerState
{
    Unknown = 0,
    OnBattery = 1,
    NoBattery = 2,
    Charging = 3,
    Charged = 4
}

public readonly record struct GamepadPowerInfo(GamepadPowerState State, int Percent)
{
    public static GamepadPowerInfo Unknown => new(GamepadPowerState.Unknown, -1);

    public bool HasBattery => State is GamepadPowerState.OnBattery or GamepadPowerState.Charging or GamepadPowerState.Charged;

    public bool HasPercentage => HasBattery && Percent is >= 0 and <= 100;

    public bool IsCharging => State == GamepadPowerState.Charging;

    public bool IsPluggedIn => State is GamepadPowerState.Charging or GamepadPowerState.Charged or GamepadPowerState.NoBattery;

    public bool IsLow => State == GamepadPowerState.OnBattery && Percent is >= 0 and <= 20;

    public string ShortLabel => State switch
    {
        GamepadPowerState.Charging when Percent is >= 0 and <= 100 => $"⚡ {Percent}%",
        GamepadPowerState.Charging => "⚡",
        GamepadPowerState.Charged => Percent is >= 0 and <= 100 ? $"⚡ {Percent}%" : "⚡ 100%",
        GamepadPowerState.OnBattery when Percent is >= 0 and <= 100 => $"{Percent}%",
        _ => ""
    };

    public string OverlayLabel => State switch
    {
        GamepadPowerState.NoBattery => "⚡",
        _ => ShortLabel
    };

    public string AccessibleLabel => State switch
    {
        GamepadPowerState.Charging when Percent is >= 0 and <= 100 => LocalizationService.FormatKey("ControllerBatteryChargingPercent", Percent),
        GamepadPowerState.Charging => LocalizationService.TranslateKey("ControllerBatteryCharging"),
        GamepadPowerState.Charged => LocalizationService.TranslateKey("ControllerBatteryCharged"),
        GamepadPowerState.OnBattery when Percent is >= 0 and <= 100 => LocalizationService.FormatKey("ControllerBatteryPercent", Percent),
        _ => ""
    };

    public static GamepadPowerInfo FromSdl(int sdlPowerState, int percent)
    {
        var state = sdlPowerState switch
        {
            1 => GamepadPowerState.OnBattery,
            2 => GamepadPowerState.NoBattery,
            3 => GamepadPowerState.Charging,
            4 => GamepadPowerState.Charged,
            _ => GamepadPowerState.Unknown
        };
        var clamped = percent is >= 0 and <= 100 ? percent : (state == GamepadPowerState.Charged ? 100 : -1);
        return new GamepadPowerInfo(state, clamped);
    }
}

public interface IGamepadBackend : IDisposable
{
    string Name { get; }
    bool PlayStation { get; }
    bool HasGamepad => false;
    GamepadPowerInfo PowerInfo => GamepadPowerInfo.Unknown;
    HashSet<ControllerAction> Read();
    ControllerSample ReadSample() => new(Read(), 0, 0, 0, 0, 0, 0);
}

// SDL 3.2.30 ABI. Gamepad subsystem and updates are owned by the WPF UI thread.
public sealed class SdlGamepadBackend : IGamepadBackend
{
    private static readonly (int Button, ControllerAction Action)[] SdlButtonMap =
    [
        (11, ControllerAction.Up), (12, ControllerAction.Down), (13, ControllerAction.Left), (14, ControllerAction.Right),
        (0, ControllerAction.Confirm), (1, ControllerAction.Back), (2, ControllerAction.Context), (3, ControllerAction.Search),
        (5, ControllerAction.Guide), (7, ControllerAction.LeftStickClick), (8, ControllerAction.RightStickClick),
        (9, ControllerAction.Previous), (10, ControllerAction.Next), (6, ControllerAction.Menu), (4, ControllerAction.View)
    ];
    private static readonly ControllerAction[] AllActions = Enum.GetValues<ControllerAction>();
    private static readonly HashSet<ControllerAction> EmptyActions = [];
    private static readonly object SharedGate = new();
    private static SdlGamepadBackend? _sharedInstance;
    private static int _sharedRefCount;

    private nint _pad;
    private readonly Dictionary<uint, nint> _devices = [];
    private readonly List<uint> _disconnectedIds = [];
    private readonly List<nint> _deviceScratch = [];
    private bool _initialized;
    private ControllerAction? _stick;
    private long _nextDeviceScan;
    private long _lastSampleTick = long.MinValue;
    private ControllerSample _lastSample = ControllerSample.Empty;
    private ulong _cachedActionsMask;
    private HashSet<ControllerAction> _cachedActionsSet = EmptyActions;
    private GamepadPowerInfo _powerInfo = GamepadPowerInfo.Unknown;
    private long _nextPowerPollTick;
    public string Name { get; private set; } = "Sin mando · teclado disponible";
    public bool PlayStation { get; private set; }
    public bool HasGamepad => _pad != 0;
    public GamepadPowerInfo PowerInfo => _pad == 0 ? GamepadPowerInfo.Unknown : _powerInfo;

    internal static int SharedRefCountForTesting
    {
        get { lock (SharedGate) return _sharedRefCount; }
    }

    internal static IGamepadBackend AcquireShared()
    {
        lock (SharedGate)
        {
            _sharedInstance ??= new SdlGamepadBackend();
            _sharedRefCount++;
            return new SharedSdlGamepadLease(_sharedInstance);
        }
    }

    private static void ReleaseShared(SdlGamepadBackend instance)
    {
        SdlGamepadBackend? toDispose = null;
        lock (SharedGate)
        {
            if (!ReferenceEquals(_sharedInstance, instance)) return;
            if (--_sharedRefCount <= 0)
            {
                _sharedRefCount = 0;
                toDispose = _sharedInstance;
                _sharedInstance = null;
            }
        }
        toDispose?.Dispose();
    }

    public SdlGamepadBackend()
    {
        try
        {
            // SDL 3.2.30's Windows joystick helper thread can busy-loop at 100% CPU after device-change
            // notifications when events are not pumped continuously. The WPF UI thread owns this backend
            // and already runs a Windows message loop, so keep device notifications on the UI thread.
            _ = SDL_SetHint("SDL_JOYSTICK_THREAD", "0");
            _ = SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            _ = SDL_SetHint("SDL_JOYSTICK_ENHANCED_REPORTS", "1");
            _initialized = SDL_InitSubSystem(0x00002000);
            if (!_initialized) Name = "No se pudo iniciar el mando · teclado disponible";
        }
        catch (DllNotFoundException) { Name = "SDL3 no está instalado · teclado disponible"; }
        catch (BadImageFormatException) { Name = "SDL3 incompatible · teclado disponible"; }
        catch (EntryPointNotFoundException) { Name = "SDL3 incompatible · teclado disponible"; }
    }
    public HashSet<ControllerAction> Read() => ReadSample().Actions;

    internal void RequestImmediateDeviceScan() => _nextDeviceScan = 0;

    public ControllerSample ReadSample()
    {
        if (!_initialized) return ControllerSample.Empty;
        var now = Environment.TickCount64;
        // Multiple UI-thread consumers (Console + Overlay) can share this backend; avoid double-pumping within the same frame.
        if (_lastSampleTick != long.MinValue && now - _lastSampleTick < 4)
            return _lastSample;

        SDL_PumpEvents();
        SDL_UpdateGamepads();
        _disconnectedIds.Clear();
        foreach (var pair in _devices)
        {
            if (!SDL_GamepadConnected(pair.Value))
                _disconnectedIds.Add(pair.Key);
        }
        for (var i = 0; i < _disconnectedIds.Count; i++)
        {
            var id = _disconnectedIds[i];
            if (_devices.Remove(id, out var device))
            {
                if (_pad == device) { _pad = 0; _powerInfo = GamepadPowerInfo.Unknown; _nextPowerPollTick = 0; Name = "Mando desconectado · pulsa un botón para conectar"; }
                SDL_CloseGamepad(device);
            }
        }
        // Every connected pad stays open: the one that is pressed becomes the active one, so the labels follow the pad in the player's hands.
        if (now >= _nextDeviceScan)
        {
            _nextDeviceScan = now + 750;
            OpenAvailableGamepads();
        }
        _deviceScratch.Clear();
        foreach (var device in _devices.Values) _deviceScratch.Add(device);
        for (var i = 0; i < _deviceScratch.Count; i++)
        {
            var device = _deviceScratch[i];
            if (device != _pad && FaceOrDirectionPressed(device)) { Select(device); break; }
        }
        if (now >= _nextPowerPollTick)
            PollPowerInfo(now);
        if (_pad == 0)
        {
            _lastSampleTick = now;
            _lastSample = ControllerSample.Empty;
            return ControllerSample.Empty;
        }

        ulong mask = 0;
        for (var i = 0; i < SdlButtonMap.Length; i++)
        {
            var (button, action) = SdlButtonMap[i];
            if (SDL_GetGamepadButton(_pad, button))
                mask |= 1UL << (int)action;
        }
        var x = SDL_GetGamepadAxis(_pad, 0); var y = SDL_GetGamepadAxis(_pad, 1);
        var rightX = SDL_GetGamepadAxis(_pad, 2); var rightY = SDL_GetGamepadAxis(_pad, 3);
        var leftTrigger = SDL_GetGamepadAxis(_pad, 4); var rightTrigger = SDL_GetGamepadAxis(_pad, 5);
        if (leftTrigger > 16_000) mask |= 1UL << (int)ControllerAction.LeftTrigger;
        if (rightTrigger > 16_000) mask |= 1UL << (int)ControllerAction.RightTrigger;
        var magnitude = Math.Max(Math.Abs((int)x), Math.Abs((int)y));
        if (magnitude > 16000) _stick = Math.Abs((int)x) >= Math.Abs((int)y) ? x > 0 ? ControllerAction.Right : ControllerAction.Left : y > 0 ? ControllerAction.Down : ControllerAction.Up;
        else if (magnitude < 10000) _stick = null;
        if (_stick is { } direction) mask |= 1UL << (int)direction;

        HashSet<ControllerAction> actions;
        if (mask == 0)
        {
            actions = EmptyActions;
        }
        else if (mask == _cachedActionsMask)
        {
            actions = _cachedActionsSet;
        }
        else
        {
            actions = new HashSet<ControllerAction>();
            for (var i = 0; i < AllActions.Length; i++)
            {
                var action = AllActions[i];
                if ((mask & (1UL << (int)action)) != 0)
                    actions.Add(action);
            }
            _cachedActionsMask = mask;
            _cachedActionsSet = actions;
        }

        var sample = new ControllerSample(actions, x, y, rightX, rightY, leftTrigger, rightTrigger);
        _lastSampleTick = now;
        _lastSample = sample;
        return sample;
    }

    private void PollPowerInfo(long now)
    {
        _nextPowerPollTick = now + 5_000;
        var resolved = GamepadPowerInfo.Unknown;
        try
        {
            if (_pad != 0)
            {
                var rawState = SDL_GetGamepadPowerInfo(_pad, out var percent);
                resolved = GamepadPowerInfo.FromSdl(rawState, percent);
            }
            if (!resolved.HasBattery)
            {
                foreach (var device in _devices.Values)
                {
                    if (device == 0 || device == _pad) continue;
                    var rawState = SDL_GetGamepadPowerInfo(device, out var percent);
                    var candidate = GamepadPowerInfo.FromSdl(rawState, percent);
                    if (candidate.HasBattery)
                    {
                        resolved = candidate;
                        break;
                    }
                    if (resolved.State == GamepadPowerState.Unknown && candidate.State != GamepadPowerState.Unknown)
                        resolved = candidate;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            resolved = GamepadPowerInfo.Unknown;
        }

        if (!resolved.HasBattery && TryReadXInputBattery() is { HasBattery: true } xinputPower)
            resolved = xinputPower;

        _powerInfo = resolved;
    }

    private static GamepadPowerInfo TryReadXInputBattery()
    {
        try
        {
            for (uint userIndex = 0; userIndex < 4; userIndex++)
            {
                if (XInputGetBatteryInformation(userIndex, 0, out var info) != 0) continue;
                // 0 = Disconnected, 1 = Wired, 2 = Alkaline, 3 = NiMH, 0xFF = Unknown
                if (info.BatteryType is 2 or 3)
                {
                    var percent = info.BatteryLevel switch
                    {
                        0 => 5,   // BATTERY_LEVEL_EMPTY
                        1 => 25,  // BATTERY_LEVEL_LOW
                        2 => 60,  // BATTERY_LEVEL_MEDIUM
                        3 => 100, // BATTERY_LEVEL_FULL
                        _ => -1
                    };
                    if (percent >= 0)
                        return new GamepadPowerInfo(GamepadPowerState.OnBattery, percent);
                }
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return GamepadPowerInfo.Unknown;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputBatteryInformation
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("xinput1_4.dll", ExactSpelling = true)]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XInputBatteryInformation pBatteryInformation);
    private void OpenAvailableGamepads()
    {
        var list = SDL_GetGamepads(out var count);
        try
        {
            for (var i = 0; i < count && list != 0; i++)
            {
                var id = (uint)Marshal.ReadInt32(list, i * sizeof(uint));
                if (!_devices.ContainsKey(id)) { var device = SDL_OpenGamepad(id); if (device != 0) _devices[id] = device; }
            }
        }
        finally { if (list != 0) SDL_free(list); }
    }
    private static bool FaceOrDirectionPressed(nint device)
    {
        if (SDL_GetGamepadButton(device, 5)) return true;
        for (var button = 0; button < 4; button++)
            if (SDL_GetGamepadButton(device, button)) return true;
        for (var button = 11; button < 15; button++)
            if (SDL_GetGamepadButton(device, button)) return true;
        return false;
    }
    private void Select(nint device)
    {
        _pad = device; _stick = null;
        Name = Marshal.PtrToStringUTF8(SDL_GetGamepadName(_pad)) ?? "Mando";
        var type = SDL_GetGamepadType(_pad); PlayStation = type is 4 or 5 or 6;
        PollPowerInfo(Environment.TickCount64);
    }
    public void ReleaseDevice() { _pad = 0; _powerInfo = GamepadPowerInfo.Unknown; _nextPowerPollTick = 0; _lastSampleTick = long.MinValue; _lastSample = ControllerSample.Empty; Name = "Pulsa un botón en el mando que quieras utilizar"; }
    public void Dispose() { foreach (var pad in _devices.Values) SDL_CloseGamepad(pad); _devices.Clear(); _pad = 0; _powerInfo = GamepadPowerInfo.Unknown; _lastSampleTick = long.MinValue; _lastSample = ControllerSample.Empty; if (_initialized) SDL_QuitSubSystem(0x00002000); _initialized = false; }

    internal sealed class SharedSdlGamepadLease(SdlGamepadBackend inner) : IGamepadBackend
    {
        private bool _disposed;
        public string Name => _disposed ? "Sin mando · teclado disponible" : inner.Name;
        public bool PlayStation => !_disposed && inner.PlayStation;
        public bool HasGamepad => !_disposed && inner.HasGamepad;
        public GamepadPowerInfo PowerInfo => _disposed ? GamepadPowerInfo.Unknown : inner.PowerInfo;
        public HashSet<ControllerAction> Read() => _disposed ? [] : inner.Read();
        public ControllerSample ReadSample() => _disposed ? ControllerSample.Empty : inner.ReadSample();
        public void ReleaseDevice() { if (!_disposed) inner.ReleaseDevice(); }
        public void RequestImmediateDeviceScan() { if (!_disposed) inner.RequestImmediateDeviceScan(); }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseShared(inner);
        }
    }

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SDL_InitSubSystem(uint flags);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_UpdateGamepads();
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_PumpEvents();
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_GetGamepads(out int count);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_OpenGamepad(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_CloseGamepad(nint pad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_free(nint data);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SDL_GamepadConnected(nint pad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_GetGamepadName(nint pad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GetGamepadType(nint pad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SDL_GetGamepadButton(nint pad, int button);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern short SDL_GetGamepadAxis(nint pad, int axis);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GetGamepadPowerInfo(nint pad, out int percent);
}

public sealed class ControllerInputService : IDisposable
{
    private readonly IGamepadBackend _backend;
    private readonly DispatcherTimer _timer;
    private ulong _heldMask;
    private ulong _downMask;
    private bool _armed;
    private DateTime _repeat;
    private DateTime? _backgroundShortcutStarted;
    private bool _backgroundShortcutRaised;
    private string _lastDeviceName;
    public ControllerNavigationRepeat NavigationRepeat { get; set; } = ControllerNavigationRepeat.Normal;
    public Func<bool> FastHorizontalNavigation { get; set; } = () => false;
    public bool BackgroundReturnEnabled { get; set; } = true;
    public Func<bool> SuppressBackgroundReturn { get; set; } = () => false;
    public Func<bool> OwnsFocus { get; set; } = () => false;
    public bool IsDown(ControllerAction action) => (_downMask & (1UL << (int)action)) != 0;
    // The press that wakes the idle screen must not also act: nothing fires again until every button has been let go.
    public void RequireRelease() => _armed = false;
    public void RequestImmediateDeviceScan()
    {
        if (_backend is SdlGamepadBackend sdl) sdl.RequestImmediateDeviceScan();
        else if (_backend is SdlGamepadBackend.SharedSdlGamepadLease lease) lease.RequestImmediateDeviceScan();
        if (_timer.Interval != TimeSpan.FromMilliseconds(16)) _timer.Interval = TimeSpan.FromMilliseconds(16);
    }
    public event Action<ControllerAction>? Action;
    public event Action? BackgroundReturnRequested;
    public event Action<ControllerSample>? Sampled;
    public event Action? DeviceChanged;
    public string Name => _backend.Name;
    public bool PlayStation => _backend.PlayStation;
    public bool HasGamepad => _backend.HasGamepad;
    public GamepadPowerInfo PowerInfo => _backend.PowerInfo;
    public void ReleaseDevice()
    {
        if (_backend is SdlGamepadBackend sdl) sdl.ReleaseDevice();
        else if (_backend is SdlGamepadBackend.SharedSdlGamepadLease lease) lease.ReleaseDevice();
        _armed = false; _heldMask = 0; _downMask = 0;
        NotifyDeviceChanged();
    }
    public ControllerInputService(IGamepadBackend backend)
    {
        _backend = backend;
        _lastDeviceName = backend.Name;
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += Tick; _timer.Start();
    }
    private void Tick(object? sender, EventArgs e)
    {
        var active = OwnsFocus();
        // Poll at full controller rate only while this window owns input. A light
        // background poll still detects connection changes without waking SDL 60 times a second.
        var interval = active ? TimeSpan.FromMilliseconds(16) : TimeSpan.FromMilliseconds(100);
        if (_timer.Interval != interval) _timer.Interval = interval;
        var sample = _backend.ReadSample();
        NotifyDeviceChanged();
        PollBackgroundReturnShortcut(sample.Actions, active, DateTime.UtcNow);
        var wasArmed = _armed;
        Process(active ? sample.Actions : [], active, DateTime.UtcNow);
        if (active && !wasArmed && sample.AnalogInUse) _armed = false;
        // Keep pointer and mouse emulation behind the same release-to-arm guard as button actions.
        Sampled?.Invoke(active && _armed ? sample : ControllerSample.Empty);
    }
    private static ulong ToMask(HashSet<ControllerAction> actions)
    {
        ulong mask = 0;
        foreach (var action in actions)
            mask |= 1UL << (int)action;
        return mask;
    }

    private void PollBackgroundReturnShortcut(HashSet<ControllerAction> actions, bool active, DateTime now)
    {
        const ulong shortcutMask = (1UL << (int)ControllerAction.LeftStickClick) | (1UL << (int)ControllerAction.RightStickClick);
        var held = BackgroundReturnEnabled && !active && !SuppressBackgroundReturn()
            && (ToMask(actions) & shortcutMask) == shortcutMask;
        if (!held)
        {
            _backgroundShortcutStarted = null;
            _backgroundShortcutRaised = false;
            return;
        }
        _backgroundShortcutStarted ??= now;
        if (_backgroundShortcutRaised || now - _backgroundShortcutStarted < TimeSpan.FromMilliseconds(900)) return;
        _backgroundShortcutRaised = true;
        BackgroundReturnRequested?.Invoke();
    }
    public void Process(HashSet<ControllerAction> down, bool active, DateTime now)
    {
        if (!active) { _armed = false; _heldMask = 0; _downMask = 0; return; }
        var downMask = ToMask(down);
        _downMask = downMask;
        if (!_armed) { if (downMask == 0) _armed = true; return; }
        if (downMask == 0) { _heldMask = 0; return; }
        var intervals = NavigationRepeat switch
        {
            ControllerNavigationRepeat.None => (Initial: 0, Repeat: 0),
            ControllerNavigationRepeat.Slow => (Initial: 600, Repeat: 220),
            ControllerNavigationRepeat.Fast => (Initial: 280, Repeat: 80),
            _ => (Initial: 380, Repeat: 120)
        };
        foreach (var action in down)
        {
            var fresh = (_heldMask & (1UL << (int)action)) == 0;
            var direction = action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right;
            if (fresh || direction && intervals.Repeat > 0 && now >= _repeat)
            {
                var rail = action is ControllerAction.Left or ControllerAction.Right
                    && NavigationRepeat is ControllerNavigationRepeat.Normal or ControllerNavigationRepeat.Fast
                    && FastHorizontalNavigation();
                var delay = fresh ? intervals.Initial : intervals.Repeat;
                if (rail) delay = fresh ? 280 : NavigationRepeat == ControllerNavigationRepeat.Fast ? 45 : 60;
                if (direction) _repeat = now.AddMilliseconds(delay);
                Action?.Invoke(action);
            }
        }
        _heldMask = downMask;
    }
    private void NotifyDeviceChanged()
    {
        var current = _backend.Name;
        if (string.Equals(current, _lastDeviceName, StringComparison.Ordinal)) return;
        _lastDeviceName = current;
        DeviceChanged?.Invoke();
    }
    public void Dispose() { _timer.Stop(); _timer.Tick -= Tick; _backend.Dispose(); }
}
