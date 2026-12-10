using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
internal sealed class LinuxEngineProfiles(LibraryStore store, ISecretProtector protector, string runtimeDirectory)
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private const int MaximumProfileBytes = 192 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public Task<T> UseAsync<T>(string engine, string accountId, Func<string, Task<T>> action, CancellationToken ct)
        => WithDirectoryAsync(engine, async directory =>
        {
            var scope = await GetScopeAsync(engine, accountId, ct).ConfigureAwait(false);
            var existing = await RestoreAsync(engine, accountId, scope, directory, ct).ConfigureAwait(false);
            var succeeded = false;
            try
            {
                var result = await action(directory).ConfigureAwait(false);
                succeeded = true;
                return result;
            }
            finally
            {
                if (existing || succeeded)
                {
                    var ciphertext = await ProtectAsync(scope, directory).ConfigureAwait(false);
                    await store.SaveDownloadEngineProfileAsync(engine, ciphertext, accountId).ConfigureAwait(false);
                }
            }
        }, ct);

    public Task<AccountLibraryReport> SyncAsync(string engine, string? existingAccount,
        Func<string, Task<AccountLibrarySnapshot>> read, CancellationToken ct)
        => WithDirectoryAsync(engine, async directory =>
        {
            var previous = await store.GetDownloadEngineProfileAsync(engine, ct).ConfigureAwait(false);
            if (existingAccount is not null)
            {
                var existingScope = await GetScopeAsync(engine, existingAccount, ct).ConfigureAwait(false);
                if (!await RestoreAsync(engine, existingAccount, existingScope, directory, ct).ConfigureAwait(false))
                    throw new InvalidOperationException("Reconnect this account before syncing its library.");
            }
            var snapshot = await read(directory).ConfigureAwait(false);
            var scope = await GetScopeAsync(engine, snapshot.AccountId, ct).ConfigureAwait(false);
            var ciphertext = await ProtectAsync(scope, directory).ConfigureAwait(false);
            return await store.ApplyDownloadEngineLibraryAsync(snapshot, ciphertext, previous, ct).ConfigureAwait(false);
        }, ct);

    public async Task DisconnectAsync(string engine, Func<Task> disconnect, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(engine, _ => new(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await disconnect().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<T> WithDirectoryAsync<T>(string engine, Func<string, Task<T>> action, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(engine, _ => new(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        string? directory = null;
        try
        {
            var root = Directory.CreateDirectory(runtimeDirectory, PrivateDirectory);
            if (root.LinkTarget is not null || root.UnixFileMode != PrivateDirectory)
                throw new IOException("The download engines require a private Linux runtime directory.");
            directory = Directory.CreateDirectory(Path.Combine(root.FullName, "engine-" + Guid.NewGuid().ToString("N")), PrivateDirectory).FullName;
            return await action(directory).ConfigureAwait(false);
        }
        finally
        {
            try { if (directory is not null) Directory.Delete(directory, recursive: true); }
            finally { gate.Release(); }
        }
    }

    private async Task<string> GetScopeAsync(string engine, string accountId, CancellationToken ct)
    {
        var library = await store.GetPreferenceAsync("metadata.libraryIdentity", ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The library identity is unavailable.");
        return $"LaunchLess/LinuxEngine/v1/{library}/{engine}/{accountId}";
    }

    private async Task<bool> RestoreAsync(string engine, string accountId, string scope, string directory, CancellationToken ct)
    {
        if (await store.GetDownloadEngineProfileAccountIdAsync(engine, ct).ConfigureAwait(false) != accountId
            || await store.GetDownloadEngineProfileAsync(engine, ct).ConfigureAwait(false) is not { } protectedProfile)
            return false;
        var archive = await protector.UnprotectAsync(protectedProfile, scope, ct).ConfigureAwait(false);
        try { await ExtractAsync(archive, directory, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(archive); }
        return true;
    }

    internal static async Task WritePrivateFileAsync(string path, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await using var stream = OpenPrivateFile(path);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> ProtectAsync(string scope, string directory)
    {
        using var buffer = new MemoryStream();
        try
        {
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                long totalBytes = 0;
                foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                         { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    // A running engine may leave locks with no useful state.
                    if (Path.GetExtension(file).Equals(".lock", StringComparison.Ordinal)) continue;
                    SavePathSafety.EnsureNoReparsePoints(file);
                    var size = new FileInfo(file).Length;
                    totalBytes += size;
                    if (totalBytes > MaximumProfileBytes) throw new InvalidDataException("The download engine profile is too large.");
                    await using var input = File.OpenRead(file);
                    await using var output = archive.CreateEntry(Path.GetRelativePath(directory, file), CompressionLevel.Fastest).Open();
                    await input.CopyToAsync(output).ConfigureAwait(false);
                }
            }
            return await protector.ProtectAsync(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)),
                scope).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))); }
    }

    internal static async Task ExtractAsync(byte[] bytes, string directory, CancellationToken ct, bool overwrite = false)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            totalBytes += entry.Length;
            if (totalBytes > MaximumProfileBytes || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("The download engine profile is invalid.");
            var target = SavePathSafety.GetSafeChildPath(directory, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!, PrivateDirectory);
            if (overwrite) File.Delete(target);
            await using var destination = OpenPrivateFile(target);
            await using var source = entry.Open();
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
        }
    }

    private static FileStream OpenPrivateFile(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile,
        Options = FileOptions.Asynchronous
    });
}
