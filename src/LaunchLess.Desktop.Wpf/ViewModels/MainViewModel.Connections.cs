using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Authentication;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public Func<SteamWebSessionCandidate, CancellationToken, Task<SteamWebSessionValidation>>? RenewSteamSessionAsync { get; set; }

    private async Task<SteamSyncReport> SyncSteamWebLibraryAsync(SteamWebSessionCandidate session, CancellationToken ct, IProgress<int> progress)
    {
        try { return await _steam.SyncLibraryWithAccessTokenAsync(session.AuthorizationToken, session.AccountId, ct, progress); }
        catch (ProviderConnectionRequiredException) when (RenewSteamSessionAsync is not null)
        {
            var validation = await RenewSteamSessionAsync(session, ct);
            var current = await _steamWebSessions.GetAsync(ct);
            if (validation.Candidate.AccountId != session.AccountId || current?.AccountId != session.AccountId
                || current.ProfileId != session.ProfileId)
                throw new ProviderConnectionRequiredException("La cuenta de Steam cambió durante la sincronización. Vuelve a conectar Steam.");
            await _steamWebSessions.SaveAsync(validation, ct);
            return await _steam.ImportLibrarySnapshotAsync(validation.Games, session.AccountId, ct, progress);
        }
    }
    private bool _amazonLibrarySessionVerified;
    private bool _amazonNeedsReconnect;

    public async Task ActivateAmazonLibraryAsync(AccountLibrarySnapshot snapshot, byte[] protectedProfile, byte[]? expectedProfile, CancellationToken ct = default, bool restoreRemoved = true)
    {
        await _store.ApplyAmazonAccountLibraryIfUnchangedAsync(snapshot, protectedProfile, expectedProfile, ct, restoreRemoved);
        _amazonLibrarySessionVerified = true;
        _amazonNeedsReconnect = false;
        await RefreshAsync(ct, throwOnFailure: true);
        await RefreshConnectionCardsAsync(ct);
    }

    public async Task<int> SyncAmazonLibraryAsync(CancellationToken ct = default, bool restoreRemoved = true)
    {
        var account = await _store.GetStorefrontAccountAsync("Amazon", ct)
            ?? throw new ProviderConnectionRequiredException("Vuelve a conectar la cuenta de Amazon.");
        var candidate = await _store.GetDownloadEngineProfileAsync("Nile", ct)
            ?? throw new ProviderConnectionRequiredException("Vuelve a conectar la cuenta de Amazon.");
        try
        {
            var verifier = new NileCandidateVerifier(new DownloadEngineProfileHost(_store));
            var result = await verifier.VerifyProfileAsync(candidate, account.AccountId, account.Name, ct);
            try { await ActivateAmazonLibraryAsync(result.Snapshot, result.ProtectedProfile, candidate, ct, restoreRemoved); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(result.ProtectedProfile); }
            return result.Snapshot.Games.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _amazonLibrarySessionVerified = false;
            _amazonNeedsReconnect = true;
            throw new ProviderConnectionRequiredException("No se pudo abrir la sesión guardada de Amazon. Vuelve a conectar la cuenta.");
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
        var copyCounts = await _store.GetProviderCopyHealthCountsAsync(ct);
        var syncAttempts = await _store.GetLatestProviderSyncAttemptsAsync(ct);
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

        void UpdateCard(string provider, bool connected, bool needsReconnect, AccountLibrarySummary library)
        {
            var card = ConnectionCards.FirstOrDefault(item => item.Provider == provider);
            if (card is null) return;
            var counts = copyCounts.TryGetValue(provider, out var foundCounts)
                ? foundCounts
                : new Services.Storefronts.ProviderCopyCounts(0, library.ImportedGameCount, 0);
            syncAttempts.TryGetValue(provider, out var attempt);
            var health = Services.Storefronts.ConnectionHealthSnapshotBuilder.Build(
                provider,
                card.HasAccountLibraryCapability,
                connected,
                needsReconnect,
                card.IsBusy,
                library,
                counts,
                attempt);
            card.Update(connected, needsReconnect, library, health);
        }

        var steamConnected = IsSteamLibraryConnected && !SteamNeedsReconnect;
        var epicConnected = IsEpicConnected && !EpicNeedsReconnect;
        UpdateCard("Steam", steamConnected, SteamNeedsReconnect || !steamConnected && steamLibrary.IsActive, steamLibrary);
        UpdateCard("Epic", epicConnected, EpicNeedsReconnect || !epicConnected && epicLibrary.IsActive, epicLibrary);
        UpdateCard("GOG", _gogLibrarySessionVerified, _gogLibraryNeedsReconnect, gogLibrary);
        UpdateCard("Amazon", _amazonLibrarySessionVerified, _amazonNeedsReconnect || !_amazonLibrarySessionVerified && amazonLibrary.IsActive, amazonLibrary);
        foreach (var provider in WebSessionLibraryProviders)
        {
            var library = await _store.GetAccountLibrarySummaryAsync(provider, ct);
            var verified = _webLibraryVerified.GetValueOrDefault(provider);
            var reconnect = _webLibraryNeedsReconnect.GetValueOrDefault(provider);
            UpdateCard(provider, verified, reconnect, library);
        }
        UpdateConnectionFriendCounts();
    }
}
