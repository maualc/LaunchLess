using System.Runtime.Versioning;
using System.Text.Json;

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
