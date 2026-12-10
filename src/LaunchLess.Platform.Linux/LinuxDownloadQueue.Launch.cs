using System.Diagnostics;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    public Task<LinuxGameSession> LaunchManagedAsync(GameCopy copy, ProcessStartInfo runtime, CancellationToken ct)
    {
        var started = new TaskCompletionSource<LinuxGameSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        _launch = StartManagedAsync(copy, runtime, started, ct);
        return started.Task;
    }

    private async Task StartManagedAsync(GameCopy copy, ProcessStartInfo runtime, TaskCompletionSource<LinuxGameSession> started,
        CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            var token = timeout.Token;
            var account = await _store.GetActiveProviderAccountExternalIdAsync(copy.Store, token).ConfigureAwait(false)
                ?? throw AccountRequired(copy.Store);
            var installations = await _store.GetLinuxInstallationsAsync(token).ConfigureAwait(false);
            if (!installations.TryGetValue(copy.Id, out var installation)
                || installation.Executable != copy.LaunchTarget || installation.InstallPath != copy.WorkingDirectory)
                throw new InvalidOperationException("The selected installation changed. Refresh the library.");

            if (installation.TargetPlatform == DownloadTargetPlatform.LinuxNative && copy.Store == "GOG")
            {
                var launch = FindGogLaunch(copy.ExternalId, installation.InstallPath, native: true);
                if (launch.Executable != copy.LaunchTarget) throw new InvalidDataException("The GOG launcher changed.");
                runtime.WorkingDirectory = launch.Directory;
                started.TrySetResult(await StartWhenIdleAsync(runtime).ConfigureAwait(false));
                return;
            }

            var runtimeArguments = runtime.ArgumentList.ToArray();
            var executableIndex = Array.IndexOf(runtimeArguments, installation.Executable);
            if (executableIndex < 0) throw new InvalidOperationException("This Windows build needs a Proton runtime.");
            var wrapper = string.Join(' ', new[] { runtime.FileName }.Concat(runtimeArguments.Take(executableIndex)).Select(QuoteWrapper));
            var extras = runtimeArguments.Skip(executableIndex + 1).ToArray();
            var epic = copy.Store == "Epic";
            var engine = epic ? "Legendary" : StoreEngine(copy.Store);
            await _profiles.UseAsync(engine, account, directory => epic
                ? _legendary.UseAsync(directory, account, () => StartAsync(directory), token)
                : StartAsync(directory), token).ConfigureAwait(false);

            async Task<bool> StartAsync(string directory)
            {
                IReadOnlyList<string> arguments;
                if (epic)
                    arguments = ["launch", copy.ExternalId, "--no-wine", "--wrapper", wrapper, "--", ..extras];
                else if (copy.Store == "GOG")
                {
                    if (!IsGogProductId(copy.ExternalId)) throw new InvalidDataException("The GOG product identifier is invalid.");
                    var launch = FindGogLaunch(copy.ExternalId, installation.InstallPath, native: false);
                    if (launch.Executable != installation.Executable) throw new InvalidDataException("The GOG launcher changed.");
                    arguments = ["launch", launch.Directory, copy.ExternalId, "--platform", "windows", "--no-wine", "--wrapper", wrapper, ..extras];
                }
                else
                {
                    if (await NileLibraryVerifier.ReadAccountIdAsync(directory, token).ConfigureAwait(false) != account)
                        throw AccountRequired(copy.Store);
                    if (await FindAmazonExecutableAsync(directory, copy.ExternalId, installation.InstallPath, token).ConfigureAwait(false) != installation.Executable)
                        throw new InvalidDataException("The Amazon launcher changed.");
                    arguments = ["launch", copy.ExternalId, "--no-wine", "--wrapper", wrapper, ..extras];
                }
                var command = _runner.CreateCommand(engine, arguments, directory);
                var engineEnvironment = command.Environment.Where(entry => entry.Key is "LEGENDARY_CONFIG_PATH" or "GOGDL_CONFIG_PATH" or "NILE_CONFIG_PATH").ToArray();
                command.Environment.Clear();
                foreach (var (key, value) in runtime.Environment) command.Environment[key] = value;
                foreach (var (key, value) in engineEnvironment) command.Environment[key] = value;
                command.Environment.Remove("LEGENDARY_WRAPPER_EXE");
                command.Environment.Remove("HEROIC_GOGDL_WRAPPER_EXE");
                var session = await StartWhenIdleAsync(command).ConfigureAwait(false);
                started.TrySetResult(session);
                await session.LauncherExited.ConfigureAwait(false);
                return true;
            }

            async Task<LinuxGameSession> StartWhenIdleAsync(ProcessStartInfo command)
            {
                await _changes.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_active?.Job.GameCopyId == copy.Id)
                        throw new InvalidOperationException("Finish or pause the active download before starting this game.");
                    return await LinuxGameSession.StartAsync(_store, copy, command, token, XdgPlatformPaths.Resolve().RuntimeDirectory).ConfigureAwait(false);
                }
                finally { _changes.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _shutdown.IsCancellationRequested)
        {
            started.TrySetCanceled();
        }
        catch (Exception error)
        {
            if (!started.TrySetException(error))
                AppDiagnosticsLog.Warning("Linux downloads", $"Store launch finalization failed ({error.GetType().Name}).");
        }
    }

    private static string QuoteWrapper(string argument) => "'" + argument.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
