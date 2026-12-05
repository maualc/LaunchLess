using System.Diagnostics;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    public Task<LinuxGameSession> LaunchEpicAsync(GameCopy copy, ProcessStartInfo runtime, CancellationToken ct)
    {
        var started = new TaskCompletionSource<LinuxGameSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        _launch = StartEpicAsync(copy, runtime, started, ct);
        return started.Task;
    }

    private async Task StartEpicAsync(GameCopy copy, ProcessStartInfo runtime, TaskCompletionSource<LinuxGameSession> started,
        CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            var token = timeout.Token;
            var account = await _store.GetActiveProviderAccountExternalIdAsync("Epic", token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Connect the Epic account that owns this game.");
            var installations = await _store.GetLinuxInstallationsAsync(token).ConfigureAwait(false);
            if (copy.Store != "Epic" || !installations.TryGetValue(copy.Id, out var installation)
                || installation.Executable != copy.LaunchTarget || installation.InstallPath != copy.WorkingDirectory)
                throw new InvalidOperationException("The selected Epic installation changed. Refresh the library.");

            await _profiles.UseAsync("Legendary", account, directory => _legendary.UseAsync(directory, account, async () =>
            {
                var runtimeArguments = runtime.ArgumentList.ToArray();
                var executableIndex = Array.IndexOf(runtimeArguments, installation.Executable);
                if (executableIndex < 0) throw new InvalidOperationException("The Epic Windows build needs a Proton runtime.");
                var wrapper = string.Join(' ', new[] { runtime.FileName }.Concat(runtimeArguments.Take(executableIndex)).Select(QuoteWrapper));
                var command = _runner.CreateCommand("Legendary", ["launch", copy.ExternalId, "--no-wine", "--wrapper", wrapper, "--", ..runtimeArguments.Skip(executableIndex + 1)], directory);
                command.Environment.Clear();
                foreach (var (key, value) in runtime.Environment) command.Environment[key] = value;
                command.Environment.Remove("LEGENDARY_WRAPPER_EXE");
                command.Environment["LEGENDARY_CONFIG_PATH"] = Path.Combine(directory, "legendary");

                var session = await LinuxGameSession.StartAsync(_store, copy, command, token).ConfigureAwait(false);
                started.TrySetResult(session);
                await session.LauncherExited.ConfigureAwait(false);
                return true;
            }, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _shutdown.IsCancellationRequested)
        {
            started.TrySetCanceled();
        }
        catch (Exception error)
        {
            if (!started.TrySetException(error))
                AppDiagnosticsLog.Warning("Linux downloads", $"Epic launch finalization failed ({error.GetType().Name}).");
        }
    }

    private static string QuoteWrapper(string argument) => "'" + argument.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
