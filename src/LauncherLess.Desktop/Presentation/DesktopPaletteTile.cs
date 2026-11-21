using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

/// <summary>
/// A palette to choose on the desktop, drawn as Console draws its palettes: three surface stripes, a sample of its text and a dot of
/// its accent, with the name below. The chosen one has an accent frame.
/// </summary>
internal sealed class DesktopPaletteTile : Button
{
    public const double FaceWidth = 120, FaceHeight = 40;

    private static readonly Lazy<ControlTemplate> Chrome = new(() => (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Border x:Name="Chrome" Background="Transparent" BorderBrush="Transparent"
                  BorderThickness="1" CornerRadius="6" Padding="{TemplateBinding Padding}">
            <ContentPresenter />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Chrome" Property="Background" Value="{DynamicResource HoverBrush}" /></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Chrome" Property="BorderBrush" Value="{DynamicResource AccentBrush}" /></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.45" /></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """));

    private readonly Border _face;
    private readonly Grid _stripes = new();
    private readonly TextBlock _sample = new() { Text = "Aa", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0) };
    private readonly Ellipse _dot = new() { Width = 13, Height = 13, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _caption;

    public DesktopPaletteTile(DesktopPalette palette, IReadOnlyList<string> colors, string accent)
    {
        Palette = palette;
        Template = Chrome.Value;
        FocusVisualStyle = null;
        Cursor = System.Windows.Input.Cursors.Hand;
        Padding = new Thickness(4);
        Margin = new Thickness(0, 0, 6, 6);
        for (var index = 0; index < 3; index++) _stripes.ColumnDefinitions.Add(new ColumnDefinition());
        _face = new Border
        {
            Width = FaceWidth, Height = FaceHeight, CornerRadius = new CornerRadius(5), ClipToBounds = true,
            BorderThickness = new Thickness(1), Child = _stripes
        };
        _face.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _caption = new TextBlock
        {
            Text = palette.Name, FontSize = 12, MaxWidth = FaceWidth, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0)
        };
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var content = new StackPanel();
        content.Children.Add(_face);
        content.Children.Add(_caption);
        Content = content;
        ToolTip = palette.Name;
        AutomationProperties.SetName(this, palette.Name);
        Paint(colors, accent);
    }

    public DesktopPalette Palette { get; }

    /// <summary>Draws the face with these colours (a palette that is being edited changes them).</summary>
    public void Paint(IReadOnlyList<string> colors, string accent)
    {
        _stripes.Children.Clear();
        var column = 0;
        foreach (var index in new[] { 0, 2, 3 })
        {
            var stripe = new Border { Background = Brush(colors[index]) };
            Grid.SetColumn(stripe, column++);
            _stripes.Children.Add(stripe);
        }
        _sample.Foreground = Brush(colors[5]);
        Grid.SetColumnSpan(_sample, 2);
        _stripes.Children.Add(_sample);
        _dot.Fill = Brush(accent);
        Grid.SetColumn(_dot, 2);
        _stripes.Children.Add(_dot);
    }

    public bool IsChosen
    {
        set
        {
            _face.BorderThickness = new Thickness(value ? 2 : 1);
            _face.SetResourceReference(Border.BorderBrushProperty, value ? "AccentBrush" : "LineBrush");
            _caption.FontWeight = value ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(this, value ? LocalizationService.TranslateKey("DesktopPaletteChosen") : "");
        }
    }

    public static SolidColorBrush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
