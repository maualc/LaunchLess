using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;

namespace LaunchLess.Desktop.Services.Epic;

internal static class EpicSessionPayload
{
    public const string Scope = "EpicSession/v1";

    public static byte[] Serialize(EpicSession session) => JsonSerializer.SerializeToUtf8Bytes(new EpicSession
    {
        AccountId = session.AccountId, DisplayName = session.DisplayName, RefreshToken = session.RefreshToken,
        AccessToken = "", ExpiresAtUtc = DateTimeOffset.MinValue, RefreshExpiresAtUtc = session.RefreshExpiresAtUtc
    });

    public static EpicSession Deserialize(byte[] plaintext) =>
        JsonSerializer.Deserialize<EpicSession>(plaintext) ?? throw new CryptographicException("Sesión Epic no válida.");
}

public sealed class ProtectedEpicSessionStore(LibraryStore library, ISecretProtector protection) : IEpicSessionStore
{
    public async Task SaveAsync(EpicSession session, CancellationToken ct = default)
    {
        var plaintext = EpicSessionPayload.Serialize(session);
        try
        {
            var ciphertext = await protection.ProtectAsync(plaintext, EpicSessionPayload.Scope, ct).ConfigureAwait(false);
            await library.SaveEpicSessionAsync(session, ciphertext, ct).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public async Task<EpicSession?> LoadAsync(CancellationToken ct = default)
    {
        if (await library.GetEpicSessionAsync(ct).ConfigureAwait(false) is not { } saved) return null;
        try
        {
            var plaintext = await protection.UnprotectAsync(saved.Session, EpicSessionPayload.Scope, ct).ConfigureAwait(false);
            try
            {
                var session = EpicSessionPayload.Deserialize(plaintext);
                return session.AccountId == saved.Account.ExternalId && !string.IsNullOrEmpty(session.RefreshToken) ? session : null;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception error) when (error is CryptographicException or JsonException) { return null; }
    }

    public Task DisconnectAsync(CancellationToken ct = default) => library.DisconnectEpicAsync(ct);
}
