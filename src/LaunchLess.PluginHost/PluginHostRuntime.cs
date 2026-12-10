using LaunchLess.PluginSdk;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins.Host;

internal static partial class PluginHostEntryPoint
{
    private sealed class LoadedPluginInstance(
        string pluginId,
        PluginLoadContext loadContext,
        ILaunchLessPlugin instance,
        RemotePluginHostContext context)
    {
        public string PluginId { get; } = pluginId;
        public PluginLoadContext LoadContext { get; } = loadContext;
        public ILaunchLessPlugin Instance { get; } = instance;
        public RemotePluginHostContext Context { get; } = context;
    }

    private sealed class RemotePluginHostContext(
        PluginLoadRequest request,
        Func<string, string, JsonElement?, CancellationToken, Task<JsonElement?>> callHost) : IPluginHostContext
    {
        public string PluginId => request.PluginId;
        public string PluginDirectory => request.PluginDirectory;
        public string DataDirectory => request.DataDirectory;
        public string AppVersion => request.AppVersion;
        public string UiLanguage => request.UiLanguage;
        public IReadOnlyDictionary<string, string> Settings => request.Settings;

        public async Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            if (!request.AllowSecrets) throw new UnauthorizedAccessException("El plugin no tiene permiso de secretos.");
            var res = await callHost("host.getSecret", PluginId, PluginRpcFraming.ToElement(new { key }), cancellationToken).ConfigureAwait(false);
            return PluginRpcFraming.FromElement<string?>(res);
        }

        public async Task SetSecretAsync(string key, string? value, CancellationToken cancellationToken = default)
        {
            if (!request.AllowSecrets) throw new UnauthorizedAccessException("El plugin no tiene permiso de secretos.");
            await callHost("host.setSecret", PluginId, PluginRpcFraming.ToElement(new { key, value }), cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<PluginGameInfo>> GetLibraryGamesAsync(CancellationToken cancellationToken = default)
        {
            if (!request.AllowLibraryRead) throw new UnauthorizedAccessException("El plugin no tiene permiso de lectura de biblioteca.");
            var res = await callHost("host.getLibraryGames", PluginId, null, cancellationToken).ConfigureAwait(false);
            return PluginRpcFraming.FromElement<PluginGameInfo[]>(res) ?? [];
        }

        public async Task NotifyAsync(PluginNotificationRequest notification, CancellationToken cancellationToken = default)
        {
            if (!request.AllowNotifications) throw new UnauthorizedAccessException("El plugin no tiene permiso de notificaciones.");
            await callHost("host.notify", PluginId, PluginRpcFraming.ToElement(notification), cancellationToken).ConfigureAwait(false);
        }

        public HttpClient CreateHttpClient() => new(new PluginNetworkPolicyHandler(request.AllowedNetworkHosts))
        {
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };

        public void LogInfo(string message) => FireLog("INFO", message);
        public void LogWarning(string message) => FireLog("WARN", message);
        public void LogError(string message, Exception? error = null) =>
            FireLog("ERROR", error is null ? message : $"{message} ({error.GetType().Name}: {error.Message})");

        private void FireLog(string level, string message)
        {
            _ = Task.Run(async () =>
            {
                try { await callHost("host.log", PluginId, PluginRpcFraming.ToElement(new { level, message }), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { Trace.WriteLine($"PluginHost log forward failed: {error.GetType().Name}"); }
            });
        }
    }

    private static partial async Task<int> RunAsync(string[] args)
    {
        var pipeName = GetArgValue(args, "--pipe");
        var parentPidText = GetArgValue(args, "--parent-pid");
        if (string.IsNullOrWhiteSpace(pipeName)) return 2;

        using var lifetime = new CancellationTokenSource();
        using var shutdownWindow = OperatingSystem.IsWindows() ? new RestartManagerShutdownWindow(lifetime) : null;
        using var terminate = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            lifetime.Cancel();
        }) : null;
        if (OperatingSystem.IsLinux())
            TrySetLinuxParentDeathSignal();
        if (int.TryParse(parentPidText, out var parentPid) && parentPid > 0)
            _ = MonitorParentAsync(parentPid, lifetime);

        var loaded = new ConcurrentDictionary<string, LoadedPluginInstance>(StringComparer.OrdinalIgnoreCase);
        var pendingCallbacks = new ConcurrentDictionary<string, TaskCompletionSource<PluginRpcEnvelope>>(StringComparer.Ordinal);
        using var writeGate = new SemaphoreSlim(1, 1);

        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var closePipeOnCancel = lifetime.Token.Register(() =>
            {
                try { pipe.Dispose(); }
                catch (Exception error) { Trace.WriteLine($"PluginHost pipe cancel dispose: {error.GetType().Name}"); }
            });
            await pipe.ConnectAsync(15_000, lifetime.Token).ConfigureAwait(false);

            async Task<JsonElement?> CallHostAsync(string method, string pluginId, JsonElement? payload, CancellationToken ct)
            {
                var id = Guid.NewGuid().ToString("N");
                var tcs = new TaskCompletionSource<PluginRpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingCallbacks[id] = tcs;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                try
                {
                    var req = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "request", id, method, pluginId, payload);
                    await PluginRpcFraming.WriteEnvelopeAsync(pipe, writeGate, req, linked.Token).ConfigureAwait(false);
                    using var reg = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));
                    var resp = await tcs.Task.ConfigureAwait(false);
                    if (!resp.Ok) throw new InvalidOperationException(resp.Error ?? "Host callback failed.");
                    return resp.Payload;
                }
                finally
                {
                    pendingCallbacks.TryRemove(id, out _);
                }
            }

            while (!lifetime.IsCancellationRequested && pipe.IsConnected)
            {
                var envelope = await PluginRpcFraming.ReadEnvelopeAsync(pipe, lifetime.Token).ConfigureAwait(false);
                if (envelope is null) break;

                if (string.Equals(envelope.Kind, "response", StringComparison.Ordinal))
                {
                    if (pendingCallbacks.TryRemove(envelope.Id, out var waiter))
                        waiter.TrySetResult(envelope);
                    continue;
                }

                if (string.Equals(envelope.Method, "shutdown", StringComparison.Ordinal))
                {
                    await ShutdownAllAsync(loaded).ConfigureAwait(false);
                    var ack = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "response", envelope.Id, Ok: true);
                    await PluginRpcFraming.WriteEnvelopeAsync(pipe, writeGate, ack, CancellationToken.None).ConfigureAwait(false);
                    break;
                }

                _ = Task.Run(async () =>
                {
                    PluginRpcEnvelope response;
                    try
                    {
                        var result = await DispatchAsync(envelope, loaded, CallHostAsync, lifetime.Token).ConfigureAwait(false);
                        response = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "response", envelope.Id, Payload: result, Ok: true);
                    }
                    catch (Exception error)
                    {
                        response = new PluginRpcEnvelope(PluginSdkConstants.ProtocolVersion, "response", envelope.Id, Ok: false, Error: $"{error.GetType().Name}: {error.Message}");
                    }

                    try
                    {
                        if (pipe.IsConnected)
                            await PluginRpcFraming.WriteEnvelopeAsync(pipe, writeGate, response, lifetime.Token).ConfigureAwait(false);
                    }
                    catch (Exception writeError) { Trace.WriteLine($"PluginHost response write failed: {writeError.GetType().Name}"); }
                }, lifetime.Token);
            }
        }
        catch (OperationCanceledException) { Trace.WriteLine("PluginHost cancelled."); }
        catch (ObjectDisposedException) { Trace.WriteLine("PluginHost pipe closed on cancellation."); }
        catch (IOException ioError) { Trace.WriteLine($"PluginHost pipe closed: {ioError.Message}"); }
        finally
        {
            foreach (var kv in pendingCallbacks.ToArray())
            {
                if (pendingCallbacks.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new IOException("La conexión con LaunchLess se cerró."));
            }
            await ShutdownAllAsync(loaded).ConfigureAwait(false);
            shutdownWindow?.NotifyExiting();
        }

        return 0;
    }

    private static async Task<JsonElement?> DispatchAsync(
        PluginRpcEnvelope envelope,
        ConcurrentDictionary<string, LoadedPluginInstance> loaded,
        Func<string, string, JsonElement?, CancellationToken, Task<JsonElement?>> callHost,
        CancellationToken ct)
    {
        switch (envelope.Method)
        {
            case "ping":
                return PluginRpcFraming.ToElement(new { pong = true, pid = Environment.ProcessId, apiVersion = PluginSdkConstants.ApiVersion });

            case "loadPlugin":
            {
                var req = PluginRpcFraming.FromElement<PluginLoadRequest>(envelope.Payload)
                    ?? throw new InvalidDataException("Solicitud de carga vacía.");
                var assemblyPath = PluginManifestValidator.ResolveContainedPath(req.PluginDirectory, req.EntryAssembly)
                    ?? throw new InvalidDataException("Ruta de ensamblado no válida.");
                Directory.CreateDirectory(req.DataDirectory);

                var context = new PluginLoadContext(req.PluginId, assemblyPath);
                ILaunchLessPlugin plugin;
                try
                {
                    var assembly = context.LoadFromAssemblyPath(assemblyPath);
                    var type = assembly.GetType(req.EntryType, throwOnError: true, ignoreCase: false)
                        ?? throw new InvalidOperationException($"No se encontró el tipo '{req.EntryType}' en '{req.EntryAssembly}'.");
                    if (Activator.CreateInstance(type) is not ILaunchLessPlugin created)
                        throw new InvalidOperationException($"El tipo '{req.EntryType}' no implementa ILaunchLessPlugin.");
                    plugin = created;

                    var hostContext = new RemotePluginHostContext(req, callHost);
                    await plugin.InitializeAsync(hostContext, ct).ConfigureAwait(false);
                    var instance = new LoadedPluginInstance(req.PluginId, context, plugin, hostContext);
                    if (loaded.TryRemove(req.PluginId, out var old))
                        await UnloadOneAsync(old).ConfigureAwait(false);
                    loaded[req.PluginId] = instance;
                }
                catch
                {
                    context.Unload();
                    throw;
                }

                var interfaces = new List<string>();
                if (plugin is IGameLifecyclePlugin) interfaces.Add("lifecycle");
                if (plugin is IGameActionPlugin) interfaces.Add("actions");
                if (plugin is IPluginMetadataProvider) interfaces.Add("metadata");
                if (plugin is IPluginOffersProvider) interfaces.Add("offers");
                if (plugin is IPluginAchievementProvider) interfaces.Add("achievements");
                if (plugin is IPluginFriendSource) interfaces.Add("friends");
                if (plugin is IPluginLibraryProvider) interfaces.Add("library");
                if (plugin is IPluginEmulatorCatalogProvider) interfaces.Add("emulation.directory");
                if (plugin is IPluginRomCatalogProvider) interfaces.Add("emulation.roms");

                return PluginRpcFraming.ToElement(new PluginLoadResponse(
                    interfaces,
                    (plugin as IPluginMetadataProvider)?.ProviderName,
                    (plugin as IPluginOffersProvider)?.ProviderName,
                    (plugin as IPluginAchievementProvider)?.ProviderName,
                    (plugin as IPluginFriendSource)?.ProviderName,
                    (plugin as IPluginLibraryProvider)?.ProviderName,
                    (plugin as IPluginEmulatorCatalogProvider)?.ProviderName,
                    (plugin as IPluginRomCatalogProvider)?.ProviderName));
            }

            case "unloadPlugin":
            {
                if (!string.IsNullOrWhiteSpace(envelope.PluginId) && loaded.TryRemove(envelope.PluginId, out var existing))
                    await UnloadOneAsync(existing).ConfigureAwait(false);
                return null;
            }

            case "lifecycle.launching":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is IGameLifecyclePlugin lifecycle)
                {
                    var evt = PluginRpcFraming.FromElement<PluginGameEvent>(envelope.Payload)!;
                    await lifecycle.OnGameLaunchingAsync(evt, ct).ConfigureAwait(false);
                }
                return null;
            }

            case "lifecycle.observed":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is IGameLifecyclePlugin lifecycle)
                {
                    var evt = PluginRpcFraming.FromElement<PluginGameEvent>(envelope.Payload)!;
                    await lifecycle.OnGameObservedAsync(evt, ct).ConfigureAwait(false);
                }
                return null;
            }

            case "lifecycle.sessionCompleted":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is IGameLifecyclePlugin lifecycle)
                {
                    var evt = PluginRpcFraming.FromElement<PluginSessionCompletedEvent>(envelope.Payload)!;
                    await lifecycle.OnGameSessionCompletedAsync(evt, ct).ConfigureAwait(false);
                }
                return null;
            }

            case "actions.list":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IGameActionPlugin actions) return PluginRpcFraming.ToElement(Array.Empty<PluginGameAction>());
                var game = PluginRpcFraming.FromElement<PluginGameInfo>(envelope.Payload)!;
                var list = await actions.GetGameActionsAsync(game, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(list);
            }

            case "actions.execute":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IGameActionPlugin actions)
                    return PluginRpcFraming.ToElement(new PluginActionResult(false, "El plugin no implementa acciones de juego."));
                var payload = envelope.Payload!.Value;
                var actionId = payload.GetProperty("actionId").GetString() ?? "";
                var game = payload.GetProperty("game").Deserialize<PluginGameInfo>(PluginRpcFraming.JsonOptions)!;
                var result = await actions.ExecuteGameActionAsync(actionId, game, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(result);
            }

            case "metadata.search":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginMetadataProvider provider) return PluginRpcFraming.ToElement(Array.Empty<PluginMetadataCandidate>());
                var query = PluginRpcFraming.FromElement<PluginMetadataQuery>(envelope.Payload)!;
                var candidates = await provider.SearchAsync(query, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(candidates);
            }

            case "metadata.details":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginMetadataProvider provider) return null;
                var externalId = PluginRpcFraming.FromElement<string>(envelope.Payload) ?? "";
                var details = await provider.GetDetailsAsync(externalId, ct).ConfigureAwait(false);
                return details is null ? null : PluginRpcFraming.ToElement(details);
            }

            case "offers.fetch":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginOffersProvider provider)
                    return PluginRpcFraming.ToElement(new PluginOfferBatch(false, [], "El plugin no implementa ofertas."));
                var req = PluginRpcFraming.FromElement<PluginOffersRequest>(envelope.Payload)!;
                var batch = await provider.FetchOffersAsync(req, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(batch);
            }

            case "achievements.catalog":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginAchievementProvider provider)
                    return PluginRpcFraming.ToElement(new PluginAchievementCatalog([], false));
                var ctx = PluginRpcFraming.FromElement<PluginAchievementContext>(envelope.Payload)!;
                var catalog = await provider.ReadCatalogAsync(ctx, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(catalog);
            }

            case "achievements.progress":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginAchievementProvider provider)
                    return PluginRpcFraming.ToElement(new PluginAchievementProgress([], false));
                var ctx = PluginRpcFraming.FromElement<PluginAchievementContext>(envelope.Payload)!;
                var progress = await provider.ReadProgressAsync(ctx, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(progress);
            }

            case "friends.read":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginFriendSource provider)
                    return PluginRpcFraming.ToElement(new PluginFriendResult(false, [], "El plugin no implementa amigos."));
                var result = await provider.ReadFriendsAsync(ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(result);
            }

            case "library.read":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginLibraryProvider provider)
                    return PluginRpcFraming.ToElement(new PluginLibrarySnapshot(false, "", "", [], false, "El plugin no implementa biblioteca."));
                var snapshot = await provider.ReadLibraryAsync(ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(snapshot);
            }

            case "emulation.catalog":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginEmulatorCatalogProvider provider)
                    return PluginRpcFraming.ToElement(new PluginEmulatorCatalog(null, [], []));
                var catalog = await provider.GetCatalogAsync(ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(catalog);
            }

            case "roms.info":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginRomCatalogProvider provider)
                    return null;
                var info = await provider.GetCatalogInfoAsync(ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(info);
            }

            case "roms.search":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginRomCatalogProvider provider)
                    return PluginRpcFraming.ToElement(new PluginRomSearchPage(false, [], 1, 1, "El plugin no implementa catálogo de ROMs."));
                var query = PluginRpcFraming.FromElement<PluginRomSearchQuery>(envelope.Payload) ?? new PluginRomSearchQuery("");
                var page = await provider.SearchRomsAsync(query, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(page);
            }

            case "roms.download":
            {
                var item = RequireLoaded(loaded, envelope.PluginId);
                if (item.Instance is not IPluginRomCatalogProvider provider)
                    return PluginRpcFraming.ToElement(new PluginRomDownloadResult(false, null, "El plugin no implementa descargas de ROMs."));
                var req = PluginRpcFraming.FromElement<PluginRomDownloadRequest>(envelope.Payload)!;
                var result = await provider.DownloadRomAsync(req, ct).ConfigureAwait(false);
                return PluginRpcFraming.ToElement(result);
            }

            default:
                throw new NotSupportedException($"Método RPC desconocido: '{envelope.Method}'.");
        }
    }

    private static LoadedPluginInstance RequireLoaded(ConcurrentDictionary<string, LoadedPluginInstance> loaded, string? pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || !loaded.TryGetValue(pluginId, out var instance))
            throw new InvalidOperationException($"El plugin '{pluginId}' no está cargado.");
        return instance;
    }

    private static async Task ShutdownAllAsync(ConcurrentDictionary<string, LoadedPluginInstance> loaded)
    {
        foreach (var key in loaded.Keys.ToArray())
        {
            if (loaded.TryRemove(key, out var item))
                await UnloadOneAsync(item).ConfigureAwait(false);
        }
    }

    private static async Task UnloadOneAsync(LoadedPluginInstance item)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await item.Instance.ShutdownAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) { Trace.WriteLine($"PluginHost shutdown error ({item.PluginId}): {error.GetType().Name}"); }
        try { item.LoadContext.Unload(); }
        catch (Exception error) { Trace.WriteLine($"PluginHost unload error ({item.PluginId}): {error.GetType().Name}"); }
    }

    private static async Task MonitorParentAsync(int parentPid, CancellationTokenSource lifetime)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) { Trace.WriteLine($"PluginHost parent monitor exited: {error.GetType().Name}"); }
        try { lifetime.Cancel(); }
        catch (ObjectDisposedException) { Trace.WriteLine("PluginHost lifetime already disposed."); }
    }

    private static void TrySetLinuxParentDeathSignal()
    {
        if (!OperatingSystem.IsLinux()) return;
        const int prSetPdeathsig = 1;
        const int sigTerm = 15;
        try { _ = Prctl(prSetPdeathsig, sigTerm, 0, 0, 0); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);

    private static string? GetArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
