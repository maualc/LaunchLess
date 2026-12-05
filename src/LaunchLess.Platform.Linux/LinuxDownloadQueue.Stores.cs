using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.SaveGames;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    private Task<string> DownloadStoreAsync(DownloadJob job, CancellationToken ct)
        => _profiles.UseAsync(StoreEngine(job.Store), job.AccountExternalId!, async directory =>
        {
            if (job.Store == "GOG")
            {
                if (!IsGogProductId(job.ExternalId)) throw new InvalidDataException("The GOG product identifier is invalid.");
                if (GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json")) != job.AccountExternalId)
                    throw AccountRequired("GOG");
                var native = job.TargetPlatform == DownloadTargetPlatform.LinuxNative;
                var content = job.Operation == "Install" ? null : FindGogContentDirectory(job.ExternalId, job.InstallPath, native);
                await RunDownloadAsync("Gogdl", DownloadContentInspector.BuildGogdlArguments(job, native, content), directory, job, ct).ConfigureAwait(false);
                var (_, executable) = FindGogLaunch(job.ExternalId, job.InstallPath, native);
                return executable;
            }

            if (!NileLibraryParser.IsValidProductId(job.ExternalId)) throw new InvalidDataException("The Amazon product identifier is invalid.");
            if (await NileLibraryVerifier.ReadAccountIdAsync(directory, ct).ConfigureAwait(false) != job.AccountExternalId)
                throw AccountRequired("Amazon");

            var command = job.Operation switch
            {
                "Install" => "install",
                "Update" => "update",
                "Repair" => "verify",
                _ => throw new InvalidDataException("The Amazon download operation is invalid.")
            };
            var errors = await RunDownloadAsync("Nile", [command, job.ExternalId, "--path", job.InstallPath], directory, job, ct).ConfigureAwait(false);
            if (errors.Split('\n').Any(line => line.TrimStart().StartsWith("ERROR [", StringComparison.Ordinal)))
                throw new EngineFailure(DownloadFailureClassifier.Classify(errors));
            return await FindAmazonExecutableAsync(directory, job.ExternalId, job.InstallPath, ct).ConfigureAwait(false);
        }, ct);

    private async Task<string> FindAmazonExecutableAsync(string directory, string id, string installPath, CancellationToken ct)
    {
        var output = new StringBuilder();
        if (await _runner.RunAsync("Nile", ["launch", id, "--json", "--no-wine"], directory, ct: ct, standardOutput: output).ConfigureAwait(false) != 0
            || output.Length == 0)
            throw new InvalidDataException("Nile did not confirm the installed game.");
        using var launch = JsonDocument.Parse(output.ToString());
        var root = launch.RootElement;
        if (ReadString(root, "game_directory") != installPath || !root.TryGetProperty("command", out var command)
            || ReadString(command, "instruction") is not { } executable)
            throw new InvalidDataException("Nile did not confirm the selected installation directory.");
        if (!Path.IsPathFullyQualified(executable)) throw new InvalidDataException("Nile did not confirm an absolute executable.");
        return SafeInstalledFile(installPath, Path.GetRelativePath(installPath, executable));
    }

    private static string FindGogContentDirectory(string id, string installPath, bool native)
    {
        SavePathSafety.EnsureNoReparsePoints(installPath);
        var marker = native ? ".gogdl-linux-manifest" : $"goggame-{id}.info";
        var direct = Path.Combine(installPath, marker);
        var matches = File.Exists(direct)
            ? [new FileInfo(direct)]
            : new DirectoryInfo(installPath).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                .Select(folder => new FileInfo(Path.Combine(folder.FullName, marker))).Where(file => file.Exists).Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Gogdl did not confirm the selected installation directory.");
        SavePathSafety.EnsureNoReparsePoints(matches[0].FullName);
        return matches[0].DirectoryName!;
    }

    private static (string Directory, string Executable) FindGogLaunch(string id, string installPath, bool native)
    {
        var directory = FindGogContentDirectory(id, installPath, native);
        if (native) return (directory, SafeInstalledFile(directory, "start.sh"));

        var manifest = new FileInfo(Path.Combine(directory, $"goggame-{id}.info"));
        if (manifest.Length > 1024 * 1024) throw new InvalidDataException("The GOG launch manifest is too large.");
        using var stream = manifest.OpenRead();
        using var json = JsonDocument.Parse(stream);
        if (!json.RootElement.TryGetProperty("playTasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The GOG launch manifest is missing play tasks.");
        foreach (var task in tasks.EnumerateArray())
        {
            if (task.TryGetProperty("isPrimary", out var primary) && primary.ValueKind == JsonValueKind.True
                && ReadString(task, "path") is { } relative)
                return (directory, SafeInstalledFile(directory, relative));
        }
        throw new InvalidDataException("The GOG launch manifest is missing its primary executable.");
    }

    private static string SafeInstalledFile(string root, string relative)
    {
        var path = SavePathSafety.GetSafeChildPath(root, relative);
        SavePathSafety.EnsureNoReparsePoints(path);
        if (!File.Exists(path)) throw new InvalidDataException("The installed game executable is missing.");
        return path;
    }

    private static DownloadJobValidationException AccountRequired(string store) =>
        new("NeedsAccount", $"Reconnect the {store} account that owns this game.");
}
