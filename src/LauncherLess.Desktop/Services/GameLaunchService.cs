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
            var launcherProcess = Process.Start(new ProcessStartInfo
            {
                FileName = copy.LaunchTarget,
                UseShellExecute = true
            });
            launcherProcess?.Dispose();
            return;
        }

        if (!File.Exists(copy.LaunchTarget))
        {
            throw new FileNotFoundException("No encuentro el ejecutable. Edita la ruta del juego para actualizarla.", copy.LaunchTarget);
        }

        var sessionId = await store.StartSessionAsync(game.Id, copy.Id, cancellationToken);
        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = copy.LaunchTarget,
                Arguments = copy.Arguments,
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
