using System.Windows;
using System.Windows.Input;

namespace LauncherLess.Desktop.Presentation;

// Which kind of device the player used last. Console shows the hints of that device and hides the pointer unless it is the mouse.
public enum ConsoleInputMode { Gamepad, Keyboard, Mouse }

public enum ControllerFamily { Xbox, PlayStation }

public sealed class ConsoleInputModeTracker
{
    // WPF raises MouseMove also when content moves under a still cursor or when the cursor is shown or hidden: only a real move counts.
    public const double PointerThreshold = 4;
    public static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(250);
    private Point? _lastPointer;
    private DateTime _quietUntil;

    public ConsoleInputMode Mode { get; private set; } = ConsoleInputMode.Gamepad;
    public bool HasObserved { get; private set; }
    public event Action? Changed;

    public ConsoleInputModeTracker(ConsoleInputMode initial = ConsoleInputMode.Gamepad) => Mode = initial;

    public bool Set(ConsoleInputMode mode)
    {
        HasObserved = true;
        if (Mode == mode) return false;
        Mode = mode;
        Changed?.Invoke();
        return true;
    }

    public bool ObserveGamepad() => Set(ConsoleInputMode.Gamepad);

    public bool ObserveKey(Key key) => !IsModifierOnly(key) && Set(ConsoleInputMode.Keyboard);

    // A click or the wheel is a deliberate act: it never waits for the quiet window.
    public bool ObserveMouseButton() => Set(ConsoleInputMode.Mouse);

    // A screen change, a window activation or a mode change can slide content under the cursor: moves right after them are not the player's.
    public void Quiet(DateTime now) => _quietUntil = now + QuietWindow;

    // gamepadAnalogActive: a stick or trigger is in use, which Steam Input and similar tools turn into pointer moves.
    public bool ObservePointer(Point position, DateTime now, bool gamepadAnalogActive)
    {
        if (_lastPointer is not { } last) { _lastPointer = position; return false; }
        if (Math.Abs(position.X - last.X) <= PointerThreshold && Math.Abs(position.Y - last.Y) <= PointerThreshold) return false;
        _lastPointer = position;
        if (now < _quietUntil || gamepadAnalogActive) return false;
        return Set(ConsoleInputMode.Mouse);
    }

    public static bool IsModifierOnly(Key key) => key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
        or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System or Key.CapsLock or Key.NumLock or Key.Scroll or Key.None;
}
