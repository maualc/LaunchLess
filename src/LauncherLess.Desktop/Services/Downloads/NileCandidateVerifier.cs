using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.AccountLibraries;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Downloads;

internal sealed class NileCandidateVerifier(DownloadEngineProfileHost profiles)
{
    private readonly DownloadEngineProcessRunner _runner = new();

    public async Task<(AccountLibrarySnapshot Snapshot, byte[] ProtectedProfile)> VerifyAsync(NileRegistration registration, CancellationToken ct)
    {
        var candidate = NileProfileArchive.CreateProtectedCandidate(registration);
        try
        {
            return await VerifyProfileAsync(candidate, registration.AccountId, registration.DisplayName, ct);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(candidate); }
    }

    public Task<(AccountLibrarySnapshot Snapshot, byte[] ProtectedProfile)> VerifyProfileAsync(byte[] candidate,
        string accountId, string displayName, CancellationToken ct) => profiles.WithCandidateAsync(candidate, async directory =>
    {
        var profileDirectory = Path.Combine(directory, "nile");
        var syncMarker = Path.Combine(profileDirectory, "syncpoint.raw");
        var previousMarker = File.Exists(syncMarker) ? await File.ReadAllTextAsync(syncMarker, ct) : null;
        var exit = await _runner.RunAsync("Nile", ["library", "sync", "--force"], directory, ct: ct);
        if (exit != 0 || !File.Exists(syncMarker))
            throw new InvalidOperationException("Amazon no confirmó la biblioteca completa. Vuelve a intentarlo.");
        var marker = await File.ReadAllTextAsync(syncMarker, ct);
        if (string.IsNullOrWhiteSpace(marker) || string.Equals(marker, previousMarker, StringComparison.Ordinal))
            throw new InvalidOperationException("Amazon no confirmó una sincronización nueva. Vuelve a intentarlo.");
        using var accountJson = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(profileDirectory, "current_user.json"), ct));
        var account = accountJson.RootElement.GetProperty("user_id").GetString();
        if (!string.Equals(account, accountId, StringComparison.Ordinal))
            throw new InvalidOperationException("La cuenta de Amazon cambió durante la sincronización.");
        var output = new StringBuilder();
        exit = await _runner.RunAsync("Nile", ["library", "list", "--json"], directory, ct: ct, standardOutput: output);
        if (exit != 0) throw new InvalidOperationException("No se pudo leer la biblioteca de Amazon.");
        var games = NileLibraryParser.Parse(output.ToString())
            .Select(game => new AccountLibraryGame(game.ProductId, game.Title, "nile://launch/" + Uri.EscapeDataString(game.ProductId), CoverUrl: game.CoverUrl))
            .ToArray();
        return new AccountLibrarySnapshot("Amazon", accountId, displayName, games);
    }, ct);
}
