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

    public static async Task<IAsyncDisposable?> TryInhibitAsync(string reason, uint flags = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return null;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalService,
                    path: PortalPath,
                    @interface: "org.freedesktop.portal.Inhibit",
                    member: "Inhibit",
                    signature: "sua{sv}");
                writer.WriteString("");
                writer.WriteUInt32(flags); // 4 = Suspend, 8 = Idle
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("reason");
                writer.WriteVariant(VariantValue.String(string.IsNullOrWhiteSpace(reason) ? "Game running" : reason));
                writer.WriteDictionaryEnd(options);
                request = writer.CreateMessage();
            }
            var handlePath = await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadObjectPathAsString())
                .WaitAsync(Timeout, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(handlePath) ? null : new PortalRequestHandle(handlePath);
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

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

    public static async Task<IAsyncDisposable?> TryBindGlobalShortcutAsync(
        string shortcutId,
        string description,
        string preferredTrigger,
        Action onActivated,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return null;
        try
        {
            var bus = DBusConnection.Session;
            var token = "launchless_" + Guid.NewGuid().ToString("N")[..12];
            var sessionPath = await TryCreateGlobalShortcutsSessionAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sessionPath)) return null;

            // Subscribe to Activated signal on org.freedesktop.portal.GlobalShortcuts
            var matchRule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = PortalService,
                Interface = "org.freedesktop.portal.GlobalShortcuts",
                Member = "Activated"
            };
            var subscription = await bus.AddMatchAsync(
                matchRule,
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    var handle = reader.ReadObjectPathAsString();
                    var id = reader.ReadString();
                    return (handle, id);
                },
                notification =>
                {
                    if (notification.HasValue && string.Equals(notification.Value.id, shortcutId, StringComparison.Ordinal))
                        onActivated();
                }).AsTask().WaitAsync(Timeout, ct).ConfigureAwait(false);

            // Bind the shortcut inside the created session
            MessageBuffer bindRequest;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalService,
                    path: PortalPath,
                    @interface: "org.freedesktop.portal.GlobalShortcuts",
                    member: "BindShortcuts",
                    signature: "oa(sa{sv})sa{sv}");
                writer.WriteObjectPath(sessionPath);
                var shortcutsArray = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteStructureStart();
                writer.WriteString(shortcutId);
                var shortcutOpts = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("description");
                writer.WriteVariant(VariantValue.String(string.IsNullOrWhiteSpace(description) ? "Toggle LaunchLess Overlay" : description));
                if (!string.IsNullOrWhiteSpace(preferredTrigger))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("preferred_trigger");
                    writer.WriteVariant(VariantValue.String(preferredTrigger));
                }
                writer.WriteDictionaryEnd(shortcutOpts);
                writer.WriteArrayEnd(shortcutsArray);
                writer.WriteString(""); // parent_window
                var opts = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("handle_token");
                writer.WriteVariant(VariantValue.String(token));
                writer.WriteDictionaryEnd(opts);
                bindRequest = writer.CreateMessage();
            }
            await bus.CallMethodAsync(bindRequest).WaitAsync(Timeout, ct).ConfigureAwait(false);
            return new GlobalShortcutRegistration(subscription, sessionPath);
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    private sealed class PortalRequestHandle(string handlePath) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                var bus = DBusConnection.Session;
                MessageBuffer request;
                using (var writer = bus.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(PortalService, handlePath, "org.freedesktop.portal.Request", "Close");
                    request = writer.CreateMessage();
                }
                await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private sealed class GlobalShortcutRegistration(IDisposable matchSubscription, string sessionPath) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            matchSubscription.Dispose();
            try
            {
                var bus = DBusConnection.Session;
                MessageBuffer closeReq;
                using (var writer = bus.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(PortalService, sessionPath, "org.freedesktop.portal.Session", "Close");
                    closeReq = writer.CreateMessage();
                }
                await bus.CallMethodAsync(closeReq).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch { }
        }
    }
}

[SupportedOSPlatform("linux")]
public sealed class LinuxStatusNotifierTray : IAsyncDisposable, IPathMethodHandler
{
    private const string WatcherService = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemPath = "/StatusNotifierItem";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private DBusConnection? _connection;
    private string? _serviceName;

    public string Path => ItemPath;
    public bool HandlesChildPaths => false;
    public bool IsRegistered { get; private set; }
    public string Status { get; private set; } = "Active";
    public event Action? ActivateRequested;
    public event Action? ConsoleModeRequested;
    public event Action? QuitRequested;

    public async Task<bool> TryRegisterAsync(CancellationToken ct = default)
    {
        var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrWhiteSpace(address))
            return false;
        try
        {
            if (_connection is null)
            {
                var conn = new DBusConnection(address);
                conn.AddMethodHandler(this);
                await conn.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                _connection = conn;
            }

            _serviceName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
            await RequestBusNameAsync(_connection, _serviceName, ct).ConfigureAwait(false);

            MessageBuffer request;
            using (var writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: WatcherService,
                    path: WatcherPath,
                    @interface: WatcherService,
                    member: "RegisterStatusNotifierItem",
                    signature: "s");
                writer.WriteString(_serviceName);
                request = writer.CreateMessage();
            }
            await _connection.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            IsRegistered = true;
            return true;
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            IsRegistered = false;
            return false;
        }
    }

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var req = context.Request;
        if (req.InterfaceAsString == PropertiesInterface)
        {
            if (req.MemberAsString == "Get")
            {
                var reader = req.GetBodyReader();
                _ = reader.ReadString();
                var prop = reader.ReadString();
                using var writer = context.CreateReplyWriter("v");
                WritePropertyVariant(writer, prop);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }
            if (req.MemberAsString == "GetAll")
            {
                using var writer = context.CreateReplyWriter("a{sv}");
                var dict = writer.WriteDictionaryStart();
                foreach (var prop in new[] { "Category", "Id", "Title", "Status", "IconName", "ItemIsMenu" })
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(prop);
                    WritePropertyVariant(writer, prop);
                }
                writer.WriteDictionaryEnd(dict);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }
        }
        else if (req.InterfaceAsString == ItemInterface)
        {
            switch (req.MemberAsString)
            {
                case "Activate":
                    TriggerActivate();
                    context.Reply(context.CreateReplyWriter(null).CreateMessage());
                    return ValueTask.CompletedTask;
                case "SecondaryActivate":
                    TriggerConsoleMode();
                    context.Reply(context.CreateReplyWriter(null).CreateMessage());
                    return ValueTask.CompletedTask;
                case "ContextMenu":
                    TriggerActivate();
                    context.Reply(context.CreateReplyWriter(null).CreateMessage());
                    return ValueTask.CompletedTask;
            }
        }

        context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", $"Unsupported method {req.InterfaceAsString}.{req.MemberAsString}");
        return ValueTask.CompletedTask;
    }

    private void WritePropertyVariant(MessageWriter writer, string propertyName)
    {
        switch (propertyName)
        {
            case "Category": writer.WriteVariant(VariantValue.String("ApplicationStatus")); break;
            case "Id": writer.WriteVariant(VariantValue.String("io.github.maualc.LaunchLess")); break;
            case "Title": writer.WriteVariant(VariantValue.String("LaunchLess")); break;
            case "Status": writer.WriteVariant(VariantValue.String(Status)); break;
            case "IconName": writer.WriteVariant(VariantValue.String("io.github.maualc.LaunchLess")); break;
            case "ItemIsMenu": writer.WriteVariant(VariantValue.Bool(false)); break;
            default: writer.WriteVariant(VariantValue.String("")); break;
        }
    }

    private static async Task RequestBusNameAsync(DBusConnection bus, string name, CancellationToken ct)
    {
        MessageBuffer request;
        using (var writer = bus.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "RequestName",
                signature: "su");
            writer.WriteString(name);
            writer.WriteUInt32(0);
            request = writer.CreateMessage();
        }
        await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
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
        _connection?.Dispose();
        _connection = null;
        return ValueTask.CompletedTask;
    }
}
