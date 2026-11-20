using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

/// <summary>
/// The pictures shipped with the app as Console backgrounds. Each one is a style of <see cref="ConsoleAmbientBackground"/>
/// (<c>wallpaper-&lt;id&gt;</c>), so it is stored, chosen and drawn like the generated backgrounds.
/// </summary>
internal static class ConsoleWallpapers
{
    public const string Prefix = "wallpaper-";

    /// <summary>The six shown first in the profile look, then the rest.</summary>
    public static IReadOnlyList<string> Featured { get; } =
        ["kanagawa", "pink-camellia", "glacier-fjord", "misty-forest", "grey-mountains", "black-amber"];

    public static IReadOnlyList<string> All { get; } =
    [
        .. Featured,
        "alpine-night", "cobalt-surf", "pink-sea", "obsidian", "floating-ceramics", "basalt-cliffs", "sunset-dunes", "citrine-quartz"
    ];

    private static readonly Dictionary<(string Id, int Width), BitmapSource> Cache = new();

    public static string Style(string id) => Prefix + id;

    public static bool IsWallpaperStyle(string? style) =>
        style is not null && style.StartsWith(Prefix, StringComparison.Ordinal) && All.Contains(style[Prefix.Length..]);

    /// <summary>The name shown for a wallpaper style, in the language of the app.</summary>
    public static string Name(string style) => LocalizationService.TranslateKey("ConsoleWallpaper" + string.Concat(
        style[Prefix.Length..].Split('-').Select(part => char.ToUpperInvariant(part[0]) + part[1..])));

    /// <summary>The picture of a wallpaper style decoded no larger than needed for <paramref name="width"/> pixels.</summary>
    public static BitmapSource? Image(string style, double width)
    {
        if (!IsWallpaperStyle(style)) return null;
        var id = style[Prefix.Length..];
        // a few sizes only, so thumbnails, previews and the full screen each decode once
        var decode = width <= 360 ? 360 : width <= 1300 ? 1280 : 0;
        if (Cache.TryGetValue((id, decode), out var cached)) return cached;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/LauncherLess;component/Assets/Wallpapers/{id}.jpg", UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (decode > 0) image.DecodePixelWidth = decode;
            image.EndInit();
            image.Freeze();
            Cache[(id, decode)] = image;
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException) { return null; }
    }
}
