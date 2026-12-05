namespace LaunchLess.Desktop.Services;

public enum PerformanceHudPosition
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3
}

public enum PerformanceHudDetail
{
    Compact = 0,
    Full = 1
}

public sealed record PerformanceHudSettings(
    bool Enabled = false,
    PerformanceHudPosition Position = PerformanceHudPosition.TopRight,
    PerformanceHudDetail Detail = PerformanceHudDetail.Compact)
{
    public const string EnabledPreferenceKey = "overlay.hud.enabled";
    public const string PositionPreferenceKey = "overlay.hud.position";
    public const string DetailPreferenceKey = "overlay.hud.detail";

    public static PerformanceHudSettings Default { get; } = new();

    public static PerformanceHudPosition ParsePosition(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "topleft" => PerformanceHudPosition.TopLeft,
        "bottomleft" => PerformanceHudPosition.BottomLeft,
        "bottomright" => PerformanceHudPosition.BottomRight,
        _ => PerformanceHudPosition.TopRight
    };

    public static string ToPreferenceValue(PerformanceHudPosition pos) => pos switch
    {
        PerformanceHudPosition.TopLeft => "topLeft",
        PerformanceHudPosition.BottomLeft => "bottomLeft",
        PerformanceHudPosition.BottomRight => "bottomRight",
        _ => "topRight"
    };

    public static PerformanceHudDetail ParseDetail(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "full" => PerformanceHudDetail.Full,
        _ => PerformanceHudDetail.Compact
    };

    public static string ToPreferenceValue(PerformanceHudDetail detail) => detail switch
    {
        PerformanceHudDetail.Full => "full",
        _ => "compact"
    };

    public static PerformanceHudSettings FromPreferences(IReadOnlyDictionary<string, string>? prefs)
    {
        if (prefs is null) return Default;
        var enabled = string.Equals(prefs.GetValueOrDefault(EnabledPreferenceKey), "true", StringComparison.OrdinalIgnoreCase);
        var pos = ParsePosition(prefs.GetValueOrDefault(PositionPreferenceKey));
        var detail = ParseDetail(prefs.GetValueOrDefault(DetailPreferenceKey));
        return new PerformanceHudSettings(enabled, pos, detail);
    }
}
