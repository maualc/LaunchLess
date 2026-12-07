using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.PluginSdk;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins.Host;

public sealed record PluginHostCrashInfo(
    int? ExitCode,
    IReadOnlyList<string> ActivePluginIds,
    string? InFlightPluginId,
    bool CircuitBreakerTripped,
    int RecentCrashCount);

internal sealed record LoadedPluginCapabilities(
    string PluginId,
    string PluginName,
    IReadOnlySet<string> Interfaces,
    string? MetadataProviderName,
    string? OffersProviderName,
    string? AchievementProviderName,
    string? FriendProviderName,
    string? LibraryProviderName = null,
    string? EmulatorCatalogProviderName = null,
    string? RomCatalogProviderName = null);

internal sealed class PluginHostClient : IAsyncDisposable
{
    private static readonly TimeSpan DefaultRpcTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProviderRpcTimeout = TimeSpan.FromSeconds(30);
    internal const int MaxAutoRestartsInWindow = 2;
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(3);

    private readonly PluginManagerService _manager;
    private readonly LibraryStore _store;
    private readonly InAppNotificationCenter? _notifications;
    private readonly string _profileDataRoot;
    private readonly string _appVersion;
    private readonly string _hostExecutablePath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginRpcEnvelope>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _inFlightPluginCalls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoadedPluginCapabilities> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _notificationRate = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _crashGate = new();
    private readonly Queue<DateTimeOffset> _recentCrashes = new();

    private Process? _process;
    private IntPtr _jobHandle;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _sessionCts;
    private Task? _readerTask;
    private volatile bool _stoppingIntentionally;
    private bool _disposed;

    public event Action<PluginHostCrashInfo>? HostCrashed;

    public void ResetCrashCounter()
    {
        lock (_crashGate) _recentCrashes.Clear();
    }

    public PluginHostClient(
        PluginManagerService manager,
        LibraryStore store,
        string profileDataRoot,
        string appVersion,
        InAppNotificationCenter? notifications = null,
        string? hostExecutablePath = null)
    {
        _manager = manager;
        _store = store;
        _profileDataRoot = Path.GetFullPath(profileDataRoot);
        _appVersion = appVersion;
        _notifications = notifications;
        _hostExecutablePath = hostExecutablePath ?? ResolveDefaultHostExecutablePath();
    }

    internal static string ResolveDefaultHostExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var standaloneName = OperatingSystem.IsWindows() ? "LaunchLess.PluginHost.exe" : "LaunchLess.PluginHost";
        var standalonePath = Path.Combine(baseDir, standaloneName);
        if (File.Exists(standalonePath))
            return standalonePath;

        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "LaunchLess.slnx"))) continue;
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                var candidate = Path.Combine(dir.FullName, "src", "LaunchLess.PluginHost", "bin", cfg, "net10.0", standaloneName);
                if (File.Exists(candidate)) return candidate;
            }
            break;
        }

        return Environment.ProcessPath
            ?? Path.Combine(baseDir, OperatingSystem.IsWindows() ? "LaunchLess.exe" : "LaunchLess.App.Avalonia");
    }

    internal static int ForwardToStandaloneHost(string[] args)
    {
        var hostPath = ResolveDefaultHostExecutablePath();
        var selfPath = Environment.ProcessPath;
        if (!File.Exists(hostPath)
            || (!string.IsNullOrWhiteSpace(selfPath)
                && string.Equals(Path.GetFullPath(hostPath), Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase)))
        {
            return 2;
        }

        var start = new ProcessStartInfo(hostPath) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start);
        if (child is null) return 2;
        child.WaitForExit();
        return child.ExitCode;
    }

    public bool IsRunning => _process is { HasExited: false } && _pipe is { IsConnected: true };
    internal int? HostProcessId => _process is { HasExited: false } process ? process.Id : null;
    public IReadOnlyCollection<LoadedPluginCapabilities> LoadedPlugins => _loaded.Values.ToArray();

    public async Task SyncEnabledCodePluginsAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_manager.IsSafeModeActive)
            {
                await StopHostUnsafeAsync().ConfigureAwait(false);
                return;
            }

            var desired = _manager.Plugins
                .Where(p => p.IsEnabled && p.Manifest.Kind == PluginKind.DotNet
                    && (p.EffectiveHealth == PluginHealthState.Ready || (IsRunning && _loaded.ContainsKey(p.Id))))
                .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

            if (desired.Count == 0)
            {
                await StopHostUnsafeAsync().ConfigureAwait(false);
                return;
            }

            await EnsureStartedUnsafeAsync(ct).ConfigureAwait(false);

            // Unload removed/disabled/quarantined plugins first.
            foreach (var loadedId in _loaded.Keys.ToArray())
            {
                if (!desired.ContainsKey(loadedId))
                {
                    try { await SendRpcCoreAsync("unloadPlugin", loadedId, null, DefaultRpcTimeout, ct).ConfigureAwait(false); }
                    catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", $"Failed unloading plugin {loadedId}", error); }
                    _loaded.TryRemove(loadedId, out _);
                }
            }

            // Load or reload enabled ready plugins.
            foreach (var plugin in desired.Values)
            {
                if (!IsRunning) break;
                if (_loaded.ContainsKey(plugin.Id) || plugin.EffectiveHealth != PluginHealthState.Ready) continue;
                await LoadSinglePluginUnsafeAsync(plugin, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task ForceReleasePluginAssembliesAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopHostUnsafeAsync().ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task ReloadPluginAsync(string pluginId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded.TryRemove(pluginId, out _) && IsRunning)
            {
                try { await SendRpcCoreAsync("unloadPlugin", pluginId, null, DefaultRpcTimeout, ct).ConfigureAwait(false); }
                catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", $"Unload before reload failed for {pluginId}", error); }
            }
        }
        finally { _lifecycleGate.Release(); }

        await SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            var resp = await SendRpcCoreAsync("ping", null, null, DefaultRpcTimeout, ct).ConfigureAwait(false);
            return resp.Ok;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Plugin host ping failed", error);
            return false;
        }
    }

    public async Task<T?> InvokePluginAsync<T>(string pluginId, string method, object? payload, bool isProviderCall, CancellationToken ct = default, TimeSpan? timeoutOverride = null)
    {
        if (!IsRunning || !_loaded.ContainsKey(pluginId)) return default;
        var timeout = timeoutOverride ?? (isProviderCall ? ProviderRpcTimeout : DefaultRpcTimeout);
        try
        {
            var element = payload is null ? (JsonElement?)null : PluginRpcFraming.ToElement(payload);
            var response = await SendRpcCoreAsync(method, pluginId, element, timeout, ct).ConfigureAwait(false);
            if (!response.Ok)
            {
                await _manager.RecordRuntimeFailureAsync(pluginId, response.Error ?? $"Error en {method}.", fatal: false, CancellationToken.None).ConfigureAwait(false);
                return default;
            }
            await _manager.RecordRuntimeSuccessAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            return PluginRpcFraming.FromElement<T>(response.Payload);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PluginHostDisconnectedException)
        {
            // Failure attribution is handled once by HandleUnexpectedHostCrashAsync.
            return default;
        }
        catch (TimeoutException error)
        {
            await _manager.RecordRuntimeFailureAsync(pluginId, $"Tiempo de espera agotado en {method}: {error.Message}", fatal: false, CancellationToken.None).ConfigureAwait(false);
            return default;
        }
        catch (Exception error)
        {
            await _manager.RecordRuntimeFailureAsync(pluginId, $"{method}: {error.Message}", fatal: false, CancellationToken.None).ConfigureAwait(false);
            return default;
        }
    }

    public async Task InvokeVoidPluginAsync(string pluginId, string method, object? payload, CancellationToken ct = default)
    {
        if (!IsRunning || !_loaded.ContainsKey(pluginId)) return;
        try
        {
            var element = payload is null ? (JsonElement?)null : PluginRpcFraming.ToElement(payload);
            var response = await SendRpcCoreAsync(method, pluginId, element, DefaultRpcTimeout, ct).ConfigureAwait(false);
            if (!response.Ok)
                await _manager.RecordRuntimeFailureAsync(pluginId, response.Error ?? $"Error en {method}.", fatal: false, CancellationToken.None).ConfigureAwait(false);
            else
                await _manager.RecordRuntimeSuccessAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PluginHostDisconnectedException)
        {
            // Failure attribution is handled once by HandleUnexpectedHostCrashAsync.
        }
        catch (Exception error)
        {
            await _manager.RecordRuntimeFailureAsync(pluginId, $"{method}: {error.Message}", fatal: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task LoadSinglePluginUnsafeAsync(InstalledPluginRecord plugin, CancellationToken ct)
    {
        try
        {
            var settings = await _manager.GetSettingsAsync(plugin.Id, ct).ConfigureAwait(false);
            var perms = plugin.Manifest.EffectivePermissions;
            var request = new PluginLoadRequest(
                plugin.Id,
                plugin.InstallDirectory,
                AppDataPaths.PluginDataRootFor(_profileDataRoot, plugin.Id),
                plugin.Manifest.EntryAssembly!,
                plugin.Manifest.EntryType!,
                _appVersion,
                LocalizationService.CurrentCode,
                settings,
                perms.AllowedNetworkHosts,
                perms.AllowsLibraryRead,
                perms.Notifications,
                perms.Secrets);

            var resp = await SendRpcCoreAsync("loadPlugin", plugin.Id, PluginRpcFraming.ToElement(request), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!resp.Ok)
            {
                await _manager.RecordRuntimeFailureAsync(plugin.Id, resp.Error ?? "No se pudo inicializar el plugin.", fatal: false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var loadedInfo = PluginRpcFraming.FromElement<PluginLoadResponse>(resp.Payload);
            var interfaces = (loadedInfo?.ImplementedInterfaces ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _loaded[plugin.Id] = new LoadedPluginCapabilities(
                plugin.Id,
                plugin.Manifest.Name,
                interfaces,
                loadedInfo?.MetadataProviderName,
                loadedInfo?.OffersProviderName,
                loadedInfo?.AchievementProviderName,
                loadedInfo?.FriendProviderName,
                loadedInfo?.LibraryProviderName,
                loadedInfo?.EmulatorCatalogProviderName,
                loadedInfo?.RomCatalogProviderName);
        }
        catch (PluginHostDisconnectedException)
        {
            // Failure attribution is handled once by HandleUnexpectedHostCrashAsync.
        }
        catch (Exception error)
        {
            await _manager.RecordRuntimeFailureAsync(plugin.Id, $"Error al cargar el plugin: {error.Message}", fatal: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task EnsureStartedUnsafeAsync(CancellationToken ct)
    {
        if (IsRunning) return;
        await StopHostUnsafeAsync().ConfigureAwait(false);

        if (!File.Exists(_hostExecutablePath))
            throw new FileNotFoundException("No se encontró el ejecutable auxiliar de plugins.", _hostExecutablePath);

        var pipeName = $"LaunchLess.PluginHost.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var startInfo = new ProcessStartInfo(_hostExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (OperatingSystem.IsLinux() && string.Equals(Path.GetFileName(_hostExecutablePath), "dotnet", StringComparison.Ordinal))
            startInfo.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location
                ?? throw new InvalidOperationException("The LaunchLess managed entry point is unavailable."));
        startInfo.ArgumentList.Add("--plugin-host");
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--parent-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("No se pudo iniciar el proceso auxiliar de plugins.");
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var jobHandle = OperatingSystem.IsWindows() ? AttachKillOnCloseJob(process) : IntPtr.Zero;

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await server.WaitForConnectionAsync(connectTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            CloseJobHandle(ref jobHandle);
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception killError) { AppDiagnosticsLog.Warning("Plugins", "Failed killing uninitialized plugin host", killError); }
            process.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _process = process;
        _jobHandle = jobHandle;
        _pipe = server;
        _sessionCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReadLoopAsync(server, _sessionCts.Token));
    }

    private async Task ReadLoopAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var envelope = await PluginRpcFraming.ReadEnvelopeAsync(pipe, ct).ConfigureAwait(false);
                if (envelope is null) break;

                if (string.Equals(envelope.Kind, "response", StringComparison.Ordinal))
                {
                    if (_pending.TryRemove(envelope.Id, out var waiter))
                        waiter.TrySetResult(envelope);
                    continue;
                }

                _ = Task.Run(() => HandleWorkerCallbackAsync(pipe, envelope, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine("PluginHostClient read loop cancelled.");
        }
        catch (IOException error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Plugin host pipe closed unexpectedly", error);
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("Plugins", "Plugin host reader error", error);
        }
        finally
        {
            var activeIds = _loaded.Keys.ToArray();
            var distinctInFlight = _inFlightPluginCalls.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var singleInFlight = distinctInFlight.Length == 1 ? distinctInFlight[0] : null;
            _loaded.Clear();
            _inFlightPluginCalls.Clear();
            foreach (var kv in _pending.ToArray())
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new PluginHostDisconnectedException("El proceso auxiliar de plugins se desconectó."));
            }

            if (!_disposed && !_stoppingIntentionally && !ct.IsCancellationRequested && !_manager.IsSafeModeActive)
            {
                int? exitCode = null;
                try
                {
                    if (_process is { HasExited: true } exitedProc) exitCode = exitedProc.ExitCode;
                }
                catch { /* process already disposed */ }
                _ = Task.Run(() => HandleUnexpectedHostCrashAsync(exitCode, activeIds, singleInFlight));
            }
        }
    }

    private async Task HandleUnexpectedHostCrashAsync(int? exitCode, IReadOnlyList<string> activePluginIds, string? inFlightPluginId)
    {
        if (_disposed || _stoppingIntentionally || _manager.IsSafeModeActive) return;

        int recentCount;
        var now = DateTimeOffset.UtcNow;
        lock (_crashGate)
        {
            while (_recentCrashes.Count > 0 && now - _recentCrashes.Peek() > CrashWindow)
                _recentCrashes.Dequeue();
            _recentCrashes.Enqueue(now);
            recentCount = _recentCrashes.Count;
        }

        var circuitBreakerTripped = recentCount > MaxAutoRestartsInWindow;
        var suspects = !string.IsNullOrWhiteSpace(inFlightPluginId)
            ? new[] { inFlightPluginId }
            : activePluginIds;

        AppDiagnosticsLog.Error("Plugins",
            $"Plugin host exited unexpectedly (exitCode={exitCode?.ToString() ?? "?"}, crashes={recentCount}/{MaxAutoRestartsInWindow}, circuitBreaker={circuitBreakerTripped}, inFlight={inFlightPluginId ?? "none"}).");

        if (circuitBreakerTripped)
        {
            _manager.TriggerInSessionSafeMode(suspects);
            try
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try { await StopHostUnsafeAsync().ConfigureAwait(false); }
                finally { _lifecycleGate.Release(); }
            }
            catch (ObjectDisposedException) { return; }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(inFlightPluginId))
            {
                try
                {
                    await _manager.RecordRuntimeFailureAsync(
                        inFlightPluginId,
                        "El proceso auxiliar de plugins se cerró inesperadamente durante la ejecución.",
                        fatal: false,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    AppDiagnosticsLog.Warning("Plugins", "Failed recording host crash failure for in-flight plugin", error);
                }
            }

            try
            {
                await SyncEnabledCodePluginsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { return; }
            catch (Exception error)
            {
                AppDiagnosticsLog.Error("Plugins", "Failed restarting plugin host after unexpected crash", error);
            }
        }

        if (_disposed) return;
        HostCrashed?.Invoke(new PluginHostCrashInfo(
            exitCode,
            activePluginIds,
            inFlightPluginId,
            circuitBreakerTripped,
            recentCount));
    }

    private sealed class PluginHostDisconnectedException(string message) : IOException(message);

    private async Task HandleWorkerCallbackAsync(NamedPipeServerStream pipe, PluginRpcEnvelope request, CancellationToken ct)
    {
        PluginRpcEnvelope response;
        try
        {
            var result = await ExecuteHostCallbackAsync(request, ct).ConfigureAwait(false);
            response = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "response", request.Id, Payload: result, Ok: true);
        }
        catch (Exception error)
        {
            response = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "response", request.Id, Ok: false, Error: error.Message);
        }

        try
        {
            if (pipe.IsConnected)
                await PluginRpcFraming.WriteEnvelopeAsync(pipe, _writeGate, response, ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Failed sending callback response to plugin host", error);
        }
    }

    private async Task<JsonElement?> ExecuteHostCallbackAsync(PluginRpcEnvelope request, CancellationToken ct)
    {
        var pluginId = request.PluginId ?? "";
        var plugin = _manager.FindPlugin(pluginId)
            ?? throw new UnauthorizedAccessException("Plugin desconocido.");
        var perms = plugin.Manifest.EffectivePermissions;

        switch (request.Method)
        {
            case "host.getSecret":
            {
                if (!perms.Secrets) throw new UnauthorizedAccessException("Permiso de secretos denegado.");
                var key = request.Payload?.GetProperty("key").GetString() ?? "";
                var val = await _manager.Secrets.GetSecretAsync(pluginId, key, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(val);
            }
            case "host.setSecret":
            {
                if (!perms.Secrets) throw new UnauthorizedAccessException("Permiso de secretos denegado.");
                var key = request.Payload?.GetProperty("key").GetString() ?? "";
                var val = request.Payload?.TryGetProperty("value", out var v) == true && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                await _manager.Secrets.SetSecretAsync(pluginId, key, val, ct).ConfigureAwait(false);
                return null;
            }
            case "host.getLibraryGames":
            {
                if (!perms.AllowsLibraryRead) throw new UnauthorizedAccessException("Permiso de lectura de biblioteca denegado.");
                var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
                var mapped = games.Select(ToPluginGameInfo).ToArray();
                return PluginRpcFraming.ToElement(mapped);
            }
            case "host.notify":
            {
                if (!perms.Notifications) throw new UnauthorizedAccessException("Permiso de notificaciones denegado.");
                if (_notifications is null) return null;
                var req = PluginRpcFraming.FromElement<PluginNotificationRequest>(request.Payload);
                if (req is null || string.IsNullOrWhiteSpace(req.Title)) return null;
                if (!AllowNotificationRate(pluginId)) return null;
                var kind = req.Severity == PluginNotificationSeverity.Warning ? InAppNotificationKind.Warning : InAppNotificationKind.Notice;
                _notifications.Enqueue(new InAppNotification(
                    $"plugin:{pluginId}:{req.Key}",
                    kind,
                    req.Title.Trim(),
                    req.Message?.Trim()), DateTimeOffset.UtcNow);
                return null;
            }
            case "host.log":
            {
                var level = request.Payload?.TryGetProperty("level", out var lv) == true ? lv.GetString() ?? "INFO" : "INFO";
                var msg = request.Payload?.TryGetProperty("message", out var ms) == true ? ms.GetString() ?? "" : "";
                AppDiagnosticsLog.Record(level, $"Plugin:{pluginId}", msg);
                return null;
            }
            default:
                throw new NotSupportedException($"Callback de host no soportado: '{request.Method}'.");
        }
    }

    internal static PluginGameInfo ToPluginGameInfo(Game game) => new(
        game.Id, game.Title, game.Platform, game.ExecutablePath, game.WorkingDirectory, game.Tags, game.IsFavorite,
        game.IsInstalled, game.PlaytimeSeconds, game.LastPlayedAtUtc,
        game.SourceCopies.Select(copy => new PluginGameCopyInfo(copy.Id, copy.Store, copy.ExternalId, copy.LaunchTarget,
            copy.WorkingDirectory, copy.IsInstalled, copy.PlaytimeSeconds)).ToArray());

    private bool AllowNotificationRate(string pluginId)
    {
        var now = DateTimeOffset.UtcNow;
        var queue = _notificationRate.GetOrAdd(pluginId, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > TimeSpan.FromMinutes(1))
                queue.Dequeue();
            if (queue.Count >= 3) return false;
            queue.Enqueue(now);
            return true;
        }
    }

    private async Task<PluginRpcEnvelope> SendRpcCoreAsync(
        string method,
        string? pluginId,
        JsonElement? payload,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("El proceso auxiliar de plugins no está activo.");
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PluginRpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        if (!string.IsNullOrWhiteSpace(pluginId))
            _inFlightPluginCalls[id] = pluginId;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested) tcs.TrySetCanceled(ct);
            else tcs.TrySetException(new TimeoutException($"La llamada '{method}' superó {timeout.TotalSeconds:0} s."));
        });

        try
        {
            var envelope = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "request", id, method, pluginId, payload);
            await PluginRpcFraming.WriteEnvelopeAsync(pipe, _writeGate, envelope, timeoutCts.Token).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _inFlightPluginCalls.TryRemove(id, out _);
        }
    }

    private async Task StopHostUnsafeAsync()
    {
        _stoppingIntentionally = true;
        try
        {
            _loaded.Clear();
            _inFlightPluginCalls.Clear();
            if (_pipe is { IsConnected: true })
            {
                try { await SendRpcCoreAsync("shutdown", null, null, TimeSpan.FromSeconds(1.5), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Graceful plugin host shutdown did not complete", error); }
            }

            try { _sessionCts?.Cancel(); }
            catch (ObjectDisposedException) { Trace.WriteLine("PluginHostClient session CTS already disposed."); }
            if (_pipe is not null)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
                _pipe = null;
            }
            if (_readerTask is not null)
            {
                try { await Task.WhenAny(_readerTask, Task.Delay(500)).ConfigureAwait(false); }
                catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Plugin host reader shutdown error", error); }
                _readerTask = null;
            }
            if (_process is not null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        if (!_process.WaitForExit(1000))
                            _process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Failed terminating plugin host process", error); }
                _process.Dispose();
                _process = null;
            }
            CloseJobHandle(ref _jobHandle);
            _sessionCts?.Dispose();
            _sessionCts = null;
        }
        finally
        {
            _stoppingIntentionally = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try { await StopHostUnsafeAsync().ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
        _lifecycleGate.Dispose();
        _writeGate.Dispose();
    }

    private static IntPtr AttachKillOnCloseJob(Process process)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };
            var length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ptr, (uint)length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally { Marshal.FreeHGlobal(ptr); }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", "Failed attaching plugin host to kill-on-close job", error);
            CloseHandle(job);
            return IntPtr.Zero;
        }
    }

    private static void CloseJobHandle(ref IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        CloseHandle(handle);
        handle = IntPtr.Zero;
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
