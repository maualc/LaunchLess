using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunPluginRecoveryChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-prec-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var profileRoot = Path.Combine(tempRoot, "profile");
            var pluginsRoot = Path.Combine(tempRoot, "plugins");
            var store = new LibraryStore(Path.Combine(profileRoot, "library.db"));
            await store.InitializeAsync();

            var srcA = Path.Combine(tempRoot, "src-a");
            Directory.CreateDirectory(srcA);
            await File.WriteAllTextAsync(Path.Combine(srcA, "feeds.json"), """
                [{ "id": "rec-a", "name": "Feed A", "url": "https://feeds.example.com/rss.xml" }]
                """);
            await File.WriteAllTextAsync(Path.Combine(srcA, "plugin.json"), """
                {
                  "schemaVersion": 1,
                  "id": "com.example.recovery-a",
                  "name": "Recovery Plugin A",
                  "version": "1.0.0",
                  "apiVersion": "1.0",
                  "kind": "declarative",
                  "author": "LaunchLess QA",
                  "description": "Declarative test plugin for permission diff and trust inspection.",
                  "capabilities": ["news.feeds"],
                  "permissions": {
                    "library": "read",
                    "networkHosts": ["feeds.example.com"]
                  },
                  "contributions": {
                    "newsFeeds": ["feeds.json"]
                  }
                }
                """);

            var manager = new PluginManagerService(store, pluginsRoot, profileRoot, new DpapiPluginSecretProtector());
            await manager.InitializeAsync();
            var installed = await manager.InstallFolderAsync(srcA);
            await manager.ApproveAndEnableAsync(installed.Id);

            // 1. Trust snapshot full-package hash changes when any file inside package changes
            var trustV1 = PluginTrustInspector.Inspect(manager.FindPlugin(installed.Id)!);
            Check(trustV1.PackageHashSha256.Length == 64 && trustV1.FileCount >= 1 && !trustV1.PermissionDiff.HasChanges,
                "PluginTrustInspector calcula SHA-256 completo del paquete y sin cambios de permisos tras aprobar");

            // 2. Upgrade with escalated permissions preserves previous grant for visual diff
            await File.WriteAllTextAsync(Path.Combine(srcA, "plugin.json"), """
                {
                  "schemaVersion": 1,
                  "id": "com.example.recovery-a",
                  "name": "Recovery Plugin A",
                  "version": "1.1.0",
                  "apiVersion": "1.0",
                  "kind": "declarative",
                  "author": "LaunchLess QA",
                  "description": "Upgraded plugin requesting additional permissions.",
                  "capabilities": ["news.feeds"],
                  "permissions": {
                    "library": "writeMetadata",
                    "networkHosts": ["feeds.example.com", "extra.example.com"],
                    "notifications": true
                  },
                  "contributions": {
                    "newsFeeds": ["feeds.json"]
                  }
                }
                """);
            var upgraded = await manager.InstallFolderAsync(srcA);
            var trustV2 = PluginTrustInspector.Inspect(upgraded);
            Check(upgraded.EffectiveHealth == PluginHealthState.NeedsApproval
                && trustV2.PackageHashSha256 != trustV1.PackageHashSha256
                && trustV2.PermissionDiff.HasPreviousGrant
                && trustV2.PermissionDiff.Added.Count >= 2
                && trustV2.PermissionDiff.Retained.Count >= 1,
                "Actualización con nuevos permisos conserva permisos previos y produce diff exacto y nuevo SHA-256");

            // 3. Faulted retry unlocks Faulted plugin without erasing failure count until success
            await manager.ApproveAndEnableAsync(upgraded.Id);
            await manager.RecordRuntimeFailureAsync(upgraded.Id, "Simulated timeout 1");
            Check(manager.FindPlugin(upgraded.Id) is { EffectiveHealth: PluginHealthState.Faulted, State.ConsecutiveFailures: 1 },
                "Primer fallo marca el plugin en estado Faulted (1/3)");

            await manager.RetryFaultedPluginAsync(upgraded.Id);
            Check(manager.FindPlugin(upgraded.Id) is { EffectiveHealth: PluginHealthState.Ready, State.ConsecutiveFailures: 1 },
                "RetryFaultedPluginAsync devuelve el plugin a Ready conservando contador de fallos (1/3) hasta éxito real");

            await manager.RecordRuntimeFailureAsync(upgraded.Id, "Simulated timeout 2");
            await manager.RecordRuntimeFailureAsync(upgraded.Id, "Simulated timeout 3");
            Check(manager.FindPlugin(upgraded.Id) is { IsEnabled: false, EffectiveHealth: PluginHealthState.Quarantined },
                "Dos fallos más tras reintentar llevan el plugin a cuarentena (3/3)");

            // 4. In-session safe mode exposes suspects and ExitSafeModeAsync disables only suspects
            await manager.ApproveAndEnableAsync(upgraded.Id);
            manager.TriggerInSessionSafeMode([upgraded.Id]);
            Check(manager.IsSafeModeActive && manager.SafeModeSuspectPluginIds.Contains(upgraded.Id, StringComparer.OrdinalIgnoreCase),
                "TriggerInSessionSafeMode activa modo seguro en sesión y expone sospechosos");

            await manager.ExitSafeModeAsync(disableSuspectsFirst: true);
            Check(!manager.IsSafeModeActive && manager.SafeModeSuspectPluginIds.Count == 0
                && manager.FindPlugin(upgraded.Id)?.IsEnabled == false,
                "ExitSafeModeAsync(disableSuspectsFirst: true) sale del modo seguro y desactiva solo los sospechosos");

            // 5. Permission dialog renders trust & diff cleanly on STA thread
            Exception? uiError = null;
            var uiThread = new Thread(() =>
            {
                Application? createdApp = null;
                try
                {
                    if (Application.Current is null)
                    {
                        createdApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
                        var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
                        createdApp.Resources = (ResourceDictionary)XamlReader.Parse(
                            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                            + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
                    }
                    var dialog = new PluginPermissionDialog(null, upgraded.Manifest, inspectionOnly: false, installedRecord: upgraded);
                    Check(dialog.Content is not null, "PluginPermissionDialog construye tarjeta de confianza y diff de permisos");
                }
                catch (Exception ex) { uiError = ex; }
                finally
                {
                    createdApp?.Shutdown();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            uiThread.SetApartmentState(ApartmentState.STA);
            uiThread.Start();
            uiThread.Join();
            if (uiError is not null) throw uiError;

            // 6. Live out-of-process host crash recovery + circuit breaker (when LaunchLess.PluginHost.exe & SamplePlugin.dll exist)
            var baseDir = AppContext.BaseDirectory;
            var hostExe = PluginHostClient.ResolveDefaultHostExecutablePath();
            var sampleDll = Path.Combine(baseDir, "LaunchLess.SamplePlugin.dll");
            if (!File.Exists(sampleDll))
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "LaunchLess.SamplePlugin", "bin", "Release", "net10.0", "LaunchLess.SamplePlugin.dll"));
                if (File.Exists(candidate)) sampleDll = candidate;
            }
            if (File.Exists(hostExe) && File.Exists(sampleDll))
            {
                var liveProfile = Path.Combine(tempRoot, "live-profile");
                var livePlugins = Path.Combine(tempRoot, "live-plugins");
                var liveStore = new LibraryStore(Path.Combine(liveProfile, "library.db"));
                await liveStore.InitializeAsync();
                var notifications = new InAppNotificationCenter();
                await using var coordinator = new PluginRuntimeCoordinator(
                    liveStore, livePlugins, liveProfile, "0.16.0", null, notifications, hostExecutablePath: hostExe);
                await coordinator.InitializeAsync();

                var dotnetSrc = Path.Combine(tempRoot, "live-dotnet-src");
                Directory.CreateDirectory(dotnetSrc);
                File.Copy(sampleDll, Path.Combine(dotnetSrc, "LaunchLess.SamplePlugin.dll"));
                var depsPath = Path.ChangeExtension(sampleDll, ".deps.json");
                if (File.Exists(depsPath))
                    File.Copy(depsPath, Path.Combine(dotnetSrc, "LaunchLess.SamplePlugin.deps.json"));
                await File.WriteAllTextAsync(Path.Combine(dotnetSrc, "plugin.json"), """
                    {
                      "schemaVersion": 1,
                      "id": "com.example.live-recovery",
                      "name": "Live Recovery Plugin",
                      "version": "1.0.0",
                      "apiVersion": "1.0",
                      "kind": "dotnet",
                      "author": "LaunchLess QA",
                      "description": "Plugin .NET para pruebas de recuperación del host.",
                      "entryAssembly": "LaunchLess.SamplePlugin.dll",
                      "entryType": "LaunchLess.SamplePlugin.SamplePluginEntry",
                      "capabilities": ["game.actions"],
                      "permissions": { "library": "read", "secrets": true }
                    }
                    """);

                var liveInstalled = await coordinator.Manager.InstallFolderAsync(dotnetSrc);
                await coordinator.Manager.ApproveAndEnableAsync(liveInstalled.Id);
                await coordinator.SyncRuntimeAsync();

                var initialPid = coordinator.HostProcessId;
                Check(coordinator.IsHostRunning && initialPid is > 0, "Host de plugins arrancado antes de simular caída");

                var crashes = new List<PluginHostCrashInfo>();
                var firstCrashTcs = new TaskCompletionSource<PluginHostCrashInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var breakerTcs = new TaskCompletionSource<PluginHostCrashInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                coordinator.HostCrashed += info =>
                {
                    lock (crashes) crashes.Add(info);
                    if (!info.CircuitBreakerTripped) firstCrashTcs.TrySetResult(info);
                    else breakerTcs.TrySetResult(info);
                };

                // Crash #1 -> auto-recovers with a new host PID
                Process.GetProcessById(initialPid!.Value).Kill(entireProcessTree: true);
                var crash1 = await firstCrashTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Check(!crash1.CircuitBreakerTripped && coordinator.IsHostRunning && coordinator.HostProcessId != initialPid,
                    "Caída inesperada #1 del host dispara recuperación automática con nuevo PID");

                // Crash #2 and #3 -> circuit breaker trips into in-session safe mode
                for (var attempt = 0; attempt < PluginHostClient.MaxAutoRestartsInWindow && !breakerTcs.Task.IsCompleted; attempt++)
                {
                    var pid = coordinator.HostProcessId;
                    if (pid is > 0)
                    {
                        try { Process.GetProcessById(pid.Value).Kill(entireProcessTree: true); }
                        catch (ArgumentException) { }
                    }
                    await Task.Delay(750);
                }

                var breakerInfo = await breakerTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Check(breakerInfo.CircuitBreakerTripped && coordinator.Manager.IsSafeModeActive && !coordinator.IsHostRunning,
                    "Caídas repetidas activan el circuit breaker y pasan a modo seguro en sesión");

                // Recover cleanly in-session without restarting the app
                await coordinator.ExitSafeModeAsync(disableSuspectsFirst: false);
                Check(!coordinator.Manager.IsSafeModeActive && coordinator.IsHostRunning,
                    "ExitSafeModeAsync reanuda el host de plugins sin reiniciar LaunchLess");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch { /* best effort cleanup */ }
        }
    }
}
