using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Platform.Linux;

public enum GamepadNavigationAction
{
    Up, Down, Left, Right, Play, Back, Search, QuickMenu, ToggleConsole, Overlay,
    PrevTab, NextTab, PageUp, PageDown
}

public enum GamepadGlyphFamily { Xbox, PlayStation, Nintendo, SteamDeck }

public sealed record GamepadGlyphSet(
    GamepadGlyphFamily Family,
    string Confirm,
    string Back,
    string Search,
    string Menu,
    string PrevTab,
    string NextTab,
    string Overlay)
{
    public static GamepadGlyphSet For(GamepadGlyphFamily family) => family switch
    {
        GamepadGlyphFamily.PlayStation => new(family, "✕", "○", "□", "△", "L1", "R1", "PS+Options"),
        GamepadGlyphFamily.Nintendo => new(family, "B", "A", "Y", "X", "L", "R", "Home+Plus"),
        GamepadGlyphFamily.SteamDeck => new(family, "A", "B", "X", "Y", "L1", "R1", "STEAM+Menu"),
        _ => new(GamepadGlyphFamily.Xbox, "A", "B", "X", "Y", "LB", "RB", "Guide+Start")
    };
}

[SupportedOSPlatform("linux")]
public sealed class SdlGamepadNavigation : IDisposable
{
    private const uint GamepadSubsystem = 0x00002000;
    private const string Library = "libSDL3.so.0";
    private nint _pad;
    private bool _initialized = true;
    private long _nextDiscovery;
    private long _nextRepeat;
    private int _repeatStreak;
    private Buttons _previous;

    [Flags]
    private enum Buttons
    {
        None = 0, Up = 1, Down = 2, Play = 4, Back = 8, ToggleConsole = 16, Left = 32, Right = 64, Search = 128, QuickMenu = 256, Overlay = 512,
        PrevTab = 1024, NextTab = 2048, PageUp = 4096, PageDown = 8192,
        Direction = Up | Down | Left | Right
    }
    private enum SdlButton
    {
        South = 0, East = 1, West = 2, North = 3, Guide = 5, Start = 6,
        LeftShoulder = 9, RightShoulder = 10,
        DPadUp = 11, DPadDown = 12, DPadLeft = 13, DPadRight = 14
    }
    private const int LeftStickHorizontal = 0;
    private const int LeftStickVertical = 1;
    private const int RightStickHorizontal = 2;
    private const int RightStickVertical = 3;
    private const int LeftTriggerAxis = 4;
    private const int RightTriggerAxis = 5;

    private SdlGamepadNavigation() { }

    public GamepadGlyphFamily CurrentGlyphFamily { get; private set; } = GamepadGlyphFamily.Xbox;
    public GamepadGlyphSet CurrentGlyphs => GamepadGlyphSet.For(CurrentGlyphFamily);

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

    public (float X, float Y) ReadRightStick()
    {
        if (!_initialized || _pad == 0) return (0f, 0f);
        var rx = SDL_GetGamepadAxis(_pad, RightStickHorizontal) / 32767f;
        var ry = SDL_GetGamepadAxis(_pad, RightStickVertical) / 32767f;
        if (MathF.Abs(rx) < 0.22f) rx = 0f;
        if (MathF.Abs(ry) < 0.22f) ry = 0f;
        return (rx, ry);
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
            _repeatStreak = 0;
        }

        if (_pad == 0 && now >= _nextDiscovery)
        {
            _nextDiscovery = now + 800;
            _pad = FindGamepad();
            if (_pad != 0) CurrentGlyphFamily = DetectGlyphFamily(_pad);
            baselineOnly = true;
        }
        if (_pad == 0) return null;

        var current = Buttons.None;
        var vertical = SDL_GetGamepadAxis(_pad, LeftStickVertical);
        var horizontal = SDL_GetGamepadAxis(_pad, LeftStickHorizontal);
        var lt = SDL_GetGamepadAxis(_pad, LeftTriggerAxis);
        var rt = SDL_GetGamepadAxis(_pad, RightTriggerAxis);
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadUp) || vertical <= -16_384) current |= Buttons.Up;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadDown) || vertical >= 16_384) current |= Buttons.Down;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadLeft) || horizontal <= -16_384) current |= Buttons.Left;
        if (SDL_GetGamepadButton(_pad, SdlButton.DPadRight) || horizontal >= 16_384) current |= Buttons.Right;
        if (SDL_GetGamepadButton(_pad, SdlButton.South)) current |= Buttons.Play;
        if (SDL_GetGamepadButton(_pad, SdlButton.East)) current |= Buttons.Back;
        if (SDL_GetGamepadButton(_pad, SdlButton.West)) current |= Buttons.Search;
        if (SDL_GetGamepadButton(_pad, SdlButton.North)) current |= Buttons.QuickMenu;
        if (SDL_GetGamepadButton(_pad, SdlButton.LeftShoulder)) current |= Buttons.PrevTab;
        if (SDL_GetGamepadButton(_pad, SdlButton.RightShoulder)) current |= Buttons.NextTab;
        if (lt >= 16_384) current |= Buttons.PageUp;
        if (rt >= 16_384) current |= Buttons.PageDown;
        var guidePressed = SDL_GetGamepadButton(_pad, SdlButton.Guide);
        if (guidePressed)
            current |= Buttons.Overlay;
        if (SDL_GetGamepadButton(_pad, SdlButton.Start))
            current |= guidePressed ? Buttons.Overlay : Buttons.ToggleConsole;
        var pressed = current & ~_previous;
        _previous = current;
        if ((current & Buttons.Direction) == Buttons.None) _repeatStreak = 0;
        if (baselineOnly || (pressed & Buttons.Direction) != 0)
        {
            _repeatStreak = 0;
            _nextRepeat = now + 310;
        }
        if (baselineOnly) return null;

        if ((pressed & Buttons.Overlay) != 0) return GamepadNavigationAction.Overlay;
        if ((pressed & Buttons.ToggleConsole) != 0) return GamepadNavigationAction.ToggleConsole;
        if ((pressed & Buttons.Back) != 0) return GamepadNavigationAction.Back;
        if ((pressed & Buttons.Play) != 0) return GamepadNavigationAction.Play;
        if ((pressed & Buttons.Search) != 0) return GamepadNavigationAction.Search;
        if ((pressed & Buttons.QuickMenu) != 0) return GamepadNavigationAction.QuickMenu;
        if ((pressed & Buttons.PrevTab) != 0) return GamepadNavigationAction.PrevTab;
        if ((pressed & Buttons.NextTab) != 0) return GamepadNavigationAction.NextTab;
        if ((pressed & Buttons.PageUp) != 0) return GamepadNavigationAction.PageUp;
        if ((pressed & Buttons.PageDown) != 0) return GamepadNavigationAction.PageDown;
        var direction = pressed & Buttons.Direction;
        if (direction == Buttons.None && now >= _nextRepeat)
        {
            direction = current & Buttons.Direction;
            _repeatStreak++;
            _nextRepeat = now + (_repeatStreak > 6 ? 65 : 110);
        }
        if ((direction & (Buttons.Up | Buttons.Down)) is Buttons.Up or Buttons.Down)
            return (direction & Buttons.Up) != 0 ? GamepadNavigationAction.Up : GamepadNavigationAction.Down;
        if ((direction & (Buttons.Left | Buttons.Right)) is Buttons.Left or Buttons.Right)
            return (direction & Buttons.Left) != 0 ? GamepadNavigationAction.Left : GamepadNavigationAction.Right;
        return null;
    }

    internal static GamepadGlyphFamily ClassifyGlyphFamily(int sdlGamepadType, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (name.Contains("Steam Deck", StringComparison.OrdinalIgnoreCase)) return GamepadGlyphFamily.SteamDeck;
            if (name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
                || name.Contains("DualShock", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PlayStation", StringComparison.OrdinalIgnoreCase)) return GamepadGlyphFamily.PlayStation;
            if (name.Contains("Nintendo", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Switch", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Pro Controller", StringComparison.OrdinalIgnoreCase)) return GamepadGlyphFamily.Nintendo;
        }
        // SDL3 SDL_GamepadType: PS3=4, PS4=5, PS5=6, NintendoSwitchPro=7, JoyConLeft=8, JoyConRight=9, JoyConPair=10
        return sdlGamepadType switch
        {
            4 or 5 or 6 => GamepadGlyphFamily.PlayStation,
            7 or 8 or 9 or 10 => GamepadGlyphFamily.Nintendo,
            _ => GamepadGlyphFamily.Xbox
        };
    }

    private static GamepadGlyphFamily DetectGlyphFamily(nint pad)
    {
        try
        {
            var type = SDL_GetGamepadType(pad);
            var namePtr = SDL_GetGamepadName(pad);
            var name = namePtr == 0 ? null : Marshal.PtrToStringUTF8(namePtr);
            return ClassifyGlyphFamily(type, name);
        }
        catch { return GamepadGlyphFamily.Xbox; }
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
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetGamepadType(nint gamepad);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint SDL_GetGamepadName(nint gamepad);
}
