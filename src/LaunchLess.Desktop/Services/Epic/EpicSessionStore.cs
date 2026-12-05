using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Epic;

public sealed class EpicSessionStore(LibraryStore store) : IEpicSessionStore
{
    public Task SaveAsync(EpicSession session, CancellationToken ct = default) => store.SaveEpicSessionAsync(session, EpicSessionProtector.Protect(session), ct);
    public async Task<EpicSession?> LoadAsync(CancellationToken ct = default)
    {
        var stored = await store.GetEpicSessionAsync(ct);
        if (stored is null) return null;
        try
        {
            var session = EpicSessionProtector.Unprotect(stored.Value.Session);
            if (session.AccountId != stored.Value.Account.ExternalId) throw new CryptographicException();
            return session;
        }
        catch (Exception exception) when (exception is CryptographicException or System.Text.Json.JsonException)
        {
            throw new EpicApiException(EpicFailure.Authentication, "La sesión de Epic guardada no se puede abrir. Conecta de nuevo la cuenta; tus juegos se conservan.");
        }
    }
    public Task DisconnectAsync(CancellationToken ct = default) => store.DisconnectEpicAsync(ct);
}
