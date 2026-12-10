using System.Text;

namespace LaunchLess.Desktop.Services;

public static class LaunchArguments
{
    public static IReadOnlyList<string> ForRom(string? arguments, string romPath)
    {
        var tokens = Tokenize(arguments);
        return tokens.Any(token => token.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
            ? tokens.Select(token => token.Replace("{rom}", romPath, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [.. tokens, romPath];
    }

    public static IReadOnlyList<string> Tokenize(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return [];
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var character in arguments)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(character))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(character);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
