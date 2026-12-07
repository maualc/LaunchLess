using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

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
