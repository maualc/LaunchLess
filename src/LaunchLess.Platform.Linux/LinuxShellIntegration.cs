using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using LaunchLess.Desktop.Services;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxSleepInhibitor : IAsyncDisposable
{
    private readonly uint _cookie;
    private int _disposed;

    internal LinuxSleepInhibitor(uint cookie) => _cookie = cookie;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: "org.freedesktop.ScreenSaver",
                    path: "/org/freedesktop/ScreenSaver",
                    @interface: "org.freedesktop.ScreenSaver",
                    member: "UnInhibit",
                    signature: "u");
                writer.WriteUInt32(_cookie);
                request = writer.CreateMessage();
            }
            await bus.CallMethodAsync(request).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception error) when (LinuxShellIntegration.IsDBusUnavailable(error)) { }
    }
}

[SupportedOSPlatform("linux")]
public static class LinuxShellIntegration
{
    public const string AutostartFileName = "io.github.maualc.LaunchLess.desktop";
    private static readonly TimeSpan DBusTimeout = TimeSpan.FromSeconds(2);

    public static async Task<IAsyncDisposable?> TryAcquireBestSleepInhibitorAsync(string reason, CancellationToken ct = default)
    {
        var list = new List<IAsyncDisposable>(3);
        if (await LinuxLogin1Inhibitor.TryAcquireAsync(reason, "sleep:idle", ct).ConfigureAwait(false) is { } login1)
            list.Add(login1);
        if (await XdgPortalClient.TryInhibitAsync(reason, ct: ct).ConfigureAwait(false) is { } portal)
            list.Add(portal);
        if (await TryAcquireSleepInhibitorAsync(reason, ct).ConfigureAwait(false) is { } screensaver)
            list.Add(screensaver);
        return list.Count switch
        {
            0 => null,
            1 => list[0],
            _ => new CompositeAsyncDisposable(list)
        };
    }

    public static async Task<bool> SetAutostartAsync(XdgPlatformPaths paths, bool enabled, bool startInConsole = false, CancellationToken ct = default)
    {
        if (File.Exists("/.flatpak-info"))
        {
            var args = startInConsole ? new[] { "launchless", "--console" } : new[] { "launchless" };
            if (await XdgPortalClient.TryRequestBackgroundAutostartAsync(enabled, args, ct).ConfigureAwait(false))
                return true;
        }
        SetAutostartEnabled(paths, enabled, startInConsole);
        return true;
    }

    private sealed class CompositeAsyncDisposable(IReadOnlyList<IAsyncDisposable> items) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var item in items)
            {
                try { await item.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
        }
    }

    public static async Task<LinuxSleepInhibitor?> TryAcquireSleepInhibitorAsync(string reason, CancellationToken ct = default)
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
                    destination: "org.freedesktop.ScreenSaver",
                    path: "/org/freedesktop/ScreenSaver",
                    @interface: "org.freedesktop.ScreenSaver",
                    member: "Inhibit",
                    signature: "ss");
                writer.WriteString("LaunchLess");
                writer.WriteString(string.IsNullOrWhiteSpace(reason) ? "Game running" : reason);
                request = writer.CreateMessage();
            }
            var cookie = await bus.CallMethodAsync(request, static (message, _) => message.GetBodyReader().ReadUInt32())
                .WaitAsync(DBusTimeout, ct).ConfigureAwait(false);
            return new LinuxSleepInhibitor(cookie);
        }
        catch (Exception error) when (IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public static async Task<bool> TryNotifyAsync(string summary, string body, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(summary)
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        try
        {
            var bus = DBusConnection.Session;
            MessageBuffer request;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: "org.freedesktop.Notifications",
                    path: "/org/freedesktop/Notifications",
                    @interface: "org.freedesktop.Notifications",
                    member: "Notify",
                    signature: "susssasa{sv}i");
                writer.WriteString("LaunchLess");
                writer.WriteUInt32(0);
                writer.WriteString("io.github.maualc.LaunchLess");
                writer.WriteString(summary);
                writer.WriteString(body ?? "");
                writer.WriteArray(Array.Empty<string>());
                var hints = writer.WriteDictionaryStart();
                writer.WriteDictionaryEnd(hints);
                writer.WriteInt32(5000);
                request = writer.CreateMessage();
            }
            await bus.CallMethodAsync(request).WaitAsync(DBusTimeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (IsDBusUnavailable(error) || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public static string GetAutostartDesktopPath(XdgPlatformPaths paths)
    {
        var configHome = Path.GetDirectoryName(paths.ConfigDirectory)
            ?? Path.Combine(paths.HomeDirectory, ".config");
        return Path.Combine(configHome, "autostart", AutostartFileName);
    }

    public static bool IsAutostartEnabled(XdgPlatformPaths paths) =>
        File.Exists(GetAutostartDesktopPath(paths));

    public static void SetAutostartEnabled(
        XdgPlatformPaths paths,
        bool enabled,
        bool startInConsole = false,
        Func<string, string?>? getEnvironment = null,
        string? processPathOverride = null)
    {
        var desktopPath = GetAutostartDesktopPath(paths);
        if (!enabled)
        {
            if (File.Exists(desktopPath)) File.Delete(desktopPath);
            return;
        }

        getEnvironment ??= Environment.GetEnvironmentVariable;
        var exec = ResolveAutostartExec(getEnvironment, processPathOverride, startInConsole);
        Directory.CreateDirectory(Path.GetDirectoryName(desktopPath)!);
        var content = string.Join('\n',
            "[Desktop Entry]",
            "Type=Application",
            "Version=1.0",
            "Name=LaunchLess",
            "Comment=Unified local game library",
            $"Exec={exec}",
            "Icon=io.github.maualc.LaunchLess",
            "Terminal=false",
            "Categories=Game;",
            "X-GNOME-Autostart-enabled=true",
            "");
        File.WriteAllText(desktopPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string MoveToTrash(string sourcePath, XdgPlatformPaths paths)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !Path.IsPathFullyQualified(sourcePath))
            throw new ArgumentException("Trash requires a rooted path.", nameof(sourcePath));
        var fullSource = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSource) && !Directory.Exists(fullSource))
            throw new FileNotFoundException("The path to move to Trash does not exist.", fullSource);

        var trashRoot = Path.Combine(paths.DataHome, "Trash");
        var filesDir = Path.Combine(trashRoot, "files");
        var infoDir = Path.Combine(trashRoot, "info");
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(infoDir);

        var baseName = Path.GetFileName(fullSource.TrimEnd('/'));
        var candidateName = baseName;
        var counter = 1;
        while (Path.Exists(Path.Combine(filesDir, candidateName))
            || Path.Exists(Path.Combine(infoDir, candidateName + ".trashinfo")))
        {
            candidateName = $"{baseName}.{counter++}";
        }

        var destination = Path.Combine(filesDir, candidateName);
        var infoPath = Path.Combine(infoDir, candidateName + ".trashinfo");
        var encodedPath = EncodeTrashPath(fullSource);
        var deletionDate = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var trashInfo = $"[Trash Info]\nPath={encodedPath}\nDeletionDate={deletionDate}\n";

        using (var infoStream = new FileStream(infoPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(infoStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            writer.Write(trashInfo);

        try
        {
            if (Directory.Exists(fullSource)) Directory.Move(fullSource, destination);
            else File.Move(fullSource, destination);
            return destination;
        }
        catch
        {
            try { File.Delete(infoPath); } catch (IOException) { }
            throw;
        }
    }

    internal static string ResolveAutostartExec(Func<string, string?> getEnvironment, string? processPathOverride, bool startInConsole)
    {
        var suffix = startInConsole ? " --console" : "";
        if (!string.IsNullOrWhiteSpace(getEnvironment("FLATPAK_ID")) || (processPathOverride is null && File.Exists("/.flatpak-info")))
            return $"flatpak run io.github.maualc.LaunchLess{suffix}";
        var appImage = getEnvironment("APPIMAGE");
        if (!string.IsNullOrWhiteSpace(appImage) && Path.IsPathFullyQualified(appImage))
            return $"{QuoteDesktopExec(appImage)}{suffix}";
        var executable = processPathOverride ?? Environment.ProcessPath ?? "launchless";
        return $"{QuoteDesktopExec(executable)}{suffix}";
    }

    private static string QuoteDesktopExec(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string EncodeTrashPath(string fullPath)
    {
        var segments = fullPath.Split('/');
        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    internal static bool IsDBusUnavailable(Exception error) =>
        error is DBusErrorReplyException or DBusConnectionException or DBusConnectFailedException or IOException or TimeoutException;
}
