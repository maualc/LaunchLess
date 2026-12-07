using LaunchLess.Core.Platform;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed class PluginSecretStore(string secretsRoot, ISecretProtector protector)
{
    private readonly string _secretsRoot = Path.GetFullPath(secretsRoot);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<string?> GetSecretAsync(string pluginId, string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(key)) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dict = await ReadDictionaryAsync(pluginId, ct).ConfigureAwait(false);
            return dict.TryGetValue(key, out var value) ? value : null;
        }
        finally { _gate.Release(); }
    }

    public async Task SetSecretAsync(string pluginId, string key, string? value, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(key)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dict = await ReadDictionaryAsync(pluginId, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(value)) dict.Remove(key);
            else dict[key] = value;

            var path = PathFor(pluginId);
            if (dict.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            FileSystemPaths.EnsurePrivateDirectory(_secretsRoot);
            var plain = JsonSerializer.SerializeToUtf8Bytes(dict);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var encrypted = await protector.ProtectAsync(plain, $"plugin:{pluginId}", ct).ConfigureAwait(false);
                await File.WriteAllBytesAsync(temp, encrypted, ct).ConfigureAwait(false);
                FileSystemPaths.EnsurePrivateFile(temp);
                File.Move(temp, path, overwrite: true);
                FileSystemPaths.EnsurePrivateFile(path);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                File.Delete(temp);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> HasSecretAsync(string pluginId, string key, CancellationToken ct = default) =>
        !string.IsNullOrEmpty(await GetSecretAsync(pluginId, key, ct).ConfigureAwait(false));

    public async Task RemoveAllForPluginAsync(string pluginId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = PathFor(pluginId);
            if (File.Exists(path)) File.Delete(path);
        }
        finally { _gate.Release(); }
    }

    private async Task<Dictionary<string, string>> ReadDictionaryAsync(string pluginId, CancellationToken ct)
    {
        var path = PathFor(pluginId);
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var encrypted = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var plain = await protector.UnprotectAsync(encrypted, $"plugin:{pluginId}", ct).ConfigureAwait(false);
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(plain)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception error) when (error is CryptographicException or JsonException or IOException)
        {
            AppDiagnosticsLog.Warning("Plugins", $"Could not decrypt plugin secrets for {pluginId}", error);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private string PathFor(string pluginId)
    {
        var safe = PluginManifestValidator.ResolveContainedPath(_secretsRoot, pluginId + ".bin")
            ?? throw new InvalidDataException("Identificador de plugin no válido para secretos.");
        return safe;
    }
}
