using LaunchLess.Desktop.Models.Epic;

namespace LaunchLess.Desktop.Services.Epic;

public interface IEpicSessionStore
{
    Task SaveAsync(EpicSession session, CancellationToken ct = default);
    Task<EpicSession?> LoadAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
}

public sealed class EpicSessionManager(EpicApiClient api, IEpicSessionStore store) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EpicSession? _session;
    private static EpicSession Clone(EpicSession session) => new()
    {
        AccountId = session.AccountId,
        DisplayName = session.DisplayName,
        AccessToken = session.AccessToken,
        RefreshToken = session.RefreshToken,
        ExpiresAtUtc = session.ExpiresAtUtc,
        RefreshExpiresAtUtc = session.RefreshExpiresAtUtc
    };
    public async Task InvalidateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { _session = null; }
        finally { _gate.Release(); }
    }
    public async Task SaveAsync(EpicSession session, CancellationToken ct = default)
    {
        var copy = Clone(session);
        await _gate.WaitAsync(ct);
        try { await store.SaveAsync(copy, ct); _session = copy; }
        finally { _gate.Release(); }
    }
    public async Task<EpicSession?> GetCurrentWithoutRenewalAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _session ??= await store.LoadAsync(ct);
            return _session is null ? null : Clone(_session);
        }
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
            return Clone(_session);
        }
        finally { _gate.Release(); }
    }
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { _session = null; await store.DisconnectAsync(CancellationToken.None); }
        finally { _gate.Release(); }
    }

    internal async Task SaveEngineRefreshAsync(EpicSession original, EpicSession refreshed)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _session ??= await store.LoadAsync().ConfigureAwait(false);
            if (_session is null || _session.AccountId != original.AccountId || refreshed.AccountId != original.AccountId
                || _session.RefreshToken != original.RefreshToken) return;
            await store.SaveAsync(refreshed).ConfigureAwait(false);
            _session = Clone(refreshed);
        }
        finally { _gate.Release(); }
    }
    public void Dispose() => _gate.Dispose();
}
