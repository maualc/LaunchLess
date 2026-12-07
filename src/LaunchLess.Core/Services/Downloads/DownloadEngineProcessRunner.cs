using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Downloads;

internal sealed record EngineProgress(double Percent, long SpeedBytesPerSecond, long TotalBytes = 0,
    long BytesDownloaded = 0, string Phase = "Preparing", double PhaseProgressPercent = 0);

internal interface IDownloadEngineProcessRunner
{
    long MaxDownloadBytesPerSecond { get; }
    void SetMaxDownloadBytesPerSecond(long bytesPerSecond);
    Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
        Func<EngineProgress, Task>? progress = null, CancellationToken ct = default, StringBuilder? standardOutput = null,
        Action<Process>? processStarted = null, StringBuilder? standardError = null, bool useDownloadProxy = false);
    Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
        Func<EngineProgress, Task>? progress, CancellationToken ct, StringBuilder? standardOutput,
        Action<Process>? processStarted, StringBuilder? standardError, bool useDownloadProxy,
        IReadOnlyDictionary<string, string>? extraEnvironment) =>
        RunAsync(engine, arguments, profileDirectory, progress, ct, standardOutput, processStarted, standardError, useDownloadProxy);
}

internal sealed partial class DownloadEngineProcessRunner(string? engineDirectory = null) : IDownloadEngineProcessRunner
{
    private readonly string _engineDirectory = engineDirectory ?? (OperatingSystem.IsLinux()
        ? Path.Combine(AppContext.BaseDirectory, "engines", "linux-x64")
        : Path.Combine(AppContext.BaseDirectory, "engines"));
    private readonly object _proxyGate = new();
    private EngineDownloadProxy? _activeProxy;
    private long _maxDownloadBytesPerSecond;

    public long MaxDownloadBytesPerSecond => Interlocked.Read(ref _maxDownloadBytesPerSecond);

    public void SetMaxDownloadBytesPerSecond(long bytesPerSecond)
    {
        if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        Interlocked.Exchange(ref _maxDownloadBytesPerSecond, bytesPerSecond);
        lock (_proxyGate) _activeProxy?.UpdateRate(bytesPerSecond);
    }

    public Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
        Func<EngineProgress, Task>? progress = null, CancellationToken ct = default, StringBuilder? standardOutput = null,
        Action<Process>? processStarted = null, StringBuilder? standardError = null, bool useDownloadProxy = false) =>
        RunAsync(engine, arguments, profileDirectory, progress, ct, standardOutput, processStarted, standardError, useDownloadProxy, extraEnvironment: null);

    public async Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
        Func<EngineProgress, Task>? progress, CancellationToken ct, StringBuilder? standardOutput,
        Action<Process>? processStarted, StringBuilder? standardError, bool useDownloadProxy,
        IReadOnlyDictionary<string, string>? extraEnvironment)
    {
        var start = CreateCommand(engine, arguments, profileDirectory);
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        await using var downloadProxy = useDownloadProxy
            ? await EngineDownloadProxy.StartAsync(MaxDownloadBytesPerSecond)
            : null;
        if (downloadProxy is not null) lock (_proxyGate) _activeProxy = downloadProxy;
        try
        {
        if (downloadProxy is not null)
        {
            // requests, used by the pinned Legendary and gogdl builds, honor these
            // proxy variables. CONNECT preserves end-to-end TLS while the one
            // shared downstream token bucket throttles every engine worker.
            start.Environment["HTTP_PROXY"] = downloadProxy.ProxyAddress;
            start.Environment["HTTPS_PROXY"] = downloadProxy.ProxyAddress;
            start.Environment["http_proxy"] = downloadProxy.ProxyAddress;
            start.Environment["https_proxy"] = downloadProxy.ProxyAddress;
            start.Environment["NO_PROXY"] = "";
            start.Environment["no_proxy"] = "";
            start.Environment.Remove("ALL_PROXY");
            start.Environment.Remove("all_proxy");
        }
        if (extraEnvironment is { Count: > 0 })
        {
            foreach (var (key, value) in extraEnvironment)
            {
                if (GameLaunchEnvironmentPolicy.IsVariableAllowed(key, out _)
                    && !key.Equals("LEGENDARY_CONFIG_PATH", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("GOGDL_CONFIG_PATH", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("NILE_CONFIG_PATH", StringComparison.OrdinalIgnoreCase)
                    && (value is null || !value.Contains('\0')))
                {
                    start.Environment[key.Trim()] = value ?? "";
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("LaunchLess could not start the download engine.");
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
        var stderr = PumpAsync(process.StandardError, reporter, ct, standardError);
        try
        {
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode;
        }
        catch
        {
            if (processStarted is null || ct.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            try { if (process.HasExited || processStarted is null || ct.IsCancellationRequested) await process.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
            try { await Task.WhenAll(stdout, stderr); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("DownloadEngineProcessRunner", "DownloadEngineProcessRunner suppressed exception", diagnosticError); }
            throw;
        }
        }
        finally
        {
            if (downloadProxy is not null)
            {
                lock (_proxyGate)
                    if (ReferenceEquals(_activeProxy, downloadProxy)) _activeProxy = null;
            }
        }
    }

    internal ProcessStartInfo CreateCommand(string engine, IReadOnlyList<string> arguments, string profileDirectory)
    {
        var executableName = engine switch
        {
            "Legendary" => "legendary",
            "Gogdl" => "gogdl",
            "Nile" => "nile",
            _ => throw new ArgumentException("Unsupported download engine.", nameof(engine))
        };
        var executable = Path.Combine(_engineDirectory, OperatingSystem.IsWindows() ? executableName + ".exe" : executableName);
        if (!File.Exists(executable)) throw new FileNotFoundException("A bundled download engine is missing.", executable);
        LaunchLess.Core.Platform.FileSystemPaths.EnsureExecutable(executable);
        var start = new ProcessStartInfo(executable) { WorkingDirectory = profileDirectory, UseShellExecute = false, CreateNoWindow = true };
        if (engine == "Legendary")
        {
            var configurationDirectory = DownloadEngineProfilePaths.LegendaryDirectory(profileDirectory);
            Directory.CreateDirectory(configurationDirectory);
            start.Environment["LEGENDARY_CONFIG_PATH"] = configurationDirectory;
        }
        else if (engine == "Gogdl")
        {
            start.Environment["GOGDL_CONFIG_PATH"] = profileDirectory;
            start.ArgumentList.Add("--auth-config-path");
            start.ArgumentList.Add(Path.Combine(profileDirectory, "auth.json"));
        }
        else start.Environment["NILE_CONFIG_PATH"] = profileDirectory;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task PumpAsync(StreamReader reader, ProgressParser parser, CancellationToken ct, StringBuilder? capture = null)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (capture is not null)
            {
                const int captureLimit = 16 * 1024 * 1024;
                lock (capture)
                {
                    var remaining = captureLimit - capture.Length;
                    if (remaining > 0)
                    {
                        capture.Append(line.AsSpan(0, Math.Min(line.Length, remaining)));
                        if (capture.Length < captureLimit) capture.Append('\n');
                    }
                }
            }
            await parser.ReadAsync(line);
        }
    }

    private sealed class ProgressParser(Func<EngineProgress, Task>? report)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private DateTimeOffset _lastReport;
        private double _percent;
        private double _phasePercent;
        private long _speed;
        private long _total;
        private long _downloaded;
        private string _phase = "Preparing";

        public async Task ReadAsync(string line)
        {
            var isVerification = line.Contains("verification progress", StringComparison.OrdinalIgnoreCase)
                || line.Contains("verifying", StringComparison.OrdinalIgnoreCase)
                || line.Contains("verification finished", StringComparison.OrdinalIgnoreCase);
            var isDependencies = line.Contains("redist", StringComparison.OrdinalIgnoreCase)
                || line.Contains("dependenc", StringComparison.OrdinalIgnoreCase);
            var isFinalizing = line.Contains("finaliz", StringComparison.OrdinalIgnoreCase);
            var isInstalling = line.Contains("installing", StringComparison.OrdinalIgnoreCase)
                || line.Contains("extracting", StringComparison.OrdinalIgnoreCase)
                || line.Contains("unpacking", StringComparison.OrdinalIgnoreCase);
            var previousPhase = _phase;
            if (isVerification) _phase = "Verifying";
            else if (isDependencies) _phase = "Dependencies";
            else if (isFinalizing) _phase = "Finalizing";
            else if (isInstalling) _phase = "Installing";
            else if (line.Contains("preparing download", StringComparison.OrdinalIgnoreCase)) _phase = "Preparing";
            else if (line.Contains("= Progress:", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("= Downloaded:", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("+ Download", StringComparison.OrdinalIgnoreCase)) _phase = "Downloading";
            if (!string.Equals(previousPhase, _phase, StringComparison.Ordinal)) _phasePercent = 0;

            var progressContext = line.Contains("progress", StringComparison.OrdinalIgnoreCase)
                || line.Contains("download", StringComparison.OrdinalIgnoreCase)
                || line.Contains("transfer", StringComparison.OrdinalIgnoreCase)
                || line.Contains("install", StringComparison.OrdinalIgnoreCase)
                || line.Contains("extract", StringComparison.OrdinalIgnoreCase)
                || line.Contains("unpack", StringComparison.OrdinalIgnoreCase)
                || isDependencies;
            var isNonTransferProgress = _phase is "Preparing" or "Verifying" or "Dependencies" or "Installing" or "Finalizing";
            var percent = progressContext ? PercentRegex().Match(line) : Match.Empty;
            if (isNonTransferProgress)
            {
                if (percent.Success && double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var phasePercent))
                    _phasePercent = Math.Clamp(phasePercent, 0, 100);
            }
            else
            {
                var gogProgress = GogProgressRegex().Match(line);
                if (!percent.Success && gogProgress.Success) percent = gogProgress;
                if (percent.Success && double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPercent))
                {
                    _percent = Math.Clamp(parsedPercent, 0, 100);
                    _phasePercent = _percent;
                }
            }

            if (DownloadedRegex().Match(line) is { Success: true } downloaded
                && double.TryParse(downloaded.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDownloaded))
            {
                var unit = downloaded.Groups[2].Value.ToUpperInvariant();
                var multiplier = unit.StartsWith('G') ? 1024d * 1024 * 1024 : unit.StartsWith('M') ? 1024d * 1024
                    : unit.StartsWith('K') ? 1024d : 1d;
                _downloaded = (long)Math.Clamp(parsedDownloaded * multiplier, 0, long.MaxValue);
            }

            var speed = isNonTransferProgress || !(line.Contains("download", StringComparison.OrdinalIgnoreCase)
                || line.Contains("(raw)", StringComparison.OrdinalIgnoreCase)) ? Match.Empty : SpeedRegex().Match(line);
            if (speed.Success && double.TryParse(speed.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSpeed))
            {
                var unit = speed.Groups[2].Value.ToUpperInvariant();
                var multiplier = unit.StartsWith('G') ? 1024d * 1024 * 1024 : unit.StartsWith('M') ? 1024d * 1024 : unit.StartsWith('K') ? 1024d : 1d;
                _speed = (long)Math.Min(long.MaxValue, parsedSpeed * multiplier);
                if (_phase == "Preparing") _phase = "Downloading";
            }
            else if (isNonTransferProgress) _speed = 0;
            var total = progressContext && !isNonTransferProgress ? TotalRegex().Match(line) : Match.Empty;
            if (!isNonTransferProgress && total.Success && long.TryParse(total.Groups[2].Value, CultureInfo.InvariantCulture, out var bytes)) _total = bytes;
            if (report is null) return;
            await _gate.WaitAsync();
            try
            {
                if (_lastReport != default && DateTimeOffset.UtcNow - _lastReport < TimeSpan.FromMilliseconds(800)) return;
                _lastReport = DateTimeOffset.UtcNow;
                await report(new EngineProgress(_percent, _speed, _total, _downloaded, _phase, _phasePercent));
            }
            finally { _gate.Release(); }
        }
    }

    [GeneratedRegex(@"([0-9]{1,3}(?:\.[0-9]+)?)\s*%", RegexOptions.CultureInvariant)] private static partial Regex PercentRegex();
    [GeneratedRegex(@"([0-9]+(?:\.[0-9]+)?)\s*(B|KB|KiB|MB|MiB|GB|GiB)\s*/s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex SpeedRegex();
    [GeneratedRegex(@"([0-9]+)\s*(?:of|/)\s*([0-9]+)\s*(?:B|bytes)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TotalRegex();
    [GeneratedRegex(@"=\s*Progress:\s*([0-9]+(?:\.[0-9]+)?)\s+[0-9]+/[0-9]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex GogProgressRegex();
    [GeneratedRegex(@"=\s*Downloaded:\s*([0-9]+(?:\.[0-9]+)?)\s*(B|KiB|MiB|GiB)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DownloadedRegex();
}
