using System.Collections.Concurrent;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Renders bundled storefront vector SVGs (<c>Assets/Connections/*.svg</c>) and PNGs
/// (<c>amazon-games.png</c>) directly in Avalonia using native vector geometries so icons
/// stay razor-sharp at every DPI and adapt automatically to light and dark themes.
/// </summary>
internal static class StorefrontIconView
{
    private const string AssetPrefix = "avares://LaunchLess.App.Avalonia/Assets/Connections/";

    // Crisp vector trophy glyph for RetroAchievements (24x24 viewBox).
    private const string RetroAchievementsTrophyPath =
        "M19 5h-2V3H7v2H5c-1.1 0-2 .9-2 2v1c0 2.55 1.92 4.63 4.39 4.94.63 1.5 1.98 2.63 3.61 2.96V19H7v2h10v-2h-4v-3.1c1.63-.33 2.98-1.46 3.61-2.96C19.08 12.63 21 10.55 21 8V7c0-1.1-.9-2-2-2zM5 8V7h2v3.82C5.84 10.4 5 9.3 5 8zm14 0c0 1.3-.84 2.4-2 2.82V7h2v1z";

    private static readonly ConcurrentDictionary<string, string?> SvgPathCache = new(StringComparer.OrdinalIgnoreCase);

    public static string? ResolveAssetFileName(string? providerIdOrName)
    {
        if (string.IsNullOrWhiteSpace(providerIdOrName)) return null;
        return providerIdOrName.Trim().ToLowerInvariant() switch
        {
            "steam" or "steamstore" => "steam.svg",
            "epic" or "epicgames" or "epic games" => "epicgames.svg",
            "gog" or "gogstore" or "gog.com" => "gogdotcom.svg",
            "amazon" or "amazongames" or "amazon games" => "amazon-games.png",
            "battlenet" or "battle.net" or "blizzard" => "battledotnet.svg",
            "xbox" or "xboxgamepass" => "xbox.svg",
            "ea" or "eaapp" or "ea app" => "ea.svg",
            "ubisoft" or "ubisoftconnect" or "ubisoft connect" => "ubisoft.svg",
            "rockstar" or "rockstargames" or "rockstar games" => "rockstargames.svg",
            "itch" or "itchio" or "itch.io" => "itchdotio.svg",
            "humble" or "humblebundle" or "humble bundle" => "humblebundle.svg",
            "gmg" or "greenmangaming" or "green man gaming" => "greenmangaming.svg",
            "playstation" or "psn" => "playstation.svg",
            "retroachievements" => ":trophy:",
            _ => null
        };
    }

    public static Control Create(string? providerIdOrName, double size = 20, IBrush? tint = null)
    {
        var asset = ResolveAssetFileName(providerIdOrName);
        if (asset == ":trophy:")
            return CreateVectorIcon(RetroAchievementsTrophyPath, size, tint);

        if (asset is not null && asset.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            var bitmap = TryLoadBitmap(asset);
            if (bitmap is not null)
            {
                return new Image
                {
                    Source = bitmap,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
        }
        else if (asset is not null && asset.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            var pathData = TryLoadSvgPathData(asset);
            if (!string.IsNullOrWhiteSpace(pathData))
                return CreateVectorIcon(pathData, size, tint);
        }

        // Clean monogram badge fallback when a provider has no bundled asset.
        var initial = string.IsNullOrWhiteSpace(providerIdOrName)
            ? "?"
            : providerIdOrName.Trim()[0].ToString().ToUpperInvariant();
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(4),
            Background = tint ?? Brushes.Gray,
            Opacity = 0.85,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = initial,
                FontSize = Math.Max(10, size * 0.55),
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    internal static string? TryLoadSvgPathData(string svgFileName)
    {
        return SvgPathCache.GetOrAdd(svgFileName, static name =>
        {
            try
            {
                var uri = new Uri(AssetPrefix + name);
                if (!AssetLoader.Exists(uri)) return null;
                using var stream = AssetLoader.Open(uri);
                var doc = XDocument.Load(stream);
                var paths = doc.Descendants()
                    .Where(e => string.Equals(e.Name.LocalName, "path", StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Attribute("d")?.Value)
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .ToArray();
                return paths.Length == 0 ? null : string.Join(" ", paths);
            }
            catch
            {
                return null;
            }
        });
    }

    private static Bitmap? TryLoadBitmap(string pngFileName)
    {
        try
        {
            var uri = new Uri(AssetPrefix + pngFileName);
            if (!AssetLoader.Exists(uri)) return null;
            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static Control CreateVectorIcon(string pathData, double size, IBrush? tint)
    {
        try
        {
            var geometry = Geometry.Parse(pathData);
            var shape = new global::Avalonia.Controls.Shapes.Path
            {
                Data = geometry,
                Fill = tint ?? Brushes.White,
                Stretch = Stretch.Uniform
            };
            return new Viewbox
            {
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Child = shape
            };
        }
        catch
        {
            return new Border { Width = size, Height = size };
        }
    }
}
