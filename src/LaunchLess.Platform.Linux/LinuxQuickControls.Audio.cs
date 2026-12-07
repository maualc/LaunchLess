using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxAudioOutput(string Id, string Name, bool IsDefault, LinuxAudioState? State)
{
    public override string ToString() => Name;
}

[SupportedOSPlatform("linux")]
public sealed partial class LinuxQuickControls
{
    public async Task SetDefaultAudioOutputAsync(LinuxAudioOutput output, CancellationToken ct)
    {
        if (output.Id.StartsWith('-') || string.IsNullOrWhiteSpace(output.Id) || output.Id.Any(char.IsControl))
            throw new ArgumentException("Invalid audio output.", nameof(output));
        if (await RunAudioCommandAsync("pactl", ["set-default-sink", output.Id], ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("The selected audio output is unavailable.");
    }

    public async Task<IReadOnlyList<ApplicationAudioStream>> ListProcessStreamsAsync(IReadOnlyCollection<int> processIds, CancellationToken ct = default)
    {
        var json = await RunAudioCommandAsync("pactl", ["-f", "json", "list", "sink-inputs"], ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(json) ? [] : ParseSinkInputs(json, processIds);
    }

    public async Task<bool> SetStreamVolumeAsync(string streamId, int volumePercent, CancellationToken ct = default)
    {
        if (!uint.TryParse(streamId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException("Invalid PipeWire/PulseAudio stream ID.", nameof(streamId));
        var percent = Math.Clamp(volumePercent, 0, 150).ToString(CultureInfo.InvariantCulture) + "%";
        return await RunAudioCommandAsync("pactl", ["set-sink-input-volume", streamId, percent], ct).ConfigureAwait(false) is not null;
    }

    public async Task<bool> SetStreamMuteAsync(string streamId, bool muted, CancellationToken ct = default)
    {
        if (!uint.TryParse(streamId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException("Invalid PipeWire/PulseAudio stream ID.", nameof(streamId));
        return await RunAudioCommandAsync("pactl", ["set-sink-input-mute", streamId, muted ? "1" : "0"], ct).ConfigureAwait(false) is not null;
    }

    public async Task<bool> HasActiveProcessAudioAsync(IReadOnlyCollection<int> processIds, CancellationToken ct = default)
    {
        if (processIds.Count == 0) return false;
        var streams = await ListProcessStreamsAsync(processIds, ct).ConfigureAwait(false);
        return streams.Any(stream => !stream.IsMuted && stream.VolumePercent > 0);
    }

    internal static IReadOnlyList<ApplicationAudioStream> ParseSinkInputs(string json, IReadOnlyCollection<int>? processIds = null)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var filter = processIds is { Count: > 0 } ? processIds.ToHashSet() : null;
            var streams = new List<ApplicationAudioStream>();
            foreach (var input in document.RootElement.EnumerateArray())
            {
                if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("index", out var indexProp)
                    || !indexProp.TryGetUInt32(out var index)) continue;
                var pid = 0;
                var appName = "Game audio";
                if (input.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    if (props.TryGetProperty("application.process.id", out var pidProp))
                    {
                        if (pidProp.ValueKind == JsonValueKind.String)
                            _ = int.TryParse(pidProp.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
                        else if (pidProp.ValueKind == JsonValueKind.Number)
                            _ = pidProp.TryGetInt32(out pid);
                    }
                    if (props.TryGetProperty("application.name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(nameProp.GetString()))
                        appName = nameProp.GetString()!;
                }
                if (filter is not null && !filter.Contains(pid)) continue;
                var muted = input.TryGetProperty("mute", out var muteProp) && muteProp.ValueKind == JsonValueKind.True;
                var volumePercent = 100;
                if (input.TryGetProperty("volume", out var volumeProp) && volumeProp.ValueKind == JsonValueKind.Object)
                {
                    var channels = new List<double>();
                    foreach (var channel in volumeProp.EnumerateObject())
                    {
                        if (channel.Value.ValueKind == JsonValueKind.Object && channel.Value.TryGetProperty("value", out var v)
                            && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var scalar))
                            channels.Add(scalar / 65536d);
                    }
                    if (channels.Count > 0) volumePercent = (int)Math.Clamp(Math.Round(channels.Average() * 100), 0, 150);
                }
                streams.Add(new ApplicationAudioStream(index.ToString(CultureInfo.InvariantCulture), pid, appName, volumePercent, muted));
            }
            return streams;
        }
        catch (JsonException) { return []; }
    }

    private async Task<IReadOnlyList<LinuxAudioOutput>> ReadAudioOutputsAsync(CancellationToken ct)
    {
        var list = RunAudioCommandAsync("pactl", ["-f", "json", "list", "sinks"], ct);
        var selected = RunAudioCommandAsync("pactl", ["get-default-sink"], ct);
        await Task.WhenAll(list, selected).ConfigureAwait(false);
        var json = await list.ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return [];
        return ParseAudioOutputs(json, await selected.ConfigureAwait(false));
    }

    internal static IReadOnlyList<LinuxAudioOutput> ParseAudioOutputs(string json, string? defaultId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var outputs = new List<LinuxAudioOutput>();
            foreach (var sink in document.RootElement.EnumerateArray())
            {
                if (sink.ValueKind != JsonValueKind.Object || !sink.TryGetProperty("name", out var name)
                    || name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 } id) continue;
                var label = sink.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
                    ? description.GetString() ?? id : id;
                LinuxAudioState? state = null;
                if (sink.TryGetProperty("mute", out var mute) && mute.ValueKind is JsonValueKind.True or JsonValueKind.False
                    && sink.TryGetProperty("volume", out var volume) && volume.ValueKind == JsonValueKind.Object)
                {
                    var channels = new List<double>();
                    foreach (var channel in volume.EnumerateObject())
                    {
                        if (channel.Value.ValueKind == JsonValueKind.Object && channel.Value.TryGetProperty("value", out var value)
                            && value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var scalar))
                            channels.Add(scalar / 65536d);
                    }
                    if (channels.Count > 0) state = new LinuxAudioState(channels.Average(), mute.GetBoolean());
                }
                outputs.Add(new LinuxAudioOutput(id, label, id == defaultId, state));
            }
            return outputs;
        }
        catch (JsonException) { return []; }
    }
}
