using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;

namespace LaunchLess.Desktop.Services.Downloads;

internal static class NileLibraryVerifier
{
    public static async Task<AccountLibrarySnapshot> ReadAsync(DownloadEngineProcessRunner runner, string directory,
        string accountId, string displayName, CancellationToken ct)
    {
        var marker = Path.Combine(directory, "nile", "syncpoint.raw");
        var before = File.Exists(marker) ? await File.ReadAllTextAsync(marker, ct) : null;
        var exit = await runner.RunAsync("Nile", ["library", "sync", "--force"], directory, ct: ct);
        var after = File.Exists(marker) ? await File.ReadAllTextAsync(marker, ct) : null;
        if (exit != 0 || string.IsNullOrWhiteSpace(after) || after == before)
            throw new InvalidOperationException("Amazon no confirmó una sincronización nueva. Vuelve a intentarlo.");
        if (await ReadAccountIdAsync(directory, ct) != accountId)
            throw new InvalidOperationException("La cuenta de Amazon cambió durante la sincronización.");
        var output = new StringBuilder();
        if (await runner.RunAsync("Nile", ["library", "list", "--json"], directory, ct: ct, standardOutput: output) != 0)
            throw new InvalidOperationException("No se pudo leer la biblioteca de Amazon.");
        var games = NileLibraryParser.Parse(output.ToString()).Select(game => new AccountLibraryGame(
            game.ProductId, game.Title, "nile://launch/" + Uri.EscapeDataString(game.ProductId), CoverUrl: game.CoverUrl)).ToArray();
        return new("Amazon", accountId, displayName, games);
    }

    public static async Task<string?> ReadAccountIdAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, "nile", "current_user.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement.TryGetProperty("user_id", out var account) && account.ValueKind == JsonValueKind.String
            ? account.GetString() : null;
    }
}
