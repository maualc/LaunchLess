using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LauncherLess.Desktop.Presentation;

internal static class ConsoleComponents
{
    public static void StyleButton(Button button, bool modern, string legacyStyle = "SecondaryButton")
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleButton" : legacyStyle);
    }

    public static void StyleNavigationButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleNavigationButton" : "NavigationButton");
    }

    public static void StyleTopNavigationButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleTopNavigationButton" : "NavigationButton");
    }

    public static void StyleActionRow(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleActionRow" : "NavigationButton");
    }

    public static void StyleInfoRow(ContentControl row, bool modern)
    {
        if (modern) row.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleInfoRow");
    }

    public static void StyleCardButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleCardButton" : "NavigationButton");
    }

    public static void StylePrimaryButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsolePrimaryButton" : "PrimaryButton");
    }

    public static void StyleComboBox(ComboBox combo, bool modern)
    {
        if (modern) combo.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleComboBox");
    }

    public static void StyleTextBox(TextBox textBox, bool modern)
    {
        if (modern) textBox.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleTextBox");
        else textBox.ClearValue(FrameworkElement.StyleProperty);
    }

    public static void StyleAchievementList(ListBox list, bool modern)
    {
        if (modern) list.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleAchievementList");
    }

    public static void StyleFilterCheckBox(CheckBox checkBox, bool modern)
    {
        if (modern) checkBox.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleFilterCheckBox");
    }

    public static void StyleSurface(Border border, bool modern)
    {
        if (!modern) return;
        border.CornerRadius = new CornerRadius(0);
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleSectionSurface");
    }

    public static void StyleDetailSurface(Border border, bool modern)
    {
        if (!modern) return;
        border.CornerRadius = new CornerRadius(0);
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailSurface");
    }

    private const double ShadowDepth = 7;
    private const byte ShadowStrength = 115;
    private static readonly Brush ShadowTop = ShadowSide(new Point(0, 1), new Point(0, 0));
    private static readonly Brush ShadowBottom = ShadowSide(new Point(0, 0), new Point(0, 1));
    private static readonly Brush ShadowLeft = ShadowSide(new Point(1, 0), new Point(0, 0));
    private static readonly Brush ShadowRight = ShadowSide(new Point(0, 0), new Point(1, 0));
    private static readonly Brush ShadowTopLeft = ShadowCorner(new Point(1, 1));
    private static readonly Brush ShadowTopRight = ShadowCorner(new Point(0, 1));
    private static readonly Brush ShadowBottomLeft = ShadowCorner(new Point(1, 0));
    private static readonly Brush ShadowBottomRight = ShadowCorner(new Point(0, 0));

    private static GradientStopCollection ShadowStops() => new()
    {
        new(Color.FromArgb(ShadowStrength, 0, 0, 0), 0),
        new(Color.FromArgb((byte)(ShadowStrength * .42), 0, 0, 0), .35),
        new(Color.FromArgb((byte)(ShadowStrength * .12), 0, 0, 0), .7),
        new(Color.FromArgb(0, 0, 0, 0), 1)
    };

    // black at the card's edge, easing out to nothing a few pixels away
    private static Brush ShadowSide(Point from, Point to)
    {
        var brush = new LinearGradientBrush(ShadowStops(), from, to);
        brush.Freeze();
        return brush;
    }

    private static Brush ShadowCorner(Point center)
    {
        var brush = new RadialGradientBrush(ShadowStops()) { Center = center, GradientOrigin = center, RadiusX = 1, RadiusY = 1 };
        brush.Freeze();
        return brush;
    }

    // A card with a soft black shadow all around it, outside the card: it looks raised and keeps its shape against any
    // background. The shadow is a ring of gradients (cheap to draw, so a long row of cards stays smooth) that overflows the
    // card's bounds; the card itself is the second child.
    public static Grid Raise(FrameworkElement surface)
    {
        var host = new Grid();
        var ring = new Grid { Margin = new Thickness(-ShadowDepth), IsHitTestVisible = false };
        ring.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ShadowDepth) });
        ring.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ring.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ShadowDepth) });
        ring.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ShadowDepth) });
        ring.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        ring.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ShadowDepth) });
        void Piece(int column, int row, Brush fill)
        {
            var piece = new Rectangle { Fill = fill };
            Grid.SetColumn(piece, column);
            Grid.SetRow(piece, row);
            ring.Children.Add(piece);
        }
        Piece(0, 0, ShadowTopLeft);
        Piece(1, 0, ShadowTop);
        Piece(2, 0, ShadowTopRight);
        Piece(0, 1, ShadowLeft);
        Piece(2, 1, ShadowRight);
        Piece(0, 2, ShadowBottomLeft);
        Piece(1, 2, ShadowBottom);
        Piece(2, 2, ShadowBottomRight);
        host.Children.Add(ring);
        host.Children.Add(surface);
        return host;
    }

    public static Grid CreateRowContent(FrameworkElement leading, FrameworkElement main, FrameworkElement? trailing)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leading.VerticalAlignment = VerticalAlignment.Center;
        leading.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(leading, 0);
        grid.Children.Add(leading);
        main.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(main, 1);
        grid.Children.Add(main);
        if (trailing is not null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center;
            trailing.Margin = new Thickness(12, 0, 2, 0);
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        return grid;
    }
}
