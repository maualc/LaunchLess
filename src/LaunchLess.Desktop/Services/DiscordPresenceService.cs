using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

internal sealed class DiscordPresenceService(GameLaunchService launcher, string pipePrefix = "discord-ipc-") : IAsyncDisposable
{
    internal const string EnabledPreference = "discord.presence.enabled";
    private const string ApplicationId = "1576912222263709868";
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _configuration;
    private Task _worker = Task.CompletedTask;
    private string _status = "DiscordPresenceOff";
    private bool _disposed;

    internal event Action<string>? StatusChanged;
    internal string Status => Volatile.Read(ref _status);

    internal void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || enabled && _configuration is not null) return;
            _configuration?.Cancel();
            _configuration = null;
            SetStatus(enabled ? "DiscordPresenceWaiting" : "DiscordPresenceOff");
            if (!enabled) return;
            var configuration = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            _configuration = configuration;
            var previous = _worker;
            _worker = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    await RunAsync(configuration.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    SetStatus("DiscordPresenceWaiting", configuration.Token);
                    AppDiagnosticsLog.Warning("DiscordPresence", "Discord presence stopped", error);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_configuration, configuration)) _configuration = null;
                        configuration.Dispose();
                    }
                }
            });
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var reconnectDelay = 1;
        string? preferredLaunch = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (launcher.FindOverlayTarget(GetForegroundWindow()) is { } foreground && !launcher.IsQuickResumePaused(foreground.LaunchId))
                    preferredLaunch = foreground.LaunchId;
                if (launcher.GetPresenceLaunch(preferredLaunch) is null)
                {
                    SetStatus("DiscordPresenceIdle", ct);
                    await Task.Delay(700, ct).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await using var pipe = await ConnectAsync(ct).ConfigureAwait(false);
                    reconnectDelay = 1;
                    Presence? last = null;
                    try
                    {
                        var incoming = ReadFrameAsync(pipe, ct);
                        while (!ct.IsCancellationRequested)
                        {
                            if (launcher.FindOverlayTarget(GetForegroundWindow()) is { } focused && !launcher.IsQuickResumePaused(focused.LaunchId))
                                preferredLaunch = focused.LaunchId;
                            var launch = launcher.GetPresenceLaunch(preferredLaunch);
                            var activity = launch is null ? null : new Presence(launch.GameTitle, launcher.PresenceStartUnixSeconds(launch),
                                launch.Store, LocalizationService.TranslateKey("DiscordPresenceVia"));
                            if (last != activity)
                            {
                                await SendActivityAsync(pipe, activity, ct).ConfigureAwait(false);
                                last = activity;
                            }
                            if (launch is null) SetStatus("DiscordPresenceIdle", ct);
                            var tick = Task.Delay(750, ct);
                            if (await Task.WhenAny(incoming, tick).ConfigureAwait(false) != incoming) continue;
                            var frame = await incoming.ConfigureAwait(false);
                            if (frame.Op == 2) throw new IOException("Discord closed the IPC connection.");
                            if (frame.Op == 3) await WriteFrameAsync(pipe, 4, frame.Data, ct).ConfigureAwait(false);
                            if (frame.Op == 1)
                            {
                                using var response = JsonDocument.Parse(frame.Data);
                                if (response.RootElement.TryGetProperty("evt", out var type) && type.GetString() == "ERROR")
                                    throw new IOException("Discord rejected the activity.");
                                if (last is not null) SetStatus("DiscordPresencePublishing", ct);
                            }
                            incoming = ReadFrameAsync(pipe, ct);
                        }
                    }
                    finally
                    {
                        if (last is not null && pipe.IsConnected)
                        {
                            using var clear = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                            try { await SendActivityAsync(pipe, null, clear.Token).ConfigureAwait(false); }
                            catch (Exception error) when (error is IOException or OperationCanceledException) { }
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or TimeoutException
                    || error is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    SetStatus("DiscordPresenceWaiting", ct);
                    await Task.Delay(TimeSpan.FromSeconds(reconnectDelay), ct).ConfigureAwait(false);
                    reconnectDelay = Math.Min(reconnectDelay * 2, 15);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<NamedPipeClientStream> ConnectAsync(CancellationToken ct)
    {
        for (var index = 0; index < 10; index++)
        {
            var pipe = new NamedPipeClientStream(".", $"{pipePrefix}{index}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(80, ct).ConfigureAwait(false);
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(TimeSpan.FromSeconds(3));
                await WriteFrameAsync(pipe, 0, JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = ApplicationId }), handshake.Token).ConfigureAwait(false);
                var reply = await ReadFrameAsync(pipe, handshake.Token).ConfigureAwait(false);
                using var json = JsonDocument.Parse(reply.Data);
                if (reply.Op == 1 && json.RootElement.TryGetProperty("evt", out var type) && type.GetString() == "READY") return pipe;
                throw new IOException("Discord did not accept the application ID.");
            }
            catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        throw new IOException("Discord IPC is unavailable.");
    }

    private static Task SendActivityAsync(Stream pipe, Presence? selected, CancellationToken ct)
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
            timestamps = new { start = selected.Start },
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
        return WriteFrameAsync(pipe, 1, JsonSerializer.SerializeToUtf8Bytes(frame), ct);
    }

    private static string DescribeGame(Presence selected)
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

    private static async Task WriteFrameAsync(Stream pipe, int op, byte[] data, CancellationToken ct)
    {
        var packet = new byte[8 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, op);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), data.Length);
        data.CopyTo(packet, 8);
        await pipe.WriteAsync(packet, ct).ConfigureAwait(false);
    }

    private static async Task<(int Op, byte[] Data)> ReadFrameAsync(Stream pipe, CancellationToken ct)
    {
        var header = new byte[8];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > 1024 * 1024) throw new IOException("Invalid Discord IPC frame.");
        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), data);
    }

    private sealed record Presence(string Title, long Start, string? Store, string Via);

    private void SetStatus(string key, CancellationToken ct = default)
    {
        if (!ct.IsCancellationRequested && Interlocked.Exchange(ref _status, key) != key) StatusChanged?.Invoke(key);
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _shutdown.Cancel();
            worker = _worker;
        }
        try { await worker.ConfigureAwait(false); }
        finally { _shutdown.Dispose(); }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
