using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed partial class LinuxDisplayProfileBackend(LinuxGameLauncher launcher) : IDisplayProfileBackend
{
    public async Task<IReadOnlyList<DisplayOutputInfo>> GetDisplaysAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE")))
        {
            var hypr = await RunToolAsync("hyprctl", ["monitors", "-j"], ct).ConfigureAwait(false);
            var parsed = ParseHyprlandMonitors(hypr);
            if (parsed.Count > 0) return parsed;
        }

        var kscreen = await RunToolAsync("kscreen-doctor", ["-j"], ct).ConfigureAwait(false);
        var kde = ParseKScreenOutputs(kscreen);
        if (kde.Count > 0) return kde;

        var xrandr = await RunToolAsync("xrandr", ["--query"], ct).ConfigureAwait(false);
        return ParseXrandrOutputs(xrandr);
    }

    public async Task<bool> ApplyModeAsync(string displayId, int width, int height, double refreshRateHz, bool? hdrEnabled = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(displayId) || width <= 0 || height <= 0 || refreshRateHz <= 0)
            return false;

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE")))
        {
            var mode = $"{displayId},{width}x{height}@{refreshRateHz.ToString("0.##", CultureInfo.InvariantCulture)},auto,1";
            return await RunToolAsync("hyprctl", ["keyword", "monitor", mode], ct).ConfigureAwait(false) is not null;
        }

        if (launcher.LocateExecutable("kscreen-doctor") is not null)
        {
            var args = new List<string> { $"output.{displayId}.mode.{width}x{height}@{Math.Round(refreshRateHz)}" };
            if (hdrEnabled.HasValue) args.Add($"output.{displayId}.hdr.{(hdrEnabled.Value ? "enable" : "disable")}");
            return await RunToolAsync("kscreen-doctor", args.ToArray(), ct).ConfigureAwait(false) is not null;
        }

        if (launcher.LocateExecutable("xrandr") is not null)
        {
            return await RunToolAsync("xrandr",
                ["--output", displayId, "--mode", $"{width}x{height}", "--rate", refreshRateHz.ToString("0.##", CultureInfo.InvariantCulture)], ct)
                .ConfigureAwait(false) is not null;
        }

        return false;
    }

    internal static IReadOnlyList<DisplayOutputInfo> ParseHyprlandMonitors(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var result = new List<DisplayOutputInfo>();
            var index = 0;
            foreach (var mon in doc.RootElement.EnumerateArray())
            {
                if (mon.ValueKind != JsonValueKind.Object) continue;
                var name = mon.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : $"monitor-{index}";
                var w = mon.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wi) ? wi : 0;
                var h = mon.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hi) ? hi : 0;
                var hz = mon.TryGetProperty("refreshRate", out var rp) && rp.TryGetDouble(out var rd) ? rd : 60d;
                var focused = mon.TryGetProperty("focused", out var fp) && fp.ValueKind == JsonValueKind.True;
                result.Add(new DisplayOutputInfo(name, name, w, h, hz, focused || index == 0, HdrSupported: false, HdrEnabled: false));
                index++;
            }
            return result;
        }
        catch (JsonException) { return []; }
    }

    internal static IReadOnlyList<DisplayOutputInfo> ParseKScreenOutputs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array) return [];
            var result = new List<DisplayOutputInfo>();
            foreach (var item in outputs.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) continue;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
                if (string.IsNullOrEmpty(name)) continue;
                var w = 0; var h = 0; var hz = 60d;
                if (item.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Object)
                {
                    if (size.TryGetProperty("width", out var wp)) _ = wp.TryGetInt32(out w);
                    if (size.TryGetProperty("height", out var hp)) _ = hp.TryGetInt32(out h);
                }
                var primary = item.TryGetProperty("priority", out var prio) && prio.TryGetInt32(out var pv) && pv == 1;
                var hdrEnabled = item.TryGetProperty("hdr", out var hdr) && hdr.ValueKind == JsonValueKind.True;
                result.Add(new DisplayOutputInfo(name, name, w, h, hz, primary, hdrEnabled, hdrEnabled));
            }
            return result;
        }
        catch (JsonException) { return []; }
    }

    internal static IReadOnlyList<DisplayOutputInfo> ParseXrandrOutputs(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var list = new List<DisplayOutputInfo>();
        string? currentName = null;
        var currentPrimary = false;
        foreach (var line in output.Split('\n'))
        {
            var header = XrandrConnectedRegex().Match(line);
            if (header.Success)
            {
                currentName = header.Groups["name"].Value;
                currentPrimary = line.Contains(" primary ", StringComparison.Ordinal);
                continue;
            }
            if (currentName is not null && line.Contains('*', StringComparison.Ordinal))
            {
                var mode = XrandrActiveModeRegex().Match(line);
                if (mode.Success
                    && int.TryParse(mode.Groups["w"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                    && int.TryParse(mode.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                    && double.TryParse(mode.Groups["hz"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hz))
                {
                    list.Add(new DisplayOutputInfo(currentName, currentName, w, h, hz, currentPrimary, false, false));
                    currentName = null;
                }
            }
        }
        return list;
    }

    private async Task<string?> RunToolAsync(string tool, string[] args, CancellationToken ct)
    {
        var exe = launcher.LocateExecutable(tool);
        if (exe is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        if (process is null) return null;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? await stdout.ConfigureAwait(false) : null;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
            return null;
        }
    }

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9._-]+)\s+connected\b", RegexOptions.CultureInvariant)]
    private static partial Regex XrandrConnectedRegex();

    [GeneratedRegex(@"^\s+(?<w>\d+)x(?<h>\d+)\s+.*?(?<hz>\d+(?:\.\d+)?)\*", RegexOptions.CultureInvariant)]
    private static partial Regex XrandrActiveModeRegex();
}
