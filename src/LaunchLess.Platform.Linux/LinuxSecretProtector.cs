using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxSecretMigrationReport(
    bool KeyringAvailable,
    int MigratedCount,
    int FailedCount,
    bool FallbackKeyRemoved);

[SupportedOSPlatform("linux")]
public sealed class LinuxSecretProtector : ISecretProtector
{
    private const byte Keyring = 1;
    private const byte LocalFile = 2;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 5;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    private static readonly IReadOnlyDictionary<string, string> KnownPreferenceScopes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["account.itch.apiKey.protected"] = "ItchApiKey/v1",
            ["achievements.retroachievements.apiKey.protected"] = "RetroAchievementsCredential/v1",
            ["offers.isThereAnyDeal.protected"] = "IsThereAnyDealApiKey/v1",
            ["metadata.screenscraper.password.protected"] = "ScreenScraperCredential/v1",
            ["metadata.screenscraper.devPassword.protected"] = "ScreenScraperCredential/v1",
            ["metadata.thegamesdb.apiKey.protected"] = "TheGamesDbCredential/v1",
            ["xbox.accountSession.protected.v1"] = "XboxAccountSession/v1",
            ["ubisoft.webSession.protected.v1"] = "UbisoftWebSession/v1",
            ["battlenet.webSession.protected.v1"] = "BattleNetWebSession/v1",
            ["steam.webSession.protected"] = "SteamWebSession/v1",
            ["steam.webSession.protected.v1"] = "SteamWebSession/v1",
            ["steam.apiKey.protected"] = "SteamCredential/v1",
            ["rockstar.webSession.protected.v1"] = "RockstarWebSession/v1",
            ["ea.webSession.protected.v1"] = "EaWebSession/v1"
        };

    private static readonly string[] KnownDownloadEngines = ["Legendary", "Gogdl", "Nile"];

    private readonly string _keyDirectory;
    private readonly LinuxSecretService? _keyring;
    private volatile bool _lastUsedLocalFallback;

    public bool LastProtectionUsedLocalFallback => _lastUsedLocalFallback;
    public bool HasLocalFallbackKey => File.Exists(Path.Combine(_keyDirectory, "master-key"));

    public static bool IsProtectedWithLocalFallback(ReadOnlySpan<byte> ciphertext) =>
        ciphertext.Length >= HeaderSize + NonceSize + TagSize
        && ciphertext[..4].SequenceEqual("LLS1"u8)
        && ciphertext[4] == LocalFile;

    public async Task<bool> IsKeyringAvailableAsync(CancellationToken ct = default) =>
        await GetOrCreateKeyringKeyAsync(ct).ConfigureAwait(false) is not null;

    public async Task<byte[]?> TryMigrateToKeyringAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
    {
        if (!IsProtectedWithLocalFallback(ciphertext.Span)) return null;
        var keyringKey = await GetOrCreateKeyringKeyAsync(ct).ConfigureAwait(false);
        if (keyringKey is null) return null;
        CryptographicOperations.ZeroMemory(keyringKey);
        var plain = await UnprotectAsync(ciphertext, scope, ct).ConfigureAwait(false);
        try
        {
            var reprotected = await ProtectAsync(plain, scope, ct).ConfigureAwait(false);
            return reprotected.Length >= HeaderSize && reprotected[4] == Keyring ? reprotected : null;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public Task<LinuxSecretMigrationReport> MigrateAllStoredSecretsAsync(LibraryStore store, CancellationToken ct = default) =>
        MigrateAllStoredSecretsAsync(store, pluginSecretsDirectory: null, ct);

    /// <summary>
    /// Detects when <c>org.freedesktop.secrets</c> is available alongside a legacy local fallback <c>master-key</c>,
    /// re-encrypts all fallback-protected preferences, provider sessions, download engine profiles, and plugin secret
    /// files into the desktop keyring, and deletes the local fallback <c>master-key</c> only if every migration succeeded.
    /// </summary>
    public async Task<LinuxSecretMigrationReport> MigrateAllStoredSecretsAsync(
        LibraryStore store,
        string? pluginSecretsDirectory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var keyringKey = await GetOrCreateKeyringKeyAsync(ct).ConfigureAwait(false);
        if (keyringKey is null)
            return new LinuxSecretMigrationReport(KeyringAvailable: false, MigratedCount: 0, FailedCount: 0, FallbackKeyRemoved: false);
        CryptographicOperations.ZeroMemory(keyringKey);

        if (!HasLocalFallbackKey)
            return new LinuxSecretMigrationReport(KeyringAvailable: true, MigratedCount: 0, FailedCount: 0, FallbackKeyRemoved: false);

        var migratedCount = 0;
        var failedCount = 0;

        // 1. Migrate protected preferences stored in LibraryStore / device credentials DB
        var allPrefs = await store.GetAllPreferencesAsync(ct).ConfigureAwait(false);
        foreach (var (key, rawValue) in allPrefs)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) continue;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(rawValue); }
            catch (FormatException) { continue; }
            if (!IsProtectedWithLocalFallback(decoded)) continue;

            var candidateScopes = KnownPreferenceScopes.TryGetValue(key, out var knownScope)
                ? new[] { knownScope, key }
                : key.StartsWith("storefront.", StringComparison.OrdinalIgnoreCase) && key.EndsWith(".session.protected.v1", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "StorefrontSessions/v1", key }
                    : new[] { key };

            byte[]? migrated = null;
            foreach (var scope in candidateScopes)
            {
                try
                {
                    migrated = await TryMigrateToKeyringAsync(decoded, scope, ct).ConfigureAwait(false);
                    if (migrated is not null) break;
                }
                catch (CryptographicException) { }
            }

            if (migrated is not null)
            {
                await store.SetPreferenceAsync(key, Convert.ToBase64String(migrated), ct).ConfigureAwait(false);
                migratedCount++;
            }
            else
            {
                failedCount++;
                AppDiagnosticsLog.Warning("LinuxSecretProtector", $"Could not migrate fallback-encrypted preference '{key}'.");
            }
        }

        // 2. Migrate Epic provider session if encrypted with local fallback
        if (await store.GetEpicSessionAsync(ct).ConfigureAwait(false) is { } epicSaved
            && IsProtectedWithLocalFallback(epicSaved.Session))
        {
            try
            {
                var plain = await UnprotectAsync(epicSaved.Session, EpicSessionPayload.Scope, ct).ConfigureAwait(false);
                try
                {
                    var session = EpicSessionPayload.Deserialize(plain);
                    var reprotected = await ProtectAsync(plain, EpicSessionPayload.Scope, ct).ConfigureAwait(false);
                    if (reprotected.Length >= HeaderSize && reprotected[4] == Keyring)
                    {
                        await store.SaveEpicSessionAsync(session, reprotected, ct).ConfigureAwait(false);
                        migratedCount++;
                    }
                    else
                    {
                        failedCount++;
                    }
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception error) when (error is CryptographicException or System.Text.Json.JsonException)
            {
                failedCount++;
                AppDiagnosticsLog.Warning("LinuxSecretProtector", "Could not migrate fallback-encrypted Epic session.", error);
            }
        }

        // 3. Migrate DownloadEngineProfiles (Legendary, Gogdl, Nile)
        var libraryIdentity = await store.GetPreferenceAsync("metadata.libraryIdentity", ct).ConfigureAwait(false);
        foreach (var engine in KnownDownloadEngines)
        {
            var payload = await store.GetDownloadEngineProfileAsync(engine, ct).ConfigureAwait(false);
            if (payload is null || !IsProtectedWithLocalFallback(payload)) continue;
            var accountId = await store.GetDownloadEngineProfileAccountIdAsync(engine, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(libraryIdentity) || string.IsNullOrWhiteSpace(accountId))
            {
                failedCount++;
                continue;
            }
            var scope = $"LaunchLess/LinuxEngine/v1/{libraryIdentity}/{engine}/{accountId}";
            try
            {
                var migrated = await TryMigrateToKeyringAsync(payload, scope, ct).ConfigureAwait(false);
                if (migrated is not null)
                {
                    await store.SaveDownloadEngineProfileAsync(engine, migrated, accountId, ct).ConfigureAwait(false);
                    migratedCount++;
                }
                else
                {
                    failedCount++;
                }
            }
            catch (CryptographicException error)
            {
                failedCount++;
                AppDiagnosticsLog.Warning("LinuxSecretProtector", $"Could not migrate fallback-encrypted engine profile '{engine}'.", error);
            }
        }

        // 4. Migrate plugin secret files (*.bin)
        if (!string.IsNullOrWhiteSpace(pluginSecretsDirectory) && Directory.Exists(pluginSecretsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(pluginSecretsDirectory, "*.bin", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    if (info.LinkTarget is not null) continue;
                    var raw = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                    if (!IsProtectedWithLocalFallback(raw)) continue;
                    var pluginId = Path.GetFileNameWithoutExtension(file);
                    var migrated = await TryMigrateToKeyringAsync(raw, $"plugin:{pluginId}", ct).ConfigureAwait(false);
                    if (migrated is not null)
                    {
                        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
                        try
                        {
                            await File.WriteAllBytesAsync(temp, migrated, ct).ConfigureAwait(false);
                            File.SetUnixFileMode(temp, PrivateFile);
                            File.Move(temp, file, overwrite: true);
                            File.SetUnixFileMode(file, PrivateFile);
                            migratedCount++;
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    }
                    else
                    {
                        failedCount++;
                    }
                }
                catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
                {
                    failedCount++;
                    AppDiagnosticsLog.Warning("LinuxSecretProtector", $"Could not migrate plugin secret file '{Path.GetFileName(file)}'.", error);
                }
            }
        }

        // 5. Remove fallback master-key ONLY when every secret migrated cleanly.
        var removed = false;
        if (failedCount == 0)
        {
            var keyPath = Path.Combine(_keyDirectory, "master-key");
            if (File.Exists(keyPath))
            {
                try
                {
                    var zeros = new byte[KeySize];
                    await using (var fs = new FileStream(keyPath, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        await fs.WriteAsync(zeros, ct).ConfigureAwait(false);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Delete(keyPath);
                    removed = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLog.Warning("LinuxSecretProtector", "Failed deleting migrated fallback master-key.", error);
                }
            }
        }

        return new LinuxSecretMigrationReport(KeyringAvailable: true, MigratedCount: migratedCount, FailedCount: failedCount, FallbackKeyRemoved: removed);
    }

    public LinuxSecretProtector(XdgPlatformPaths paths) : this(Path.Combine(paths.StateDirectory, "secrets"), new LinuxSecretService()) { }

    internal LinuxSecretProtector(string directory, LinuxSecretService? keyring)
    {
        _keyDirectory = directory;
        _keyring = keyring;
    }

    public async Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var masterKey = await GetOrCreateKeyringKeyAsync(ct).ConfigureAwait(false);
        var origin = masterKey is null ? LocalFile : Keyring;
        _lastUsedLocalFallback = origin == LocalFile;
        masterKey ??= await ReadLocalKeyAsync(create: true, ct).ConfigureAwait(false);
        var scopedKey = DeriveKey(masterKey, scope);
        try
        {
            var result = new byte[checked(HeaderSize + NonceSize + TagSize + plaintext.Length)];
            "LLS1"u8.CopyTo(result);
            result[4] = origin;
            var nonce = result.AsSpan(HeaderSize, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var encryption = new AesGcm(scopedKey, TagSize);
            encryption.Encrypt(nonce, plaintext.Span, result.AsSpan(HeaderSize + NonceSize + TagSize),
                result.AsSpan(HeaderSize + NonceSize, TagSize), result.AsSpan(0, HeaderSize));
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(scopedKey); }
    }

    public async Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (ciphertext.Length < HeaderSize + NonceSize + TagSize || !ciphertext.Span[..4].SequenceEqual("LLS1"u8))
            throw new CryptographicException("The credential was protected with an unavailable format.");
        var masterKey = ciphertext.Span[4] switch
        {
            Keyring when _keyring is not null => await _keyring.TryGetKeyAsync(create: false, ct).ConfigureAwait(false),
            LocalFile => await ReadLocalKeyAsync(create: false, ct).ConfigureAwait(false),
            _ => null
        } ?? throw new CryptographicException("The LaunchLess keyring entry is unavailable.");
        var scopedKey = DeriveKey(masterKey, scope);
        var plaintext = new byte[ciphertext.Length - HeaderSize - NonceSize - TagSize];
        try
        {
            using var encryption = new AesGcm(scopedKey, TagSize);
            encryption.Decrypt(ciphertext.Span.Slice(HeaderSize, NonceSize), ciphertext.Span[(HeaderSize + NonceSize + TagSize)..],
                ciphertext.Span.Slice(HeaderSize + NonceSize, TagSize), plaintext, ciphertext.Span[..HeaderSize]);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(scopedKey); }
    }

    private static byte[] DeriveKey(byte[] master, string scope)
    {
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, "LaunchLess/Secrets/v1"u8.ToArray(), Encoding.UTF8.GetBytes(scope)); }
        finally { CryptographicOperations.ZeroMemory(master); }
    }

    private async Task<byte[]> ReadLocalKeyAsync(bool create, CancellationToken ct)
    {
        if (!(create || Directory.Exists(_keyDirectory))) throw new CryptographicException("The local LaunchLess key is unavailable.");
        EnsurePrivateDirectory();
        var keyPath = Path.Combine(_keyDirectory, "master-key");
        if (!File.Exists(keyPath) && create) await CreateLocalKeyAsync(keyPath, ct).ConfigureAwait(false);
        var keyFile = new FileInfo(keyPath);
        if (!keyFile.Exists || keyFile.LinkTarget is not null || File.GetUnixFileMode(keyPath) != PrivateFile || keyFile.Length != KeySize)
            throw new CryptographicException("The local LaunchLess key is unavailable or has invalid permissions.");
        var key = await File.ReadAllBytesAsync(keyPath, ct).ConfigureAwait(false);
        if (key.Length == KeySize) return key;
        CryptographicOperations.ZeroMemory(key);
        throw new CryptographicException("The local LaunchLess key is invalid.");
    }

    private async Task<byte[]?> GetOrCreateKeyringKeyAsync(CancellationToken ct)
    {
        if (_keyring is null || string.IsNullOrEmpty(Tmds.DBus.Protocol.DBusAddress.Session)) return null;
        EnsurePrivateDirectory();
        var lockPath = Path.Combine(_keyDirectory, "keyring.lock");
        if (new FileInfo(lockPath).LinkTarget is not null)
            throw new CryptographicException("The LaunchLess keyring lock cannot be a symbolic link.");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            FileStream locked;
            try
            {
                locked = new FileStream(lockPath, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, UnixCreateMode = PrivateFile
                });
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
                continue;
            }

            using (locked) return await _keyring.TryGetKeyAsync(create: true, ct).ConfigureAwait(false);
        }
        return null;
    }

    private void EnsurePrivateDirectory()
    {
        var directory = Directory.CreateDirectory(_keyDirectory, PrivateDirectory);
        if (directory.LinkTarget is not null || File.GetUnixFileMode(directory.FullName) != PrivateDirectory)
            throw new CryptographicException("The LaunchLess secrets directory must have permissions 0700 and cannot be a symbolic link.");
    }

    private static async Task CreateLocalKeyAsync(string path, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            await using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile
            }))
            {
                await stream.WriteAsync(key, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(temporary);
        }
    }
}
