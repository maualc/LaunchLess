using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Exact vector icon SVG paths and factory helpers mirrored 1:1 from Windows WPF
/// (ControllerIcons.cs, DesktopEmulationView.xaml, PersonalCapturesView.cs, DesktopProfileView.xaml,
/// StorefrontBrowserView.cs, DesktopBrowserView.cs, MainWindow.xaml).
/// </summary>
internal static class WindowsParityIcons
{
    // Navigation & Browser
    public const string Back = "M19,12 H5 M12,5 L5,12 L12,19";
    public const string Forward = "M5,12 H19 M12,5 L19,12 L12,19";
    public const string BrowserBack = "M15,3 L6,12 L15,21 M6,12 H23";
    public const string BrowserForward = "M9,3 L18,12 L9,21 M1,12 H18";
    public const string Reload = "M20,7 A9,9 0 1 0 21,15 M15,7 H21 V1";
    public const string RefreshSmall = "M18,7 A8,8 0 1 0 19,14 M18,2 L18,7 L13,7";
    public const string Rescan = "M20,12 A8,8 0 1 1 17.5,6.2 M20,4 V9 H15";
    public const string Home = "M2,11 L12,2 L22,11 M5,9 V22 H10 V15 H14 V22 H19 V9";
    public const string ExternalLink = "M10,4 H4 V20 H20 V14 M14,2 H22 V10 M22,2 L11,13";
    public const string OpenFolderExternal = "M14,4 H20 V10 M10,14 L20,4 M18,14 V19 H5 V6 H10";
    public const string Plus = "M12,5 V19 M5,12 H19";
    public const string PlusLarge = "M12,1 V23 M1,12 H23";
    public const string Close = "M4,4 L20,20 M20,4 L4,20";
    public const string CloseCompact = "M2,2 L14,14 M14,2 L2,14";
    public const string ChevronLeft = "M15,5 L8,12 L15,19";
    public const string ChevronRight = "M9,5 L16,12 L9,19";
    public const string ChevronRightLarge = "M9,4 L17,12 L9,20";
    public const string ChevronDown = "M6,9 L12,15 L18,9";
    public const string ChevronUp = "M6,15 L12,9 L18,15";

    // News & Media
    public const string News = "M3,4 H17 V20 H3 Z M17,8 H21 V19 C21,19.6 20.6,20 20,20 H17 M6,8 H14 M6,12 H14 M6,16 H11";
    public const string Folder = "M3,6 H9 L11,8 H21 V18 H3 Z";
    public const string FolderCompact = "M2,6 H9 L11,8 H22 V20 H2 Z";
    public const string ImagePlaceholder = "M3,5 H21 V19 H3 Z M7,16 L11,11.5 L14,14.5 L17,10.5 L20,16 M8,9 H8.1";
    public const string VideoPlaceholder = "M4,6 H20 V18 H4 Z M10,9.5 L15.5,12 L10,14.5 Z";
    public const string PlayTriangle = "M0,0 L14,8.5 L0,17 Z";
    public const string PlayFilled = "M8,5 L19,12 L8,19 Z";
    public const string PauseFilled = "M7,5 H10.5 V19 H7 Z M13.5,5 H17 V19 H13.5 Z";
    public const string EnterFullscreen = "M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15";
    public const string ExitFullscreen = "M9,4 V9 H4 M15,4 V9 H20 M20,15 H15 V20 M4,15 H9 V20";
    public const string Speaker = "M4,9.5 H8 L13,5.5 V18.5 L8,14.5 H4 Z";
    public const string SpeakerWaves = "M16,9 A4,4 0 0 1 16,15 M18.6,6.4 A8,8 0 0 1 18.6,17.6";
    public const string SpeakerMuted = "M16.5,9.5 L21.5,14.5 M21.5,9.5 L16.5,14.5";
    public const string SkipForwardArc = "M12,5.5 A7.5,7.5 0 1 0 18.8,9.5 M9,2.6 L12,5.5 L9,8.4";
    public const string SkipBackArc = "M12,5.5 A7.5,7.5 0 1 1 5.2,9.5 M15,2.6 L12,5.5 L15,8.4";

    // Emulation Systems (DesktopEmulationView.xaml)
    public const string Cartridge = "M5,3 H19 L22,6 V21 H2 V6 Z M6,6 H18 V15 H6 Z M6,18 H18";
    public const string Handheld = "M6,2 H18 A2,2 0 0 1 20,4 V19 L17,22 H6 A2,2 0 0 1 4,20 V4 A2,2 0 0 1 6,2 Z M7,5 H17 V12 H7 Z M9,15 V19 M7,17 H11 M15,17 H16 M17,15 H18";
    public const string Disc = "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M12,9 A3,3 0 1 1 12,15 A3,3 0 1 1 12,9 Z M5,12 A7,7 0 0 1 12,5 M19,12 A7,7 0 0 1 12,19";
    public const string Arcade = "M4,20 H20 V14 H4 Z M8,14 V9 M8,6 A2.5,2.5 0 1 1 8,11 A2.5,2.5 0 1 1 8,6 Z M14,17 H15 M17,16 H18";
    public const string Computer = "M3,4 H21 V15 H3 Z M8,19 H16 M12,15 V19 M6,7 H18 V12 H6 Z";
    public const string Fantasy = "M12,2 L21,7 V17 L12,22 L3,17 V7 Z M12,7 L17,10 V14 L12,17 L7,14 V10 Z";
    public const string CircuitTraces = "M0,111 H37 L49,123 H72 M178,44 H201 L217,60 H244 M9,77 H28 V65 H43 M201,126 H222 V112 H236 M39,145 H64 M201,89 H224";
    public const string PixelHeart = "M0,5 H5 V0 H15 V5 H20 V0 H30 V5 H35 V15 H30 V20 H25 V25 H20 V30 H15 V25 H10 V20 H5 V15 H0 Z";
    public const string DPad = "M8,0 H16 V8 H24 V16 H16 V24 H8 V16 H0 V8 H8 Z";
    public const string WarningTriangle = "M8,1 L15,14 H1 Z M8,5 V9 M8,11 V12";

    // Friends, Profile & Misc
    public const string Friends = "M9,11 A4,4 0 1 1 9,3 A4,4 0 1 1 9,11 Z M1,21 C1,16 4.5,13.5 9,13.5 C13.5,13.5 17,16 17,21 M16,3.3 A4,4 0 0 1 16,10.7 M19,13.8 C21.5,14.8 23,17.3 23,21";
    public const string Profile = "M16,6 A5,5 0 1 1 6,6 A5,5 0 1 1 16,6 M1,23 C1,12 21,12 21,23";
    public const string Star = "M12,2 L14.4,8.2 L21,9.2 L16,13.6 L17.4,20.2 L12,16.8 L6.6,20.2 L8,13.6 L3,9.2 L9.6,8.2 Z";
    public const string EditPencil = "M3,13.5 L3,16 L5.5,16 L13.8,7.7 L11.3,5.2 Z M15.6,5.9 C15.9,5.6 15.9,5.1 15.6,4.8 L14.2,3.4 C13.9,3.1 13.4,3.1 13.1,3.4 L12,4.5 L14.5,7 Z";
    public const string Chat = "M3,5 H21 V16 H9 L4,20 V16 H3 Z";
    public const string ProfileLink = "M14,3 H21 V10 M21,3 L11,13 M19,14 V21 H3 V5 H10";
    public const string Separate = "M4,12 H20 M8,7 L3,12 L8,17 M16,7 L21,12 L16,17";
    public const string Drive = "M2,5 L22,5 L25,10 L25,21 L1,21 L1,10 Z M4,11 L22,11 L22,18 L4,18 Z M6,15 L8,15 L8,17 L6,17 Z M10,15 L12,15 L12,17 L10,17 Z";

    // Windows Friend Availability Colors (Converters.cs L124-125)
    public static readonly IBrush FriendPlayingBrush = new SolidColorBrush(Color.Parse("#5CC25F"));
    public static readonly IBrush FriendOnlineBrush = new SolidColorBrush(Color.Parse("#4FA3F7"));
    public static readonly IBrush FriendAwayBrush = new SolidColorBrush(Color.Parse("#E0A43A"));
    public static readonly IBrush FriendBusyBrush = new SolidColorBrush(Color.Parse("#E25C5C"));
    public static readonly IBrush FriendOfflineBrush = new SolidColorBrush(Color.Parse("#6E7684"));

    public static global::Avalonia.Controls.Shapes.Path CreateStroke(
        string data,
        double size,
        IBrush? stroke = null,
        double strokeThickness = 1.8,
        double opacity = 1.0)
    {
        var pad = Math.Ceiling(strokeThickness * 0.75);
        var inner = Math.Max(4, size - pad * 2);
        return new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = inner,
            Height = inner,
            Margin = new Thickness(pad),
            ClipToBounds = false,
            Stretch = Stretch.Uniform,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Opacity = opacity,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static global::Avalonia.Controls.Shapes.Path CreateStrokeBound(
        Control resourceHost,
        string data,
        double size,
        string brushResourceKey = "TextBrush",
        double strokeThickness = 1.8,
        double opacity = 1.0)
    {
        var path = CreateStroke(data, size, null, strokeThickness, opacity);
        path[!Shape.StrokeProperty] = resourceHost.GetResourceObservable(brushResourceKey).ToBinding();
        return path;
    }

    public static global::Avalonia.Controls.Shapes.Path CreateFill(
        string data,
        double size,
        IBrush? fill = null,
        double opacity = 1.0)
    {
        return new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Fill = fill,
            Opacity = opacity,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static global::Avalonia.Controls.Shapes.Path CreateFillBound(
        Control resourceHost,
        string data,
        double size,
        string brushResourceKey = "AccentBrush",
        double opacity = 1.0)
    {
        var path = CreateFill(data, size, null, opacity);
        path[!Shape.FillProperty] = resourceHost.GetResourceObservable(brushResourceKey).ToBinding();
        return path;
    }

    public static string SystemIconPath(string? systemIdOrName)
    {
        var s = (systemIdOrName ?? "").ToLowerInvariant();
        if (s.Contains("gb") || s.Contains("nds") || s.Contains("3ds") || s.Contains("psp") || s.Contains("vita")
            || s.Contains("game gear") || s.Contains("lynx") || s.Contains("wonderswan") || s.Contains("switch") || s.Contains("handheld"))
            return Handheld;
        if (s.Contains("ps1") || s.Contains("ps2") || s.Contains("ps3") || s.Contains("psx") || s.Contains("playstation")
            || s.Contains("dreamcast") || s.Contains("saturn") || s.Contains("gamecube") || s.Contains("wii")
            || s.Contains("xbox") || s.Contains("cd") || s.Contains("3do") || s.Contains("pc engine cd"))
            return Disc;
        if (s.Contains("arcade") || s.Contains("mame") || s.Contains("fba") || s.Contains("fbneo") || s.Contains("neogeo") || s.Contains("neo geo"))
            return Arcade;
        if (s.Contains("dos") || s.Contains("amiga") || s.Contains("c64") || s.Contains("msx") || s.Contains("zx")
            || s.Contains("atari st") || s.Contains("pc-98") || s.Contains("scumm") || s.Contains("computer"))
            return Computer;
        if (s.Contains("pico") || s.Contains("tic") || s.Contains("wasm") || s.Contains("fantasy"))
            return Fantasy;
        return Cartridge;
    }
}
