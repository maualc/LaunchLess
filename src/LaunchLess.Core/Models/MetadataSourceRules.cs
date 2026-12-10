namespace LaunchLess.Desktop.Models;

public sealed record MetadataSourceRules(Dictionary<string, string[]> Pc, Dictionary<string, string[]> Emulation)
{
    public const string PreferenceKey = "library.metadataSources.v1";
    public static MetadataSourceRules Empty() => new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    public string[] GetOrder(bool emulated, string slot) =>
        (emulated ? Emulation : Pc).GetValueOrDefault(slot) ?? [];

    public static bool AllowsReplacement(IReadOnlyList<string> order, string incoming, string current, string? pin,
        bool hasValue, bool defaultAllows)
    {
        if (pin is not null)
            return string.Equals(pin, incoming, StringComparison.OrdinalIgnoreCase) || !hasValue;
        if (order.Count == 0) return defaultAllows;
        var incomingRank = Rank(order, incoming);
        return incomingRank < int.MaxValue && (!hasValue || incomingRank <= Rank(order, current));
    }

    private static int Rank(IReadOnlyList<string> order, string provider)
    {
        for (var index = 0; index < order.Count; index++)
            if (string.Equals(order[index], provider, StringComparison.OrdinalIgnoreCase)) return index;
        return int.MaxValue;
    }
}
