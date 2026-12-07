using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public static class LinuxMemoryTrimmer
{
    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: true);
            _ = MallocTrim(0);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);
}

[SupportedOSPlatform("linux")]
public sealed class LinuxLogin1Inhibitor : IAsyncDisposable
{
    private SafeFileHandle? _fd;

    internal LinuxLogin1Inhibitor(SafeFileHandle fd) => _fd = fd;

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _fd, null)?.Dispose();
        return ValueTask.CompletedTask;
    }

    public static async Task<LinuxLogin1Inhibitor?> TryAcquireAsync(string reason, string what = "sleep:idle", CancellationToken ct = default)
    {
        try
        {
            var bus = DBusConnection.System;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: "org.freedesktop.login1",
                    path: "/org/freedesktop/login1",
                    @interface: "org.freedesktop.login1.Manager",
                    member: "Inhibit",
                    signature: "ssss");
                writer.WriteString(what);
                writer.WriteString("LaunchLess");
                writer.WriteString(string.IsNullOrWhiteSpace(reason) ? "Game running" : reason);
                writer.WriteString("block");
                request = writer.CreateMessage();
            }
            var fd = await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadHandle<SafeFileHandle>())
                .WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return fd is { IsInvalid: false } ? new LinuxLogin1Inhibitor(fd) : null;
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }
}

[SupportedOSPlatform("linux")]
public static class XdgPortalClient
{
    private const string PortalService = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static async Task<bool> TryRequestBackgroundAutostartAsync(bool autostart, IReadOnlyList<string> commandLine, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalService,
                    path: PortalPath,
                    @interface: "org.freedesktop.portal.Background",
                    member: "RequestBackground",
                    signature: "sa{sv}");
                writer.WriteString("");
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("reason");
                writer.WriteVariant(VariantValue.String("Start LaunchLess automatically on login"));
                writer.WriteDictionaryEntryStart();
                writer.WriteString("autostart");
                writer.WriteVariant(VariantValue.Bool(autostart));
                writer.WriteDictionaryEntryStart();
                writer.WriteString("background");
                writer.WriteVariant(VariantValue.Bool(false));
                if (commandLine.Count > 0)
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("commandline");
                    writer.WriteVariant(VariantValue.Array(commandLine.ToArray()));
                }
                writer.WriteDictionaryEnd(options);
                request = writer.CreateMessage();
            }
            await bus.CallMethodAsync(request).WaitAsync(Timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public static async Task<bool> TryOpenUriAsync(string uri, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalService,
                    path: PortalPath,
                    @interface: "org.freedesktop.portal.OpenURI",
                    member: "OpenURI",
                    signature: "ssa{sv}");
                writer.WriteString("");
                writer.WriteString(uri);
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEnd(options);
                request = writer.CreateMessage();
            }
            await bus.CallMethodAsync(request).WaitAsync(Timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public static async Task<string?> TryCreateGlobalShortcutsSessionAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return null;
        try
        {
            var bus = DBusConnection.Session;
            var token = "launchless_" + Guid.NewGuid().ToString("N")[..12];
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalService,
                    path: PortalPath,
                    @interface: "org.freedesktop.portal.GlobalShortcuts",
                    member: "CreateSession",
                    signature: "a{sv}");
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("session_handle_token");
                writer.WriteVariant(VariantValue.String(token));
                writer.WriteDictionaryEnd(options);
                request = writer.CreateMessage();
            }
            return await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadObjectPathAsString())
                .WaitAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }
}

[SupportedOSPlatform("linux")]
public sealed class LinuxStatusNotifierTray : IAsyncDisposable
{
    private const string WatcherService = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    public bool IsRegistered { get; private set; }
    public string Status { get; private set; } = "Active";
    public event Action? ActivateRequested;
    public event Action? ConsoleModeRequested;
    public event Action? QuitRequested;

    public async Task<bool> TryRegisterAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: WatcherService,
                    path: WatcherPath,
                    @interface: WatcherService,
                    member: "RegisterStatusNotifierItem",
                    signature: "s");
                writer.WriteString("io.github.maualc.LaunchLess");
                request = writer.CreateMessage();
            }
            await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            IsRegistered = true;
            return true;
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            IsRegistered = false;
            return false;
        }
    }

    public void SetMinimizedToTray(bool minimized)
    {
        Status = minimized ? "Passive" : "Active";
        if (minimized) LinuxMemoryTrimmer.TrimWorkingSet();
    }

    public void TriggerActivate() => ActivateRequested?.Invoke();
    public void TriggerConsoleMode() => ConsoleModeRequested?.Invoke();
    public void TriggerQuit() => QuitRequested?.Invoke();

    public ValueTask DisposeAsync()
    {
        IsRegistered = false;
        return ValueTask.CompletedTask;
    }
}
