using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Linux;
using LaunchLess.PluginSdk;

internal static class LinuxPluginHostCheck
{
    [SupportedOSPlatform("linux")]
    public static async Task<int> RunAsync(string application, string pluginAssembly)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var writeGate = new SemaphoreSlim(1);
        var ct = deadline.Token;
        var pipeName = "launchless-check-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Path.GetFullPath(application)) { UseShellExecute = false };
        foreach (var argument in new[] { "--plugin-host", "--pipe", pipeName, "--parent-pid", Environment.ProcessId.ToString() })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The plugin host did not start.");
        var directory = Directory.CreateTempSubdirectory("launchless-plugin-checks-");
        try
        {
            await pipe.WaitForConnectionAsync(ct);
            var ping = await RequestAsync("ping");
            if (ping?.GetProperty("pid").GetInt32() != process.Id)
                throw new InvalidOperationException("The plugin host must execute in a separate process.");
            var assembly = Path.GetFullPath(pluginAssembly);
            var settings = new Dictionary<string, string> { ["mode"] = "linux" };
            const string pluginId = "sample.linux";
            var request = new PluginLoadRequest(pluginId, Path.GetDirectoryName(assembly)!, directory.FullName,
                Path.GetFileName(assembly), "LaunchLess.SamplePlugin.SamplePluginEntry", "0.17.0", "en-US",
                settings, [], true, true, true);
            var load = PluginRpcFraming.FromElement<PluginLoadResponse>(
                await RequestAsync("loadPlugin", pluginId, PluginRpcFraming.ToElement(request)));
            if (load?.ImplementedInterfaces.Contains("actions") != true
                || await File.ReadAllTextAsync(Path.Combine(directory.FullName, "init.txt"), ct)
                    != "token=ok-from-worker;games=0;setting=linux")
                throw new InvalidOperationException("The Linux worker did not load the sample plugin and complete its callbacks.");
            await RequestAsync("shutdown");
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidOperationException("The Linux plugin host did not shut down cleanly.");
            Console.WriteLine("PASS: Linux plugin process, named-pipe RPC, plugin load, callbacks and shutdown.");
            await CheckManagedPluginAsync(Path.GetFullPath(application), assembly, directory.FullName, ct);
            return 0;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            directory.Delete(recursive: true);
        }

        async Task<JsonElement?> RequestAsync(string method, string? plugin = null, JsonElement? payload = null)
        {
            var version = PluginSdkConstants.ProtocolVersion;
            var id = Guid.NewGuid().ToString("N");
            await PluginRpcFraming.WriteEnvelopeAsync(pipe, writeGate, new(version, "request", id, method, plugin, payload), ct);
            while (await PluginRpcFraming.ReadEnvelopeAsync(pipe, ct) is { } reply)
            {
                if (reply.Kind == "response" && reply.Id == id)
                {
                    if (!reply.Ok) throw new InvalidOperationException(reply.Error);
                    return reply.Payload;
                }
                if (reply.Kind != "request") continue;
                var response = reply.Method switch
                {
                    "host.getSecret" => PluginRpcFraming.ToElement("ok-from-worker"),
                    "host.getLibraryGames" => PluginRpcFraming.ToElement(Array.Empty<PluginGameInfo>()),
                    _ => (JsonElement?)null
                };
                await PluginRpcFraming.WriteEnvelopeAsync(pipe, writeGate,
                    new(version, "response", reply.Id, Payload: response), ct);
            }
            throw new EndOfStreamException("The Linux plugin host disconnected.");
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckManagedPluginAsync(string application, string assembly, string root, CancellationToken ct)
    {
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(root, "state"));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.Combine(root, "runtime"));
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", null);
        var paths = XdgPlatformPaths.Resolve();
        using var session = await LinuxLibrarySession.OpenAsync(paths, ct);
        var protector = new LinuxSecretProtector(paths);
        var manager = new PluginManagerService(session.Store, session.PluginsRoot, session.ProfileDataRoot, protector);
        await manager.InitializeAsync(ct: ct);
        await using var host = new PluginHostClient(manager, session.Store, session.ProfileDataRoot, "0.17.0",
            hostExecutablePath: application);
        var bundle = Path.Combine(root, "plugin-fixture.zip");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(assembly, Path.GetFileName(assembly));
            await using var manifest = zip.CreateEntry("plugin.json").Open();
            await JsonSerializer.SerializeAsync(manifest, new
            {
                schemaVersion = 1, id = "sample.linux", name = "Fixture", author = "LaunchLess",
                description = "Linux plugin fixture", kind = "dotNet", apiVersion = PluginSdkConstants.ApiVersion,
                version = "1.0.0", entryAssembly = Path.GetFileName(assembly),
                entryType = "LaunchLess.SamplePlugin.SamplePluginEntry",
                permissions = new { library = "read", secrets = true, notifications = true }
            }, cancellationToken: ct);
        }
        var plugin = await manager.InstallPackageAsync(bundle, ct);
        await host.SyncEnabledCodePluginsAsync(ct);
        if (plugin.IsEnabled || host.IsRunning) throw new InvalidOperationException("The installed plugin ran before approval.");

        await manager.ApproveAndEnableAsync(plugin.Id, ct);
        await host.SyncEnabledCodePluginsAsync(ct);
        if (!await host.PingAsync(ct) || !host.LoadedPlugins.Any(item => item.PluginId == plugin.Id)
            || await manager.Secrets.GetSecretAsync(plugin.Id, "handshakeToken", ct) != "ok-from-worker")
            throw new InvalidOperationException("The approved Linux plugin did not start or use its encrypted secret store.");

        await manager.DisableAsync(plugin.Id, ct);
        await host.SyncEnabledCodePluginsAsync(ct);
        if (host.IsRunning) throw new InvalidOperationException("The last disabled plugin left a worker running.");
        await manager.UninstallAsync(plugin.Id, ct);
        if (manager.Plugins.Count != 0 || await manager.Secrets.GetSecretAsync(plugin.Id, "handshakeToken", ct) is not null)
            throw new InvalidOperationException("Removing a Linux plugin left its catalog entry or secrets.");
        manager.MarkStartupCompleted();
        Console.WriteLine("PASS: Linux plugin install, permission approval, encrypted settings, disable and removal.");
    }
}
