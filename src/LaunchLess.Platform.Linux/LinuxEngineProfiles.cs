using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.SaveGames;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
internal sealed class LinuxEngineProfiles(LibraryStore store, ISecretProtector protector, string runtimeDirectory)
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private const int MaximumProfileBytes = 192 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async Task<T> UseAsync<T>(string engine, string accountId, Func<string, Task<T>> action, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(engine, _ => new(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        string? directory = null;
        string? scope = null;
        var loaded = false;
        try
        {
            var root = Directory.CreateDirectory(runtimeDirectory, PrivateDirectory);
            if (root.LinkTarget is not null || root.UnixFileMode != PrivateDirectory)
                throw new IOException("The download engines require a private Linux runtime directory.");
            directory = Directory.CreateDirectory(Path.Combine(root.FullName, "engine-" + Guid.NewGuid().ToString("N")), PrivateDirectory).FullName;
            var library = await store.GetPreferenceAsync("metadata.libraryIdentity", ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The library identity is unavailable.");
            scope = $"LaunchLess/LinuxEngine/v1/{library}/{engine}/{accountId}";
            if (await store.GetDownloadEngineProfileAccountIdAsync(engine, ct).ConfigureAwait(false) == accountId
                && await store.GetDownloadEngineProfileAsync(engine, ct).ConfigureAwait(false) is { } protectedProfile)
            {
                var archive = await protector.UnprotectAsync(protectedProfile, scope, ct).ConfigureAwait(false);
                try { await ExtractAsync(archive, directory, ct).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(archive); }
            }
            loaded = true;
            return await action(directory).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (loaded && directory is not null && scope is not null) await SaveAsync(engine, accountId, scope, directory).ConfigureAwait(false);
            }
            finally
            {
                try { if (directory is not null) Directory.Delete(directory, recursive: true); }
                finally { gate.Release(); }
            }
        }
    }

    internal static async Task WritePrivateFileAsync(string path, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await using var stream = OpenPrivateFile(path);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private async Task SaveAsync(string engine, string accountId, string scope, string directory)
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
            var ciphertext = await protector.ProtectAsync(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)),
                scope).ConfigureAwait(false);
            await store.SaveDownloadEngineProfileAsync(engine, ciphertext, accountId).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))); }
    }

    private static async Task ExtractAsync(byte[] bytes, string directory, CancellationToken ct)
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
