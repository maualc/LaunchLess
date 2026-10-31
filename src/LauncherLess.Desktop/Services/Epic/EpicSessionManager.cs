using LauncherLess.Desktop.Models.Epic;

namespace LauncherLess.Desktop.Services.Epic;

public sealed class EpicSessionManager(EpicApiClient api, EpicSessionStore store)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EpicSession? _session;
    public async Task InvalidateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { _session = null; }
        finally { _gate.Release(); }
    }
    public async Task SaveAsync(EpicSession session, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await store.SaveAsync(session, ct); _session = session; }
        finally { _gate.Release(); }
    }
    public async Task<EpicSession> GetValidAsync(bool forceRenewal = false, CancellationToken ct = default, string? rejectedAccessToken = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _session ??= await store.LoadAsync(ct);
            if (_session is null) throw new EpicApiException(EpicFailure.Authentication, "Conecta tu cuenta de Epic desde Conexiones.");
            if (forceRenewal && rejectedAccessToken is not null && _session.AccessToken != rejectedAccessToken) forceRenewal = false;
            if (forceRenewal || _session.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                if (_session.RefreshExpiresAtUtc <= DateTimeOffset.UtcNow) throw new EpicApiException(EpicFailure.Authentication, "La sesión de Epic ha caducado. Vuelve a conectar la cuenta.");
                var received = await api.RenewSessionAsync(_session.RefreshToken, ct);
                var renewed = new EpicSession { AccountId=received.AccountId, DisplayName=string.IsNullOrWhiteSpace(received.DisplayName)?_session.DisplayName:received.DisplayName,
                    AccessToken=received.AccessToken,RefreshToken=received.RefreshToken,ExpiresAtUtc=received.ExpiresAtUtc,RefreshExpiresAtUtc=received.RefreshExpiresAtUtc };
                if (renewed.AccountId != _session.AccountId) throw new EpicApiException(EpicFailure.Authentication, "La sesión renovada no corresponde a la cuenta conectada.");
                // Once the server rotates a refresh token, saving it must survive user cancellation.
                await store.SaveAsync(renewed, CancellationToken.None);
                _session = renewed;
            }
            return _session;
        }
        finally { _gate.Release(); }
    }
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await store.DisconnectAsync(ct); _session = null; }
        finally { _gate.Release(); }
    }
}
