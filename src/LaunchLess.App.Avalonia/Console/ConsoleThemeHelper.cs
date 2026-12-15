using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Shared Windows-parity Console visual tokens, vector iconography, and modern 10-foot UI builders.
/// Keeps every Console screen aligned with Windows ControllerWindow's theme-reactive design language.
/// </summary>
internal static class ConsoleThemeHelper
{
    public static IBrush CanvasBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "CanvasBrush", "#101010");
    public static IBrush SurfaceBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "SurfaceBrush", "#1B1B1B");
    public static IBrush RaisedBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "RaisedBrush", "#262626");
    public static IBrush LineBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "LineBrush", "#333333");
    public static IBrush TextBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush", "#F2F2F2");
    public static IBrush MutedBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "MutedBrush", "#B3B3B3");
    public static IBrush AccentBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "AccentBrush", "#4A9EFF");
    public static IBrush AccentTextBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "AccentTextBrush", "#101010");
    public static IBrush SelectedBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "SelectedBrush", "#2E3440");
    public static IBrush HoverBrush => AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "HoverBrush", "#2A2A2E");

    public static readonly IBrush DiscountBgBrush = new SolidColorBrush(Color.Parse("#A8D891"));
    public static readonly IBrush DiscountFgBrush = new SolidColorBrush(Color.Parse("#142519"));
    public static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#67E48A"));
    public static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#F3B64B"));
    public static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#FF6B7A"));

    public static readonly IBrush PlatinumBrush = new SolidColorBrush(Color.Parse("#C8D9FF"));
    public static readonly IBrush GoldBrush = new SolidColorBrush(Color.Parse("#E8C46A"));
    public static readonly IBrush SilverBrush = new SolidColorBrush(Color.Parse("#C0C4CC"));
    public static readonly IBrush BronzeBrush = new SolidColorBrush(Color.Parse("#D79A70"));

    // Crisp vector icon paths matching Windows ControllerIcons
    public const string IconHome = "M4,12 L12,4 L20,12 M6,10.5 V20 H10.5 V14.5 H13.5 V20 H18 V10.5";
    public const string IconLibrary = "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z";
    public const string IconEmulation = "M5,7 H19 C22,7 23,10 23,14 C23,19 20,20 17,16 H7 C4,20 1,19 1,14 C1,10 2,7 5,7 Z M7,10 V14 M5,12 H9 M16,11 H16.1 M19,14 H19.1";
    public const string IconTrophy = "M7,4 H17 V10 C17,13 15,15 12,15 C9,15 7,13 7,10 Z M7,6 H4 V9 C4,10.5 5.2,11.5 7,11.5 M17,6 H20 V9 C20,10.5 18.8,11.5 17,11.5 M12,15 V19 M8,20 H16";
    public const string IconOffers = "M3,4 H12 L21,13 L13,21 L3,11 Z M7.5,8.5 H7.6";
    public const string IconStores = "M3,9 V21 H21 V9 M2,9 L4.5,3 H19.5 L22,9 Z M9,21 V14 H15 V21";
    public const string IconDownloads = "M12,3 V15 M7,10 L12,15 L17,10 M4,19 H20";
    public const string IconMedia = "M3,4 H21 V20 H3 Z M7,16 L11,11.5 L14,14.5 L17,10.5 L21,16 M8,8.5 H8.1";
    public const string IconBrowser = "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M2,12 H22 M12,2 C7,7 7,17 12,22 M12,2 C17,7 17,17 12,22";
    public const string IconSearch = "M10.5,3 A7.5,7.5 0 1 0 10.5,18 A7.5,7.5 0 1 0 10.5,3 Z M16,16 L21,21";
    public const string IconRefresh = "M19,8 A7.5,7.5 0 1 0 19.5,14 M19,3 V8 H14";
    public const string IconMenu = "M4,7 H20 M4,12 H20 M4,17 H20";
    public const string IconBack = "M15,5 L8,12 L15,19";
    public const string IconForward = "M9,5 L16,12 L9,19";
    public const string IconPlay = "M6,4 L20,12 L6,20 Z";
    public const string IconPause = "M6,4 H10 V20 H6 Z M14,4 H18 V20 H14 Z";
    public const string IconHeart = "M12,20.5 L10.6,19.2 C5.4,14.5 2,11.4 2,7.6 C2,4.5 4.4,2 7.5,2 C9.2,2 10.9,2.8 12,4.1 C13.1,2.8 14.8,2 16.5,2 C19.6,2 22,4.5 22,7.6 C22,11.4 18.6,14.5 13.4,19.2 Z";
    public const string IconSettings = "M12,8.5 A3.5,3.5 0 1 0 12,15.5 A3.5,3.5 0 1 0 12,8.5 Z M19.4,15 A1.65,1.65 0 0 0 19.73,16.82 L19.79,16.88 A2,2 0 1 1 16.96,19.71 L16.9,19.65 A1.65,1.65 0 0 0 15.08,19.32 A1.65,1.65 0 0 0 14.08,20.83 V21 A2,2 0 1 1 10.08,21 V20.91 A1.65,1.65 0 0 0 9,19.4 A1.65,1.65 0 0 0 7.18,19.73 L7.12,19.79 A2,2 0 1 1 4.29,16.96 L4.35,16.9 A1.65,1.65 0 0 0 4.68,15.08 A1.65,1.65 0 0 0 3.17,14.08 H3 A2,2 0 1 1 3,10.08 H3.09 A1.65,1.65 0 0 0 4.6,9 A1.65,1.65 0 0 0 4.27,7.18 L4.21,7.12 A2,2 0 1 1 7.04,4.29 L7.1,4.35 A1.65,1.65 0 0 0 8.92,4.68 H9 A1.65,1.65 0 0 0 9.92,3.17 V3 A2,2 0 1 1 13.92,3 V3.09 A1.65,1.65 0 0 0 14.92,4.6 A1.65,1.65 0 0 0 16.74,4.27 L16.8,4.21 A2,2 0 1 1 19.63,7.04 L19.57,7.1 A1.65,1.65 0 0 0 19.24,8.92 V9 A1.65,1.65 0 0 0 20.75,9.92 H21 A2,2 0 1 1 21,13.92 H20.91 A1.65,1.65 0 0 0 19.4,15 Z";
    public const string IconConnections = "M5,3 A3,3 0 1 1 5,9 A3,3 0 1 1 5,3 Z M19,3 A3,3 0 1 1 19,9 A3,3 0 1 1 19,3 Z M12,15 A3,3 0 1 1 12,21 A3,3 0 1 1 12,15 Z M8,8 L10,15 M16,8 L14,15 M8,6 H16";
    public const string IconProfile = "M12,12 A4.5,4.5 0 1 1 12,3 A4.5,4.5 0 1 1 12,12 Z M4,21 C4,16.5 7.5,14 12,14 C16.5,14 20,16.5 20,21";
    public const string IconFriends = "M9,11 A4,4 0 1 1 9,3 A4,4 0 1 1 9,11 Z M1,21 C1,16 4.5,13.5 9,13.5 C13.5,13.5 17,16 17,21 M16,3.3 A4,4 0 0 1 16,10.7 M19,13.8 C21.5,14.8 23,17.3 23,21";
    public const string IconSound = "M3,9 H7 L13,4 V20 L7,15 H3 Z M16.5,8.5 C18.2,10.3 18.2,13.7 16.5,15.5 M19.5,6 C22.5,9.2 22.5,14.8 19.5,18";
    public const string IconMute = "M3,9 H7 L13,4 V20 L7,15 H3 Z M16,9 L22,15 M22,9 L16,15";
    public const string IconMusic = "M9,18 V6 L20,3 V15 M9,18 A2.5,2.5 0 1 1 4,18 A2.5,2.5 0 1 1 9,18 M20,15 A2.5,2.5 0 1 1 15,15 A2.5,2.5 0 1 1 20,15";
    public const string IconDevice = "M3,5 H21 V17 H3 Z M8,21 H16 M12,17 V21";
    public const string IconPower = "M12,2 V11 M6.5,5.5 A8,8 0 1 0 17.5,5.5";
    public const string IconDesktop = "M4,4 H20 V16 H4 Z M9,20 H15 M12,16 V20";
    public const string IconKeyboard = "M2,6 H22 V18 H2 Z M5,10 H7 M9,10 H11 M13,10 H15 M17,10 H19 M7,14 H17";
    public const string IconExternal = "M14,3 H21 V10 M21,3 L11,13 M19,14 V21 H3 V5 H10";
    public const string IconPlus = "M12,4 V20 M4,12 H20";
    public const string IconClose = "M5,5 L19,19 M19,5 L5,19";
    public const string IconFilter = "M3,5 H21 L14,13 V19 L10,21 V13 Z";
    public const string IconSort = "M4,6 H20 M4,12 H15 M4,18 H10";
    public const string IconStar = "M12,2 L14.9,8.6 L22,9.3 L16.6,14 L18.2,21 L12,17.3 L5.8,21 L7.4,14 L2,9.3 L9.1,8.6 Z";
    public const string IconCheck = "M4,12 L9.5,17.5 L20,6.5";
    public const string IconActivity = "M3,13 H7 L10,5 L14,19 L17,13 H21";
    public const string IconNews = "M3,4 H17 V20 H3 Z M17,8 H21 V19 C21,19.6 20.6,20 20,20 H17 M6,8 H14 M6,12 H14 M6,16 H11";
    public const string IconSurprise = "M4,4 H20 V20 H4 Z M8.5,8.5 H8.6 M15.5,8.5 H15.6 M12,12 H12.1 M8.5,15.5 H8.6 M15.5,15.5 H15.6";
    public const string IconFolder = "M3,6 H9 L11,8 H21 V19 H3 Z";
    public const string IconCloud = "M7,18 H18 A4,4 0 0 0 18.5,10.1 A5.5,5.5 0 0 0 7.8,8.5 A4,4 0 0 0 7,18 Z";
    public const string IconAccessibility = "M12,4 A2,2 0 1 1 12,8 A2,2 0 1 1 12,4 Z M4,10 H20 M12,10 V15 M9,21 L12,15 L15,21";
    public const string IconPalette = "M12,3 A9,9 0 1 0 12,21 C13.5,21 14,20 14,19 C14,18 13.5,17.5 14.5,17 H16.5 A4.5,4.5 0 0 0 21,12.5 A9,9 0 0 0 12,3 Z";
    public const string IconEdit = "M3,17.5 L3,21 H6.5 L20,7.5 L16.5,4 Z M14.8,5.7 L18.3,9.2";
    public const string IconSwitchProfile = "M3,7 H21 M17,3 L21,7 L17,11 M21,17 H3 M7,13 L3,17 L7,21";
    public const string IconSpeedtest = "M4,18 A10,10 0 1 1 20,18 M12,14 L17,9 M12,14 A1.5,1.5 0 1 1 12,17 A1.5,1.5 0 1 1 12,14";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Geometry> ParsedIconGeometries =
        new(StringComparer.Ordinal);

    private static Geometry GetCachedGeometry(string data) =>
        ParsedIconGeometries.GetOrAdd(data, Geometry.Parse);

    public static global::Avalonia.Controls.Shapes.Path MakeIcon(
        string data,
        double size = 20,
        IBrush? stroke = null,
        double strokeThickness = 1.8,
        bool filled = false)
    {
        var brush = stroke ?? TextBrush;
        var pad = filled ? 0 : Math.Ceiling(strokeThickness * 0.75);
        var inner = Math.Max(4, size - pad * 2);
        return new global::Avalonia.Controls.Shapes.Path
        {
            Data = GetCachedGeometry(data),
            Width = inner,
            Height = inner,
            Margin = new Thickness(pad),
            ClipToBounds = false,
            Stretch = Stretch.Uniform,
            Stroke = filled ? null : brush,
            Fill = filled ? brush : null,
            StrokeThickness = filled ? 0 : strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>
    /// Creates a 24x24 viewBox-normalized vector icon so glyphs with different aspect ratios
    /// (e.g., Search, Refresh, Hamburger Menu) sit on the exact same optical center line.
    /// </summary>
    public static Viewbox MakeNormalizedIcon(
        string data,
        double size = 20,
        IBrush? stroke = null,
        double strokeThickness = 1.8,
        bool filled = false)
    {
        var brush = stroke ?? TextBrush;
        var path = new global::Avalonia.Controls.Shapes.Path
        {
            Data = GetCachedGeometry(data),
            Margin = new Thickness(0),
            ClipToBounds = false,
            Stroke = filled ? null : brush,
            Fill = filled ? brush : null,
            StrokeThickness = filled ? 0 : strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var canvas = new Canvas
        {
            Width = 24,
            Height = 24,
            ClipToBounds = false,
            Children = { path }
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = false,
            Child = canvas
        };
    }

    public static Border MakeSectionSurface(Control child, Thickness? padding = null, double cornerRadius = 0) => new()
    {
        Background = SurfaceBrush,
        BorderBrush = LineBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(cornerRadius),
        Padding = padding ?? new Thickness(20, 14),
        Child = child
    };

    public static Button MakeConsoleButton(
        string label,
        Action onClick,
        bool primary = false,
        string? iconData = null,
        double minHeight = 48,
        double fontSize = 16,
        double cornerRadius = 0)
    {
        var fg = primary ? AccentTextBrush : TextBrush;
        Control content;
        if (!string.IsNullOrWhiteSpace(iconData))
        {
            content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    MakeIcon(iconData, Math.Max(16, fontSize), fg, 1.8),
                    new TextBlock { Text = label, FontSize = fontSize, FontWeight = primary ? FontWeight.SemiBold : FontWeight.Medium, Foreground = fg, VerticalAlignment = VerticalAlignment.Center }
                }
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = label,
                FontSize = fontSize,
                FontWeight = primary ? FontWeight.SemiBold : FontWeight.Medium,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var btn = new Button
        {
            Content = content,
            MinHeight = minHeight,
            Padding = new Thickness(18, 8),
            CornerRadius = new CornerRadius(cornerRadius),
            Background = primary ? AccentBrush : RaisedBrush,
            BorderBrush = primary ? AccentBrush : LineBrush,
            BorderThickness = new Thickness(1),
            Foreground = fg,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        if (primary) btn.Classes.Add("accent");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public static Button MakeChipButton(string label, bool active, Action onClick, double fontSize = 15, double minHeight = 42)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = label,
                FontSize = fontSize,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = active ? AccentBrush : TextBrush,
                VerticalAlignment = VerticalAlignment.Center
            },
            MinHeight = minHeight,
            Padding = new Thickness(16, 6),
            CornerRadius = new CornerRadius(0),
            Background = active ? SelectedBrush : RaisedBrush,
            BorderBrush = active ? AccentBrush : LineBrush,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public static Button MakeIconOnlyButton(
        string iconData,
        string tooltip,
        Action onClick,
        double size = 48,
        double iconSize = 20,
        bool circular = false,
        IBrush? iconBrush = null)
    {
        var btn = new Button
        {
            Width = size,
            Height = size,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(circular ? size / 2 : 0),
            Background = RaisedBrush,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = MakeIcon(iconData, iconSize, iconBrush ?? TextBrush, 1.8)
        };
        ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>
    /// Windows ControllerWindow.Settings.cs big-picture full-width setting row (72-92px tall,
    /// leading 48px icon column, 22px title + 15px description, trailing checkbox/value/chevron, 1px divider).
    /// </summary>
    public static Border MakeBigPictureSettingRow(
        string iconData,
        string title,
        string? description,
        Control trailing,
        Action? onClick = null)
    {
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 21,
            FontWeight = FontWeight.Normal,
            Foreground = TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 3,
            Children = { titleBlock }
        };
        if (!string.IsNullOrWhiteSpace(description))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 15,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("48,*,Auto"),
            ColumnSpacing = 14,
            MinHeight = string.IsNullOrWhiteSpace(description) ? 68 : 84
        };
        var icon = MakeIcon(iconData, 24, TextBrush, 1.8);
        rowGrid.Children.Add(icon);
        Grid.SetColumn(textStack, 1);
        rowGrid.Children.Add(textStack);
        trailing.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(trailing, 2);
        rowGrid.Children.Add(trailing);

        var wrapper = new StackPanel { Spacing = 0 };
        if (onClick is not null)
        {
            var btn = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(16, 10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = rowGrid
            };
            btn.Click += (_, _) => onClick();
            wrapper.Children.Add(btn);
        }
        else
        {
            wrapper.Children.Add(new Border
            {
                Padding = new Thickness(16, 10),
                Child = rowGrid
            });
        }

        wrapper.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(62, 0, 0, 0),
            Background = LineBrush,
            Opacity = 0.7
        });

        return new Border { Child = wrapper };
    }

    public static Control MakeToggleCheckBadge(bool isChecked) => new Border
    {
        Width = 30,
        Height = 30,
        CornerRadius = new CornerRadius(2),
        Background = CanvasBrush,
        BorderBrush = isChecked ? AccentBrush : TextBrush,
        BorderThickness = new Thickness(2),
        Child = isChecked ? MakeIcon(IconCheck, 18, AccentBrush, 2.4) : null
    };

    public static Control MakeValueChevron(string valueText) => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 10,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new TextBlock
            {
                Text = valueText,
                FontSize = 18,
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            },
            MakeIcon(IconForward, 18, MutedBrush, 2.0)
        }
    };

    public static Border MakeStatusPill(string text, IBrush? fg = null, IBrush? bg = null) => new()
    {
        Background = bg ?? RaisedBrush,
        BorderBrush = LineBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(3),
        Padding = new Thickness(8, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = fg ?? MutedBrush
        }
    };
}
