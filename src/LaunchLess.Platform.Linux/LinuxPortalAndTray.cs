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

public sealed record TrayRecentGame(long GameId, string Title);

public sealed record TrayMenuEntry(int Id, string Label, bool IsSeparator, long? GameId = null);

[SupportedOSPlatform("linux")]
public sealed class LinuxStatusNotifierTray : IAsyncDisposable, IPathMethodHandler
{
    private const string WatcherService = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemPath = "/StatusNotifierItem";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string MenuPath = "/MenuBar";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private const int MenuIdOpen = 1;
    private const int MenuIdConsoleMode = 2;
    private const int MenuIdRecentSeparator = 3;
    private const int MenuIdRecentBase = 10;
    private const int MaxRecentGames = 5;
    private const int MenuIdFooterSeparator = 20;
    private const int MenuIdCheckUpdates = 21;
    private const int MenuIdQuit = 22;

    private readonly object _menuGate = new();
    private readonly DBusMenuHandler _menuHandler;
    private DBusConnection? _connection;
    private string? _serviceName;
    private IReadOnlyList<TrayRecentGame> _recentGames = [];
    private uint _menuRevision = 1;

    public LinuxStatusNotifierTray()
    {
        _menuHandler = new DBusMenuHandler(this);
    }

    public string Path => ItemPath;
    public bool HandlesChildPaths => false;
    public bool IsRegistered { get; private set; }
    public string Status { get; private set; } = "Active";
    public event Action? ActivateRequested;
    public event Action? ConsoleModeRequested;
    public event Action<long>? RecentGameLaunchRequested;
    public event Action? CheckUpdatesRequested;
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
                conn.AddMethodHandler(_menuHandler);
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

    public void UpdateRecentGames(IReadOnlyList<TrayRecentGame> games)
    {
        var cleaned = new List<TrayRecentGame>(MaxRecentGames);
        var seenIds = new HashSet<long>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (games is not null)
        {
            foreach (var game in games)
            {
                if (game is null || string.IsNullOrWhiteSpace(game.Title))
                    continue;
                var title = game.Title.Trim();
                if (game.GameId > 0)
                {
                    if (!seenIds.Add(game.GameId)) continue;
                }
                else if (!seenTitles.Add(title))
                {
                    continue;
                }
                cleaned.Add(new TrayRecentGame(game.GameId, title));
                if (cleaned.Count >= MaxRecentGames)
                    break;
            }
        }

        uint revision;
        DBusConnection? connection;
        lock (_menuGate)
        {
            _recentGames = cleaned;
            _menuRevision++;
            revision = _menuRevision;
            connection = _connection;
        }

        if (connection is not null)
            EmitLayoutUpdated(connection, revision);
    }

    public IReadOnlyList<TrayMenuEntry> BuildMenuEntries()
    {
        IReadOnlyList<TrayRecentGame> recent;
        lock (_menuGate)
            recent = _recentGames;

        var isSpanish = string.Equals(LocalizationService.CurrentCode, "es-ES", StringComparison.OrdinalIgnoreCase);
        var entries = new List<TrayMenuEntry>(recent.Count > 0 ? 6 + recent.Count : 5)
        {
            new(MenuIdOpen, isSpanish ? "Abrir LaunchLess" : "Open LaunchLess", IsSeparator: false),
            new(MenuIdConsoleMode, isSpanish ? "Abrir modo Consola" : "Open Console Mode", IsSeparator: false)
        };

        if (recent.Count > 0)
        {
            entries.Add(new(MenuIdRecentSeparator, string.Empty, IsSeparator: true));
            for (var i = 0; i < recent.Count && i < MaxRecentGames; i++)
                entries.Add(new(MenuIdRecentBase + i, recent[i].Title, IsSeparator: false, GameId: recent[i].GameId));
        }

        entries.Add(new(MenuIdFooterSeparator, string.Empty, IsSeparator: true));
        entries.Add(new(MenuIdCheckUpdates, isSpanish ? "Buscar actualizaciones" : "Check for updates", IsSeparator: false));
        entries.Add(new(MenuIdQuit, isSpanish ? "Salir de LaunchLess" : "Quit LaunchLess", IsSeparator: false));
        return entries;
    }

    public bool InvokeMenuItem(int id)
    {
        switch (id)
        {
            case MenuIdOpen:
                TriggerActivate();
                return true;
            case MenuIdConsoleMode:
                TriggerConsoleMode();
                return true;
            case MenuIdCheckUpdates:
                TriggerCheckUpdates();
                return true;
            case MenuIdQuit:
                TriggerQuit();
                return true;
        }

        if (id >= MenuIdRecentBase && id < MenuIdRecentBase + MaxRecentGames)
        {
            TrayRecentGame? match = null;
            lock (_menuGate)
            {
                var index = id - MenuIdRecentBase;
                if (index >= 0 && index < _recentGames.Count)
                    match = _recentGames[index];
            }
            if (match is not null)
            {
                RecentGameLaunchRequested?.Invoke(match.GameId);
                return true;
            }
        }

        return false;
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
                foreach (var prop in new[] { "Category", "Id", "Title", "Status", "IconName", "IconThemePath", "Menu", "WindowId", "ItemIsMenu", "ToolTip" })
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
            case "IconThemePath": writer.WriteVariant(VariantValue.String("")); break;
            case "Menu": writer.WriteVariant(VariantValue.ObjectPath(new ObjectPath(MenuPath))); break;
            case "WindowId": writer.WriteVariant(VariantValue.UInt32(0u)); break;
            case "ItemIsMenu": writer.WriteVariant(VariantValue.Bool(false)); break;
            case "ToolTip":
                writer.WriteSignature("(sa(iiay)ss)");
                writer.WriteStructureStart();
                writer.WriteString("io.github.maualc.LaunchLess");
                var icons = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteArrayEnd(icons);
                writer.WriteString("LaunchLess");
                writer.WriteString(Status);
                break;
            default: writer.WriteVariant(VariantValue.String("")); break;
        }
    }

    private uint GetMenuRevision()
    {
        lock (_menuGate)
            return _menuRevision;
    }

    private static void EmitLayoutUpdated(DBusConnection connection, uint revision)
    {
        try
        {
            MessageBuffer signal;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteSignalHeader(
                    destination: null,
                    path: MenuPath,
                    @interface: MenuInterface,
                    member: "LayoutUpdated",
                    signature: "ui");
                writer.WriteUInt32(revision);
                writer.WriteInt32(0);
                signal = writer.CreateMessage();
            }
            _ = connection.TrySendMessage(signal);
        }
        catch { }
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
    public void TriggerCheckUpdates() => CheckUpdatesRequested?.Invoke();
    public void TriggerQuit() => QuitRequested?.Invoke();

    public ValueTask DisposeAsync()
    {
        IsRegistered = false;
        _connection?.Dispose();
        _connection = null;
        return ValueTask.CompletedTask;
    }

    private sealed class DBusMenuHandler(LinuxStatusNotifierTray owner) : IPathMethodHandler
    {
        public string Path => MenuPath;
        public bool HandlesChildPaths => false;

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
                    WriteMenuInterfaceProperty(writer, prop);
                    context.Reply(writer.CreateMessage());
                    return ValueTask.CompletedTask;
                }
                if (req.MemberAsString == "GetAll")
                {
                    using var writer = context.CreateReplyWriter("a{sv}");
                    var dict = writer.WriteDictionaryStart();
                    foreach (var prop in new[] { "Version", "TextDirection", "Status", "IconThemePath" })
                    {
                        writer.WriteDictionaryEntryStart();
                        writer.WriteString(prop);
                        WriteMenuInterfaceProperty(writer, prop);
                    }
                    writer.WriteDictionaryEnd(dict);
                    context.Reply(writer.CreateMessage());
                    return ValueTask.CompletedTask;
                }
            }
            else if (req.InterfaceAsString == MenuInterface)
            {
                switch (req.MemberAsString)
                {
                    case "GetLayout":
                        HandleGetLayout(context);
                        return ValueTask.CompletedTask;
                    case "GetGroupProperties":
                        HandleGetGroupProperties(context);
                        return ValueTask.CompletedTask;
                    case "GetProperty":
                        HandleGetProperty(context);
                        return ValueTask.CompletedTask;
                    case "Event":
                        HandleEvent(context);
                        return ValueTask.CompletedTask;
                    case "AboutToShow":
                        HandleAboutToShow(context);
                        return ValueTask.CompletedTask;
                }
            }

            context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", $"Unsupported method {req.InterfaceAsString}.{req.MemberAsString}");
            return ValueTask.CompletedTask;
        }

        private void HandleGetLayout(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            var parentId = reader.ReadInt32();
            var recursionDepth = reader.ReadInt32();
            var propertyNames = reader.ReadArrayOfString();
            var entries = owner.BuildMenuEntries();
            var revision = owner.GetMenuRevision();

            using var writer = context.CreateReplyWriter("u(ia{sv}av)");
            writer.WriteUInt32(revision);

            if (parentId == 0)
            {
                writer.WriteStructureStart();
                writer.WriteInt32(0);
                WriteRootProperties(writer, propertyNames);
                var children = writer.WriteArrayStart(DBusType.Variant);
                if (recursionDepth != 0)
                {
                    foreach (var entry in entries)
                    {
                        writer.WriteSignature("(ia{sv}av)");
                        WriteEntryNode(writer, entry, propertyNames);
                    }
                }
                writer.WriteArrayEnd(children);
            }
            else
            {
                var found = entries.FirstOrDefault(item => item.Id == parentId);
                if (found is not null)
                {
                    WriteEntryNode(writer, found, propertyNames);
                }
                else
                {
                    writer.WriteStructureStart();
                    writer.WriteInt32(parentId);
                    var emptyProps = writer.WriteDictionaryStart();
                    writer.WriteDictionaryEnd(emptyProps);
                    var emptyChildren = writer.WriteArrayStart(DBusType.Variant);
                    writer.WriteArrayEnd(emptyChildren);
                }
            }

            context.Reply(writer.CreateMessage());
        }

        private void HandleGetGroupProperties(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            var ids = reader.ReadArrayOfInt32();
            var propertyNames = reader.ReadArrayOfString();
            var entries = owner.BuildMenuEntries();

            using var writer = context.CreateReplyWriter("a(ia{sv})");
            var array = writer.WriteArrayStart(DBusType.Struct);

            if (ids.Length == 0)
            {
                writer.WriteStructureStart();
                writer.WriteInt32(0);
                WriteRootProperties(writer, propertyNames);
                foreach (var entry in entries)
                {
                    writer.WriteStructureStart();
                    writer.WriteInt32(entry.Id);
                    WriteEntryProperties(writer, entry, propertyNames);
                }
            }
            else
            {
                var byId = entries.ToDictionary(item => item.Id);
                foreach (var id in ids)
                {
                    if (id == 0)
                    {
                        writer.WriteStructureStart();
                        writer.WriteInt32(0);
                        WriteRootProperties(writer, propertyNames);
                    }
                    else if (byId.TryGetValue(id, out var entry))
                    {
                        writer.WriteStructureStart();
                        writer.WriteInt32(entry.Id);
                        WriteEntryProperties(writer, entry, propertyNames);
                    }
                }
            }

            writer.WriteArrayEnd(array);
            context.Reply(writer.CreateMessage());
        }

        private void HandleGetProperty(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            var id = reader.ReadInt32();
            var name = reader.ReadString();
            var entries = owner.BuildMenuEntries();

            using var writer = context.CreateReplyWriter("v");
            if (id == 0)
            {
                writer.WriteVariant(name == "children-display"
                    ? VariantValue.String("submenu")
                    : VariantValue.String(""));
            }
            else
            {
                var entry = entries.FirstOrDefault(item => item.Id == id);
                writer.WriteVariant(ResolveEntryProperty(entry, name));
            }
            context.Reply(writer.CreateMessage());
        }

        private void HandleEvent(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            var id = reader.ReadInt32();
            var eventId = reader.ReadString();
            _ = reader.ReadVariantValue();
            _ = reader.ReadUInt32();

            if (string.Equals(eventId, "clicked", StringComparison.Ordinal))
                owner.InvokeMenuItem(id);

            context.Reply(context.CreateReplyWriter(null).CreateMessage());
        }

        private static void HandleAboutToShow(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            _ = reader.ReadInt32();
            using var writer = context.CreateReplyWriter("b");
            writer.WriteBool(false);
            context.Reply(writer.CreateMessage());
        }

        private static void WriteMenuInterfaceProperty(MessageWriter writer, string propertyName)
        {
            switch (propertyName)
            {
                case "Version": writer.WriteVariant(VariantValue.UInt32(3u)); break;
                case "TextDirection": writer.WriteVariant(VariantValue.String("ltr")); break;
                case "Status": writer.WriteVariant(VariantValue.String("normal")); break;
                case "IconThemePath": writer.WriteVariant(VariantValue.Array(Array.Empty<string>())); break;
                default: writer.WriteVariant(VariantValue.String("")); break;
            }
        }

        private static void WriteEntryNode(MessageWriter writer, TrayMenuEntry entry, string[] propertyNames)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(entry.Id);
            WriteEntryProperties(writer, entry, propertyNames);
            var children = writer.WriteArrayStart(DBusType.Variant);
            writer.WriteArrayEnd(children);
        }

        private static void WriteRootProperties(MessageWriter writer, string[] propertyNames)
        {
            var dict = writer.WriteDictionaryStart();
            if (ShouldIncludeProperty(propertyNames, "children-display"))
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString("children-display");
                writer.WriteVariant(VariantValue.String("submenu"));
            }
            writer.WriteDictionaryEnd(dict);
        }

        private static void WriteEntryProperties(MessageWriter writer, TrayMenuEntry entry, string[] propertyNames)
        {
            var dict = writer.WriteDictionaryStart();
            if (entry.IsSeparator)
            {
                if (ShouldIncludeProperty(propertyNames, "type"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("type");
                    writer.WriteVariant(VariantValue.String("separator"));
                }
                if (ShouldIncludeProperty(propertyNames, "visible"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("visible");
                    writer.WriteVariant(VariantValue.Bool(true));
                }
            }
            else
            {
                if (ShouldIncludeProperty(propertyNames, "type"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("type");
                    writer.WriteVariant(VariantValue.String("standard"));
                }
                if (ShouldIncludeProperty(propertyNames, "label"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("label");
                    writer.WriteVariant(VariantValue.String(entry.Label));
                }
                if (ShouldIncludeProperty(propertyNames, "enabled"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("enabled");
                    writer.WriteVariant(VariantValue.Bool(true));
                }
                if (ShouldIncludeProperty(propertyNames, "visible"))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("visible");
                    writer.WriteVariant(VariantValue.Bool(true));
                }
            }
            writer.WriteDictionaryEnd(dict);
        }

        private static VariantValue ResolveEntryProperty(TrayMenuEntry? entry, string name)
        {
            if (entry is null) return VariantValue.String("");
            if (entry.IsSeparator)
            {
                return name switch
                {
                    "type" => VariantValue.String("separator"),
                    "visible" => VariantValue.Bool(true),
                    _ => VariantValue.String("")
                };
            }
            return name switch
            {
                "type" => VariantValue.String("standard"),
                "label" => VariantValue.String(entry.Label),
                "enabled" => VariantValue.Bool(true),
                "visible" => VariantValue.Bool(true),
                _ => VariantValue.String("")
            };
        }

        private static bool ShouldIncludeProperty(string[] propertyNames, string propertyName) =>
            propertyNames.Length == 0 || Array.Exists(propertyNames, item => string.Equals(item, propertyName, StringComparison.Ordinal));
    }
}
