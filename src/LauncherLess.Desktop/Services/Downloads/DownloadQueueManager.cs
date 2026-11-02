using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Downloads;

public sealed class DownloadQueueManager : IAsyncDisposable
{
    private readonly LibraryStore _store;
    private readonly EpicSessionManager _epicSessions;
    private readonly DownloadEngineProfileHost _profiles;
    private readonly DownloadEngineProcessRunner _runner = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _jobsGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _stopReasons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _worker;
    private CancellationTokenSource? _activeCancellation;
    private string? _activeJobId;
    private bool _initialized;
    private bool _disposed;
    public event Action<DownloadJob>? JobChanged;

    public DownloadQueueManager(LibraryStore store, EpicSessionManager epicSessions)
    {
        _store = store;
        _epicSessions = epicSessions;
        _profiles = new DownloadEngineProfileHost(store);
    }

    public static string DefaultInstallRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "LauncherLess");
    public IReadOnlyList<DownloadJob> Jobs => _jobs.Values.OrderBy(job => job.CreatedAtUtc).ToArray();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await DownloadEngineProfileHost.ClearStaleSessionsAsync(ct);
        var jobs = await _store.GetDownloadJobsAsync(ct);
        await _jobsGate.WaitAsync(ct);
        try
        {
            foreach (var job in jobs)
            {
                if (job.State == "Downloading")
                {
                    job.State = "Paused"; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; await PersistAsync(job, ct);
                }
                _jobs[job.Id] = job;
            }
            _initialized = true;
        }
        finally { _jobsGate.Release(); }
        _worker = Task.Run(WorkerAsync);
        if (_jobs.Values.Any(job => job.State == "Queued")) SignalWorker();
        foreach (var job in Jobs) Publish(job);
    }

    public async Task ReloadPersistedJobsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_jobs.Values.Any(job => job.State is "Queued" or "Downloading"))
            throw new InvalidOperationException("Pausa las descargas antes de recargar la cola.");
        var persisted = await _store.GetDownloadJobsAsync(ct);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (_jobs.Values.Any(job => job.State is "Queued" or "Downloading"))
                throw new InvalidOperationException("La cola cambió mientras se recargaba.");
            _jobs.Clear();
            foreach (var job in persisted) _jobs[job.Id] = job;
        }
        finally { _jobsGate.Release(); }
        foreach (var job in Jobs) Publish(job);
    }

    public async Task<bool> HasGogCredentialsAsync(CancellationToken ct = default)
    {
        try { return await _profiles.HasGogCredentialsAsync(ct); }
        catch (CryptographicException)
        {
            await _store.RemoveDownloadEngineProfileAsync("Gogdl", CancellationToken.None);
            return false;
        }
    }

    public async Task<long?> EstimateDownloadSizeAsync(GameCopy copy, string language, CancellationToken ct = default)
    {
        if (copy.Store is not ("Epic" or "GOG")) return null;
        var engine = copy.Store == "Epic" ? "Legendary" : "Gogdl";
        if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct)) return null;
        return await _profiles.WithProfileAsync(engine, async directory =>
        {
            IReadOnlyList<string> arguments;
            if (engine == "Legendary")
            {
                await SeedLegendarySessionAsync(directory, ct);
                arguments = ["info", copy.ExternalId, "--json"];
            }
            else arguments = ["info", copy.ExternalId, "--platform", "windows", "--lang", language, "--skip-dlcs"];
            var output = new StringBuilder();
            try { await _runner.RunAsync(engine, arguments, directory, ct: ct, standardOutput: output); }
            finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
            return ParseEstimatedSize(output.ToString());
        }, ct);
    }

    public async Task ConnectGogAsync(string authorizationCode, CancellationToken ct = default)
    {
        _ = await HasGogCredentialsAsync(ct);
        await _profiles.WithProfileAsync("Gogdl", async directory =>
        {
            await GogAuthorization.SaveCodeAsync(authorizationCode, Path.Combine(directory, "auth.json"), ct);
            return true;
        }, ct);
    }

    public async Task<DownloadJob> EnqueueAsync(GameCopy copy, string title, string installRoot, string language,
        string operation = "Install", long? estimatedSizeBytes = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (copy.Store is not ("Epic" or "GOG")) throw new InvalidOperationException("Las descargas integradas están disponibles para Epic y GOG.");
        if (string.IsNullOrWhiteSpace(copy.ExternalId) || string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("Faltan identificadores para descargar esta copia.");
        if (copy.Store == "Epic")
        {
            if (copy.OwnershipStatus != "CurrentAccount") throw new InvalidOperationException("Conecta y sincroniza la cuenta propietaria de Epic antes de descargar.");
            if (!string.IsNullOrWhiteSpace(copy.ManagedBy)) throw new InvalidOperationException("Esta copia necesita el cliente oficial de " + copy.ManagedBy + ".");
            if (string.IsNullOrWhiteSpace(copy.ProviderNamespace) || string.IsNullOrWhiteSpace(copy.CatalogItemId))
                throw new InvalidOperationException("Epic no ha proporcionado los identificadores necesarios para instalar este juego.");
            _ = await _epicSessions.GetValidAsync(ct: ct);
        }
        else
        {
            if (copy.OwnershipStatus != "CurrentAccount") throw new InvalidOperationException("Sincroniza la biblioteca de la cuenta GOG propietaria antes de descargar.");
            if (!await HasGogCredentialsAsync(ct)) throw new InvalidOperationException("Conecta tu cuenta de GOG desde Descargas antes de instalar.");
        }

        operation = operation switch { "Update" => "Update", "Repair" => "Repair", _ => "Install" };
        if (copy.IsInstalled && copy.InstallBackend != BackendFor(copy.Store))
            throw new InvalidOperationException("Esta instalación no la gestiona LauncherLess; usa el cliente que la instaló.");
        if (!copy.IsInstalled && operation is "Update" or "Repair") throw new InvalidOperationException("Instala el juego antes de actualizarlo o repararlo.");
        if (copy.IsInstalled && operation == "Install") operation = "Update";

        string root;
        string path;
        if (copy.IsInstalled)
        {
            path = Path.GetFullPath(copy.WorkingDirectory);
            root = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("La ruta de instalación no es válida.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(installRoot)) throw new InvalidOperationException("Selecciona una carpeta de instalación.");
            root = Path.GetFullPath(installRoot.Trim());
            Directory.CreateDirectory(root);
            path = Path.GetFullPath(Path.Combine(root, SafeFolderName(title)));
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("La carpeta del juego debe estar dentro de la ubicación elegida.");
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new InvalidOperationException("La carpeta elegida ya contiene archivos. Selecciona otra ubicación o usa Reanudar para continuar la descarga existente.");
        }
        var volume = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(volume) || !DriveInfo.GetDrives().Any(drive => drive.IsReady && string.Equals(drive.RootDirectory.FullName, volume, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("No se encuentra la unidad de destino.");
        var freeSpace = new DriveInfo(volume).AvailableFreeSpace;
        if (freeSpace < 512L * 1024 * 1024) throw new InvalidOperationException("Quedan menos de 512 MB libres en la unidad de destino.");
        if (estimatedSizeBytes is > 0 && freeSpace < estimatedSizeBytes.Value)
            throw new InvalidOperationException("No hay espacio libre suficiente para el tamaño estimado de esta descarga.");

        var job = new DownloadJob(Guid.NewGuid().ToString("N"), copy.GameId, copy.Id, copy.Store, copy.ExternalId, title,
            root, path, LocalizationService.NormalizeCode(language), operation, totalBytes: estimatedSizeBytes ?? 0);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (_jobs.Values.Any(existing => SamePath(existing.InstallPath, job.InstallPath)
                && existing.State is "Queued" or "Downloading"))
                throw new InvalidOperationException("Ya hay una descarga activa en esa carpeta.");
            if (!_jobs.TryAdd(job.Id, job)) throw new InvalidOperationException("No se pudo añadir la tarea a la cola.");
            await PersistAsync(job, ct);
        }
        catch { _jobs.TryRemove(job.Id, out _); throw; }
        finally { _jobsGate.Release(); }
        Publish(job); SignalWorker(); return job;
    }

    public async Task PauseAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State != "Downloading") return;
            _stopReasons[id] = "Paused";
            if (_activeJobId == id) _activeCancellation?.Cancel();
        }
        finally { _jobsGate.Release(); }
    }

    public async Task ResumeAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Paused" or "Queued")) return;
            job.State = "Queued"; job.ErrorMessage = null; job.SpeedBytesPerSecond = 0;
            await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task CancelAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is "Completed" or "Canceled" or "Failed") return;
            if (_activeJobId == id && job.State == "Downloading")
            {
                _stopReasons[id] = "Canceled"; _activeCancellation?.Cancel(); return;
            }
            job.State = "Canceled"; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
    }

    public async Task RetryAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Failed" or "Canceled" or "SetupPending")) return;
            if (!Directory.Exists(job.InstallPath)) Directory.CreateDirectory(job.InstallPath);
            job.State = "Queued"; job.ErrorMessage = null; job.SpeedBytesPerSecond = 0; await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task RemoveFromHistoryAsync(string id, bool deleteFiles, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is "Downloading" or "Queued") throw new InvalidOperationException("Pausa o cancela la descarga antes de quitarla.");
            if (job.State == "SetupPending") throw new InvalidOperationException(LocalizationService.Translate("Reintenta la preparación o desinstala el juego antes de quitar esta tarea."));
            if (deleteFiles)
            {
                if (job.State is "Completed" or "SetupPending") throw new InvalidOperationException("Una instalación completada se debe desinstalar desde la ficha del juego.");
                if (job.Operation != "Install") throw new InvalidOperationException("Los archivos de una instalación existente no se pueden quitar como archivos parciales.");
                DeleteGameFolderSafely(job.InstallRoot, job.InstallPath);
            }
            await _store.RemoveDownloadJobAsync(id, ct);
            _jobs.TryRemove(id, out _);
        }
        finally { _jobsGate.Release(); }
        PublishRemoved(id);
    }

    public async Task UninstallAsync(GameCopy copy, CancellationToken ct = default)
    {
        if (copy.InstallBackend != BackendFor(copy.Store) || !copy.IsInstalled)
            throw new InvalidOperationException("LauncherLess no gestiona esta instalación.");
        if (_jobs.Values.Any(item => item.GameCopyId == copy.Id && item.State is "Queued" or "Downloading"))
            throw new InvalidOperationException("Espera a que termine la descarga antes de desinstalar el juego.");
        var jobs = await _store.GetDownloadJobsAsync(ct);
        var job = jobs.Where(item => item.GameCopyId == copy.Id && item.State == "Completed")
            .OrderByDescending(item => item.CreatedAtUtc).FirstOrDefault();
        var installRoot = job?.InstallRoot ?? Path.GetDirectoryName(Path.GetFullPath(copy.WorkingDirectory))
            ?? throw new InvalidOperationException("La ruta de instalación no es válida.");
        if (job is not null && !SamePath(job.InstallPath, copy.WorkingDirectory)) throw new InvalidOperationException("La ruta instalada no coincide con el registro de descarga.");
        if (copy.Store == "Epic")
        {
            await _profiles.WithProfileAsync("Legendary", async directory =>
            {
                await SeedLegendarySessionAsync(directory, ct);
                var exit = 0;
                try { exit = await _runner.RunAsync("Legendary", ["-y", "uninstall", copy.ExternalId, "--keep-files"], directory, ct: ct); }
                finally { await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                if (exit != 0) throw new InvalidOperationException("Legendary no pudo retirar la instalación de su catálogo. Los archivos se conservan.");
                return true;
            }, ct);
        }
        DeleteGameFolderSafely(installRoot, copy.WorkingDirectory);
        await _store.ClearManagedInstallationAsync(copy.Id, ct);
        foreach (var pending in _jobs.Values.Where(item => item.GameCopyId == copy.Id && item.State == "SetupPending").ToArray())
        {
            await _store.RemoveDownloadJobAsync(pending.Id, ct);
            _jobs.TryRemove(pending.Id, out _);
            PublishRemoved(pending.Id);
        }
    }

    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken ct = default)
    {
        if (copy.InstallBackend != BackendFor(copy.Store) || !copy.IsInstalled)
            throw new InvalidOperationException("LauncherLess no gestiona esta instalación.");
        var session = await _store.StartSessionAsync(game.Id, copy.Id, ct);
        var timer = Stopwatch.StartNew();
        var state = "Finished";
        try
        {
            var engine = copy.Store == "Epic" ? "Legendary" : "Gogdl";
            if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct))
                throw new InvalidOperationException("Conecta de nuevo tu cuenta GOG para iniciar el juego.");
            await _profiles.WithProfileAsync(engine, async directory =>
            {
                IReadOnlyList<string> arguments;
                if (engine == "Legendary")
                {
                    await SeedLegendarySessionAsync(directory, ct);
                    arguments = ["launch", copy.ExternalId];
                }
                else
                {
                    var pendingSetup = _jobs.Values.Where(item => item.GameCopyId == copy.Id && item.State == "SetupPending")
                        .OrderByDescending(item => item.CreatedAtUtc).FirstOrDefault();
                    if (pendingSetup is not null)
                    {
                        try
                        {
                            await CompleteGogSetupAsync(pendingSetup, directory, ct);
                            pendingSetup.State = "Completed"; pendingSetup.ErrorMessage = null; pendingSetup.ProgressPercent = 100;
                            await SaveAndPublishAsync(pendingSetup);
                        }
                        catch (GogSetupPendingException error)
                        {
                            pendingSetup.ErrorMessage = "No se pudieron instalar las dependencias de GOG. Reintenta la preparación.";
                            await SaveAndPublishAsync(pendingSetup);
                            throw new InvalidOperationException(pendingSetup.ErrorMessage, error);
                        }
                    }
                    arguments = ["launch", copy.WorkingDirectory, copy.ExternalId, "--platform", "windows"];
                }
                var exit = 0;
                try { exit = await _runner.RunAsync(engine, arguments, directory, ct: ct); }
                finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                if (exit != 0) throw new InvalidOperationException("El motor no pudo iniciar el juego.");
                return true;
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { state = "Interrupted"; throw; }
        catch { state = "Failed"; throw; }
        finally
        {
            timer.Stop();
            await _store.FinishSessionAsync(session, (long)timer.Elapsed.TotalSeconds, state, CancellationToken.None);
        }
    }

    private async Task WorkerAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                await _signal.WaitAsync(_shutdown.Token);
                while (!_shutdown.IsCancellationRequested)
                {
                    DownloadJob? job = null;
                    await _jobsGate.WaitAsync(_shutdown.Token);
                    try
                    {
                        job = _jobs.Values.Where(candidate => candidate.State == "Queued").OrderBy(candidate => candidate.CreatedAtUtc).FirstOrDefault();
                        if (job is null) break;
                        _activeJobId = job.Id; _activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                        job.State = "Downloading"; job.ErrorMessage = null; job.SpeedBytesPerSecond = 0; await PersistAsync(job, CancellationToken.None); Publish(job);
                    }
                    finally { _jobsGate.Release(); }
                    try { await ExecuteJobAsync(job!, _activeCancellation!.Token); }
                    catch (Exception error)
                    {
                        job!.State = "Failed"; job.SpeedBytesPerSecond = 0;
                        job.ErrorMessage = error.Message;
                        try { await SaveAndPublishAsync(job); } catch (Exception) { }
                    }
                    finally
                    {
                        _activeCancellation?.Dispose(); _activeCancellation = null; _activeJobId = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private async Task ExecuteJobAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            var engine = job.Store == "Epic" ? "Legendary" : "Gogdl";
            if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct))
                throw new InvalidOperationException("Conecta de nuevo tu cuenta GOG antes de descargar.");
            var lastSaved = DateTimeOffset.MinValue;
            using var progressGate = new SemaphoreSlim(1, 1);
            var exitCode = await _profiles.WithProfileAsync(engine, async directory =>
            {
                IReadOnlyList<string> arguments;
                if (engine == "Legendary")
                {
                    await SeedLegendarySessionAsync(directory, ct);
                    var command = "install";
                    arguments = ["-y", command, job.ExternalId, "--base-path", job.InstallRoot, "--game-folder", Path.GetFileName(job.InstallPath), "--platform", "Windows", "--skip-dlcs", "--skip-sdl"];
                    if (job.Operation == "Update") arguments = [.. arguments, "--update-only"];
                    if (job.Operation == "Repair") arguments = [.. arguments, "--repair"];
                }
                else
                {
                    var command = job.Operation switch
                    {
                        "Install" => "download",
                        "Update" => "update",
                        "Repair" => "repair",
                        _ => throw new InvalidOperationException("gogdl no admite esta operación de descarga.")
                    };
                    arguments = [command, job.ExternalId, "--platform", "windows", "--path", job.InstallPath,
                        "--support", Path.Combine(job.InstallPath, "__support"), "--skip-dlcs", "--lang", job.Language];
                }
                var code = 0;
                try { code = await _runner.RunAsync(engine, arguments, directory, async report =>
                {
                    await progressGate.WaitAsync(ct);
                    try
                    {
                        job.ProgressPercent = report.Percent;
                        if (report.TotalBytes > 0) job.TotalBytes = report.TotalBytes;
                        job.BytesDownloaded = job.TotalBytes > 0 ? (long)(job.TotalBytes * report.Percent / 100d) : job.BytesDownloaded;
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
                }, ct); }
                finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                return code;
            }, ct);

            if (exitCode != 0) throw new InvalidOperationException($"{(job.Store == "Epic" ? "Legendary" : "gogdl")} terminó con el código {exitCode}. Comprueba la cuenta y vuelve a intentarlo.");
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(job.InstallPath)) throw new InvalidOperationException("El motor terminó sin crear la carpeta de instalación.");
            if (job.Operation != "Repair")
                await _store.SetManagedInstallationAsync(job.GameCopyId, BackendFor(job.Store), job.InstallPath, "", CancellationToken.None);
            if (engine == "Gogdl")
                await _profiles.WithProfileAsync(engine, directory => CompleteGogSetupAsync(job, directory, ct), ct);
            ct.ThrowIfCancellationRequested();
            job.State = "Completed"; job.ProgressPercent = 100; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null;
            await SaveAndPublishAsync(job);
        }
        catch (GogSetupPendingException)
        {
            job.State = "SetupPending"; job.SpeedBytesPerSecond = 0;
            job.ErrorMessage = "No se pudieron instalar las dependencias de GOG. Reintenta la preparación.";
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (OperationCanceledException)
        {
            var reason = _stopReasons.TryRemove(job.Id, out var requested) ? requested : "Paused";
            job.State = reason; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (Exception error)
        {
            job.State = "Failed"; job.SpeedBytesPerSecond = 0;
            job.ErrorMessage = error is CryptographicException
                ? "No se puede abrir la sesión protegida del motor. Vuelve a conectar la cuenta."
                : error.Message;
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
        var code = await _runner.RunAsync("Gogdl", ["redist", "--ids", string.Join(',', dependencyIds), "--path", redistRoot], profileDirectory, ct: ct);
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

    private async Task SeedLegendarySessionAsync(string profileDirectory, CancellationToken ct)
    {
        var session = await _epicSessions.GetValidAsync(ct: ct);
        var directory = Path.Combine(profileDirectory, "legendary"); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "userdata.json");
        var hasMatchingSession = false;
        if (File.Exists(path))
        {
            try
            {
                using var current = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                hasMatchingSession = current.RootElement.TryGetProperty("account_id", out var account)
                    && string.Equals(account.GetString(), session.AccountId, StringComparison.Ordinal);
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
        var path = Path.Combine(profileDirectory, "legendary", "userdata.json");
        if (!File.Exists(path)) return;
        try
        {
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            var root = json.RootElement;
            string Read(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            var id = Read("account_id"); var access = Read("access_token"); var refresh = Read("refresh_token");
            if (id.Length == 0 || access.Length == 0 || refresh.Length == 0) return;
            if (!DateTimeOffset.TryParse(Read("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)) return;
            var current = await _epicSessions.GetValidAsync(ct: ct);
            if (current.AccountId != id) throw new CryptographicException("La sesión del motor corresponde a otra cuenta.");
            DateTimeOffset? refreshExpires = DateTimeOffset.TryParse(Read("refresh_expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var refreshExpiry) ? refreshExpiry : current.RefreshExpiresAtUtc;
            await _epicSessions.SaveAsync(new EpicSession
            {
                AccountId = id, DisplayName = string.IsNullOrWhiteSpace(Read("displayName")) ? current.DisplayName : Read("displayName"),
                AccessToken = access, RefreshToken = refresh, ExpiresAtUtc = expires, RefreshExpiresAtUtc = refreshExpires
            }, CancellationToken.None);
        }
        catch (JsonException) { }
    }

    private async Task SaveAndPublishAsync(DownloadJob job)
    {
        await _jobsGate.WaitAsync();
        try { job.UpdatedAtUtc = DateTimeOffset.UtcNow; await PersistAsync(job, CancellationToken.None); Publish(job); }
        finally { _jobsGate.Release(); }
    }
    private Task PersistAsync(DownloadJob job, CancellationToken ct) => _store.SaveDownloadJobAsync(job, ct);
    private DownloadJob RequireJob(string id) => _jobs.TryGetValue(id, out var job) ? job : throw new InvalidOperationException("No se encuentra la tarea de descarga.");
    private void Publish(DownloadJob job) => JobChanged?.Invoke(job);
    private void PublishRemoved(string id) => JobChanged?.Invoke(new DownloadJob(id, 0, 0, "", "", "", "", "", "en-US", state: "Removed"));
    private void SignalWorker() { if (!_disposed) try { _signal.Release(); } catch (SemaphoreFullException) { } }
    private static string BackendFor(string store) => store == "Epic" ? "Legendary" : "Gogdl";
    private static long? ParseEstimatedSize(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            var candidates = new[] { "download_size", "install_size", "disk_size", "size" };
            foreach (var key in candidates)
            {
                var value = FindJsonNumber(json.RootElement, key);
                if (value is > 0) return value;
            }
        }
        catch (JsonException) { }
        var match = Regex.Match(output, @"(?:download|install|disk|total)\s+(?:size|space)[^\r\n]{0,32}?([0-9]+(?:\.[0-9]+)?)\s*(B|KB|KiB|MB|MiB|GB|GiB|TB|TiB)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)) return null;
        var unit = match.Groups[2].Value.ToUpperInvariant();
        var power = unit.StartsWith('T') ? 4 : unit.StartsWith('G') ? 3 : unit.StartsWith('M') ? 2 : unit.StartsWith('K') ? 1 : 0;
        var factor = unit.Contains('I') ? 1024d : 1000d;
        return (long)(amount * Math.Pow(factor, power));
    }
    private static long? FindJsonNumber(JsonElement element, string wanted)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var value)) return value;
                if (FindJsonNumber(property.Value, wanted) is { } nested) return nested;
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) if (FindJsonNumber(item, wanted) is { } nested) return nested;
        return null;
    }
    private static string SafeFolderName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(title.Trim().Select(character => invalid.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray()).Trim().TrimEnd('.');
        if (name.Length > 72) name = name[..72].TrimEnd();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new InvalidOperationException("El nombre del juego no produce una carpeta de instalación válida.");
        return name;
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
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true; _shutdown.Cancel(); _activeCancellation?.Cancel();
        try { if (_worker is not null) await _worker; } catch (OperationCanceledException) { }
        _activeCancellation?.Dispose(); _shutdown.Dispose(); _signal.Dispose(); _jobsGate.Dispose();
    }
}
