using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxGameLaunchAutomation(
    IReadOnlyList<GameLaunchTool> Tools,
    GameLaunchOverrides? Overrides);

/// <summary>In-memory ring buffer of recent Linux per-game companion tool execution logs (max 20 sessions).</summary>
public sealed class LinuxGameLaunchSessionLogStore
{
    public static LinuxGameLaunchSessionLogStore Shared { get; } = new();

    private const int MaxSessions = 20;
    private readonly object _gate = new();
    private readonly LinkedList<SessionBucket> _sessions = new();

    private sealed class SessionBucket(string launchId, long gameId, string gameTitle, DateTimeOffset startedAtUtc)
    {
        public string LaunchId { get; } = launchId;
        public long GameId { get; } = gameId;
        public string GameTitle { get; } = gameTitle;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public List<GameLaunchToolExecutionEvent> Events { get; } = [];
    }

    public void Record(string launchId, long gameId, string gameTitle, GameLaunchToolExecutionEvent evt)
    {
        lock (_gate)
        {
            var existing = _sessions.FirstOrDefault(s => string.Equals(s.LaunchId, launchId, StringComparison.Ordinal));
            if (existing is null)
            {
                existing = new SessionBucket(launchId, gameId, gameTitle, evt.TimestampUtc);
                _sessions.AddFirst(existing);
                while (_sessions.Count > MaxSessions) _sessions.RemoveLast();
            }
            existing.Events.Add(evt);
        }
    }

    public IReadOnlyList<GameLaunchSessionLogEntry> GetLogsForGame(long gameId)
    {
        lock (_gate)
        {
            return _sessions
                .Where(s => s.GameId == gameId)
                .Select(s => new GameLaunchSessionLogEntry(s.LaunchId, s.GameId, s.GameTitle, s.StartedAtUtc, s.Events.ToArray()))
                .ToArray();
        }
    }

    public GameLaunchSessionLogEntry? GetLatestLogForGame(long gameId) => GetLogsForGame(gameId).FirstOrDefault();
}

/// <summary>
/// Executes per-game pre-launch tools, companion processes (terminated cleanly via SIGTERM/SIGKILL on game exit),
/// and post-exit tools on Linux, plus applies validated argument and environment variable overrides.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxGameLaunchToolRunner(LibraryStore store, LinuxGameLaunchSessionLogStore? logs = null)
{
    private const int SigTerm = 15;
    private const int SigKill = 9;

    private sealed record TrackedCompanion(
        string ToolId,
        string ToolName,
        int ProcessId,
        ulong ProcStartTime,
        string ExecutablePath,
        bool AutoCloseOnGameExit);

    private sealed class ActiveLaunchToolSession(Game game, GameCopy copy)
    {
        private readonly object _gate = new();
        private readonly List<TrackedCompanion> _companions = [];
        private bool _completed;

        public Game Game { get; } = game;
        public GameCopy Copy { get; } = copy;

        public bool TryAddCompanion(TrackedCompanion companion)
        {
            lock (_gate)
            {
                if (_completed) return false;
                _companions.Add(companion);
                return true;
            }
        }

        public bool TryCompleteAndDrainCompanions(out TrackedCompanion[] companions)
        {
            lock (_gate)
            {
                if (_completed)
                {
                    companions = [];
                    return false;
                }
                _completed = true;
                companions = _companions.ToArray();
                _companions.Clear();
                return true;
            }
        }
    }

    private readonly LinuxGameLaunchSessionLogStore _logs = logs ?? LinuxGameLaunchSessionLogStore.Shared;
    private readonly ConcurrentDictionary<string, ActiveLaunchToolSession> _activeSessions = new(StringComparer.Ordinal);

    public LinuxGameLaunchSessionLogStore Logs => _logs;

    public async Task<LinuxGameLaunchAutomation> GetGameLaunchAutomationAsync(long gameId, CancellationToken ct = default)
    {
        var tools = await store.GetGameLaunchToolsAsync(gameId, ct).ConfigureAwait(false);
        var overrides = await store.GetGameLaunchOverridesAsync(gameId, ct).ConfigureAwait(false);
        return new LinuxGameLaunchAutomation(tools, overrides);
    }

    public static bool IsEnvironmentVariableAllowed(string key, out string? reason) =>
        GameLaunchEnvironmentPolicy.IsVariableAllowed(key, out reason);

    public static IReadOnlyList<GameLaunchEnvironmentEntry> ParseEnvironmentLines(string text, out string? error)
    {
        error = null;
        var list = new List<GameLaunchEnvironmentEntry>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var sep = line.IndexOf('=');
            if (sep <= 0)
            {
                error = LocalizationService.FormatKey("LaunchToolsInvalidEnvLine", line);
                return [];
            }
            var key = line[..sep].Trim();
            var value = line[(sep + 1)..];
            if (value.Contains('\0'))
            {
                error = LocalizationService.FormatKey("LaunchToolsInvalidEnvLine", line);
                return [];
            }
            if (!IsEnvironmentVariableAllowed(key, out error))
                return [];
            if (indexByKey.TryGetValue(key, out var existingIndex))
                list[existingIndex] = new GameLaunchEnvironmentEntry(key, value);
            else
            {
                indexByKey[key] = list.Count;
                list.Add(new GameLaunchEnvironmentEntry(key, value));
            }
        }
        return list;
    }

    public static string FormatEnvironmentLines(IEnumerable<GameLaunchEnvironmentEntry> entries) =>
        string.Join(Environment.NewLine, entries.Select(e => $"{e.Key}={e.Value}"));

    public static string ExpandPlaceholders(string template, Game game, GameCopy? copy)
    {
        if (string.IsNullOrEmpty(template)) return "";
        var exePath = (copy?.LaunchTarget ?? game.ExecutablePath ?? "").Trim();
        var rawGameDir = copy is not null && !string.IsNullOrWhiteSpace(copy.WorkingDirectory)
            ? copy.WorkingDirectory
            : !string.IsNullOrWhiteSpace(exePath) && Path.IsPathFullyQualified(exePath)
                ? Path.GetDirectoryName(exePath) ?? ""
                : game.WorkingDirectory ?? "";
        var gameDir = rawGameDir.Length > 1 ? rawGameDir.Trim().TrimEnd('/') : rawGameDir.Trim();
        var safeTitle = (game.Title ?? "")
            .Replace("\"", "", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\0", "", StringComparison.Ordinal);

        return PlaceholderRegex().Replace(template, match => match.Value.ToLowerInvariant() switch
        {
            "{gamedir}" => gameDir,
            "{exepath}" => exePath,
            "{gametitle}" => safeTitle,
            _ => match.Value
        });
    }

    public static void ApplyOverridesToStartInfo(ProcessStartInfo psi, GameLaunchOverrides? overrides)
    {
        ArgumentNullException.ThrowIfNull(psi);
        if (overrides is null) return;
        if (!string.IsNullOrWhiteSpace(overrides.ExtraArguments))
        {
            var tokens = LaunchArguments.Tokenize(overrides.ExtraArguments);
            if (psi.ArgumentList.Count > 0 || string.IsNullOrEmpty(psi.Arguments))
            {
                foreach (var token in tokens) psi.ArgumentList.Add(token);
            }
            else
            {
                psi.Arguments = $"{psi.Arguments} {overrides.ExtraArguments.Trim()}";
            }
        }
        if (overrides.EnvironmentVariables.Count > 0 && !psi.UseShellExecute)
        {
            foreach (var entry in overrides.EnvironmentVariables)
            {
                if (IsEnvironmentVariableAllowed(entry.Key, out _) && (entry.Value is null || !entry.Value.Contains('\0')))
                    psi.Environment[entry.Key.Trim()] = entry.Value ?? "";
            }
        }
    }

    public async Task<IReadOnlyList<string>> RunPreLaunchAndCompanionsAsync(
        string launchId,
        Game game,
        GameCopy copy,
        CancellationToken ct = default)
    {
        var tools = await LoadApplicableToolsAsync(game.Id, copy.Id, ct).ConfigureAwait(false);
        if (tools.Count == 0) return [];

        var session = new ActiveLaunchToolSession(game, copy);
        _activeSessions[launchId] = session;
        var warnings = new List<string>();

        try
        {
            foreach (var tool in tools.Where(t => t.Phase == GameLaunchToolPhase.PreLaunch))
            {
                ct.ThrowIfCancellationRequested();
                var result = await ExecuteToolOnceAsync(tool, game, copy, waitForExit: tool.WaitForExit, ct).ConfigureAwait(false);
                _logs.Record(launchId, game.Id, game.Title, result.Event);
                if (!result.Event.Succeeded)
                {
                    warnings.Add($"{tool.Name}: {result.Event.Message}");
                    if (tool.FailurePolicy == GameLaunchToolFailurePolicy.AbortLaunch)
                    {
                        _activeSessions.TryRemove(launchId, out _);
                        session.TryCompleteAndDrainCompanions(out _);
                        throw new InvalidOperationException(
                            LocalizationService.FormatKey("LaunchToolsPreLaunchAborted", tool.Name, result.Event.Message));
                    }
                }
            }

            foreach (var tool in tools.Where(t => t.Phase == GameLaunchToolPhase.Companion))
            {
                ct.ThrowIfCancellationRequested();
                var result = await ExecuteToolOnceAsync(tool, game, copy, waitForExit: false, ct).ConfigureAwait(false);
                _logs.Record(launchId, game.Id, game.Title, result.Event);
                if (result.TrackedCompanion is not null)
                {
                    if (!session.TryAddCompanion(result.TrackedCompanion))
                        await CloseTrackedCompanionsAsync(launchId, session, [result.TrackedCompanion]).ConfigureAwait(false);
                }
                else if (!result.Event.Succeeded)
                {
                    warnings.Add($"{tool.Name}: {result.Event.Message}");
                    if (tool.FailurePolicy == GameLaunchToolFailurePolicy.AbortLaunch)
                    {
                        _activeSessions.TryRemove(launchId, out _);
                        if (session.TryCompleteAndDrainCompanions(out var started))
                            await CloseTrackedCompanionsAsync(launchId, session, started).ConfigureAwait(false);
                        throw new InvalidOperationException(
                            LocalizationService.FormatKey("LaunchToolsPreLaunchAborted", tool.Name, result.Event.Message));
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            _activeSessions.TryRemove(launchId, out _);
            if (session.TryCompleteAndDrainCompanions(out var started))
                await CloseTrackedCompanionsAsync(launchId, session, started).ConfigureAwait(false);
            throw;
        }

        return warnings;
    }

    public async Task CompleteSessionAsync(string launchId, bool runPostExit = true, CancellationToken ct = default)
    {
        if (!_activeSessions.TryRemove(launchId, out var session)) return;
        if (!session.TryCompleteAndDrainCompanions(out var companions)) return;

        await CloseTrackedCompanionsAsync(launchId, session, companions).ConfigureAwait(false);

        if (!runPostExit) return;

        IReadOnlyList<GameLaunchTool> tools;
        try { tools = await LoadApplicableToolsAsync(session.Game.Id, session.Copy.Id, ct).ConfigureAwait(false); }
        catch { return; }

        foreach (var tool in tools.Where(t => t.Phase == GameLaunchToolPhase.PostExit))
        {
            try
            {
                var result = await ExecuteToolOnceAsync(tool, session.Game, session.Copy, waitForExit: tool.WaitForExit, ct).ConfigureAwait(false);
                _logs.Record(launchId, session.Game.Id, session.Game.Title, result.Event);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                _logs.Record(launchId, session.Game.Id, session.Game.Title, new GameLaunchToolExecutionEvent(
                    DateTimeOffset.UtcNow, tool.Id, tool.Name, GameLaunchToolPhase.PostExit, false, null, error.Message));
            }
        }
    }

    public async Task CompleteAllActiveSessionsAsync(bool runPostExit = false)
    {
        foreach (var launchId in _activeSessions.Keys.ToArray())
            await CompleteSessionAsync(launchId, runPostExit: runPostExit, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<GameLaunchToolExecutionEvent> TestToolAsync(GameLaunchTool tool, Game game, GameCopy? copy, CancellationToken ct = default)
    {
        var result = await ExecuteToolOnceAsync(tool, game, copy, waitForExit: tool.Phase != GameLaunchToolPhase.Companion && tool.WaitForExit, ct).ConfigureAwait(false);
        _logs.Record("test-" + Guid.NewGuid().ToString("N")[..8], game.Id, game.Title, result.Event);
        return result.Event;
    }

    private async Task<IReadOnlyList<GameLaunchTool>> LoadApplicableToolsAsync(long gameId, long copyId, CancellationToken ct)
    {
        var all = await store.GetGameLaunchToolsAsync(gameId, ct).ConfigureAwait(false);
        return all.Where(t => t.IsEnabled && (t.GameCopyId is null || t.GameCopyId == copyId)).ToArray();
    }

    private async Task CloseTrackedCompanionsAsync(string launchId, ActiveLaunchToolSession session, IReadOnlyList<TrackedCompanion> companions)
    {
        foreach (var companion in companions.Where(c => c.AutoCloseOnGameExit))
        {
            try
            {
                if (companion.ProcStartTime == 0) continue;
                var current = LinuxProcfs.ReadProcess(companion.ProcessId);
                if (current is null || current.Value.StartTime != companion.ProcStartTime) continue;

                _ = LinuxSuspensionGuard.TrySignalProcess(companion.ProcessId, companion.ProcStartTime, SigTerm);
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var check = LinuxProcfs.ReadProcess(companion.ProcessId);
                    if (check is null || check.Value.StartTime != companion.ProcStartTime || check.Value.State is 'Z' or 'X')
                        break;
                    await Task.Delay(100).ConfigureAwait(false);
                }

                var survivor = LinuxProcfs.ReadProcess(companion.ProcessId);
                if (survivor is not null && survivor.Value.StartTime == companion.ProcStartTime && survivor.Value.State is not ('Z' or 'X'))
                    _ = LinuxSuspensionGuard.TrySignalProcess(companion.ProcessId, companion.ProcStartTime, SigKill);

                _logs.Record(launchId, session.Game.Id, session.Game.Title, new GameLaunchToolExecutionEvent(
                    DateTimeOffset.UtcNow, companion.ToolId, companion.ToolName, GameLaunchToolPhase.Companion,
                    true, null, LocalizationService.TranslateKey("LaunchToolsCompanionClosed")));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
            {
                // Companion already exited or is inaccessible.
            }
        }
    }

    private static async Task<(GameLaunchToolExecutionEvent Event, TrackedCompanion? TrackedCompanion)> ExecuteToolOnceAsync(
        GameLaunchTool tool,
        Game game,
        GameCopy? copy,
        bool waitForExit,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var exe = tool.ExecutablePath.Trim();
        if (!Path.IsPathFullyQualified(exe) || !File.Exists(exe))
        {
            return (new GameLaunchToolExecutionEvent(now, tool.Id, tool.Name, tool.Phase, false, null,
                LocalizationService.TranslateKey("LaunchToolsMissingExecutable")), null);
        }

        var expandedArgs = ExpandPlaceholders(tool.Arguments, game, copy);
        var workDir = !string.IsNullOrWhiteSpace(tool.WorkingDirectory)
            ? ExpandPlaceholders(tool.WorkingDirectory, game, copy)
            : Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory;
        if (!Directory.Exists(workDir)) workDir = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        foreach (var token in LaunchArguments.Tokenize(expandedArgs))
            psi.ArgumentList.Add(token);

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
            {
                return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, false, null,
                    LocalizationService.TranslateKey("LaunchToolsStartFailed")), null);
            }

            if (tool.Phase == GameLaunchToolPhase.Companion)
            {
                var procIdentity = LinuxProcfs.ReadProcess(process.Id);
                var tracked = new TrackedCompanion(tool.Id, tool.Name, process.Id, procIdentity?.StartTime ?? 0, exe, tool.AutoCloseOnGameExit);
                return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, true, null,
                    LocalizationService.FormatKey("LaunchToolsCompanionStarted", process.Id)), tracked);
            }

            if (!waitForExit)
            {
                return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, true, null,
                    LocalizationService.TranslateKey("LaunchToolsStartedDetached")), null);
            }

            var timeout = TimeSpan.FromSeconds(Math.Clamp(tool.TimeoutSeconds, 1, 120));
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var code = process.ExitCode;
                return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, code == 0, code,
                    code == 0
                        ? LocalizationService.TranslateKey("LaunchToolsExitedOk")
                        : LocalizationService.FormatKey("LaunchToolsExitedNonZero", code)), null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); } catch { }
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); } catch { }
                return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, false, null,
                    LocalizationService.FormatKey("LaunchToolsTimedOut", tool.TimeoutSeconds)), null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return (new GameLaunchToolExecutionEvent(DateTimeOffset.UtcNow, tool.Id, tool.Name, tool.Phase, false, null, error.Message), null);
        }
        finally
        {
            process?.Dispose();
        }
    }

    [GeneratedRegex(@"\{(?:gameDir|exePath|gameTitle)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();
}
