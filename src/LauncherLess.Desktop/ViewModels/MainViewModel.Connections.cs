using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Downloads;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private bool _amazonLibrarySessionVerified;
    private bool _amazonNeedsReconnect;

    public async Task ActivateAmazonLibraryAsync(AccountLibrarySnapshot snapshot, byte[] protectedProfile, byte[]? expectedProfile, CancellationToken ct = default)
    {
        await _store.ApplyAmazonAccountLibraryIfUnchangedAsync(snapshot, protectedProfile, expectedProfile, ct);
        _amazonLibrarySessionVerified = true;
        _amazonNeedsReconnect = false;
        await RefreshAsync(ct);
        await RefreshConnectionCardsAsync(ct);
    }

    public async Task<int> SyncAmazonLibraryAsync(CancellationToken ct = default)
    {
        var account = await _store.GetStorefrontAccountAsync("Amazon", ct)
            ?? throw new InvalidOperationException("Vuelve a conectar la cuenta de Amazon.");
        var candidate = await _store.GetDownloadEngineProfileAsync("Nile", ct)
            ?? throw new InvalidOperationException("Vuelve a conectar la cuenta de Amazon.");
        try
        {
            var verifier = new NileCandidateVerifier(new DownloadEngineProfileHost(_store));
            var result = await verifier.VerifyProfileAsync(candidate, account.AccountId, account.Name, ct);
            try { await ActivateAmazonLibraryAsync(result.Snapshot, result.ProtectedProfile, candidate, ct); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(result.ProtectedProfile); }
            return result.Snapshot.Games.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _amazonLibrarySessionVerified = false;
            _amazonNeedsReconnect = true;
            throw new InvalidOperationException("No se pudo abrir la sesión guardada de Amazon. Vuelve a conectar la cuenta.");
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(candidate); }
    }

    public async Task DisconnectAmazonLibraryAsync(CancellationToken ct = default)
    {
        await _downloads.DisconnectAmazonAsync(ct);
        _amazonLibrarySessionVerified = false;
        _amazonNeedsReconnect = false;
        await RefreshConnectionCardsAsync(ct);
    }

    public async Task RefreshConnectionCardsAsync(CancellationToken ct = default)
    {
        var steamLibrary = await _store.GetAccountLibrarySummaryAsync("Steam", ct);
        var epicLibrary = await _store.GetAccountLibrarySummaryAsync("Epic", ct);
        var gogLibrary = await _store.GetAccountLibrarySummaryAsync("GOG", ct);
        var amazonLibrary = await _store.GetAccountLibrarySummaryAsync("Amazon", ct);
        if (!_amazonNeedsReconnect && !_amazonLibrarySessionVerified && amazonLibrary.IsActive && amazonLibrary.HasImportedLibrary)
        {
            var active = await _store.GetActiveProviderAccountExternalIdAsync("Amazon", ct);
            var profileAccount = await _store.GetDownloadEngineProfileAccountIdAsync("Nile", ct);
            _amazonLibrarySessionVerified = !string.IsNullOrWhiteSpace(active) && string.Equals(active, profileAccount, StringComparison.Ordinal);
        }
        var steamConnected = IsSteamLibraryConnected && !SteamNeedsReconnect;
        var epicConnected = IsEpicConnected && !EpicNeedsReconnect;
        ConnectionCards.First(card => card.Provider == "Steam")
            .Update(steamConnected, SteamNeedsReconnect || !steamConnected && steamLibrary.IsActive, steamLibrary);
        ConnectionCards.First(card => card.Provider == "Epic")
            .Update(epicConnected, EpicNeedsReconnect || !epicConnected && epicLibrary.IsActive, epicLibrary);
        ConnectionCards.First(card => card.Provider == "GOG")
            .Update(_gogLibrarySessionVerified, _gogLibraryNeedsReconnect, gogLibrary);
        ConnectionCards.First(card => card.Provider == "Amazon")
            .Update(_amazonLibrarySessionVerified, _amazonNeedsReconnect || !_amazonLibrarySessionVerified && amazonLibrary.IsActive, amazonLibrary);
    }
}
