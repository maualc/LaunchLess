using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.PluginSdk;

internal static class LinuxPluginHostCheck
{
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
}
