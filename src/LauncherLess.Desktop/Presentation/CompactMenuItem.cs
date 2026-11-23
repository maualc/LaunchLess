using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

internal sealed class CompactMenuItem : MenuItem
{
    private static readonly FontFamily IconFont = new("Segoe MDL2 Assets");

    public CompactMenuItem(string header, string glyph)
    {
        Header = header;
        Icon = new TextBlock
        {
            Text = glyph,
            FontFamily = IconFont,
            FontSize = 13,
            IsHitTestVisible = false
        };
        SetResourceReference(StyleProperty, "CompactContextMenuItem");
    }
}
