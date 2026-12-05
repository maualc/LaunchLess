using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Platform.Linux;

public enum GamepadNavigationAction { Up, Down, Play, Back, ToggleConsole }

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
    private enum Buttons { None = 0, Up = 1, Down = 2, Play = 4, Back = 8, ToggleConsole = 16 }
    private enum SdlButton { South = 0, East = 1, Start = 6, DPadUp = 11, DPadDown = 12 }
    private const int LeftStickVertical = 1;

    private SdlGamepadNavigation() { }

    public static SdlGamepadNavigation? TryOpen()
    {
        try { return SDL_InitSubSystem(GamepadSubsystem) ? new() : null; }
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
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadUp) || vertical <= -16_384) current |= Buttons.Up;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadDown) || vertical >= 16_384) current |= Buttons.Down;
        if (SDL_GetGamepadButton(_pad, SdlButton.South)) current |= Buttons.Play;
        if (SDL_GetGamepadButton(_pad, SdlButton.East)) current |= Buttons.Back;
        if (SDL_GetGamepadButton(_pad, SdlButton.Start)) current |= Buttons.ToggleConsole;
        var pressed = current & ~_previous;
        _previous = current;
        if (baselineOnly || (pressed & (Buttons.Up | Buttons.Down)) != 0) _nextRepeat = now + 320;
        if (baselineOnly) return null;

        if ((pressed & Buttons.ToggleConsole) != 0) return GamepadNavigationAction.ToggleConsole;
        if ((pressed & Buttons.Back) != 0) return GamepadNavigationAction.Back;
        if ((pressed & Buttons.Play) != 0) return GamepadNavigationAction.Play;
        var direction = pressed & (Buttons.Up | Buttons.Down);
        if (direction == Buttons.None && now >= _nextRepeat)
        {
            direction = current & (Buttons.Up | Buttons.Down);
            _nextRepeat = now + 110;
        }
        return direction switch
        {
            Buttons.Up => GamepadNavigationAction.Up,
            Buttons.Down => GamepadNavigationAction.Down,
            _ => null
        };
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
}
