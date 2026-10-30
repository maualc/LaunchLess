using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Authentication;

namespace LauncherLess.Desktop.Services.Authentication;

public sealed class SteamWebSessionValidation
{
    internal SteamWebSessionValidation(SteamWebSessionCandidate candidate, IReadOnlyList<SteamOwnedGame> games)
    {
        Candidate = candidate;
        Games = games;
    }

    public SteamWebSessionCandidate Candidate { get; }
    public IReadOnlyList<SteamOwnedGame> Games { get; }
    public int GameCount => Games.Count;
    public bool LibraryAvailable => true;
    public bool PlaytimeAvailable => true;
    public bool AchievementsAvailable => false;
    public StoreCapabilities Capabilities { get; } = new(
        new StoreCapability(StoreCapabilityState.Available, "La consulta de biblioteca devolvió una respuesta válida para esta cuenta."),
        new StoreCapability(StoreCapabilityState.Available, "La respuesta de biblioteca incluye tiempo jugado."),
        new StoreCapability(StoreCapabilityState.NotVerified, "Los endpoints de logros no se han probado con esta sesión web; usa la clave API avanzada."));
}

public sealed class SteamWebSessionService(SteamWebApiClient api)
{
    public async Task<SteamWebSessionValidation> VerifyAsync(SteamWebSessionCandidate candidate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var games = await api.GetOwnedGamesWithAccessTokenAsync(candidate.AuthorizationToken, candidate.AccountId, ct);
        return new SteamWebSessionValidation(candidate, games);
    }
}
