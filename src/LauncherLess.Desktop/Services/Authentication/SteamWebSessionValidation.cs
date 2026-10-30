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
    public bool AchievementsAvailable => Candidate.AchievementsAvailable;
    public StoreCapabilities Capabilities => new(
        new StoreCapability(StoreCapabilityState.Available, "La consulta de biblioteca devolvió una respuesta válida para esta cuenta."),
        new StoreCapability(StoreCapabilityState.Available, "La respuesta de biblioteca incluye tiempo jugado."),
        AchievementsAvailable
            ? new StoreCapability(StoreCapabilityState.Available, "Steam Community confirmó una sesión autenticada de la misma cuenta para leer sus logros.")
            : new StoreCapability(StoreCapabilityState.NotVerified, "La biblioteca funciona, pero Steam Community no confirmó la sesión necesaria para leer logros."));

    internal SteamWebSessionValidation WithCandidate(SteamWebSessionCandidate candidate) => new(candidate, Games);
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
