using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Epic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Downloads;

public sealed partial class DownloadQueueManager
{
    private async Task WorkerAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                if (HasStorageIssue)
                    await _storageRecovery.WaitAsync(_shutdown.Token);
                await WaitForQueueOrScheduleAsync();
                while (!_shutdown.IsCancellationRequested)
                {
                    if (HasStorageIssue) break;
                    DownloadJob? candidate = null;
                    DownloadJob? job = null;
                    await _jobsGate.WaitAsync(_shutdown.Token);
                    try
                    {
                        if (_queuePaused) break;
                        var now = DateTimeOffset.UtcNow;
                        candidate = _jobs.Values.Where(item => IsEligibleForQueue(item, _queuePaused, now))
                            .OrderByDescending(item => item.Priority).ThenBy(item => item.QueueOrder)
                            .ThenBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).FirstOrDefault();
                        if (candidate is null) break;
                        var validation = await ValidateDownloadJobAsync(candidate, _shutdown.Token);
                        if (!validation.IsReady)
                        {
                            candidate.State = validation.Readiness.ToString();
                            var readinessFailure = DownloadFailureClassifier.Classify(validation.Message, state: candidate.State);
                            candidate.FailureCode = readinessFailure.Code; candidate.FailureDiagnostic = readinessFailure.Diagnostic;
                            candidate.ErrorMessage = readinessFailure.UserMessage;
                            candidate.SpeedBytesPerSecond = 0; candidate.UpdatedAtUtc = DateTimeOffset.UtcNow;
                            await PersistAsync(candidate, CancellationToken.None); Publish(candidate);
                            continue;
                        }
                        job = candidate;
                        job.ScheduledForUtc = null;
                        job.State = "Downloading"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null;
                        job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0; job.ProgressPhase = "Preparing";
                        job.PhaseProgressPercent = 0; await PersistAsync(job, CancellationToken.None); Publish(job);
                        _activeJobId = job.Id;
                        _activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                        BeginActiveExecution();
                    }
                    catch (DownloadQueueStorageException error)
                    {
                        if (candidate is not null)
                        {
                            if (candidate.State == "Downloading") RestoreQueuedAfterStartFailure(candidate);
                            _pendingStorageWrites[candidate.Id] = candidate;
                            Publish(candidate);
                        }
                        RegisterStorageIssue(error);
                        break;
                    }
                    finally { _jobsGate.Release(); }
                    if (job is null) break;
                    try
                    {
                        if (_executeDownloadJob is { } execute) await execute(job, _activeCancellation!.Token);
                        else await ExecuteJobAsync(job, _activeCancellation!.Token);
                    }
                    catch (DownloadQueueStorageException error) { HandleExecutionStorageFailure(job, error); }
                    catch (Exception error)
                    {
                        job!.State = "Failed"; job.SpeedBytesPerSecond = 0;
                        ApplyFailure(job, error.Message, error);
                        try { await SaveAndPublishAsync(job); }
                        catch (DownloadQueueStorageException storageError) { HandleExecutionStorageFailure(job, storageError); }
                        catch (Exception saveError) { RegisterWorkerFailure(saveError, job); }
                    }
                    finally
                    {
                        _activeCancellation?.Dispose(); _activeCancellation = null; _activeJobId = null;
                        EndActiveExecution();
                    }
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
            catch (DownloadQueueStorageException error) { RegisterStorageIssue(error); }
            catch (Exception error) { RegisterWorkerFailure(error, _activeJobId is { } id && _jobs.TryGetValue(id, out var active) ? active : null); }
        }
    }

    private static void RestoreQueuedAfterStartFailure(DownloadJob job)
    {
        job.State = "Queued"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null;
        job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0; job.ProgressPhase = "Preparing";
        job.PhaseProgressPercent = 0;
    }

    private static bool IsEligibleForQueue(DownloadJob job, bool queuePaused, DateTimeOffset now) =>
        !queuePaused && job.State == "Queued" && (job.ScheduledForUtc is null || job.ScheduledForUtc <= now);

    private async Task WaitForQueueOrScheduleAsync()
    {
        if (_shutdown.IsCancellationRequested) return;
        if (_queuePaused)
        {
            await _signal.WaitAsync(_shutdown.Token);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var next = _jobs.Values
            .Where(job => job.State == "Queued" && job.ScheduledForUtc is DateTimeOffset scheduled && scheduled > now)
            .Select(job => job.ScheduledForUtc!.Value)
            .DefaultIfEmpty()
            .Min();
        if (next == default)
        {
            await _signal.WaitAsync(_shutdown.Token);
            return;
        }

        // The one-minute cap also notices system clock changes and lets suspended devices
        // reevaluate deadlines promptly after the process resumes.
        var delay = next - now;
        if (delay > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
        if (delay <= TimeSpan.Zero) return;
        await _signal.WaitAsync(delay, _shutdown.Token);
    }

    private async Task ExecuteJobAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            var readiness = await ValidateDownloadJobAsync(job, ct);
            if (!readiness.IsReady)
            {
                job.State = readiness.Readiness.ToString();
                ApplyFailure(job, readiness.Message, state: job.State);
                job.SpeedBytesPerSecond = 0; job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await SaveAndPublishAsync(job);
                return;
            }
            var engine = BackendFor(job.Store);
            if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct))
                throw new InvalidOperationException("Conecta de nuevo tu cuenta GOG antes de descargar.");
            if (engine == "Gogdl")
            {
                var languageEstimate = await EstimateDownloadSizeAsync(job.Store, job.ExternalId, job.Language, ct);
                if (languageEstimate.IsContentLanguageSupported != true)
                    throw new DownloadJobValidationException("NeedsReview", languageEstimate.Note
                        ?? "Could not verify that the saved content language is offered. Review the job and retry.");
            }
            var lastSaved = DateTimeOffset.MinValue;
            var bytesBeforeRun = job.BytesDownloaded;
            var engineOutput = new StringBuilder();
            var engineError = new StringBuilder();
            using var progressGate = new SemaphoreSlim(1, 1);
            var exitCode = await _profiles.WithProfileAsync(engine, async directory =>
            {
                var currentIdentity = await ValidateDownloadJobAsync(job, ct);
                if (!currentIdentity.IsReady)
                    throw new DownloadJobValidationException(currentIdentity.Readiness.ToString(), currentIdentity.Message ?? "The game copy or library changed. Review this job before continuing.");
                IReadOnlyList<string> arguments;
                if (engine == "Legendary")
                {
                    await SeedLegendarySessionAsync(directory, ct, job.AccountExternalId);
                    arguments = DownloadContentInspector.BuildLegendaryArguments(job);
                }
                else if (engine == "Gogdl")
                {
                    var profileAccount = GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json"));
                    if (!string.Equals(profileAccount, job.AccountExternalId, StringComparison.Ordinal))
                        throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
                    arguments = DownloadContentInspector.BuildGogdlArguments(job);
                }
                else
                {
                    if (!LaunchLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(job.ExternalId))
                        throw new DownloadJobValidationException("NeedsReview", "El identificador de Amazon no es válido.");
                    if (!string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), job.AccountExternalId, StringComparison.Ordinal))
                        throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
                    var command = job.Operation switch { "Install" => "install", "Update" => "update", "Repair" => "verify", _ => throw new InvalidOperationException("Operación de Amazon no compatible.") };
                    arguments = [command, job.ExternalId, "--path", job.InstallPath];
                }
                // Cumulative queue reservation is enforced at admission/UI time; the single active job must not be starved by queued/paused jobs.
                EnsureTargetVolumeAvailable(job, reservedByOtherJobs: 0);
                var code = 0;
                try
                {
                    code = await _runner.RunAsync(engine, arguments, directory, async report =>
                    {
                        await progressGate.WaitAsync(ct);
                        try
                        {
                            job.ProgressPhase = report.Phase;
                            job.PhaseProgressPercent = report.PhaseProgressPercent;
                            if (report.Phase != "Verifying") job.ProgressPercent = report.Percent;
                            if (report.TotalBytes > 0) job.TotalBytes = report.TotalBytes;
                            if (report.BytesDownloaded > 0) job.BytesDownloaded = report.BytesDownloaded > long.MaxValue - bytesBeforeRun
                                ? long.MaxValue : bytesBeforeRun + report.BytesDownloaded;
                            job.SpeedBytesPerSecond = report.SpeedBytesPerSecond;
                            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                            Publish(job);
                            if (job.UpdatedAtUtc - lastSaved >= TimeSpan.FromSeconds(2))
                            {
                                lastSaved = job.UpdatedAtUtc;
                                await PersistAsync(job, CancellationToken.None);
                            }
                        }
                        finally { progressGate.Release(); }
                    }, ct, standardOutput: engineOutput, standardError: engineError, useDownloadProxy: true);

                    if (code == 0 && engine == "Legendary"
                        && DownloadContentInspector.ShouldInstallLegendaryDlcsSeparately(job)
                        && job.SelectedDlcIds.Count > 0)
                    {
                        var totalDlcs = job.SelectedDlcIds.Count;
                        for (var i = 0; i < totalDlcs; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var dlcId = job.SelectedDlcIds[i];
                            var bytesBeforeDlc = job.BytesDownloaded;
                            job.ProgressPhase = "Installing";
                            job.PhaseProgressPercent = Math.Round((double)i / totalDlcs * 100.0, 1);
                            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                            Publish(job);
                            var dlcArgs = DownloadContentInspector.BuildLegendarySelectedDlcArguments(job, dlcId);
                            var dlcCode = await _runner.RunAsync(engine, dlcArgs, directory, async report =>
                            {
                                await progressGate.WaitAsync(ct);
                                try
                                {
                                    job.ProgressPhase = "Installing";
                                    job.PhaseProgressPercent = Math.Round(((i + report.Percent / 100.0) / totalDlcs) * 100.0, 1);
                                    if (report.BytesDownloaded > 0) job.BytesDownloaded = report.BytesDownloaded > long.MaxValue - bytesBeforeDlc
                                        ? long.MaxValue : bytesBeforeDlc + report.BytesDownloaded;
                                    job.SpeedBytesPerSecond = report.SpeedBytesPerSecond;
                                    job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                                    Publish(job);
                                    if (job.UpdatedAtUtc - lastSaved >= TimeSpan.FromSeconds(2))
                                    {
                                        lastSaved = job.UpdatedAtUtc;
                                        await PersistAsync(job, CancellationToken.None);
                                    }
                                }
                                finally { progressGate.Release(); }
                            }, ct, standardOutput: engineOutput, standardError: engineError, useDownloadProxy: true);
                            if (dlcCode != 0)
                            {
                                code = dlcCode;
                                break;
                            }
                        }
                    }
                }
                finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                if (engine == "Nile" && engineError.ToString().Split('\n').Any(line => line.TrimStart().StartsWith("ERROR [", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Nile informó de un error durante la operación de descarga.");
                if (code == 0 && engine == "Nile" && !NileInstallationMatches(directory, job.ExternalId, job.InstallPath))
                    throw new InvalidOperationException("Nile no confirmó la instalación en la carpeta elegida.");
                return code;
            }, ct);

            if (exitCode != 0)
            {
                var engineName = engine;
                var rawDiagnostic = SummarizeEngineDiagnostic(engineError.ToString(), engineOutput.ToString());
                var failure = DownloadFailureClassifier.Classify(rawDiagnostic);
                var diagnostic = string.Join(" | ", new[] { $"{engineName} exited with code {exitCode}.", rawDiagnostic }.Where(value => !string.IsNullOrWhiteSpace(value)));
                throw new DownloadEngineExecutionException(failure.Code, failure.UserMessage, diagnostic);
            }
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(job.InstallPath)) throw new InvalidOperationException("El motor terminó sin crear la carpeta de instalación.");
            await RunStorageOperationAsync("save the managed installation", token =>
                _store.SetManagedInstallationAsync(job, "", token), CancellationToken.None);
            if (engine == "Gogdl")
                await _profiles.WithProfileAsync(engine, directory => CompleteGogSetupAsync(job, directory, ct), ct);
            ct.ThrowIfCancellationRequested();
            job.State = "Completed"; job.ProgressPercent = 100; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null;
            job.FailureCode = null; job.FailureDiagnostic = null; job.PauseReason = null;
            await SaveAndPublishAsync(job);
        }
        catch (GogSetupPendingException error)
        {
            job.State = "SetupPending"; job.SpeedBytesPerSecond = 0;
            job.FailureCode = "SetupPending"; job.ErrorMessage = DownloadFailureClassifier.UserMessage("SetupPending");
            job.FailureDiagnostic = DownloadFailureClassifier.SanitizeDiagnostic(error.Message);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (DownloadJobValidationException error)
        {
            job.State = error.State; job.SpeedBytesPerSecond = 0; ApplyFailure(job, error.Message, error, error.State);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (DownloadQueueStorageException) { throw; }
        catch (OperationCanceledException)
        {
            if (_shutdown.IsCancellationRequested)
            {
                job.State = "Paused"; job.PauseReason = "Interrupted"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                try { await PersistAsync(job, CancellationToken.None); }
                catch { /* Best effort when shutting down or entering maintenance */ }
                Publish(job);
                return;
            }
            if (HasStorageIssue)
            {
                _stopReasons.TryRemove(job.Id, out _);
                job.State = "Paused"; job.PauseReason = "StorageUnavailable"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow; _pendingStorageWrites[job.Id] = job; Publish(job);
                return;
            }
            var reason = _stopReasons.TryRemove(job.Id, out var requested) ? requested : "Paused";
            await _jobsGate.WaitAsync(CancellationToken.None);
            try
            {
                var resumedDuringStop = reason == "Paused" && job.PauseReason == "Queue" && !_queuePaused;
                job.State = resumedDuringStop ? "Queued" : reason;
                job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; job.FailureCode = null; job.FailureDiagnostic = null;
                job.PauseReason = resumedDuringStop ? null : reason == "Paused" ? job.PauseReason ?? "User" : null;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistAsync(job, CancellationToken.None); Publish(job);
            }
            finally { _jobsGate.Release(); }
            if (job.State == "Queued") SignalWorker();
        }
        catch (Exception error)
        {
            job.State = "Failed"; job.SpeedBytesPerSecond = 0;
            ApplyFailure(job, error.Message, error);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
    }

    private async Task<bool> CompleteGogSetupAsync(DownloadJob job, string profileDirectory, CancellationToken ct)
    {
        var gogConfig = Path.Combine(profileDirectory, "heroic_gogdl");
        var manifestPath = Path.Combine(gogConfig, "manifests", job.ExternalId);
        if (!File.Exists(manifestPath))
            throw new GogSetupPendingException("No se encontró el manifiesto de instalación de GOG.");

        var dependencyIds = ReadGogDependencyIds(manifestPath);
        if (dependencyIds.Count == 0) return true;

        var redistRoot = Path.GetFullPath(Path.Combine(job.InstallPath, "__support", "redist"));
        Directory.CreateDirectory(redistRoot);
        var code = await _runner.RunAsync("Gogdl", ["redist", "--ids", string.Join(',', dependencyIds), "--path", redistRoot],
            profileDirectory, ct: ct, useDownloadProxy: true);
        if (code != 0) throw new GogSetupPendingException($"gogdl terminó con el código {code} al descargar los prerrequisitos.");

        var redistManifest = Path.Combine(redistRoot, ".gogdl-redist-manifest");
        if (!File.Exists(redistManifest)) throw new GogSetupPendingException("gogdl no creó el manifiesto de prerrequisitos.");
        await InstallGogRedistributablesAsync(redistRoot, redistManifest, dependencyIds, ct);
        return true;
    }

    private static IReadOnlyList<string> ReadGogDependencyIds(string manifestPath)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Read(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name.Equals("redist", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String)
                            Add(property.Value.GetString());
                        else if (property.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dependency in property.Value.EnumerateArray())
                                if (dependency.ValueKind == JsonValueKind.String) Add(dependency.GetString()); else Read(dependency);
                        }
                        else Read(property.Value);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Array)
                    foreach (var child in element.EnumerateArray()) Read(child);
            }
            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value) && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
                    ids.Add(value);
            }
            Read(manifest.RootElement);
            return ids.ToArray();
        }
        catch (JsonException error) { throw new GogSetupPendingException("El manifiesto de GOG no es válido.", error); }
        catch (IOException error) { throw new GogSetupPendingException("No se pudo leer el manifiesto de GOG.", error); }
    }

    private static async Task InstallGogRedistributablesAsync(string redistRoot, string manifestPath,
        IReadOnlyCollection<string> dependencyIds, CancellationToken ct)
    {
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath, ct));
        if (!manifest.RootElement.TryGetProperty("depots", out var depots) || depots.ValueKind != JsonValueKind.Array)
            throw new GogSetupPendingException("El manifiesto de prerrequisitos de GOG no contiene la lista de instaladores.");
        var requestedDependencies = dependencyIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(redistRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = root + Path.DirectorySeparatorChar;
        foreach (var depot in depots.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!depot.TryGetProperty("dependencyId", out var dependencyId) || dependencyId.ValueKind != JsonValueKind.String
                || !requestedDependencies.Contains(dependencyId.GetString() ?? "")) continue;
            if (!depot.TryGetProperty("executable", out var executable) || executable.ValueKind != JsonValueKind.Object
                || !executable.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String) continue;
            var relativePath = pathValue.GetString();
            if (string.IsNullOrWhiteSpace(relativePath)) continue;
            var executablePath = Path.GetFullPath(Path.Combine(root, relativePath));
            if (!executablePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new GogSetupPendingException("Un instalador de GOG apunta fuera de la carpeta de prerrequisitos.");
            if (!File.Exists(executablePath)) throw new GogSetupPendingException("No se encuentra un instalador de prerrequisitos de GOG.");
            if ((File.GetAttributes(executablePath) & FileAttributes.ReparsePoint) != 0)
                throw new GogSetupPendingException("No se ejecutará un instalador de prerrequisitos que sea un vínculo externo.");
            var extension = Path.GetExtension(executablePath);
            var arguments = executable.TryGetProperty("arguments", out var argumentValue) && argumentValue.ValueKind == JsonValueKind.String
                ? argumentValue.GetString() ?? "" : "";
            var start = new ProcessStartInfo
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = root
            };
            if (string.Equals(extension, ".msi", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
                start.Arguments = "/i " + QuoteWindowsArgument(executablePath) + (arguments.Length == 0 ? "" : " " + arguments);
            }
            else if (string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = executablePath;
                start.Arguments = arguments;
            }
            else continue;
            try
            {
                using var process = Process.Start(start) ?? throw new GogSetupPendingException("Windows no pudo iniciar un instalador de GOG.");
                await process.WaitForExitAsync(CancellationToken.None);
                if (process.ExitCode is not (0 or 3010 or 1641))
                    throw new GogSetupPendingException($"Un instalador de GOG terminó con el código {process.ExitCode}.");
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new GogSetupPendingException("Windows canceló o bloqueó el instalador de prerrequisitos de GOG.", error);
            }
        }
    }

    // Filesystem paths cannot contain quotes; preserve their directory separators.
    private static string QuoteWindowsArgument(string value) => "\"" + value + "\"";

    private sealed class GogSetupPendingException(string message, Exception? inner = null) : Exception(message, inner);

    private static string? SummarizeEngineDiagnostic(string standardError, string standardOutput)
    {
        var text = string.Join(Environment.NewLine, new[] { standardError, standardOutput }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DownloadFailureClassifier.SanitizeDiagnostic(text);
    }

    private async Task SeedLegendarySessionAsync(string profileDirectory, CancellationToken ct, string? expectedAccountId = null)
    {
        var session = await _epicSessions.GetValidAsync(ct: ct);
        if (!string.IsNullOrWhiteSpace(expectedAccountId)
            && !string.Equals(session.AccountId, expectedAccountId, StringComparison.Ordinal))
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        var directory = DownloadEngineProfilePaths.LegendaryDirectory(profileDirectory); Directory.CreateDirectory(directory);
        var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
        var hasMatchingSession = false;
        if (File.Exists(path))
        {
            try
            {
                using var current = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                hasMatchingSession = current.RootElement.TryGetProperty("account_id", out var account)
                    && string.Equals(account.GetString(), session.AccountId, StringComparison.Ordinal)
                    && current.RootElement.TryGetProperty("refresh_token", out var token)
                    && string.Equals(token.GetString(), session.RefreshToken, StringComparison.Ordinal);
            }
            catch (JsonException) { }
        }
        if (!hasMatchingSession)
        {
            var seed = JsonSerializer.SerializeToUtf8Bytes(new { account_id = session.AccountId, refresh_token = session.RefreshToken, expires_at = (string?)null });
            await File.WriteAllBytesAsync(path, seed, ct); CryptographicOperations.ZeroMemory(seed);
        }
    }

    private async Task SyncLegendarySessionAsync(string profileDirectory, CancellationToken ct)
    {
        var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
        if (!File.Exists(path)) return;
        try
        {
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            var root = json.RootElement;
            string Read(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            var id = Read("account_id"); var access = Read("access_token"); var refresh = Read("refresh_token");
            if (id.Length == 0 || access.Length == 0 || refresh.Length == 0) return;
            if (!DateTimeOffset.TryParse(Read("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)) return;
            var current = await _epicSessions.GetCurrentWithoutRenewalAsync(ct);
            if (current is not null && current.AccountId != id) throw new CryptographicException("La sesión del motor corresponde a otra cuenta.");
            DateTimeOffset? refreshExpires = DateTimeOffset.TryParse(Read("refresh_expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var refreshExpiry) ? refreshExpiry : current?.RefreshExpiresAtUtc;
            await _epicSessions.SaveAsync(new EpicSession
            {
                AccountId = id, DisplayName = string.IsNullOrWhiteSpace(Read("displayName")) ? (current?.DisplayName ?? "") : Read("displayName"),
                AccessToken = access, RefreshToken = refresh, ExpiresAtUtc = expires, RefreshExpiresAtUtc = refreshExpires
            }, CancellationToken.None);
        }
        catch (JsonException) { }
    }

    private static string BackendFor(string store) => store switch { "Epic" => "Legendary", "GOG" => "Gogdl", "Amazon" => "Nile", _ => throw new InvalidOperationException("Tienda no compatible con descargas.") };

    private static bool NileInstallationMatches(string directory, string productId, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "nile", "installed.json")));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var matching = document.RootElement.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == productId).ToArray();
            return matching.Length == 1 && matching[0].TryGetProperty("path", out var installedPath)
                && installedPath.ValueKind == JsonValueKind.String && SamePath(installedPath.GetString() ?? "", path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
    }
    internal static DownloadSizeEstimate ParseLegendaryEstimate(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("manifest", out var manifest)
                || manifest.ValueKind != JsonValueKind.Object
                || !TryReadNonNegativeInt64(manifest, "download_size", out var transfer)
                || !TryReadNonNegativeInt64(manifest, "disk_size", out var installed))
                return DownloadSizeEstimate.Unknown();
            return new(transfer, installed, null, null, null, false, null,
                "Manifest sizes include the full base game. Updates and temporary space are checked by Legendary before installation.");
        }
        catch (JsonException) { return DownloadSizeEstimate.Unknown(); }
    }

    internal static DownloadSizeEstimate ParseNileEstimate(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !TryReadNonNegativeInt64(json.RootElement, "download_size", out var transfer))
                return DownloadSizeEstimate.Unknown("Nile did not return a valid download size.");
            return new(transfer, null, null, null, null, false, null,
                "Nile's manifest reports download bytes. Installed size and update space are not provided.");
        }
        catch (JsonException) { return DownloadSizeEstimate.Unknown("Nile did not return a valid download size."); }
    }
    private static DownloadSizeEstimate ParseGogEstimate(string output, string externalId, string language)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (!root.TryGetProperty("size", out var size))
                return DownloadSizeEstimate.Unknown("gogdl did not return the expected size schema.");

            var supportedLanguages = root.TryGetProperty("languages", out var languages)
                && languages.ValueKind == JsonValueKind.Array
                ? languages.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (supportedLanguages.Count == 0 || !supportedLanguages.Contains(language))
                return new(null, null, null, null, null, false, false,
                    "This game does not offer the selected content language according to the GOG manifest.");

            var productSizes = size;
            if (size.ValueKind == JsonValueKind.Object
                && size.TryGetProperty(externalId, out var selectedProductSizes))
                productSizes = selectedProductSizes;
            if (productSizes.ValueKind != JsonValueKind.Object)
                return DownloadSizeEstimate.Unknown("gogdl returned an unrecognized size format.");

            if (TryReadSizePair(productSizes, out var directDownload, out var directInstalled))
                return new(directDownload, directInstalled, null, null, null, false, true,
                    "gogdl reports manifest sizes; exact temporary space depends on files already present.");

            long downloadBytes = 0;
            long installedBytes = 0;
            var found = false;
            foreach (var component in new[] { "*", language }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!productSizes.TryGetProperty(component, out var componentSize)
                    || !TryReadSizePair(componentSize, out var componentDownload, out var componentInstalled))
                    continue;
                downloadBytes = checked(downloadBytes + componentDownload);
                installedBytes = checked(installedBytes + componentInstalled);
                found = true;
            }

            return found
                ? new(downloadBytes, installedBytes, null, null, null, false, true,
                    "This includes neutral content and the selected language; exact temporary space depends on files already present.")
                : DownloadSizeEstimate.Unknown("gogdl did not find sizes for the selected language.");
        }
        catch (JsonException)
        {
            return DownloadSizeEstimate.Unknown("gogdl returned an unreadable estimate response.");
        }
        catch (OverflowException)
        {
            return DownloadSizeEstimate.Unknown("The size reported by gogdl exceeds the supported limit.");
        }
    }

    private static bool TryReadSizePair(JsonElement element, out long downloadBytes, out long installedBytes)
    {
        downloadBytes = 0;
        installedBytes = 0;
        return element.ValueKind == JsonValueKind.Object
            && TryReadNonNegativeInt64(element, "download_size", out downloadBytes)
            && TryReadNonNegativeInt64(element, "disk_size", out installedBytes);
    }

    private static bool TryReadNonNegativeInt64(JsonElement element, string propertyName, out long value)
    {
        value = 0;
        return element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out value)
            && value >= 0;
    }
    private static void EnsureTargetVolumeAvailable(DownloadJob job, long reservedByOtherJobs = 0)
    {
        if (!DestinationVolumeService.TryGetAvailableBytes(job.InstallPath, out var available, out var volume))
            throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
        var freshInstall = job.Operation == "Install" && (!Directory.Exists(job.InstallPath) || !Directory.EnumerateFileSystemEntries(job.InstallPath).Any());
        var effectiveOperation = freshInstall ? job.Operation : job.Operation == "Install" ? "Resume" : job.Operation;
        var estimate = new DownloadSizeEstimate(job.EstimatedDownloadBytes, job.EstimatedInstalledBytes, null,
            job.RequiredFreeBytes, volume, false);
        var assessment = DownloadStoragePolicy.EvaluateWithQueueReserve(effectiveOperation, estimate, available, reservedByOtherJobs, volume);
        if (assessment.State == DownloadStorageState.Insufficient)
            throw new InvalidOperationException(LocalizationService.Format("Not enough space: missing {0} on {1}.",
                FormatBytes(assessment.MissingBytes ?? 0), assessment.VolumeLabel ?? "destination"));
        if (!DestinationVolumeService.TryValidateWritableDirectory(job.InstallRoot, out var writeError))
            throw new UnauthorizedAccessException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));
    }

    private static void ApplyFailure(DownloadJob job, string? message, Exception? exception = null, string? state = null)
    {
        if (exception is DownloadEngineExecutionException engineFailure)
        {
            job.FailureCode = engineFailure.Code;
            job.FailureDiagnostic = DownloadFailureClassifier.SanitizeDiagnostic(engineFailure.Diagnostic);
            job.ErrorMessage = engineFailure.UserMessage;
            job.NotifyAll();
            return;
        }
        var failure = DownloadFailureClassifier.Classify(message, exception, state);
        job.FailureCode = failure.Code;
        job.FailureDiagnostic = failure.Diagnostic;
        job.ErrorMessage = failure.UserMessage;
        job.NotifyAll();
    }

    private sealed class DownloadEngineExecutionException(string code, string userMessage, string diagnostic)
        : Exception(userMessage)
    {
        public string Code { get; } = code;
        public string UserMessage { get; } = userMessage;
        public string Diagnostic { get; } = diagnostic;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)Math.Max(0, bytes); var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
    private static bool SamePath(string left, string right)
    {
        try { return string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
    internal static void DeleteGameFolderSafely(string installRoot, string installPath)
    {
        var root = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = root + Path.DirectorySeparatorChar;
        if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase) || !target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ruta seleccionada no está dentro de la carpeta de esta instalación.");
        for (var current = target; current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current) ?? root)
        {
            if (!Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("No se eliminará una carpeta que contiene un vínculo externo.");
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) break;
        }
        if (Directory.Exists(target))
        {
            var pending = new Stack<string>(); pending.Push(target);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("No se eliminará una instalación que contiene un vínculo externo.");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(target, recursive: true);
        }
        else if (File.Exists(target)) throw new InvalidOperationException("La ruta de instalación es un archivo, no una carpeta.");
    }

}
