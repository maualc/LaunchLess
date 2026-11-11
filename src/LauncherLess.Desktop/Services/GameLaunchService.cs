using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using System.Diagnostics;

namespace LauncherLess.Desktop.Services;

public sealed class GameLaunchService(LibraryStore store)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _launcherSessions = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _tracking = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LaunchReservation> _launchReservations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private static readonly TimeSpan LaunchRequestTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProtocolHandoffTimeout = TimeSpan.FromSeconds(20);
    public event Action? SessionChanged;
    public event Action? TrackingFailed;
    public bool HasActiveGameSession => !_launcherSessions.IsEmpty;

    public Task WhenIdleAsync() => Task.WhenAll(_tracking.Values.ToArray());
    public async Task StopTrackingAsync() { _shutdown.Cancel(); await WhenIdleAsync(); }

    private void QueueTracking(long copyId, string reservationKey, LaunchReservation reservation,
        Func<CancellationToken, Task> action, CancellationToken ct)
    {
        var task = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            try { await action(linked.Token); }
            catch { TrackingFailed?.Invoke(); }
            finally
            {
                _launcherSessions.TryRemove(copyId, out _);
                RemoveReservation(reservationKey, reservation);
                SessionChanged?.Invoke();
            }
        });
        _tracking[copyId] = task;
        _ = task.ContinueWith(_ => ((ICollection<KeyValuePair<long, Task>>)_tracking).Remove(new(copyId, task)), TaskScheduler.Default);
    }
    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken cancellationToken = default, string? profileId = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (copy.IsRetired) throw new InvalidOperationException("Esta copia se ha retirado. Restáurala antes de iniciarla.");
        var capturedProfileId = profileId ?? await store.GetActiveLocalProfileIdAsync(cancellationToken);
        var (reservationKey, reservation) = ReserveLaunch(copy, capturedProfileId);
        try { await LaunchReservedAsync(game, copy, cancellationToken, reservationKey, reservation); }
        catch
        {
            RemoveReservation(reservationKey, reservation);
            throw;
        }
    }

    public async Task LaunchManagedAsync(GameCopy copy, Func<string, Task> launch, string? profileId = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (copy.IsRetired) throw new InvalidOperationException("Esta copia se ha retirado. Restáurala antes de iniciarla.");
        var capturedProfileId = profileId ?? await store.GetActiveLocalProfileIdAsync(_shutdown.Token);
        var (reservationKey, reservation) = ReserveLaunch(copy, capturedProfileId);
        try
        {
            await launch(reservation.Id);
            if (!reservation.HasTracking) reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
        }
        catch
        {
            RemoveReservation(reservationKey, reservation);
            throw;
        }
    }

    private async Task LaunchReservedAsync(Game game, GameCopy copy, CancellationToken cancellationToken,
        string reservationKey, LaunchReservation reservation)
    {
        if (copy.Store == "Steam" && !copy.IsInstalled)
        {
            if (!uint.TryParse(copy.ExternalId, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId == 0)
                throw new InvalidOperationException("El identificador de Steam no es válido. Vuelve a sincronizar la biblioteca.");
            using var protocol = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"steam\shell\open\command");
            if (protocol is null) throw new InvalidOperationException("Instala o abre el cliente oficial de Steam para instalar este juego.");
            Process.Start(new ProcessStartInfo($"steam://install/{appId}") { UseShellExecute = true })?.Dispose();
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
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
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
            return;
        }
        if (copy.Store == "Rockstar")
        {
            if (!File.Exists(copy.LaunchTarget) || !Directory.Exists(copy.WorkingDirectory)) throw new FileNotFoundException("No se encuentra la instalación de Rockstar. Vuelve a buscar los juegos instalados.");
            var launcher = AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher();
            if (launcher is null) throw new FileNotFoundException("No se encuentra Rockstar Games Launcher. Instálalo o vuelve a abrir su cliente oficial.");
            var start = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(launcher)! };
            start.ArgumentList.Add("-launchTitleInFolder"); start.ArgumentList.Add(copy.WorkingDirectory);
            using var launched = Process.Start(start) ?? throw new InvalidOperationException("Windows no pudo abrir Rockstar Games Launcher.");
            reservation.SetDeadline(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(90));
            if (!_launcherSessions.TryAdd(copy.Id, 0)) throw new InvalidOperationException("Ya se está registrando una sesión de este juego.");
            QueueTracking(copy.Id, reservationKey, reservation, ct => TrackRockstarGameAsync(game, copy, reservation, ct), cancellationToken);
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
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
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
        Process? process = null;
        long sessionId = 0;
        try
        {
            process = Process.Start(new ProcessStartInfo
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

            sessionId = await store.StartSessionAsync(game.Id, copy.Id, null, null, cancellationToken, reservation.ProfileId);
            var directory = Directory.Exists(copy.WorkingDirectory) ? copy.WorkingDirectory : Path.GetDirectoryName(copy.LaunchTarget)!;
            var launchedProcess = process!;
            reservation.MarkObserved();
            QueueTracking(copy.Id, reservationKey, reservation, ct => TrackSessionAsync(launchedProcess, sessionId, directory, ct), cancellationToken);
            process = null;
            SessionChanged?.Invoke();
        }
        catch
        {
            _launcherSessions.TryRemove(copy.Id, out _);
            if (sessionId != 0) await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None);
            process?.Dispose();
            SessionChanged?.Invoke();
            throw;
        }
    }

    public void ObserveManagedLaunch(Game game, GameCopy copy, Process launcherProcess, string accountExternalId,
        string libraryIdentity, string reservationId)
    {
        var reservationKey = ReservationKey(copy);
        if (!_launchReservations.TryGetValue(reservationKey, out var reservation)
            || reservation.IsExpired(DateTimeOffset.UtcNow)
            || !string.Equals(reservation.Id, reservationId, StringComparison.Ordinal))
        {
            launcherProcess.Dispose();
            TrackingFailed?.Invoke();
            return;
        }
        if (!reservation.TryAttachTracking()) { launcherProcess.Dispose(); return; }
        if (!_launcherSessions.TryAdd(copy.Id, 0))
        { RemoveReservation(reservationKey, reservation); launcherProcess.Dispose(); return; }
        LocalProcessTree tree;
        try { tree = new LocalProcessTree(launcherProcess, copy.WorkingDirectory); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            launcherProcess.Dispose(); _launcherSessions.TryRemove(copy.Id, out _);
            RemoveReservation(reservationKey, reservation); TrackingFailed?.Invoke(); return;
        }
        QueueTracking(copy.Id, reservationKey, reservation,
            ct => TrackManagedSessionAsync(game, copy, launcherProcess, tree, accountExternalId, libraryIdentity, reservation, ct), CancellationToken.None);
    }

    private (string Key, LaunchReservation Reservation) ReserveLaunch(GameCopy copy, string profileId)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _launchReservations)
            if (entry.Value.IsExpired(now)) RemoveReservation(entry.Key, entry.Value);

        var key = ReservationKey(copy);
        var reservation = new LaunchReservation(now + LaunchRequestTimeout, profileId);
        if (!_launchReservations.TryAdd(key, reservation))
            throw new InvalidOperationException("Ya hay una solicitud de inicio activa para esta copia.");
        return (key, reservation);
    }

    private static string ReservationKey(GameCopy copy)
    {
        var copyIdentity = string.IsNullOrWhiteSpace(copy.StableId)
            ? $"{copy.Store}|{copy.ExternalId}|{copy.Id}"
            : copy.StableId;
        return $"{copy.LibraryIdentity ?? "legacy"}|{copyIdentity}";
    }

    private void RemoveReservation(string key, LaunchReservation reservation) =>
        ((System.Collections.Generic.ICollection<KeyValuePair<string, LaunchReservation>>)_launchReservations)
            .Remove(new(key, reservation));

    private sealed class LaunchReservation(DateTimeOffset expiresAtUtc, string profileId)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string ProfileId { get; } = profileId;
        private long _expiresAtTicks = expiresAtUtc.UtcDateTime.Ticks;
        private int _trackingAttached;
        public bool HasTracking => Volatile.Read(ref _trackingAttached) != 0;
        public bool IsExpired(DateTimeOffset now) => !HasTracking && Interlocked.Read(ref _expiresAtTicks) is var ticks
            && ticks != long.MaxValue && ticks <= now.UtcDateTime.Ticks;
        public void SetDeadline(DateTimeOffset deadline) => Interlocked.Exchange(ref _expiresAtTicks, deadline.UtcDateTime.Ticks);
        public bool TryAttachTracking() => Interlocked.CompareExchange(ref _trackingAttached, 1, 0) == 0;
        public void MarkObserved() => Interlocked.Exchange(ref _expiresAtTicks, long.MaxValue);
    }

    private async Task TrackRockstarGameAsync(Game game, GameCopy copy, LaunchReservation reservation, CancellationToken ct)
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
                        var session = await store.StartSessionAsync(game.Id, copy.Id, null, null, ct, reservation.ProfileId);
                        reservation.MarkObserved();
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

    private async Task TrackManagedSessionAsync(Game game, GameCopy copy, Process launcherProcess,
        LocalProcessTree tree, string accountExternalId, string libraryIdentity, LaunchReservation reservation,
        CancellationToken cancellationToken)
    {
        using (launcherProcess)
        {
            long sessionId = 0;
            var state = "Finished";
            try
            {
                await tree.ObserveAsync(async seconds =>
                {
                    if (sessionId != 0) await store.CheckpointSessionAsync(sessionId, seconds, cancellationToken);
                    SessionChanged?.Invoke();
                }, cancellationToken, async () =>
                {
                    sessionId = await store.StartSessionAsync(game.Id, copy.Id, accountExternalId, libraryIdentity,
                        cancellationToken, reservation.ProfileId);
                    reservation.MarkObserved();
                    SessionChanged?.Invoke();
                }, waitForGameDescendant: true, startupTimeout: TimeSpan.FromMinutes(2));
            }
            catch (OperationCanceledException)
            {
                state = "Interrupted";
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            finally
            {
                if (sessionId != 0)
                {
                    await store.FinishSessionAsync(sessionId, tree.ElapsedSeconds, state, CancellationToken.None);
                    SessionChanged?.Invoke();
                }
            }
        }
    }
}
