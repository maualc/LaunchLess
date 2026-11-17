using LauncherLess.Desktop.Infrastructure;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace LauncherLess.Desktop.Services.Downloads;

internal sealed class DownloadEngineProfileHost(LibraryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/DownloadEngineProfile/v1");
    private static readonly string LegacySessionRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "EngineSessions");
    private static readonly Dictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    private string SessionRoot => GetSessionRoot(store.DatabasePath);
    private static string GetSessionRoot(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? LegacySessionRoot, "EngineSessions");

    public async Task<T> WithProfileAsync<T>(string engine, Func<string, Task<T>> action, CancellationToken ct = default)
    {
        var gate = GetGate(engine);
        await gate.WaitAsync(ct);
        var directory = Path.Combine(SessionRoot, Guid.NewGuid().ToString("N"));
        var profileLoaded = false;
        try
        {
            Directory.CreateDirectory(directory);
            RestrictDirectory(directory);
            if (await store.GetDownloadEngineProfileAsync(engine, ct) is { } protectedPayload)
            {
                var archive = ProtectedData.Unprotect(protectedPayload, Entropy, DataProtectionScope.CurrentUser);
                try { ExtractArchive(archive, directory); }
                finally { CryptographicOperations.ZeroMemory(archive); }
            }
            profileLoaded = true;
            return await action(directory);
        }
        finally
        {
            try
            {
                if (profileLoaded && Directory.Exists(directory))
                {
                    var archive = CreateArchive(directory);
                    try
                    {
                        var protectedPayload = ProtectedData.Protect(archive, Entropy, DataProtectionScope.CurrentUser);
                        await store.SaveDownloadEngineProfileAsync(engine, protectedPayload, ReadProfileAccountId(engine, directory), CancellationToken.None);
                        CryptographicOperations.ZeroMemory(protectedPayload);
                    }
                    finally { CryptographicOperations.ZeroMemory(archive); }
                }
            }
            finally
            {
                WipeAndDelete(directory);
                gate.Release();
            }
        }
    }

    // A candidate is never persisted on failure; callers commit the protected
    // result only after validating both identity and the complete library.
    public async Task<(T Result, byte[] ProtectedProfile)> WithCandidateAsync<T>(byte[] protectedCandidate,
        Func<string, Task<T>> action, CancellationToken ct = default)
    {
        var gate = GetGate("Nile");
        await gate.WaitAsync(ct);
        var directory = Path.Combine(SessionRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            RestrictDirectory(directory);
            var archive = ProtectedData.Unprotect(protectedCandidate, Entropy, DataProtectionScope.CurrentUser);
            try { ExtractArchive(archive, directory); }
            finally { CryptographicOperations.ZeroMemory(archive); }
            var result = await action(directory);
            ct.ThrowIfCancellationRequested();
            var updated = CreateArchive(directory);
            try { return (result, ProtectedData.Protect(updated, Entropy, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(updated); }
        }
        finally { try { WipeAndDelete(directory); } finally { gate.Release(); } }
    }

    public async Task<bool> HasGogCredentialsAsync(CancellationToken ct = default) => await WithProfileAsync("Gogdl", directory =>
    {
        var path = Path.Combine(directory, "auth.json");
        if (!File.Exists(path)) return Task.FromResult(false);
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            return Task.FromResult(json.RootElement.TryGetProperty(GogAuthorization.ClientId, out var credentials)
                && credentials.TryGetProperty("user_id", out var userId) && userId.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrWhiteSpace(userId.GetString())
                && credentials.TryGetProperty("refresh_token", out var refresh)
                && refresh.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(refresh.GetString()));
        }
        catch (System.Text.Json.JsonException) { return Task.FromResult(false); }
    }, ct);

    public async Task RemoveProfileAsync(string engine, CancellationToken ct = default)
    {
        var gate = GetGate(engine);
        await gate.WaitAsync(ct);
        try { await store.RemoveDownloadEngineProfileAsync(engine, ct); }
        finally { gate.Release(); }
    }

    public async Task DisconnectAmazonAccountAsync(CancellationToken ct = default)
    {
        var gate = GetGate("Nile");
        await gate.WaitAsync(ct);
        try { await store.DisconnectAmazonAccountAsync(ct); }
        finally { gate.Release(); }
    }

    public static async Task ClearStaleSessionsAsync(string? databasePath = null, CancellationToken ct = default)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LegacySessionRoot };
        if (!string.IsNullOrWhiteSpace(databasePath)) roots.Add(GetSessionRoot(databasePath));
        if (!roots.Any(Directory.Exists)) return;
        var engineDirectory = Path.Combine(AppContext.BaseDirectory, "engines");
        foreach (var processName in new[] { "legendary", "gogdl", "nile" })
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(process.MainModule?.FileName ?? ""), Path.GetFullPath(Path.Combine(engineDirectory, processName + ".exe")), StringComparison.OrdinalIgnoreCase)) return;
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        foreach (var root in roots.Where(Directory.Exists))
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();
            WipeAndDelete(directory);
            await Task.Yield();
        }
    }

    private SemaphoreSlim GetGate(string engine)
    {
        var key = Path.GetFullPath(store.DatabasePath) + "\0" + engine;
        lock (Locks)
        {
            if (!Locks.TryGetValue(key, out var gate)) Locks[key] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    private static string? ReadProfileAccountId(string engine, string directory)
    {
        if (engine == "Gogdl") return GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json"));
        if (engine == "Nile") return ReadNileAccountId(directory);
        var path = DownloadEngineProfilePaths.LegendarySession(directory);
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            return json.RootElement.TryGetProperty("account_id", out var account) && account.ValueKind == System.Text.Json.JsonValueKind.String
                ? account.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    internal static string? ReadNileAccountId(string directory)
    {
        try
        {
            using var user = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "nile", "current_user.json")));
            return user.RootElement.TryGetProperty("user_id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String ? id.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    private static void RestrictDirectory(string path)
    {
        var sid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No se ha podido identificar al usuario actual.");
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static byte[] CreateArchive(string root)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                var entry = archive.CreateEntry(relative, CompressionLevel.Fastest);
                using var source = File.OpenRead(file);
                using var destination = entry.Open(); source.CopyTo(destination);
            }
        }
        return output.ToArray();
    }

    private static void ExtractArchive(byte[] data, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var input = new MemoryStream(data, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var path = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new CryptographicException("El perfil del motor no es válido.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open(); using var destination = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(destination);
        }
    }

    private static void WipeAndDelete(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None);
                    if (stream.Length is > 0 and <= 4 * 1024 * 1024)
                    {
                        var zeros = new byte[(int)stream.Length]; stream.Position = 0; stream.Write(zeros); CryptographicOperations.ZeroMemory(zeros);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
