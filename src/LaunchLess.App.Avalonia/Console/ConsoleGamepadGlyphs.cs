using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public enum ConsoleGlyphButton
{
    Confirm,
    Back,
    Search,
    Menu,
    PrevTab,
    NextTab,
    PageUp,
    PageDown,
    Start,
    Overlay,
    RightStick
}

/// <summary>
/// Crisp Avalonia vector Path/Geometry controller button glyphs for Xbox, PlayStation, Nintendo, and Steam Deck,
/// switching dynamically based on whichever SDL3 controller is active.
/// </summary>
public static class ConsoleGamepadGlyphs
{
    // PlayStation vector geometries (24x24 viewbox)
    private static readonly Geometry PsCrossGeometry = Geometry.Parse("M 6,6 L 18,18 M 18,6 L 6,18");
    private static readonly Geometry PsCircleGeometry = Geometry.Parse("M 12,5 A 7,7 0 1 1 11.99,5 Z");
    private static readonly Geometry PsSquareGeometry = Geometry.Parse("M 6,6 L 18,6 L 18,18 L 6,18 Z");
    private static readonly Geometry PsTriangleGeometry = Geometry.Parse("M 12,5 L 19,17.5 L 5,17.5 Z");

    // Shared directional / stick / menu vector geometries (24x24 viewbox)
    private static readonly Geometry MenuLinesGeometry = Geometry.Parse("M 5,8 L 19,8 M 5,12 L 19,12 M 5,16 L 19,16");
    private static readonly Geometry RightStickGeometry = Geometry.Parse("M 12,4 A 8,8 0 1 1 11.99,4 Z M 12,9 A 3,3 0 1 1 11.99,9 Z");
    private static readonly Geometry OverlayGuideGeometry = Geometry.Parse("M 12,4 L 19,12 L 12,20 L 5,12 Z M 12,8.5 L 15.5,12 L 12,15.5 L 8.5,12 Z");

    public static Control CreateGlyph(
        GamepadGlyphFamily family,
        ConsoleGlyphButton button,
        double size = 22,
        IBrush? accentBrush = null)
    {
        return button switch
        {
            ConsoleGlyphButton.Confirm => CreateFaceButton(family, FaceSlot.South, size),
            ConsoleGlyphButton.Back => CreateFaceButton(family, FaceSlot.East, size),
            ConsoleGlyphButton.Search => CreateFaceButton(family, FaceSlot.West, size),
            ConsoleGlyphButton.Menu => CreateFaceButton(family, FaceSlot.North, size),
            ConsoleGlyphButton.PrevTab => CreateShoulderPill(ShoulderLabel(family, isLeft: true), size, accentBrush),
            ConsoleGlyphButton.NextTab => CreateShoulderPill(ShoulderLabel(family, isLeft: false), size, accentBrush),
            ConsoleGlyphButton.PageUp => CreateTriggerPill(TriggerLabel(family, isLeft: true), size),
            ConsoleGlyphButton.PageDown => CreateTriggerPill(TriggerLabel(family, isLeft: false), size),
            ConsoleGlyphButton.Start => CreateIconBadge(MenuLinesGeometry, size, Color.Parse("#2B3242"), Brushes.White),
            ConsoleGlyphButton.Overlay => CreateIconBadge(OverlayGuideGeometry, size, Color.Parse("#2D3A58"), accentBrush ?? new SolidColorBrush(Color.Parse("#7AA2F7"))),
            ConsoleGlyphButton.RightStick => CreateRightStickGlyph(size),
            _ => CreateFaceButton(family, FaceSlot.South, size)
        };
    }

    public static StackPanel CreateHintItem(
        GamepadGlyphFamily family,
        ConsoleGlyphButton button,
        string label,
        double glyphSize = 20,
        IBrush? foreground = null)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(CreateGlyph(family, button, glyphSize));
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = Math.Max(12, glyphSize * 0.65),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = foreground ?? AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush", "#E6ECF5"),
            Opacity = 0.9
        });
        return panel;
    }

    public static StackPanel CreateHintPair(
        GamepadGlyphFamily family,
        ConsoleGlyphButton leftButton,
        ConsoleGlyphButton rightButton,
        string label,
        double glyphSize = 20,
        IBrush? foreground = null)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(CreateGlyph(family, leftButton, glyphSize));
        panel.Children.Add(CreateGlyph(family, rightButton, glyphSize));
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = Math.Max(12, glyphSize * 0.65),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = foreground ?? AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush", "#E6ECF5"),
            Opacity = 0.9,
            Margin = new Thickness(2, 0, 0, 0)
        });
        return panel;
    }

    public static string FamilyDisplayName(GamepadGlyphFamily family) => family switch
    {
        GamepadGlyphFamily.PlayStation => "PlayStation",
        GamepadGlyphFamily.Nintendo => "Nintendo",
        GamepadGlyphFamily.SteamDeck => "Steam Deck",
        _ => "Xbox"
    };

    private enum FaceSlot { South, East, West, North }

    private static Control CreateFaceButton(GamepadGlyphFamily family, FaceSlot slot, double size)
    {
        if (family == GamepadGlyphFamily.PlayStation)
        {
            var (geo, stroke) = slot switch
            {
                FaceSlot.South => (PsCrossGeometry, Color.Parse("#7DB3FF")),
                FaceSlot.East => (PsCircleGeometry, Color.Parse("#FF6B7B")),
                FaceSlot.West => (PsSquareGeometry, Color.Parse("#E384D9")),
                _ => (PsTriangleGeometry, Color.Parse("#4FD8A2"))
            };
            return CreateIconBadge(geo, size, Color.Parse("#1F2430"), new SolidColorBrush(stroke), strokeWidth: 2.2);
        }

        if (family == GamepadGlyphFamily.Nintendo)
        {
            var (letter, fill, fg) = slot switch
            {
                FaceSlot.South => ("B", Color.Parse("#2B313D"), Color.Parse("#F5F7FA")),
                FaceSlot.East => ("A", Color.Parse("#D63B49"), Color.Parse("#FFFFFF")),
                FaceSlot.West => ("Y", Color.Parse("#2B313D"), Color.Parse("#F5F7FA")),
                _ => ("X", Color.Parse("#2B313D"), Color.Parse("#F5F7FA"))
            };
            return CreateCircularLetterBadge(letter, size, fill, fg, Color.Parse("#8A94A6"));
        }

        if (family == GamepadGlyphFamily.SteamDeck)
        {
            var letter = slot switch
            {
                FaceSlot.South => "A",
                FaceSlot.East => "B",
                FaceSlot.West => "X",
                _ => "Y"
            };
            return CreateCircularLetterBadge(letter, size, Color.Parse("#22262E"), Color.Parse("#F0F4F8"), Color.Parse("#687488"));
        }

        // Xbox classic colored face buttons
        var (xboxLetter, xboxFill, xboxFg) = slot switch
        {
            FaceSlot.South => ("A", Color.Parse("#2F9E44"), Color.Parse("#FFFFFF")),
            FaceSlot.East => ("B", Color.Parse("#D94848"), Color.Parse("#FFFFFF")),
            FaceSlot.West => ("X", Color.Parse("#2B7DE9"), Color.Parse("#FFFFFF")),
            _ => ("Y", Color.Parse("#E5A91F"), Color.Parse("#151820"))
        };
        return CreateCircularLetterBadge(xboxLetter, size, xboxFill, xboxFg, Color.FromArgb(120, 255, 255, 255));
    }

    private static Control CreateCircularLetterBadge(string letter, double size, Color fill, Color fg, Color border) =>
        new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(fill),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1.2),
            Child = new TextBlock
            {
                Text = letter,
                FontSize = Math.Max(10, size * 0.56),
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(fg),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static Control CreateIconBadge(Geometry geometry, double size, Color bg, IBrush stroke, double strokeWidth = 2.0) =>
        new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
            BorderThickness = new Thickness(1.1),
            Padding = new Thickness(size * 0.16),
            Child = new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = new Canvas
                {
                    Width = 24,
                    Height = 24,
                    Children =
                    {
                        new global::Avalonia.Controls.Shapes.Path
                        {
                            Data = geometry,
                            Stroke = stroke,
                            StrokeThickness = strokeWidth,
                            StrokeLineCap = PenLineCap.Round,
                            StrokeJoin = PenLineJoin.Round
                        }
                    }
                }
            }
        };

    private static Control CreateShoulderPill(string label, double size, IBrush? accent) =>
        new Border
        {
            Height = size,
            MinWidth = size * 1.45,
            Padding = new Thickness(6, 0),
            CornerRadius = new CornerRadius(6, 6, 3, 3),
            Background = new SolidColorBrush(Color.Parse("#252B37")),
            BorderBrush = accent ?? new SolidColorBrush(Color.Parse("#5E6B82")),
            BorderThickness = new Thickness(1.2),
            Child = new TextBlock
            {
                Text = label,
                FontSize = Math.Max(10, size * 0.50),
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static Control CreateTriggerPill(string label, double size) =>
        new Border
        {
            Height = size,
            MinWidth = size * 1.45,
            Padding = new Thickness(6, 0),
            CornerRadius = new CornerRadius(4, 4, 8, 8),
            Background = new SolidColorBrush(Color.Parse("#1F2430")),
            BorderBrush = new SolidColorBrush(Color.Parse("#546074")),
            BorderThickness = new Thickness(1.2),
            Child = new TextBlock
            {
                Text = label,
                FontSize = Math.Max(10, size * 0.48),
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse("#D8E1F0")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static Control CreateRightStickGlyph(double size) =>
        new Grid
        {
            Width = size,
            Height = size,
            Children =
            {
                CreateIconBadge(RightStickGeometry, size, Color.Parse("#222834"), new SolidColorBrush(Color.Parse("#9FB4D6")), 1.8),
                new TextBlock
                {
                    Text = "R",
                    FontSize = Math.Max(8, size * 0.38),
                    FontWeight = FontWeight.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };

    private static string ShoulderLabel(GamepadGlyphFamily family, bool isLeft) => family switch
    {
        GamepadGlyphFamily.PlayStation => isLeft ? "L1" : "R1",
        GamepadGlyphFamily.Nintendo => isLeft ? "L" : "R",
        GamepadGlyphFamily.SteamDeck => isLeft ? "L1" : "R1",
        _ => isLeft ? "LB" : "RB"
    };

    private static string TriggerLabel(GamepadGlyphFamily family, bool isLeft) => family switch
    {
        GamepadGlyphFamily.PlayStation => isLeft ? "L2" : "R2",
        GamepadGlyphFamily.Nintendo => isLeft ? "ZL" : "ZR",
        GamepadGlyphFamily.SteamDeck => isLeft ? "L2" : "R2",
        _ => isLeft ? "LT" : "RT"
    };
}

/// <summary>
/// Multi-controller SDL3 gamepad poller for Console Mode.
/// Opens every connected gamepad simultaneously so any player controller can drive Console Mode,
/// dynamically switches the active <see cref="GamepadGlyphFamily"/> to match the controller that last sent input,
/// and falls back cleanly when SDL3 is unavailable.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleMultiGamepadPoller : IDisposable
{
    private const uint GamepadSubsystem = 0x00002000;
    private const string Library = "libSDL3.so.0";
    private const int LeftStickHorizontal = 0;
    private const int LeftStickVertical = 1;
    private const int RightStickHorizontal = 2;
    private const int RightStickVertical = 3;
    private const int LeftTriggerAxis = 4;
    private const int RightTriggerAxis = 5;

    [Flags]
    private enum Buttons
    {
        None = 0,
        Up = 1, Down = 2, Play = 4, Back = 8, ToggleConsole = 16,
        Left = 32, Right = 64, Search = 128, QuickMenu = 256, Overlay = 512,
        PrevTab = 1024, NextTab = 2048, PageUp = 4096, PageDown = 8192,
        Direction = Up | Down | Left | Right
    }

    private enum SdlButton
    {
        South = 0, East = 1, West = 2, North = 3, Guide = 5, Start = 6,
        LeftShoulder = 9, RightShoulder = 10,
        DPadUp = 11, DPadDown = 12, DPadLeft = 13, DPadRight = 14
    }

    private sealed class PadSlot(uint id, nint handle, GamepadGlyphFamily family, string name)
    {
        public uint Id { get; } = id;
        public nint Handle { get; } = handle;
        public GamepadGlyphFamily Family { get; } = family;
        public string Name { get; } = name;
        public Buttons Previous { get; set; }
        public long NextRepeat { get; set; }
        public int RepeatStreak { get; set; }
        public bool NeedsBaseline { get; set; } = true;
    }

    private readonly Dictionary<uint, PadSlot> _pads = [];
    private bool _initialized;
    private long _nextDiscovery;
    private uint? _activePadId;

    public GamepadGlyphFamily ActiveGlyphFamily { get; private set; } = GamepadGlyphFamily.Xbox;
    public string? ActiveControllerName { get; private set; }
    public int ConnectedControllerCount => _pads.Count;

    private ConsoleMultiGamepadPoller() => _initialized = true;

    public static ConsoleMultiGamepadPoller? TryOpen()
    {
        try
        {
            SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            return SDL_InitSubSystem(GamepadSubsystem) ? new ConsoleMultiGamepadPoller() : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public (float X, float Y) ReadLeftStick()
    {
        if (!_initialized || _pads.Count == 0) return (0f, 0f);

        if (_activePadId is { } activeId && _pads.TryGetValue(activeId, out var active))
        {
            var stick = ReadLeftStickFor(active);
            if (MathF.Abs(stick.X) > 0.01f || MathF.Abs(stick.Y) > 0.01f)
                return stick;
        }

        foreach (var pad in _pads.Values)
        {
            var stick = ReadLeftStickFor(pad);
            if (MathF.Abs(stick.X) > 0.01f || MathF.Abs(stick.Y) > 0.01f)
            {
                SetActivePad(pad);
                return stick;
            }
        }

        return (0f, 0f);
    }

    public (float X, float Y) ReadRightStick()
    {
        if (!_initialized || _pads.Count == 0) return (0f, 0f);

        // Prefer active controller, else check any connected controller with movement above deadzone
        if (_activePadId is { } activeId && _pads.TryGetValue(activeId, out var active))
        {
            var stick = ReadRightStickFor(active);
            if (MathF.Abs(stick.X) > 0.01f || MathF.Abs(stick.Y) > 0.01f)
                return stick;
        }

        foreach (var pad in _pads.Values)
        {
            var stick = ReadRightStickFor(pad);
            if (MathF.Abs(stick.X) > 0.01f || MathF.Abs(stick.Y) > 0.01f)
            {
                SetActivePad(pad);
                return stick;
            }
        }

        return (0f, 0f);
    }

    public GamepadNavigationAction? Poll(bool baselineOnly = false, bool suppressLeftStickNavigation = false)
    {
        if (!_initialized) return null;
        SDL_PumpEvents();
        SDL_UpdateGamepads();
        var now = Environment.TickCount64;

        // Remove disconnected gamepads
        List<uint>? disconnected = null;
        foreach (var (id, slot) in _pads)
        {
            if (!SDL_GamepadConnected(slot.Handle))
            {
                SDL_CloseGamepad(slot.Handle);
                (disconnected ??= []).Add(id);
            }
        }
        if (disconnected is not null)
        {
            foreach (var id in disconnected)
            {
                _pads.Remove(id);
                if (_activePadId == id) _activePadId = null;
            }
            if (_activePadId is null && _pads.Count > 0)
                SetActivePad(_pads.Values.First());
        }

        // Periodically discover newly attached controllers (multi-controller hotplug)
        if (now >= _nextDiscovery)
        {
            _nextDiscovery = now + 900;
            DiscoverNewGamepads();
        }

        if (_pads.Count == 0) return null;

        GamepadNavigationAction? result = null;
        foreach (var pad in _pads.Values)
        {
            var action = PollPad(pad, now, baselineOnly || pad.NeedsBaseline, suppressLeftStickNavigation);
            pad.NeedsBaseline = false;
            if (action is not null && result is null)
            {
                SetActivePad(pad);
                result = action;
            }
        }

        return result;
    }

    public int? BatteryPercentage()
    {
        if (!_initialized || _pads.Count == 0) return null;
        var pad = _activePadId is { } id && _pads.TryGetValue(id, out var found)
            ? found
            : _pads.Values.First();
        var state = SDL_GetGamepadPowerInfo(pad.Handle, out var percent);
        return state > 0 && percent is >= 0 and <= 100 ? percent : null;
    }

    private void DiscoverNewGamepads()
    {
        var list = SDL_GetGamepads(out var count);
        if (list == 0) return;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var id = unchecked((uint)Marshal.ReadInt32(list, index * sizeof(uint)));
                if (_pads.ContainsKey(id)) continue;
                var handle = SDL_OpenGamepad(id);
                if (handle == 0) continue;
                var (family, name) = DetectGlyphFamilyAndName(handle);
                var slot = new PadSlot(id, handle, family, name);
                _pads[id] = slot;
                if (_activePadId is null)
                    SetActivePad(slot);
            }
        }
        finally
        {
            SDL_free(list);
        }
    }

    private void SetActivePad(PadSlot pad)
    {
        _activePadId = pad.Id;
        ActiveGlyphFamily = pad.Family;
        ActiveControllerName = pad.Name;
    }

    private static float ShapeAxis(short raw, float deadzone = 0.18f)
    {
        var value = raw / 32767f;
        var magnitude = MathF.Abs(value);
        if (magnitude <= deadzone) return 0f;
        var scaled = (magnitude - deadzone) / (1f - deadzone);
        return MathF.CopySign(scaled * scaled, value);
    }

    private static (float X, float Y) ReadLeftStickFor(PadSlot pad) =>
        (ShapeAxis(SDL_GetGamepadAxis(pad.Handle, LeftStickHorizontal)),
         ShapeAxis(SDL_GetGamepadAxis(pad.Handle, LeftStickVertical)));

    private static (float X, float Y) ReadRightStickFor(PadSlot pad) =>
        (ShapeAxis(SDL_GetGamepadAxis(pad.Handle, RightStickHorizontal)),
         ShapeAxis(SDL_GetGamepadAxis(pad.Handle, RightStickVertical)));

    private static GamepadNavigationAction? PollPad(PadSlot pad, long now, bool baselineOnly, bool suppressLeftStickNavigation)
    {
        var h = pad.Handle;
        var current = Buttons.None;
        var vertical = suppressLeftStickNavigation ? (short)0 : SDL_GetGamepadAxis(h, LeftStickVertical);
        var horizontal = suppressLeftStickNavigation ? (short)0 : SDL_GetGamepadAxis(h, LeftStickHorizontal);
        var lt = SDL_GetGamepadAxis(h, LeftTriggerAxis);
        var rt = SDL_GetGamepadAxis(h, RightTriggerAxis);

        if (SDL_GetGamepadButton(h, SdlButton.DPadUp) || vertical <= -16_384) current |= Buttons.Up;
        if (SDL_GetGamepadButton(h, SdlButton.DPadDown) || vertical >= 16_384) current |= Buttons.Down;
        if (SDL_GetGamepadButton(h, SdlButton.DPadLeft) || horizontal <= -16_384) current |= Buttons.Left;
        if (SDL_GetGamepadButton(h, SdlButton.DPadRight) || horizontal >= 16_384) current |= Buttons.Right;
        if (SDL_GetGamepadButton(h, SdlButton.South)) current |= Buttons.Play;
        if (SDL_GetGamepadButton(h, SdlButton.East)) current |= Buttons.Back;
        if (SDL_GetGamepadButton(h, SdlButton.West)) current |= Buttons.Search;
        if (SDL_GetGamepadButton(h, SdlButton.North)) current |= Buttons.QuickMenu;
        if (SDL_GetGamepadButton(h, SdlButton.LeftShoulder)) current |= Buttons.PrevTab;
        if (SDL_GetGamepadButton(h, SdlButton.RightShoulder)) current |= Buttons.NextTab;
        if (lt >= 16_384) current |= Buttons.PageUp;
        if (rt >= 16_384) current |= Buttons.PageDown;

        var guidePressed = SDL_GetGamepadButton(h, SdlButton.Guide);
        if (guidePressed) current |= Buttons.Overlay;
        if (SDL_GetGamepadButton(h, SdlButton.Start))
            current |= guidePressed ? Buttons.Overlay : Buttons.ToggleConsole;

        var pressed = current & ~pad.Previous;
        pad.Previous = current;

        if ((current & Buttons.Direction) == Buttons.None) pad.RepeatStreak = 0;
        if (baselineOnly || (pressed & Buttons.Direction) != 0)
        {
            pad.RepeatStreak = 0;
            pad.NextRepeat = now + 310;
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
        if (direction == Buttons.None && now >= pad.NextRepeat)
        {
            direction = current & Buttons.Direction;
            pad.RepeatStreak++;
            pad.NextRepeat = now + (pad.RepeatStreak > 6 ? 65 : 110);
        }
        if ((direction & (Buttons.Up | Buttons.Down)) is Buttons.Up or Buttons.Down)
            return (direction & Buttons.Up) != 0 ? GamepadNavigationAction.Up : GamepadNavigationAction.Down;
        if ((direction & (Buttons.Left | Buttons.Right)) is Buttons.Left or Buttons.Right)
            return (direction & Buttons.Left) != 0 ? GamepadNavigationAction.Left : GamepadNavigationAction.Right;
        return null;
    }

    private static (GamepadGlyphFamily Family, string Name) DetectGlyphFamilyAndName(nint pad)
    {
        try
        {
            var type = SDL_GetGamepadType(pad);
            var namePtr = SDL_GetGamepadName(pad);
            var name = namePtr == 0 ? "Controller" : (Marshal.PtrToStringUTF8(namePtr) ?? "Controller");
            return (ClassifyGlyphFamily(type, name), name);
        }
        catch
        {
            return (GamepadGlyphFamily.Xbox, "Controller");
        }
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
        return sdlGamepadType switch
        {
            4 or 5 or 6 => GamepadGlyphFamily.PlayStation,
            7 or 8 or 9 or 10 => GamepadGlyphFamily.Nintendo,
            _ => GamepadGlyphFamily.Xbox
        };
    }

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        foreach (var pad in _pads.Values)
            SDL_CloseGamepad(pad.Handle);
        _pads.Clear();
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
