using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Platform.Linux;

public enum GamepadNavigationAction { Up, Down, Left, Right, Play, Back, Search, QuickMenu, ToggleConsole, Overlay }

[SupportedOSPlatform("linux")]
public sealed class SdlGamepadNavigation : IDisposable
{
    private const uint GamepadSubsystem = 0x00002000;
    private const string Library = "libSDL3.so.0";
    private nint _pad;
    private bool _initialized = true;
    private long _nextDiscovery;
    private long _nextRepeat;
    private Buttons _previous;

    [Flags]
    private enum Buttons
    {
        None = 0, Up = 1, Down = 2, Play = 4, Back = 8, ToggleConsole = 16, Left = 32, Right = 64, Search = 128, QuickMenu = 256, Overlay = 512,
        Direction = Up | Down | Left | Right
    }
    private enum SdlButton { South = 0, East = 1, West = 2, North = 3, Guide = 5, Start = 6, DPadUp = 11, DPadDown = 12, DPadLeft = 13, DPadRight = 14 }
    private const int LeftStickHorizontal = 0;
    private const int LeftStickVertical = 1;

    private SdlGamepadNavigation() { }

    public static SdlGamepadNavigation? TryOpen()
    {
        try
        {
            SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            return SDL_InitSubSystem(GamepadSubsystem) ? new() : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public GamepadNavigationAction? Poll(bool baselineOnly = false)
    {
        if (!_initialized) return null;
        SDL_PumpEvents();
        SDL_UpdateGamepads();
        var now = Environment.TickCount64;
        if (_pad != 0 && !SDL_GamepadConnected(_pad))
        {
            SDL_CloseGamepad(_pad);
            _pad = 0;
            _previous = Buttons.None;
        }

        if (_pad == 0 && now >= _nextDiscovery)
        {
            _nextDiscovery = now + 800;
            _pad = FindGamepad();
            baselineOnly = true;
        }
        if (_pad == 0) return null;

        var current = Buttons.None;
        var vertical = SDL_GetGamepadAxis(_pad, LeftStickVertical);
        var horizontal = SDL_GetGamepadAxis(_pad, LeftStickHorizontal);
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadUp) || vertical <= -16_384) current |= Buttons.Up;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadDown) || vertical >= 16_384) current |= Buttons.Down;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadLeft) || horizontal <= -16_384) current |= Buttons.Left;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadRight) || horizontal >= 16_384) current |= Buttons.Right;
        if (SDL_GetGamepadButton(_pad, SdlButton.South)) current |= Buttons.Play;
        if (SDL_GetGamepadButton(_pad, SdlButton.East)) current |= Buttons.Back;
        if (SDL_GetGamepadButton(_pad, SdlButton.West)) current |= Buttons.Search;
        if (SDL_GetGamepadButton(_pad, SdlButton.North)) current |= Buttons.QuickMenu;
        if (SDL_GetGamepadButton(_pad, SdlButton.Start))
            current |= SDL_GetGamepadButton(_pad, SdlButton.Guide) ? Buttons.Overlay : Buttons.ToggleConsole;
        var pressed = current & ~_previous;
        _previous = current;
        if (baselineOnly || (pressed & Buttons.Direction) != 0) _nextRepeat = now + 320;
        if (baselineOnly) return null;

        if ((pressed & Buttons.Overlay) != 0) return GamepadNavigationAction.Overlay;
        if ((pressed & Buttons.ToggleConsole) != 0) return GamepadNavigationAction.ToggleConsole;
        if ((pressed & Buttons.Back) != 0) return GamepadNavigationAction.Back;
        if ((pressed & Buttons.Play) != 0) return GamepadNavigationAction.Play;
        if ((pressed & Buttons.Search) != 0) return GamepadNavigationAction.Search;
        if ((pressed & Buttons.QuickMenu) != 0) return GamepadNavigationAction.QuickMenu;
        var direction = pressed & Buttons.Direction;
        if (direction == Buttons.None && now >= _nextRepeat)
        {
            direction = current & Buttons.Direction;
            _nextRepeat = now + 110;
        }
        if ((direction & (Buttons.Up | Buttons.Down)) is Buttons.Up or Buttons.Down)
            return (direction & Buttons.Up) != 0 ? GamepadNavigationAction.Up : GamepadNavigationAction.Down;
        if ((direction & (Buttons.Left | Buttons.Right)) is Buttons.Left or Buttons.Right)
            return (direction & Buttons.Left) != 0 ? GamepadNavigationAction.Left : GamepadNavigationAction.Right;
        return null;
    }

    private static nint FindGamepad()
    {
        var list = SDL_GetGamepads(out var count);
        if (list == 0) return 0;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var id = unchecked((uint)Marshal.ReadInt32(list, index * sizeof(uint)));
                var pad = SDL_OpenGamepad(id);
                if (pad != 0) return pad;
            }
            return 0;
        }
        finally { SDL_free(list); }
    }

    public int? BatteryPercentage()
    {
        if (!_initialized || _pad == 0) return null;
        var state = SDL_GetGamepadPowerInfo(_pad, out var percent);
        return state > 0 && percent is >= 0 and <= 100 ? percent : null;
    }

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        if (_pad != 0) SDL_CloseGamepad(_pad);
        SDL_QuitSubSystem(GamepadSubsystem);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_InitSubSystem(uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_PumpEvents();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_UpdateGamepads();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint SDL_GetGamepads(out int count);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint SDL_OpenGamepad(uint id);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_CloseGamepad(nint gamepad);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_free(nint memory);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_GamepadConnected(nint gamepad);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_GetGamepadButton(nint gamepad, SdlButton button);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern short SDL_GetGamepadAxis(nint gamepad, int axis);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetGamepadPowerInfo(nint gamepad, out int percent);
}
