using System.Collections.Concurrent;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LaunchLess.Desktop.Models;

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
        var key = providerIdOrName.Trim().ToLowerInvariant();
        return key switch
        {
            "steam" or "steamstore" or "steam store" => "steam.svg",
            "epic" or "epicgames" or "epic games" or "epic games store" or "epic store" => "epicgames.svg",
            "gog" or "gogstore" or "gog.com" or "gog galaxy" => "gogdotcom.svg",
            "amazon" or "amazongames" or "amazon games" or "prime gaming" => "amazon-games.png",
            "battlenet" or "battle.net" or "blizzard" => "battledotnet.svg",
            "xbox" or "xboxgamepass" or "xbox game pass" or "xbox store" or "microsoft store" => "xbox.svg",
            "ea" or "eaapp" or "ea app" or "origin" => "ea.svg",
            "ubisoft" or "ubisoftconnect" or "ubisoft connect" or "ubisoft store" => "ubisoft.svg",
            "rockstar" or "rockstargames" or "rockstar games" => "rockstargames.svg",
            "itch" or "itchio" or "itch.io" => "itchdotio.svg",
            "humble" or "humblebundle" or "humble bundle" or "humble store" => "humblebundle.svg",
            "gmg" or "greenmangaming" or "green man gaming" => "greenmangaming.svg",
            "playstation" or "playstation store" or "psn" => "playstation.svg",
            "retroachievements" => ":trophy:",
            _ when key.Contains("steam", StringComparison.Ordinal) => "steam.svg",
            _ when key.Contains("epic", StringComparison.Ordinal) => "epicgames.svg",
            _ when key.Contains("gog", StringComparison.Ordinal) => "gogdotcom.svg",
            _ when key.Contains("xbox", StringComparison.Ordinal) => "xbox.svg",
            _ when key.Contains("playstation", StringComparison.Ordinal) => "playstation.svg",
            _ when key.Contains("ubisoft", StringComparison.Ordinal) => "ubisoft.svg",
            _ when key.Contains("rockstar", StringComparison.Ordinal) => "rockstargames.svg",
            _ when key.Contains("battle", StringComparison.Ordinal) => "battledotnet.svg",
            _ when key.Contains("amazon", StringComparison.Ordinal) => "amazon-games.png",
            _ when key.Contains("itch", StringComparison.Ordinal) => "itchdotio.svg",
            _ when key.Contains("humble", StringComparison.Ordinal) => "humblebundle.svg",
            _ when key.Contains("green man", StringComparison.Ordinal) => "greenmangaming.svg",
            _ => null
        };
    }

    public static bool HasIcon(string? providerIdOrName) => ResolveAssetFileName(providerIdOrName) is not null;

    /// <summary>
    /// Builds a horizontal row of crisp storefront icons for one or more store names
    /// (with tooltips and graceful text fallback for unknown/local stores).
    /// </summary>
    public static Control CreateStoreStrip(
        IEnumerable<string?> stores,
        double iconSize = 15,
        IBrush? tint = null,
        double spacing = 6)
    {
        var distinct = stores
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinct.Length == 0)
            return new StackPanel { Orientation = Orientation.Horizontal };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = spacing,
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        foreach (var store in distinct)
        {
            var label = GameCopy.StoreLabel(store);
            if (HasIcon(store))
            {
                var icon = Create(store, iconSize, tint);
                AutomationProperties.SetName(icon, label);
                panel.Children.Add(icon);
            }
            else
            {
                panel.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = Math.Max(11, iconSize - 2),
                    Foreground = tint ?? Brushes.Gray,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
        }
        return panel;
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
                ClipToBounds = false,
                Stretch = Stretch.Uniform
            };
            return new Viewbox
            {
                Width = size,
                Height = size,
                ClipToBounds = false,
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

/// <summary>
/// XAML-bindable storefront logo badge that renders the official SVG/PNG storefront icon
/// (Steam, Epic, GOG, Xbox, PlayStation, EA, Ubisoft, Battle.net, Rockstar, Amazon, itch.io, Humble, GMG)
/// with automatic theme tinting and tooltip, falling back to text only for stores without an icon.
/// </summary>
public sealed class StoreBadgeIcon : ContentControl
{
    public static readonly StyledProperty<string?> StoreProperty =
        AvaloniaProperty.Register<StoreBadgeIcon, string?>(nameof(Store));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<StoreBadgeIcon, double>(nameof(IconSize), 16d);

    public static readonly StyledProperty<IBrush?> TintProperty =
        AvaloniaProperty.Register<StoreBadgeIcon, IBrush?>(nameof(Tint));

    static StoreBadgeIcon()
    {
        StoreProperty.Changed.AddClassHandler<StoreBadgeIcon>((c, _) => c.RebuildIcon());
        IconSizeProperty.Changed.AddClassHandler<StoreBadgeIcon>((c, _) => c.RebuildIcon());
        TintProperty.Changed.AddClassHandler<StoreBadgeIcon>((c, _) => c.RebuildIcon());
    }

    public string? Store
    {
        get => GetValue(StoreProperty);
        set => SetValue(StoreProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public IBrush? Tint
    {
        get => GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebuildIcon();
    }

    private void RebuildIcon()
    {
        var store = Store;
        if (string.IsNullOrWhiteSpace(store))
        {
            Content = null;
            return;
        }

        var tint = Tint ?? AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush", "#E8ECF1");
        if (StorefrontIconView.HasIcon(store))
        {
            Content = StorefrontIconView.Create(store, IconSize, tint);
        }
        else
        {
            Content = new TextBlock
            {
                Text = store,
                FontSize = Math.Max(10, IconSize - 4),
                FontWeight = FontWeight.SemiBold,
                Foreground = tint,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        }
    }
}
