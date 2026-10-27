using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using System.Diagnostics;

namespace LauncherLess.Desktop.Services;

public sealed class GameLaunchService(LibraryStore store)
{
    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken cancellationToken = default)
    {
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
        var sessionId = await store.StartSessionAsync(game.Id, copy.Id, cancellationToken);
        try
        {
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

            _ = TrackSessionAsync(process, sessionId, cancellationToken);
        }
        catch
        {
            await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None);
            throw;
        }
    }

    private static string ApplyRomArgument(string template, string romPath)
    {
        var quotedRom = $"\"{romPath}\"";
        return template.Contains("{rom}", StringComparison.OrdinalIgnoreCase)
            ? template.Replace("{rom}", quotedRom, StringComparison.OrdinalIgnoreCase)
            : string.IsNullOrWhiteSpace(template) ? quotedRom : $"{template} {quotedRom}";
    }

    private async Task TrackSessionAsync(Process process, long sessionId, CancellationToken cancellationToken)
    {
        using (process)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                while (!process.HasExited)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                    if (!process.HasExited)
                    {
                        await store.CheckpointSessionAsync(sessionId, (long)watch.Elapsed.TotalSeconds, cancellationToken);
                    }
                }

                await store.FinishSessionAsync(sessionId, (long)watch.Elapsed.TotalSeconds, "Finished", CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                await store.FinishSessionAsync(sessionId, (long)watch.Elapsed.TotalSeconds, "Interrupted", CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                await store.FinishSessionAsync(sessionId, (long)watch.Elapsed.TotalSeconds, "Interrupted", CancellationToken.None);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None);
            }
        }
    }
}
