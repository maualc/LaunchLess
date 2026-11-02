using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Downloads;

internal sealed record EngineProgress(double Percent, long SpeedBytesPerSecond, long TotalBytes = 0);

internal sealed partial class DownloadEngineProcessRunner
{
    private readonly string _engineDirectory = Path.Combine(AppContext.BaseDirectory, "engines");

    public async Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
        Func<EngineProgress, Task>? progress = null, CancellationToken ct = default, StringBuilder? standardOutput = null,
        Action<Process>? processStarted = null)
    {
        var executable = Path.Combine(_engineDirectory, engine == "Legendary" ? "legendary.exe" : "gogdl.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Falta el motor de descarga incluido con LauncherLess.", executable);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = profileDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (engine == "Legendary")
        {
            start.Environment["LEGENDARY_CONFIG_PATH"] = profileDirectory;
            Directory.CreateDirectory(Path.Combine(profileDirectory, "legendary"));
        }
        else
        {
            start.Environment["GOGDL_CONFIG_PATH"] = profileDirectory;
            start.ArgumentList.Add("--auth-config-path");
            start.ArgumentList.Add(Path.Combine(profileDirectory, "auth.json"));
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("Windows no pudo iniciar el motor de descarga.");
        if (processStarted is not null)
        {
            try
            {
                var observer = Process.GetProcessById(process.Id);
                try { processStarted(observer); }
                catch { observer.Dispose(); }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        var reporter = new ProgressParser(progress);
        var stdout = PumpAsync(process.StandardOutput, reporter, ct, standardOutput);
        var stderr = PumpAsync(process.StandardError, reporter, ct);
        try
        {
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
            throw;
        }
    }

    private static async Task PumpAsync(StreamReader reader, ProgressParser parser, CancellationToken ct, StringBuilder? capture = null)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (capture is not null && capture.Length < 1024 * 1024) lock (capture) capture.AppendLine(line);
            await parser.ReadAsync(line);
        }
    }

    private sealed class ProgressParser(Func<EngineProgress, Task>? report)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private DateTimeOffset _lastReport;
        private double _percent;
        private long _speed;
        private long _total;

        public async Task ReadAsync(string line)
        {
            var percent = PercentRegex().Match(line);
            if (percent.Success && double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPercent))
                _percent = Math.Clamp(parsedPercent, 0, 100);
            var speed = SpeedRegex().Match(line);
            if (speed.Success && double.TryParse(speed.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSpeed))
            {
                var unit = speed.Groups[2].Value.ToUpperInvariant();
                var multiplier = unit.StartsWith('G') ? 1024d * 1024 * 1024 : unit.StartsWith('M') ? 1024d * 1024 : unit.StartsWith('K') ? 1024d : 1d;
                _speed = (long)Math.Min(long.MaxValue, parsedSpeed * multiplier);
            }
            var total = TotalRegex().Match(line);
            if (total.Success && long.TryParse(total.Groups[2].Value, CultureInfo.InvariantCulture, out var bytes)) _total = bytes;
            if (report is null) return;
            await _gate.WaitAsync();
            try
            {
                if (_lastReport != default && DateTimeOffset.UtcNow - _lastReport < TimeSpan.FromMilliseconds(800)) return;
                _lastReport = DateTimeOffset.UtcNow;
                await report(new EngineProgress(_percent, _speed, _total));
            }
            finally { _gate.Release(); }
        }
    }

    [GeneratedRegex(@"([0-9]{1,3}(?:\.[0-9]+)?)\s*%", RegexOptions.CultureInvariant)] private static partial Regex PercentRegex();
    [GeneratedRegex(@"([0-9]+(?:\.[0-9]+)?)\s*(B|KB|KiB|MB|MiB|GB|GiB)\s*/s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex SpeedRegex();
    [GeneratedRegex(@"([0-9]+)\s*(?:of|/)\s*([0-9]+)\s*(?:B|bytes)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TotalRegex();
}
