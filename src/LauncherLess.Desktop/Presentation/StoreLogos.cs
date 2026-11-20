using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

// The marks of the stores a game can come from, drawn from the SVG files of Assets/Connections.
internal static class StoreLogos
{
    private static readonly ConnectionLogoGeometryConverter Geometries = new();

    // The file (without extension) that holds a store's mark; the stores without one are written out by name.
    public static string? AssetFor(string store) => store switch
    {
        "Steam" => "steam",
        "Epic" => "epicgames",
        "GOG" => "gogdotcom",
        "EA" => "ea",
        "Ubisoft" => "ubisoft",
        "Rockstar" => "rockstargames",
        "BattleNet" => "battledotnet",
        "Xbox" => "xbox",
        "PlayStation" => "playstation",
        _ => null
    };

    public static FrameworkElement? Create(string store, double size, Brush fill)
    {
        if (AssetFor(store) is not { } asset
            || Geometries.Convert(asset, typeof(Geometry), null!, CultureInfo.InvariantCulture) is not Geometry geometry) return null;
        return new Viewbox
        {
            Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Path { Data = geometry, Fill = fill, Stretch = Stretch.Uniform }
        };
    }
}
