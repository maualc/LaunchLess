using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LaunchLess.Desktop.Presentation;

// The marks of the stores a game can come from, drawn from the SVG files of Assets/Connections.
internal static class StoreLogos
{
    private static readonly ConnectionLogoGeometryConverter Geometries = new();

    // The file (without extension) that holds a store's mark; the stores without one are written out by name.
    public static string? AssetFor(string? store) => store?.Trim().ToLowerInvariant() switch
    {
        "steam" => "steam",
        "epic" or "epic games" or "epic games store" => "epicgames",
        "gog" or "gog.com" => "gogdotcom",
        "ea" => "ea",
        "ubisoft" => "ubisoft",
        "rockstar" => "rockstargames",
        "battlenet" => "battledotnet",
        "xbox" or "microsoft store" or "pc game pass" => "xbox",
        "itch" or "itch.io" => "itchdotio",
        "playstation" or "playstation store" => "playstation",
        "humble" or "humble store" or "humble bundle" => "humblebundle",
        "green man gaming" or "gmg" => "greenmangaming",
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
