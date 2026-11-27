using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LauncherLess.Desktop.Services;

public enum ControllerAction { Up, Down, Left, Right, Confirm, Back, Context, Search, Previous, Next, Menu, LeftTrigger, RightTrigger, LeftStickClick, RightStickClick, View, Guide }
public readonly record struct ControllerSample(HashSet<ControllerAction> Actions, short LeftX, short LeftY, short RightX, short RightY, short LeftTrigger, short RightTrigger)
{
    public static ControllerSample Empty => new([], 0, 0, 0, 0, 0, 0);
    public bool AnalogInUse => Math.Abs((int)LeftX) > 6_000 || Math.Abs((int)LeftY) > 6_000
        || Math.Abs((int)RightX) > 6_000 || Math.Abs((int)RightY) > 6_000
        || LeftTrigger > 16_000 || RightTrigger > 16_000;
    public bool HasInput => Actions.Count > 0 || AnalogInUse;
}
public interface IGamepadBackend : IDisposable
{
    string Name { get; }
    bool PlayStation { get; }
    bool HasGamepad => false;
    HashSet<ControllerAction> Read();
    ControllerSample ReadSample() => new(Read(), 0, 0, 0, 0, 0, 0);
}

// SDL 3.2.30 ABI. Gamepad subsystem and updates are owned by the WPF UI thread.
public sealed class SdlGamepadBackend : IGamepadBackend
{
    private static readonly object SharedGate = new();
    private static SdlGamepadBackend? _sharedInstance;
    private static int _sharedRefCount;

    private nint _pad;
    private readonly Dictionary<uint, nint> _devices = [];
    private bool _initialized;
    private ControllerAction? _stick;
    private long _nextDeviceScan;
    private long _lastSampleTick = long.MinValue;
    private ControllerSample _lastSample = ControllerSample.Empty;
    public string Name { get; private set; } = "Sin mando · teclado disponible";
    public bool PlayStation { get; private set; }
    public bool HasGamepad => _pad != 0;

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
            _initialized = SDL_InitSubSystem(0x00002000);
            if (!_initialized) Name = "No se pudo iniciar el mando · teclado disponible";
        }
        catch (DllNotFoundException) { Name = "SDL3 no está instalado · teclado disponible"; }
        catch (BadImageFormatException) { Name = "SDL3 incompatible · teclado disponible"; }
        catch (EntryPointNotFoundException) { Name = "SDL3 incompatible · teclado disponible"; }
    }
    public HashSet<ControllerAction> Read() => ReadSample().Actions;

    public ControllerSample ReadSample()
    {
        if (!_initialized) return ControllerSample.Empty;
        var now = Environment.TickCount64;
        // Multiple UI-thread consumers (Console + Overlay) can share this backend; avoid double-pumping within the same frame.
        if (_lastSampleTick != long.MinValue && now - _lastSampleTick < 4)
            return new([.. _lastSample.Actions], _lastSample.LeftX, _lastSample.LeftY,
                _lastSample.RightX, _lastSample.RightY, _lastSample.LeftTrigger, _lastSample.RightTrigger);

        var actions = new HashSet<ControllerAction>();
        SDL_PumpEvents();
        SDL_UpdateGamepads();
        foreach (var (id, device) in _devices.ToArray())
            if (!SDL_GamepadConnected(device)) { if (_pad == device) { _pad = 0; Name = "Mando desconectado · pulsa un botón para conectar"; } SDL_CloseGamepad(device); _devices.Remove(id); }
        // Every connected pad stays open: the one that is pressed becomes the active one, so the labels follow the pad in the player's hands.
        if (now >= _nextDeviceScan)
        {
            _nextDeviceScan = now + 750;
            OpenAvailableGamepads();
        }
        foreach (var device in _devices.Values.ToArray())
            if (device != _pad && FaceOrDirectionPressed(device)) { Select(device); break; }
        if (_pad == 0)
        {
            _lastSampleTick = now;
            _lastSample = ControllerSample.Empty;
            return ControllerSample.Empty;
        }
        var buttons = new[] { (11, ControllerAction.Up), (12, ControllerAction.Down), (13, ControllerAction.Left), (14, ControllerAction.Right), (0, ControllerAction.Confirm), (1, ControllerAction.Back), (2, ControllerAction.Context), (3, ControllerAction.Search), (5, ControllerAction.Guide), (7, ControllerAction.LeftStickClick), (8, ControllerAction.RightStickClick), (9, ControllerAction.Previous), (10, ControllerAction.Next), (6, ControllerAction.Menu), (4, ControllerAction.View) };
        foreach (var (button, action) in buttons) if (SDL_GetGamepadButton(_pad, button)) actions.Add(action);
        var x = SDL_GetGamepadAxis(_pad, 0); var y = SDL_GetGamepadAxis(_pad, 1);
        var rightX = SDL_GetGamepadAxis(_pad, 2); var rightY = SDL_GetGamepadAxis(_pad, 3);
        var leftTrigger = SDL_GetGamepadAxis(_pad, 4); var rightTrigger = SDL_GetGamepadAxis(_pad, 5);
        if (leftTrigger > 16_000) actions.Add(ControllerAction.LeftTrigger);
        if (rightTrigger > 16_000) actions.Add(ControllerAction.RightTrigger);
        var magnitude = Math.Max(Math.Abs((int)x), Math.Abs((int)y));
        if (magnitude > 16000) _stick = Math.Abs((int)x) >= Math.Abs((int)y) ? x > 0 ? ControllerAction.Right : ControllerAction.Left : y > 0 ? ControllerAction.Down : ControllerAction.Up;
        else if (magnitude < 10000) _stick = null;
        if (_stick is { } direction) actions.Add(direction);
        var sample = new ControllerSample(actions, x, y, rightX, rightY, leftTrigger, rightTrigger);
        _lastSampleTick = now;
        _lastSample = sample;
        return sample;
    }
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
    private static bool FaceOrDirectionPressed(nint device) =>
        SDL_GetGamepadButton(device, 5)
        || Enumerable.Range(0, 4).Any(button => SDL_GetGamepadButton(device, button))
        || Enumerable.Range(11, 4).Any(button => SDL_GetGamepadButton(device, button));
    private void Select(nint device)
    {
        _pad = device; _stick = null;
        Name = Marshal.PtrToStringUTF8(SDL_GetGamepadName(_pad)) ?? "Mando";
        var type = SDL_GetGamepadType(_pad); PlayStation = type is 4 or 5 or 6;
    }
    public void ReleaseDevice() { _pad = 0; _lastSampleTick = long.MinValue; _lastSample = ControllerSample.Empty; Name = "Pulsa un botón en el mando que quieras utilizar"; }
    public void Dispose() { foreach (var pad in _devices.Values) SDL_CloseGamepad(pad); _devices.Clear(); _pad = 0; _lastSampleTick = long.MinValue; _lastSample = ControllerSample.Empty; if (_initialized) SDL_QuitSubSystem(0x00002000); _initialized = false; }

    internal sealed class SharedSdlGamepadLease(SdlGamepadBackend inner) : IGamepadBackend
    {
        private bool _disposed;
        public string Name => _disposed ? "Sin mando · teclado disponible" : inner.Name;
        public bool PlayStation => !_disposed && inner.PlayStation;
        public bool HasGamepad => !_disposed && inner.HasGamepad;
        public HashSet<ControllerAction> Read() => _disposed ? [] : inner.Read();
        public ControllerSample ReadSample() => _disposed ? ControllerSample.Empty : inner.ReadSample();
        public void ReleaseDevice() { if (!_disposed) inner.ReleaseDevice(); }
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
}

public sealed class ControllerInputService : IDisposable
{
    private readonly IGamepadBackend _backend;
    private readonly DispatcherTimer _timer;
    private HashSet<ControllerAction> _held = [];
    private HashSet<ControllerAction> _down = [];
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
    public bool IsDown(ControllerAction action) => _down.Contains(action);
    // The press that wakes the idle screen must not also act: nothing fires again until every button has been let go.
    public void RequireRelease() => _armed = false;
    public event Action<ControllerAction>? Action;
    public event Action? BackgroundReturnRequested;
    public event Action<ControllerSample>? Sampled;
    public event Action? DeviceChanged;
    public string Name => _backend.Name;
    public bool PlayStation => _backend.PlayStation;
    public bool HasGamepad => _backend.HasGamepad;
    public void ReleaseDevice()
    {
        if (_backend is SdlGamepadBackend sdl) sdl.ReleaseDevice();
        else if (_backend is SdlGamepadBackend.SharedSdlGamepadLease lease) lease.ReleaseDevice();
        _armed = false; _held = []; _down = [];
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
    private void PollBackgroundReturnShortcut(HashSet<ControllerAction> actions, bool active, DateTime now)
    {
        var held = BackgroundReturnEnabled && !active && !SuppressBackgroundReturn()
            && actions.Contains(ControllerAction.LeftStickClick) && actions.Contains(ControllerAction.RightStickClick);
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
        if (!active) { _armed = false; _held = []; _down = []; return; }
        _down = down;
        if (!_armed) { if (down.Count == 0) _armed = true; return; }
        var intervals = NavigationRepeat switch
        {
            ControllerNavigationRepeat.None => (Initial: 0, Repeat: 0),
            ControllerNavigationRepeat.Slow => (Initial: 600, Repeat: 220),
            ControllerNavigationRepeat.Fast => (Initial: 280, Repeat: 80),
            _ => (Initial: 380, Repeat: 120)
        };
        foreach (var action in down)
        {
            var fresh = !_held.Contains(action);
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
        _held = down;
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
