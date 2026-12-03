using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins.Host;

internal sealed record PluginRpcEnvelope(
    int ProtocolVersion,
    string Kind, // "request" | "response"
    string Id,
    string? Method = null,
    string? PluginId = null,
    JsonElement? Payload = null,
    bool Ok = true,
    string? Error = null);

internal sealed record PluginLoadRequest(
    string PluginId,
    string PluginDirectory,
    string DataDirectory,
    string EntryAssembly,
    string EntryType,
    string AppVersion,
    string UiLanguage,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<string> AllowedNetworkHosts,
    bool AllowLibraryRead,
    bool AllowNotifications,
    bool AllowSecrets);

internal sealed record PluginLoadResponse(
    IReadOnlyList<string> ImplementedInterfaces,
    string? MetadataProviderName = null,
    string? OffersProviderName = null,
    string? AchievementProviderName = null,
    string? FriendProviderName = null,
    string? LibraryProviderName = null,
    string? EmulatorCatalogProviderName = null,
    string? RomCatalogProviderName = null);

internal static class PluginRpcFraming
{
    public const int MaxMessageBytes = 8 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task WriteEnvelopeAsync(Stream stream, SemaphoreSlim writeGate, PluginRpcEnvelope envelope, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        if (json.Length > MaxMessageBytes)
            throw new InvalidOperationException("El mensaje RPC del plugin supera el tamaño máximo permitido.");
        var lengthPrefix = BitConverter.GetBytes(json.Length);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(lengthPrefix, ct).ConfigureAwait(false);
            await stream.WriteAsync(json, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public static async Task<PluginRpcEnvelope?> ReadEnvelopeAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;
        var length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"Longitud de mensaje RPC no válida: {length}.");
        var buffer = new byte[length];
        if (!await ReadExactAsync(stream, buffer, ct).ConfigureAwait(false))
            return null;
        return JsonSerializer.Deserialize<PluginRpcEnvelope>(buffer, JsonOptions);
    }

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, JsonOptions);

    public static T? FromElement<T>(JsonElement? element) =>
        element is null ? default : element.Value.Deserialize<T>(JsonOptions);

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
