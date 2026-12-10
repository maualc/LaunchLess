using System.Buffers.Binary;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

public sealed record DiscordPresenceActivity(string Title, long StartUnixSeconds, string? Store, string Via);

public static class DiscordIpcProtocol
{
    public const string EnabledPreference = "discord.presence.enabled";
    public const string ApplicationId = "1576912222263709868";

    public static async Task HandshakeAsync(Stream stream, CancellationToken ct)
    {
        await WriteFrameAsync(stream, 0,
            JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = ApplicationId }), ct).ConfigureAwait(false);
        var reply = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
        using var json = JsonDocument.Parse(reply.Data);
        if (reply.Op == 1 && json.RootElement.TryGetProperty("evt", out var type) && type.GetString() == "READY")
            return;
        throw new IOException("Discord did not accept the application ID.");
    }

    public static Task SendActivityAsync(Stream stream, DiscordPresenceActivity? selected, CancellationToken ct)
    {
        var badge = selected?.Store switch
        {
            "Steam" => (Key: "store_steam", Name: "Steam"),
            "Epic" => (Key: "store_epic", Name: "Epic Games"),
            "GOG" => (Key: "store_gog", Name: "GOG"),
            _ => default
        };
        var activity = selected is null ? null : new
        {
            type = 0,
            details = DescribeGame(selected),
            state = badge.Name,
            status_display_type = 2,
            timestamps = new { start = selected.StartUnixSeconds },
            assets = CreateAssets(badge.Key, badge.Name),
            buttons = new[]
            {
                new { label = LocalizationService.TranslateKey("DiscordPresenceGitHub"), url = ProductIdentity.RepositoryUrl }
            }
        };
        var frame = new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity },
            nonce = Guid.NewGuid().ToString("N")
        };
        return WriteFrameAsync(stream, 1, JsonSerializer.SerializeToUtf8Bytes(frame), ct);
    }

    public static async Task WriteFrameAsync(Stream stream, int op, byte[] data, CancellationToken ct)
    {
        var packet = new byte[8 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, op);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), data.Length);
        data.CopyTo(packet, 8);
        await stream.WriteAsync(packet, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(int Op, byte[] Data)> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > 1024 * 1024) throw new IOException("Invalid Discord IPC frame.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), data);
    }

    private static string DescribeGame(DiscordPresenceActivity selected)
    {
        var title = selected.Title;
        var limit = 128 - selected.Via.Length - 1;
        if (title.Length > limit)
        {
            if (char.IsHighSurrogate(title[limit - 1])) limit--;
            title = title[..limit].TrimEnd();
        }
        return title + " " + selected.Via;
    }

    private static Dictionary<string, string> CreateAssets(string? key, string? name)
    {
        var assets = new Dictionary<string, string>
        {
            ["large_image"] = "launchless_logo",
            ["large_text"] = "LaunchLess"
        };
        if (key is not null && name is not null)
        {
            assets["small_image"] = key;
            assets["small_text"] = name;
        }
        return assets;
    }
}
