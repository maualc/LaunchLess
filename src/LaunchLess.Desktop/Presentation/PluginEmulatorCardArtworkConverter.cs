using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using LaunchLess.Desktop.Services.Plugins;

namespace LaunchLess.Desktop.Presentation;

public sealed class PluginEmulatorCardArtworkConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ResolvedPluginEmulatorEntry entry ? ForEntry(entry) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static PluginEmulatorCardArtwork ForEntry(ResolvedPluginEmulatorEntry entry)
    {
        var accent = ParseHexColor(entry.AccentColorHex, Color.FromRgb(0x87, 0x9F, 0xC4));
        var shade = Color.FromRgb(
            (byte)(18 + accent.R * 0.39),
            (byte)(22 + accent.G * 0.39),
            (byte)(29 + accent.B * 0.39));
        IReadOnlyList<string> logoSources = string.IsNullOrWhiteSpace(entry.LogoUrl) ? [] : [entry.LogoUrl];
        return new PluginEmulatorCardArtwork(accent, shade, entry.ConsoleLogoPath, logoSources);
    }

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#")) span = span[1..];
        if (span.Length != 6) return fallback;
        if (uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
        return fallback;
    }
}

internal sealed record PluginEmulatorCardArtwork(Color Accent, Color Shade, string? ConsoleLogoPath, IReadOnlyList<string> LogoSources);
