using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using System.Diagnostics;

namespace LauncherLess.Desktop.Services;

public sealed class GameLaunchService(LibraryStore store)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _launcherSessions = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _tracking = new();
    private readonly CancellationTokenSource _shutdown = new();
    public event Action? SessionChanged;
    public event Action? TrackingFailed;

    public Task WhenIdleAsync() => Task.WhenAll(_tracking.Values.ToArray());
    public async Task StopTrackingAsync() { _shutdown.Cancel(); await WhenIdleAsync(); }

    private void QueueTracking(long copyId, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        var task = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            try { await action(linked.Token); }
            catch { TrackingFailed?.Invoke(); }
            finally { _launcherSessions.TryRemove(copyId, out _); }
        });
        _tracking[copyId] = task;
        _ = task.ContinueWith(_ => ((ICollection<KeyValuePair<long, Task>>)_tracking).Remove(new(copyId, task)), TaskScheduler.Default);
    }
    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken cancellationToken = default)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (copy.Store == "Steam" && !copy.IsInstalled)
        {
            if (!uint.TryParse(copy.ExternalId, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId == 0)
                throw new InvalidOperationException("El identificador de Steam no es válido. Vuelve a sincronizar la biblioteca.");
            using var protocol = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"steam\shell\open\command");
            if (protocol is null) throw new InvalidOperationException("Instala o abre el cliente oficial de Steam para instalar este juego.");
            Process.Start(new ProcessStartInfo($"steam://install/{appId}") { UseShellExecute = true })?.Dispose();
            return;
        }
        if (copy.Store == "GOG" && !File.Exists(copy.LaunchTarget))
        {
            var scheme = "goggalaxy";
            if (!Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uri) || uri.Scheme != scheme)
                throw new InvalidOperationException("La dirección de la tienda no es válida. Vuelve a sincronizar la cuenta.");
            using var protocol = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(scheme + @"\shell\open\command");
            if (protocol is null) throw new InvalidOperationException($"Instala o abre el cliente oficial de {copy.DisplayLabel} para iniciar o instalar el juego.");
            Process.Start(new ProcessStartInfo(copy.LaunchTarget) { UseShellExecute = true })?.Dispose();
            return;
        }
        if (copy.Store == "Rockstar")
        {
            if (!File.Exists(copy.LaunchTarget) || !Directory.Exists(copy.WorkingDirectory)) throw new FileNotFoundException("No se encuentra la instalación de Rockstar. Vuelve a buscar los juegos instalados.");
            var launcher = AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher();
            if (launcher is null) throw new FileNotFoundException("No se encuentra Rockstar Games Launcher. Instálalo o vuelve a abrir su cliente oficial.");
            var start = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(launcher)! };
            start.ArgumentList.Add("-launchTitleInFolder"); start.ArgumentList.Add(copy.WorkingDirectory);
            Process.Start(start)?.Dispose();
            if (_launcherSessions.TryAdd(copy.Id, 0)) QueueTracking(copy.Id, ct => TrackRockstarGameAsync(game, copy, ct), cancellationToken);
            return;
        }
        if (copy.Store is "Steam" or "Epic")
        {
            if(copy.Store=="Epic")
            {
                if(!Uri.TryCreate(copy.LaunchTarget,UriKind.Absolute,out var uri) || uri.Scheme!="com.epicgames.launcher") throw new InvalidOperationException("La dirección de inicio de Epic no es válida. Vuelve a sincronizar el juego.");
                using var protocol=Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"com.epicgames.launcher\shell\open\command");
                if(protocol is null) throw new InvalidOperationException("Instala o abre el cliente oficial de Epic Games para iniciar o instalar este juego.");
            }
            var launcherProcess = Process.Start(new ProcessStartInfo
            {
                FileName = copy.Store == "Epic" && !copy.IsInstalled ? "com.epicgames.launcher://library" : copy.LaunchTarget,
                UseShellExecute = true
            });
            launcherProcess?.Dispose();
            if (copy.Store == "Epic" && copy.IsInstalled)
            {
                // Epic's imported hours have no last-played date. Remember the launch
                // without adding a local session on top of the provider's playtime.
                await store.RecordEpicLaunchAsync(game.Id, copy.Id, cancellationToken);
                SessionChanged?.Invoke();
            }
            return;
        }

        if (copy.Store == "Emulador" && !File.Exists(copy.ExternalId))
        {
            throw new FileNotFoundException("No encuentro la ROM. Edita el juego para seleccionar su ubicación actual.", copy.ExternalId);
        }

        if (!File.Exists(copy.LaunchTarget))
        {
            throw new FileNotFoundException("No encuentro el ejecutable o emulador. Edita el juego para actualizar su ruta.", copy.LaunchTarget);
        }

        var arguments = copy.Store == "Emulador"
            ? ApplyRomArgument(copy.Arguments, copy.ExternalId)
            : copy.Arguments;
        if (!_launcherSessions.TryAdd(copy.Id, 0)) throw new InvalidOperationException("Ya se está registrando una sesión de este juego.");
        long sessionId = 0;
        try
        {
            sessionId = await store.StartSessionAsync(game.Id, copy.Id, cancellationToken);
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = copy.LaunchTarget,
                Arguments = arguments,
                WorkingDirectory = Directory.Exists(copy.WorkingDirectory)
                    ? copy.WorkingDirectory
                    : Path.GetDirectoryName(copy.LaunchTarget) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            });

            if (process is null)
            {
                throw new InvalidOperationException("Windows no pudo iniciar el juego.");
            }

            var directory = Directory.Exists(copy.WorkingDirectory) ? copy.WorkingDirectory : Path.GetDirectoryName(copy.LaunchTarget)!;
            QueueTracking(copy.Id, ct => TrackSessionAsync(process, sessionId, directory, ct), cancellationToken);
            SessionChanged?.Invoke();
        }
        catch
        {
            _launcherSessions.TryRemove(copy.Id, out _);
            if (sessionId != 0) await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None);
            SessionChanged?.Invoke();
            throw;
        }
    }

    private async Task TrackRockstarGameAsync(Game game, GameCopy copy, CancellationToken ct)
    {
        try
        {
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(90))
            {
                foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(copy.LaunchTarget)))
                {
                    var selected = false;
                    try
                    {
                        if (!string.Equals(process.MainModule?.FileName, copy.LaunchTarget, StringComparison.OrdinalIgnoreCase)) continue;
                        var session = await store.StartSessionAsync(game.Id, copy.Id, ct);
                        SessionChanged?.Invoke();
                        selected = true; await TrackSessionAsync(process, session, copy.WorkingDirectory, ct); return;
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    finally { if (!selected) process.Dispose(); }
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static string ApplyRomArgument(string template, string romPath)
    {
        var quotedRom = $"\"{romPath}\"";
        return template.Contains("{rom}", StringComparison.OrdinalIgnoreCase)
            ? template.Replace("{rom}", quotedRom, StringComparison.OrdinalIgnoreCase)
            : string.IsNullOrWhiteSpace(template) ? quotedRom : $"{template} {quotedRom}";
    }

    private async Task TrackSessionAsync(Process process, long sessionId, string directory, CancellationToken cancellationToken)
    {
        using (process)
        {
            var tree = new LocalProcessTree(process, directory);
            var state = "Finished";
            try
            {
                await tree.ObserveAsync(async seconds =>
                {
                    await store.CheckpointSessionAsync(sessionId, seconds, cancellationToken);
                    SessionChanged?.Invoke();
                }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                state = "Interrupted";
            }
            catch (InvalidOperationException)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            finally
            {
                await store.FinishSessionAsync(sessionId, tree.ElapsedSeconds, state, CancellationToken.None);
                SessionChanged?.Invoke();
            }
        }
    }
}
