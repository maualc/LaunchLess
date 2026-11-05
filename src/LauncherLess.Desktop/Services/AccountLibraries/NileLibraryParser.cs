using System.Text.Json;

namespace LauncherLess.Desktop.Services.AccountLibraries;

public sealed record NileLibraryGame(string ProductId, string Title, string? CoverUrl = null);

public static class NileLibraryParser
{
    public static bool IsValidProductId(string? productId) => productId is { Length: > 0 and <= 256 }
        && productId[0] != '.' && !productId.Contains("..", StringComparison.Ordinal)
        && productId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    // Nile's library list --json is an array of entitlements with a product object.
    public static IReadOnlyList<NileLibraryGame> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16 * 1024 * 1024)
            throw new InvalidOperationException("La respuesta de biblioteca de Amazon no es válida.");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("La biblioteca de Amazon no contiene una lista válida.");
            var games = new List<NileLibraryGame>();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("product", out var product)
                    || product.ValueKind != JsonValueKind.Object
                    || !product.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                    || !product.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("La biblioteca de Amazon contiene un producto incompleto.");
                var productId = id.GetString()?.Trim() ?? "";
                var name = title.GetString()?.Trim() ?? "";
                // Nile uses product IDs as manifest filenames and CLI arguments.
                if (!IsValidProductId(productId) || name.Length == 0 || !identities.Add(productId))
                    throw new InvalidOperationException("La biblioteca de Amazon contiene productos incompletos o duplicados.");
                string? cover = null;
                if (product.TryGetProperty("productDetail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                {
                    if (detail.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                        cover = ReadHttps(details, "backgroundUrl2");
                    cover ??= ReadHttps(detail, "iconUrl");
                }
                games.Add(new(productId, name, cover));
            }
            return games;
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException("No se pudo leer la biblioteca de Amazon.", error);
        }
    }

    private static string? ReadHttps(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0 && uri.IsDefaultPort ? uri.AbsoluteUri : null;
    }
}
