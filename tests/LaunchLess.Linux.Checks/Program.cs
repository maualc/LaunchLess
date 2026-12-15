using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Platform.Linux;
using Microsoft.Data.Sqlite;

if (args is ["--portable"])
{
    await RunPortableChecksAsync();
    return 0;
}

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("Full Linux checks require Linux (pass --portable to run cross-platform CEF & Phase 0 checks on this OS).");
    return 2;
}

if (args is ["--activation-child", var testHome, var testPackage, var testRuntime, var requestedGame])
    return await RunActivationChildAsync(testHome, testPackage, testRuntime, requestedGame);

if (args is [LinuxSuspensionGuard.Command])
    return LinuxSuspensionGuard.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());

if (args is ["--secret-service"])
{
    await CheckDesktopKeyringAsync();
    return 0;
}

if (args is ["--ludusavi", var ludusaviArchive])
{
    await CheckLudusaviAsync(ludusaviArchive);
    return 0;
}

await RunAsync();
return 0;

[SupportedOSPlatform("linux")]
static async Task RunAsync()
{
    var root = Directory.CreateTempSubdirectory("launchless-linux-checks-");
    try
    {
        var home = Directory.CreateDirectory(Path.Combine(root.FullName, "home")).FullName;
        var package = Directory.CreateDirectory(Path.Combine(root.FullName, "app")).FullName;
        var mount = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
        var paths = XdgPlatformPaths.Resolve(home, package, name => name switch
        {
            "XDG_DATA_HOME" => Path.Combine(mount, "data"),
            "XDG_CONFIG_HOME" => "invalid-relative-path",
            _ => null
        });
        Check(paths.ConfigDirectory == Path.Combine(home, ".config", "launchless"), "Relative XDG overrides are ignored.");
        Check(paths.DataDirectory == Path.Combine(mount, "data", "launchless"), "XDG data override is used.");
        Check(paths.RuntimeDirectory == Path.Combine(paths.StateDirectory, "runtime"), "Runtime has a private state fallback.");

        await CheckSteamAsync(home, mount, paths);
        await CheckLaunchAndLibraryAsync(root.FullName, paths);
        await CheckEmulationAsync(root.FullName, paths);
        await CheckQuickControlsAsync(root.FullName);
        await CheckPersonalCapturesAsync(root.FullName, paths);
        await CheckLocalSecretsAsync(root.FullName, paths);
        await CheckStoreDownloadsAsync(root.FullName, paths);
        await CheckGogAndAmazonDownloadsAsync(root.FullName, paths);
        await CheckProtonInstallAsync(root.FullName);
        await CheckAppImageUpdateAsync(root.FullName);
        await CheckProfileSwitchAsync(paths);
        await CheckPortableAsync(root.FullName, paths);
        await CheckActivationAsync(root.FullName, package);
        await CheckDiscordPresenceAsync(root.FullName);
        await CheckExternalImportAndDiagnosticsAsync(root.FullName, paths);
        await CheckShellIntegrationAsync(root.FullName, paths);
        LaunchLess.Linux.Checks.ExtendedPlatformChecks.Run(root.FullName, paths, Check);
        LaunchLess.Linux.Checks.GamingCompatibilityChecks.Run(root.FullName, paths, Check);
        await LaunchLess.Linux.Checks.StressAndPortabilityChecks.RunAsync(root.FullName, Check);
        await LaunchLess.Linux.Checks.CefAndStorefrontChecks.RunAsync(root.FullName, Check);
        await LaunchLess.Linux.Checks.Phase0ParityChecks.RunPortableAsync(root.FullName, Check);
        await LaunchLess.Linux.Checks.Phase0ParityChecks.RunLinuxAsync(root.FullName, paths, Check);
        LaunchLess.Linux.Checks.Block4PlatformChecks.RunPortable(root.FullName, Check);
        LaunchLess.Linux.Checks.Block4PlatformChecks.RunLinux(root.FullName, Check);
        Console.WriteLine("PASS: XDG, SQLite, Steam discovery, native launch, umu, emulation, Quick Menu, captures, secrets, store downloads, Proton install, AppImage updates, profiles, game sessions, Quick Resume, Discord IPC, Heroic/Lutris import, diagnostics, shell integration, CEF OSR, storefront capture, Phase 0, and Block 4 checks.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        root.Delete(recursive: true);
    }
}

static async Task RunPortableChecksAsync()
{
    var root = Directory.CreateTempSubdirectory("launchless-linux-portable-checks-");
    try
    {
        await LaunchLess.Linux.Checks.CefAndStorefrontChecks.RunAsync(root.FullName, Check);
        await LaunchLess.Linux.Checks.Phase0ParityChecks.RunPortableAsync(root.FullName, Check);
        LaunchLess.Linux.Checks.Block4PlatformChecks.RunPortable(root.FullName, Check);
        Console.WriteLine("PASS: All portable Linux checks passed.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        root.Delete(recursive: true);
    }
}

[SupportedOSPlatform("linux")]
static async Task CheckGogAndAmazonDownloadsAsync(string root, XdgPlatformPaths paths)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var ct = timeout.Token;
    using var library = await LinuxLibrarySession.OpenAsync(paths, ct);
    var tools = Directory.CreateDirectory(Path.Combine(root, "store-download-tools")).FullName;
    await WriteExecutableAsync(Path.Combine(tools, "gogdl"), """
        #!/bin/sh
        set -eu
        test "$1" = --auth-config-path
        test "$(stat -c '%a' "$2")" = 600
        shift 2
        test "$2" = 54321
        test "$4" = linux
        test "$5" = --path
        case "$1" in
          download) destination="$6/GOG Installer Name" ;;
          repair) destination="$6"; test -f "$destination/.gogdl-linux-manifest" ;;
          *) exit 2 ;;
        esac
        mkdir -p "$destination"
        printf '{}' > "$destination/.gogdl-linux-manifest"
        printf '#!/bin/sh\nsleep 1\n' > "$destination/start.sh"
        chmod +x "$destination/start.sh"
        """);
    await WriteExecutableAsync(Path.Combine(tools, "nile"), """
        #!/bin/sh
        set -eu
        profile="$NILE_CONFIG_PATH/nile"
        case "$1 $2" in
          'library sync')
            echo fresh > "$profile/syncpoint.raw" ;;
          'library list')
            printf '[{"product":{"id":"fixture-nile-game","title":"Amazon fixture"}}]' ;;
          'install fixture-nile-game')
            test "$3" = --path
            mkdir -p "$4"
            printf 'fixture' > "$4/fixture.exe"
            printf '%s' "$4" > "$profile/install-path" ;;
          'launch fixture-nile-game')
            destination=$(cat "$profile/install-path")
            if [ "$3" = --json ]; then
              printf '{"game_directory":"%s","command":{"instruction":"%s/fixture.exe"}}' "$destination" "$destination"
            else
              test "$3" = --no-wine
              test "$4" = --wrapper
              test "$WINEPREFIX" != ''
              sleep 1
            fi ;;
          *) exit 2 ;;
        esac
        """);
    await WriteExecutableAsync(Path.Combine(tools, "umu-run"), "#!/bin/sh\nexit 0\n");
    var protector = new LinuxSecretProtector(Path.Combine(root, "store-download-key"), keyring: null);
    var runner = new DownloadEngineProcessRunner(tools);
    var profiles = new LinuxEngineProfiles(library.Store, protector, paths.RuntimeDirectory);
    await profiles.SyncAsync("Gogdl", null, async directory =>
    {
        await File.WriteAllBytesAsync(Path.Combine(directory, "auth.json"),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                { [GogAuthorization.ClientId] = new { user_id = "12345", access_token = "fixture" } }), ct);
        return new("GOG", "12345", "GOG fixture", [new("54321", "GOG fixture", "goggalaxy://openGameView/54321")]);
    }, ct);
    await profiles.SyncAsync("Nile", null, async directory =>
    {
        Directory.CreateDirectory(Path.Combine(directory, "nile"));
        await File.WriteAllBytesAsync(Path.Combine(directory, "nile", "current_user.json"),
            "{\"user_id\":\"amazon-fixture\"}"u8.ToArray(), ct);
        return await NileLibraryVerifier.ReadAsync(runner, directory, "amazon-fixture", "Amazon fixture", ct);
    }, ct);
    var before = await library.Store.GetDownloadEngineProfileAsync("Nile", ct);
    try
    {
        await profiles.SyncAsync("Nile", "amazon-fixture",
            directory => NileLibraryVerifier.ReadAsync(runner, directory, "amazon-fixture", "Amazon fixture", ct), ct);
        throw new Exception("Nile sync reused an old marker.");
    }
    catch (InvalidOperationException) { }
    var after = await library.Store.GetDownloadEngineProfileAsync("Nile", ct);
    Check(before!.AsSpan().SequenceEqual(after),
        "A stale Nile synchronization leaves the verified profile in place.");

    await using var queue = new LinuxDownloadQueue(library.Store, new ProtectedEpicSessionStore(library.Store, protector), protector,
        paths.RuntimeDirectory, runner);
    await queue.InitializeAsync(ct);
    var launcher = new LinuxGameLauncher(tools);
    foreach (var (provider, title, target) in new[]
             {
                 ("GOG", "GOG fixture", DownloadTargetPlatform.LinuxNative),
                 ("Amazon", "Amazon fixture", DownloadTargetPlatform.LinuxProton)
             })
    {
        var game = (await library.Store.GetGamesAsync(title, "all", LibraryStore.AllCollectionsId, ct)).Single();
        var copy = game.SourceCopies.Single(item => item.Store == provider);
        var installRoot = Path.Combine(root, "GOG and Amazon installs");
        await queue.EnqueueAsync(copy, title, installRoot, target, ct: ct);
        DownloadJob job;
        do
        {
            await Task.Delay(30, ct);
            job = (await queue.GetJobsAsync(ct)).Single(item => item.GameCopyId == copy.Id);
        } while (job.State is "Queued" or "Downloading");
        Check(job.State == "Completed", $"{provider} install reached {job.State} ({job.FailureCode}).");
        var receipt = (await library.Store.GetLinuxInstallationsAsync(ct))[copy.Id];
        var command = target == DownloadTargetPlatform.LinuxNative
            ? launcher.PrepareNativeLaunch(receipt.Executable, [])
            : launcher.PrepareProtonLaunch(receipt.Executable, [], new UmuRuntime(Path.Combine(root, "amazon-wine")));
        await using var session = await queue.LaunchManagedAsync(copy with { LaunchTarget = receipt.Executable, WorkingDirectory = receipt.InstallPath }, command, ct);
        Check((await session.Completion.WaitAsync(ct)).State == "Finished", $"{provider} launches from its Linux receipt.");
        if (provider == "GOG")
        {
            File.Delete(receipt.Executable);
            await queue.EnqueueAsync(copy, title, installRoot, target, ct: ct, operation: "Repair");
            do
            {
                await Task.Delay(30, ct);
                job = (await queue.GetJobsAsync(ct)).Single(item => item.GameCopyId == copy.Id && item.Operation == "Repair");
            } while (job.State is "Queued" or "Downloading");
            Check(job.State == "Completed" && File.Exists(receipt.Executable), "GOG repair uses the existing content directory.");
        }
    }
}

[SupportedOSPlatform("linux")]
static async Task CheckStoreDownloadsAsync(string root, XdgPlatformPaths paths)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var ct = timeout.Token;
    using var library = await LinuxLibrarySession.OpenAsync(paths, ct);
    var protector = new LinuxSecretProtector(Path.Combine(root, "download-key"), keyring: null);
    var auth = new EpicSession { AccountId = "download-fixture", DisplayName = "Fixture", AccessToken = "fake-epic-access",
        RefreshToken = "fake-epic-refresh", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) };
    await new ProtectedEpicSessionStore(library.Store, protector).SaveAsync(auth, ct);
    var item = new EpicLibraryItem("fixture-namespace", "fixture-catalog", "FixtureApp", "PUBLIC", "Fixture download");
    await library.Store.ApplyEpicSnapshotAsync(new(auth.AccountId, [item], [new(item, "Fixture download", null)], new([], false), 0, 0), ct);
    var game = (await library.Store.GetGamesAsync("Fixture download", "all", LibraryStore.AllCollectionsId, ct)).Single();
    var copy = game.SourceCopies.Single(copy => copy.Store == "Epic");

    var tools = Directory.CreateDirectory(Path.Combine(root, "download-tools")).FullName;
    await WriteExecutableAsync(Path.Combine(tools, "legendary"), """
        #!/bin/sh
        set -eu
        test $(stat -c '%a' "$LEGENDARY_CONFIG_PATH/user.json") = 600
        case "$1" in
          list-saves)
            printf '[{"app_name":"FixtureApp","timestamp":1760000000}]'
            exit 0 ;;
          -y)
            if [ "$2" = sync-saves ]; then
              test "$3" = FixtureApp
              test "$4" = --save-path
              test "$6" = --skip-upload
              printf 'cloud fixture' > "$5/save.dat"
              exit 0
            fi
            shift ;;
          launch)
            test "$2" = FixtureApp
            test "$3" = --no-wine
            test "$4" = --wrapper
            test "$WINEPREFIX" != ''
            sleep 2 &
            exit 0
            ;;
          *) exit 2 ;;
        esac
        test "$1" = install
        test "$2" = FixtureApp
        shift 2
        while [ "$#" -gt 0 ]; do
          case "$1" in
            --base-path) base=$2; shift ;;
            --game-folder) folder=$2; shift ;;
            --platform) test "$2" = Windows; shift ;;
          esac
          shift
        done
        destination="$base/$folder"
        mkdir -p "$destination"
        printf 'fixture' > "$destination/fixture.exe"
        printf '{"FixtureApp":{"install_path":"%s","executable":"fixture.exe"}}' "$destination" > "$LEGENDARY_CONFIG_PATH/installed.json"
        """);
    await using var queue = new LinuxDownloadQueue(library.Store, new FixtureEpicSessionStore(auth), protector,
        paths.RuntimeDirectory, new DownloadEngineProcessRunner(tools));
    await queue.InitializeAsync(ct);
    await queue.EnqueueAsync(copy, game.Title, Path.Combine(root, "installed fixtures"), DownloadTargetPlatform.LinuxProton,
        DateTimeOffset.UtcNow.AddHours(1), ct);
    var job = (await queue.GetJobsAsync(ct)).Single();
    Check(job.TargetPlatform == DownloadTargetPlatform.LinuxProton && job.IsScheduled && job.State == "Queued"
        && (await library.Store.GetDownloadJobsAsync(ct)).Count == 0, "Scheduled Linux downloads stay outside the Windows queue.");
    await queue.ScheduleAsync(job.Id, null, ct);
    do
    {
        await Task.Delay(30, ct);
        job = (await queue.GetJobsAsync(ct)).Single();
    } while (job.State is "Queued" or "Downloading");
    Check(job.State == "Completed", $"The Legendary fixture completes a download. State {job.State}, code {job.FailureCode}.");
    var installation = (await library.Store.GetLinuxInstallationsAsync(ct))[copy.Id];
    Check(File.Exists(installation.Executable)
        && (await library.Store.GetManagedInstallReceiptAsync(copy.Id, ct)) is null,
        "Linux installs create an independent, account-bound receipt.");
    Check(await library.Store.GetDownloadEngineProfileAsync("Legendary", ct) is { Length: > 32 } profile
        && profile.AsSpan().IndexOf("fake-epic-refresh"u8) < 0 && !Directory.EnumerateDirectories(paths.RuntimeDirectory, "engine-*").Any(),
        "The download profile is encrypted and its private workspace is removed.");

    var installedCopy = copy with { LaunchTarget = installation.Executable, WorkingDirectory = installation.InstallPath };
    await WriteExecutableAsync(Path.Combine(tools, "umu-run"), "#!/bin/sh\nexit 0\n");
    var launcher = new LinuxGameLauncher(tools);
    var prefix = Path.Combine(root, "fixture prefix");
    var runtime = launcher.PrepareProtonLaunch(installation.Executable, [], new UmuRuntime(prefix));
    await using var play = await queue.LaunchManagedAsync(installedCopy, runtime, ct);
    var result = await play.Completion.WaitAsync(ct);
    Check(result is { State: "Finished", DurationSeconds: >= 1 }, "Legendary launches a Proton command and tracks the detached game process.");

    var saveFolder = Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "users", "steamuser", "Saved Games", "Fixture")).FullName;
    var saveFile = Path.Combine(saveFolder, "save.dat");
    await File.WriteAllTextAsync(saveFile, "local fixture", ct);
    await library.Store.SaveGameCloudSaveConfigAsync(new(game.Id, LocalPathOverride: @"C:\Games\Fixture\Saves"), ct);
    var snapshots = new GameSaveSnapshotService(library.Store, _ => false);
    var cloud = queue.CreateCloudSaveSync(snapshots, _ => false);
    await cloud.SaveConfigAsync(new(game.Id, CloudSaveProviderKind.EpicLegendary, LocalPathOverride: saveFolder), ct);
    var transfer = await cloud.SyncWithResolutionAsync(game, CloudSaveResolution.UseRemoteDownload, installedCopy, ct: ct);
    Check(transfer.Succeeded && transfer.PreSyncSnapshotId is not null && await File.ReadAllTextAsync(saveFile, ct) == "cloud fixture",
        "Linux cloud downloads snapshot the Proton saves before replacing them.");
    var review = await snapshots.PreviewRestoreAsync(game.Id, transfer.PreSyncSnapshotId!, ct);
    await snapshots.RestoreAsync(review, ct);
    Check(await File.ReadAllTextAsync(saveFile, ct) == "local fixture"
        && (await library.Store.GetGameCloudSaveConfigAsync(game.Id, ct)).LocalPathOverride == @"C:\Games\Fixture\Saves",
        "Cloud backup recovery restores the original Linux save and keeps the Windows cloud path.");
}

[SupportedOSPlatform("linux")]
static async Task CheckAppImageUpdateAsync(string root)
{
    var file = Path.Combine(root, "LaunchLess.AppImage");
    var original = new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, (byte)'A', (byte)'I', 2, 0, 0, 0, 0, 0, 2, 0, 62, 0, 1 };
    var updated = original.ToArray();
    updated[^1] = 2;
    await File.WriteAllBytesAsync(file, original);
    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    using var http = new HttpClient(new AppImageFixtureHttpHandler(updated));
    using var releaseService = new AppUpdateService(root, http, channel: AppUpdateChannel.AppImage);
    var result = await releaseService.CheckForUpdatesAsync();
    Check(result.UpdateAvailable && result.LatestRelease?.InstallerFileName == AppImageFixtureHttpHandler.FileName,
        "AppImage checks skip releases that only have a Windows installer.");
    var release = result.LatestRelease!;
    using var updater = new LinuxAppImageUpdater(http);
    try
    {
        await updater.ApplyAsync(file, release with { ExpectedSha256 = new string('0', 64) });
        throw new InvalidOperationException("The AppImage update accepted a bad checksum.");
    }
    catch (InvalidDataException) { }
    Check((await File.ReadAllBytesAsync(file)).SequenceEqual(original)
        && !Directory.EnumerateFiles(root, ".launchless-update-*.part").Any(), "A failed update preserves the current AppImage and cleans up the staged file.");

    using var previous = File.OpenRead(file);
    await updater.ApplyAsync(file, release);
    var stillOpen = new byte[original.Length];
    await previous.ReadExactlyAsync(stillOpen);
    Check(stillOpen.SequenceEqual(original) && (await File.ReadAllBytesAsync(file)).SequenceEqual(updated)
        && File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute), "The verified AppImage atomically replaces the executable for future launches.");
}

[SupportedOSPlatform("linux")]
static async Task CheckLudusaviAsync(string archive)
{
    var root = Directory.CreateTempSubdirectory("launchless-ludusavi-checks-");
    try
    {
        const string title = "LaunchLess save fixture";
        const string payload = "Fixture save contents";
        var prefix = Path.Combine(root.FullName, "wine prefix");
        var saves = Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "users", "fixture", "AppData", "Roaming", "LaunchLessFixture"));
        await File.WriteAllTextAsync(Path.Combine(saves.FullName, "fixture.sav"), payload);

        using var http = new HttpClient(new LudusaviFixtureHttpHandler(await File.ReadAllBytesAsync(archive)));
        using var tool = new LudusaviToolService(root.FullName, httpClient: http, winePrefix: prefix);
        var executable = await tool.InstallPinnedVersionAsync();
        Check(File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute), "The verified Linux binary is executable.");
        var configuration = Directory.CreateDirectory(Path.Combine(root.FullName, "Tools", "Ludusavi", "Config"));
        await File.WriteAllTextAsync(Path.Combine(configuration.FullName, "manifest.yaml"), """
            LaunchLess save fixture:
              files:
                <winAppData>/LaunchLessFixture/fixture.sav:
                  when:
                    - os: windows
            """);
        var preview = await tool.PreviewBackupAsync(1, title);
        Check(preview.PreviewExitCode == 0 && preview.StandardOutput.Contains("fixture.sav", StringComparison.Ordinal),
            "The preview finds the selected Proton prefix's save file.");
        await tool.BackupReviewedAsync(preview);
        var backup = Directory.EnumerateFiles(tool.BackupPath, "fixture.sav", SearchOption.AllDirectories).Single();
        Check(await File.ReadAllTextAsync(backup) == payload, "The reviewed save is copied into the profile's backup folder.");
        Console.WriteLine("PASS: Ludusavi Linux installation, Wine-prefix preview and reviewed backup.");
    }
    finally { root.Delete(recursive: true); }
}

[SupportedOSPlatform("linux")]
static async Task CheckProfileSwitchAsync(XdgPlatformPaths paths)
{
    string original;
    using (var library = await LinuxLibrarySession.OpenAsync(paths))
    {
        original = await library.Store.GetActiveLocalProfileIdAsync();
        var originalGames = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var second = await library.Store.CreateLocalProfileAsync("Linux fixture profile");
        await library.SwitchProfileAsync(second.Id);
        Check(await library.Store.GetActiveLocalProfileIdAsync() == second.Id
            && (await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 0,
            "Switching profiles opens an isolated library without reopening the app.");

        await library.SwitchProfileAsync(original);
        var restored = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        Check(restored.Select(game => game.Title).SequenceEqual(originalGames.Select(game => game.Title)),
            "Switching back restores the original profile library.");
    }
    using var reopened = await LinuxLibrarySession.OpenAsync(paths);
    Check(await reopened.Store.GetActiveLocalProfileIdAsync() == original, "The active Linux profile is persisted across restarts.");
}

[SupportedOSPlatform("linux")]
static async Task CheckProtonInstallAsync(string root)
{
    var fixtureRoot = Path.Combine(root, "managed-runtimes");
    using var archive = new MemoryStream();
    using (var gzip = new GZipStream(archive, CompressionLevel.Fastest, leaveOpen: true))
    using (var tar = new TarWriter(gzip))
    using (var executable = new MemoryStream("#!/bin/sh\nexit 0\n"u8.ToArray()))
    {
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "GE-Proton-Fixture/proton")
        {
            DataStream = executable, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        });
    }
    var bytes = archive.ToArray();
    using var valid = new HttpClient(new ProtonFixtureHttpHandler(bytes, Convert.ToHexString(SHA512.HashData(bytes))));
    var success = await new ProtonReleaseInstaller(fixtureRoot, valid).InstallLatestAsync(null, CancellationToken.None);
    Check(File.Exists(Path.Combine(success.Directory, "proton")) && success.Id.StartsWith("GE-Proton-Fixture", StringComparison.Ordinal),
        "A verified GE-Proton archive installs to the managed runtime directory.");

    var rejectedRoot = Path.Combine(root, "rejected-runtimes");
    using var invalid = new HttpClient(new ProtonFixtureHttpHandler(bytes, new string('0', 128)));
    try
    {
        await new ProtonReleaseInstaller(rejectedRoot, invalid).InstallLatestAsync(null, CancellationToken.None);
        throw new InvalidOperationException("A GE-Proton download with a bad checksum was installed.");
    }
    catch (InvalidDataException)
    {
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(rejectedRoot, "Runtimes", "Proton")).Any(),
            "Checksum failure leaves the managed Proton catalog empty.");
    }
}

[SupportedOSPlatform("linux")]
static async Task CheckLocalSecretsAsync(string root, XdgPlatformPaths paths)
{
    var secretDirectory = Path.Combine(root, "secret-fixture");
    var protector = new LinuxSecretProtector(secretDirectory, keyring: null);
    var plaintext = "synthetic credential"u8.ToArray();
    var encrypted = await protector.ProtectAsync(plaintext, "first-scope");
    var another = new LinuxSecretProtector(secretDirectory, keyring: null);
    Check(encrypted[4] == 2 && encrypted.AsSpan().IndexOf(plaintext) < 0,
        "The fallback produces an authenticated envelope.");
    Check((await another.UnprotectAsync(encrypted, "first-scope")).SequenceEqual(plaintext)
        && File.GetUnixFileMode(Path.Combine(secretDirectory, "master-key")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
        "The fallback key survives restarts with permissions 0600.");
    try
    {
        await another.UnprotectAsync(encrypted, "different-scope");
        throw new InvalidOperationException("A credential was accepted in the wrong scope.");
    }
    catch (CryptographicException) { }

    using var library = await LinuxLibrarySession.OpenAsync(paths);
    var session = new EpicSession { AccountId = "fixture-account", DisplayName = "Fixture", AccessToken = "fixture-access",
        RefreshToken = "fixture-refresh", ExpiresAtUtc = DateTimeOffset.UtcNow, RefreshExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) };
    var sessions = new ProtectedEpicSessionStore(library.Store, another);
    await sessions.SaveAsync(session);
    var restored = await sessions.LoadAsync();
    Check(restored is { AccessToken.Length: 0 } && restored.RefreshToken == session.RefreshToken,
        "Linux restores only the encrypted refresh credential from its Epic session.");
    await sessions.DisconnectAsync();
    Check(await sessions.LoadAsync() is null, "Disconnecting removes the protected Epic session.");

    const string fixtureKey = "fixture-itad-key";
    var offerKey = new ProtectedOfferApiKey(library.Store, another);
    await offerKey.SaveAsync(fixtureKey);
    var stored = await library.Store.GetPreferenceAsync("offers.isThereAnyDeal.protected");
    Check(stored is not null && Convert.FromBase64String(stored).AsSpan().IndexOf("fixture-itad-key"u8) < 0
        && await new ProtectedOfferApiKey(library.Store, protector).GetApiKeyAsync() == fixtureKey,
        "Linux stores the IsThereAnyDeal key encrypted and reloads it on demand.");
    await offerKey.RemoveAsync();
    Check(await offerKey.GetApiKeyAsync() is null, "Removing the key clears the encrypted offers credential.");
}

[SupportedOSPlatform("linux")]
static async Task CheckDesktopKeyringAsync()
{
    var root = Directory.CreateTempSubdirectory("launchless-keyring-checks-");
    try
    {
        var protector = new LinuxSecretProtector(root.FullName, new LinuxSecretService());
        var plaintext = "keyring fixture"u8.ToArray();
        var encrypted = await protector.ProtectAsync(plaintext, "test");
        Check(encrypted[4] == 1 && (await protector.UnprotectAsync(encrypted, "test")).SequenceEqual(plaintext),
            "Secret Service stores and retrieves the Linux master key.");
        Console.WriteLine("PASS: Linux Secret Service keyring checks.");
    }
    finally { root.Delete(recursive: true); }
}

[SupportedOSPlatform("linux")]
static async Task CheckQuickControlsAsync(string root)
{
    var tools = Directory.CreateDirectory(Path.Combine(root, "audio-tools")).FullName;
    await WriteExecutableAsync(Path.Combine(tools, "wpctl"), """
        #!/bin/sh
        [ "$2" = '@DEFAULT_AUDIO_SINK@' ] || exit 1
        case "$1" in
            get-volume) printf 'Volume: 0.63 [MUTED]\n' ;;
            set-volume) [ "$3" = '0.50' ] ;;
            set-mute) [ "$3" = '0' ] ;;
            *) exit 1 ;;
        esac
        """);
    var controls = new LinuxQuickControls(new LinuxGameLauncher(tools));
    var snapshot = await controls.ReadStateAsync(CancellationToken.None);
    Check(snapshot.Audio is { Volume: 0.63, IsMuted: true }
        && await controls.SetVolumeAsync(0.5, CancellationToken.None)
        && await controls.SetMuteAsync(false, CancellationToken.None), "PipeWire controls preserve mute state and use invariant volume values.");

    await WriteExecutableAsync(Path.Combine(tools, "pactl"), """
        #!/bin/sh
        case "$1" in
            -f) printf '%s\n' '[{"name":"speakers","description":"Speakers","mute":false,"volume":{"front-left":{"value":32768}}},{"name":"headphones","description":"Headphones","mute":true}]' ;;
            get-default-sink) printf 'speakers\n' ;;
            set-default-sink) [ "$2" = headphones ] ;;
            *) exit 1 ;;
        esac
        """);
    snapshot = await controls.ReadStateAsync(CancellationToken.None);
    Check(snapshot.AudioOutputs.Count == 2 && snapshot.AudioOutputs[0] is { IsDefault: true, State.Volume: 0.5 },
        "Quick controls expose PulseAudio-compatible output names, default output and volume.");
    await controls.SetDefaultAudioOutputAsync(snapshot.AudioOutputs[1], CancellationToken.None);

    var backlight = Directory.CreateDirectory(Path.Combine(root, "backlight")).FullName;
    Directory.CreateDirectory(Path.Combine(backlight, "disabled"));
    var panel = Directory.CreateDirectory(Path.Combine(backlight, "panel")).FullName;
    await File.WriteAllTextAsync(Path.Combine(panel, "brightness"), "24\n");
    await File.WriteAllTextAsync(Path.Combine(panel, "max_brightness"), "120\n");
    Check(LinuxQuickControls.ReadBrightness(backlight) is { Device: "panel", Fraction: 0.2 },
        "Brightness detection skips unavailable backlights and reports a normalized level.");
}

[SupportedOSPlatform("linux")]
static async Task CheckPersonalCapturesAsync(string root, XdgPlatformPaths paths)
{
    using var library = await LinuxLibrarySession.OpenAsync(paths);
    var upper = Directory.CreateDirectory(Path.Combine(root, "Captures")).FullName;
    var lower = Directory.CreateDirectory(Path.Combine(root, "captures")).FullName;
    var alias = Path.Combine(root, "capture-alias");
    Directory.CreateSymbolicLink(alias, lower);
    var upperClip = Path.Combine(upper, "Test.mp4");
    var lowerClip = Path.Combine(lower, "Test.mp4");
    foreach (var clip in new[] { upperClip, lowerClip })
    {
        await File.WriteAllTextAsync(clip, "clip fixture");
        File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddMinutes(-1));
    }

    await using var catalog = new PersonalMediaCatalogService(library.Store, () => [], _ => null);
    await catalog.AddFolderAsync(upper);
    await catalog.AddFolderAsync(alias);
    var page = await catalog.GetPageAsync(new("videos"), 0, 100);
    Check(page.Items.Select(item => item.Asset.LocalPath).ToHashSet().SetEquals([upperClip, lowerClip]),
        "Linux captures preserve case-distinct folders and resolve explicitly selected folder aliases.");
    await catalog.SetExclusionAsync(upperClip, directory: false, excluded: true);
    page = await catalog.GetPageAsync(new("videos"), 0, 100);
    Check(page.Items.Single().Asset.LocalPath == lowerClip && File.Exists(upperClip),
        "Hiding a capture keeps its file and does not affect a capture in a case-distinct folder.");
}

[SupportedOSPlatform("linux")]
static async Task CheckEmulationAsync(string root, XdgPlatformPaths paths)
{
    var linuxCompliance = EmulationCompliancePolicy.AuditExternalPresets(LinuxEmulatorDiscovery.BuiltInPresetsForAudit);
    Check(linuxCompliance.Count == 0, "Linux built-in emulator presets pass anti-takedown compliance: " + string.Join("; ", linuxCompliance));

    var emulatorTools = Directory.CreateDirectory(Path.Combine(root, "emulators")).FullName;
    var dolphin = Path.Combine(emulatorTools, "dolphin-emu");
    await WriteExecutableAsync(dolphin, "#!/bin/sh\nexit 0\n");
    await WriteExecutableAsync(Path.Combine(emulatorTools, "flatpak"), "#!/bin/sh\nprintf '%s\\n' org.DolphinEmu.dolphin-emu\n");
    var images = Directory.CreateDirectory(Path.Combine(paths.HomeDirectory, "Applications")).FullName;
    await WriteExecutableAsync(Path.Combine(images, "Dolphin-Test.AppImage"), "#!/bin/sh\nexit 0\n");
    var launcher = new LinuxGameLauncher(emulatorTools);
    var options = await new LinuxEmulatorDiscovery(paths, launcher).FindAsync();
    Check(options.Count == 3 && options.Any(option => option.Profile.ExecutablePath == dolphin)
        && options.Any(option => option.Profile.ArgumentsTemplate.Contains("--file-forwarding", StringComparison.Ordinal)),
        "Native, AppImage and Flatpak emulators are discovered.");

    using var library = await LinuxLibrarySession.OpenAsync(paths);
    var profile = await library.Store.SaveEmulatorProfileAsync(options.Single(option => option.Profile.ExecutablePath == dolphin).Profile);
    var roms = Directory.CreateDirectory(Path.Combine(root, "ROM fixtures")).FullName;
    var rom = Path.Combine(roms, "Test Game.iso");
    await File.WriteAllTextAsync(rom, "Synthetic test disc");
    var folder = await library.Store.SaveRomScanFolderAsync(new RomScanFolder(0, roms, "gamecube", 16, profile.Id, false, "", true, null));
    var scanner = new RomScannerService(library.Store, new RomHashCalculator());
    var preview = await scanner.ScanFolderAsync(folder, profile);
    var report = await library.Store.ImportScannedRomsAsync(folder, profile, preview.Candidates);
    var games = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
    var copy = games.SelectMany(game => game.SourceCopies).Single(gameCopy => gameCopy.Store == "Emulador");
    var compatibility = new LinuxGameCompatibility(library.DataRoot, library.Steam, launcher);
    var command = compatibility.PrepareLaunch(copy, new());
    Check(report.Added == 1 && command.FileName == dolphin && command.ArgumentList.SequenceEqual(["-b", "-e", rom]),
        "An imported ROM is launched with a single literal path argument, including spaces.");
}

[SupportedOSPlatform("linux")]
static async Task CheckActivationAsync(string root, string package)
{
    var home = Directory.CreateDirectory(Path.Combine(root, "activation-home")).FullName;
    var runtime = Directory.CreateDirectory(Path.Combine(root, "runtime")).FullName;
    var paths = ActivationPaths(home, package, runtime);
    var received = new TaskCompletionSource<LinuxActivationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var owner = await LinuxLibrarySession.OpenOrActivateAsync(paths, new(), request => received.TrySetResult(request), timeout.Token)
        ?? throw new InvalidOperationException("The instance activation test could not open the primary instance.");

    const string title = "Game with spaces and \"quotes\"";
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test process path is unavailable.");
    var childCommand = new ProcessStartInfo(executable) { UseShellExecute = false };
    if (Path.GetFileName(executable) == "dotnet") childCommand.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (var argument in new[] { "--activation-child", home, package, runtime, title }) childCommand.ArgumentList.Add(argument);
    using var child = Process.Start(childCommand) ?? throw new InvalidOperationException("The secondary instance did not start.");
    try { await child.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) when (!child.HasExited) { child.Kill(); throw; }
    Check(child.ExitCode == 0 && await received.Task.WaitAsync(timeout.Token) == new LinuxActivationRequest(true, title),
        "A secondary process activates the primary instance and forwards the selected game without opening its library.");
}

[SupportedOSPlatform("linux")]
static async Task<int> RunActivationChildAsync(string home, string package, string runtime, string title)
{
    using var unexpectedSession = await LinuxLibrarySession.OpenOrActivateAsync(ActivationPaths(home, package, runtime),
        new LinuxActivationRequest(true, title), null);
    return unexpectedSession is null ? 0 : 1;
}

static XdgPlatformPaths ActivationPaths(string home, string package, string runtime) =>
    XdgPlatformPaths.Resolve(home, package, name => name == "XDG_RUNTIME_DIR" ? runtime : null);

static async Task CheckSteamAsync(string home, string mount, XdgPlatformPaths paths)
{
    var native = Path.Combine(home, ".local", "share", "Steam");
    var flatpak = Path.Combine(home, ".var", "app", LinuxSteamInstallation.FlatpakAppId, ".local", "share", "Steam");
    var snap = Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam");
    var libraryA = Path.Combine(mount, "Games A");
    var libraryB = Path.Combine(mount, "games A");
    await WriteSteamGameAsync(native, 10, "Native", "native-game");
    await WriteSteamGameAsync(flatpak, 20, "Flatpak", "flatpak-game");
    await WriteSteamGameAsync(snap, 30, "Snap", "snap-game");
    await WriteSteamGameAsync(libraryA, 40, "Game With \"Quotes\"", "first-Game");
    await WriteSteamGameAsync(libraryB, 50, "Case Distinct", "second-game");
    await WriteSteamGameAsync(libraryB, 60, "Incomplete", "incomplete", flags: 2);

    Directory.CreateDirectory(Path.Combine(home, ".steam"));
    Directory.CreateSymbolicLink(Path.Combine(home, ".steam", "steam"), native);
    await File.WriteAllTextAsync(Path.Combine(native, "steamapps", "libraryfolders.vdf"),
        "\"libraryfolders\" { \"1\" { \"path\" \"" + libraryA + "\" } \"2\" { \"path\" \"" + libraryB + "\" } }");

    var scanner = new LinuxSteamInstallation(paths);
    var clients = scanner.FindClients();
    Check(clients.Count == 3, "Native aliases are deduplicated and all three distributions are detected.");
    var installed = scanner.ReadInstalledGames(clients.Single(client => client.Distribution == SteamDistribution.Native));
    Check(installed.Select(game => game.AppId).ToHashSet().SetEquals(["10", "40", "50"]), "Case-distinct external libraries are scanned.");
    Check(installed.Single(game => game.AppId == "40").Title == "Game With \"Quotes\"", "VDF escapes remain valid in titles.");
}

static async Task WriteSteamGameAsync(string root, uint id, string name, string folder, int flags = 4)
{
    var apps = Path.Combine(root, "steamapps");
    Directory.CreateDirectory(Path.Combine(apps, "common", folder));
    var escapedName = name.Replace("\"", "\\\"", StringComparison.Ordinal);
    await File.WriteAllTextAsync(Path.Combine(apps, $"appmanifest_{id}.acf"),
        $$"""
        "AppState"
        {
            "appid" "{{id}}"
            "name" "{{escapedName}}"
            "StateFlags" "{{flags}}"
            "installdir" "{{folder}}"
        }
        """);
}

[SupportedOSPlatform("linux")]
static async Task CheckLaunchAndLibraryAsync(string root, XdgPlatformPaths paths)
{
    var tools = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
    foreach (var name in new[] { "umu-run", "steam", "flatpak", "flatpak-spawn", "snap", "gamescope", "mangohud", "gamemoderun" })
        await WriteExecutableAsync(Path.Combine(tools, name), "#!/bin/sh\nexit 0\n");
    var launcher = new LinuxGameLauncher(tools);
    var gameFile = Path.Combine(root, "Game with spaces");
    await WriteExecutableAsync(gameFile, "#!/bin/sh\nprintf '%s' \"$1\"\n");
    const string argument = "literal spaces; $HOME";
    var command = launcher.PrepareNativeLaunch(gameFile, [argument]);
    command.RedirectStandardOutput = true;
    using var process = Process.Start(command) ?? throw new InvalidOperationException("The native fixture failed to launch.");
    Check(await process.StandardOutput.ReadToEndAsync() == argument, "Native arguments are passed literally.");
    await process.WaitForExitAsync();
    Check(process.ExitCode == 0, "The native fixture exits successfully.");

    var steam = launcher.PrepareSteamLaunch(SteamDistribution.Flatpak, "20");
    Check(steam.ArgumentList.SequenceEqual(["run", LinuxSteamInstallation.FlatpakAppId, "-applaunch", "20"]),
        "Flatpak Steam receives the selected app ID.");
    var sandboxed = new LinuxGameLauncher(tools, insideFlatpak: true).PrepareSteamLaunch(SteamDistribution.Flatpak, "20");
    Check(sandboxed.FileName == Path.Combine(tools, "flatpak-spawn") && sandboxed.ArgumentList.SequenceEqual(
        ["--host", "flatpak", "run", LinuxSteamInstallation.FlatpakAppId, "-applaunch", "20"]),
        "The Flatpak package delegates the Steam launch to the host client.");

    var windowsGame = Path.Combine(root, "Windows game.exe");
    var prefix = Path.Combine(root, "wine prefix");
    await File.WriteAllTextAsync(windowsGame, "");
    var proton = launcher.PrepareProtonLaunch(windowsGame, [argument], new UmuRuntime(prefix),
        options: new LinuxLaunchOptions(Gamescope: true, GameMode: true, MangoHud: true));
    Check(proton.FileName == Path.Combine(tools, "gamescope")
        && proton.ArgumentList.SequenceEqual(["-f", "--", Path.Combine(tools, "gamemoderun"), Path.Combine(tools, "mangohud"),
            Path.Combine(tools, "umu-run"), windowsGame, argument])
        && proton.Environment["WINEPREFIX"] == prefix, "The wrappers preserve the runtime prefix and launch arguments.");

    using var library = await LinuxLibrarySession.OpenAsync(paths);
    await library.Store.SaveGameAsync(new GameDraft("Native test", "Linux", gameFile, "", "", null, "", ""));
    var games = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
    Check(games.Single().ExecutablePath == gameFile && games.Single().SourceCopies.Single().IsInstalled,
        "The active profile can persist and reload a Linux executable.");

    var copy = games.Single().SourceCopies.Single();
    var compatibility = new LinuxGameCompatibility(library.DataRoot, library.Steam, launcher);
    var hud = new PerformanceHudSettings(true, PerformanceHudPosition.BottomLeft, PerformanceHudDetail.Full);
    var withHud = compatibility.PrepareLaunch(copy, new(), hud: hud);
    Check(withHud.FileName == Path.Combine(tools, "mangohud")
        && withHud.Environment["MANGOHUD_CONFIG"]!.StartsWith("read_cfg,position=bottom-left,hud_compact=0", StringComparison.Ordinal),
        "The profile HUD selection activates MangoHud with the requested position and detail.");
    var withoutHud = compatibility.PrepareLaunch(copy, new(UseMangoHud: false), hud: hud);
    Check(withoutHud.FileName == gameFile, "A per-game HUD override takes precedence over the profile setting.");
    var memory = new LinuxPerformanceTelemetry().Read();
    Check(memory.TotalMemoryGiB > 0 && memory.UsedMemoryGiB >= 0 && memory.UsedMemoryGiB <= memory.TotalMemoryGiB,
        "Linux telemetry reads a valid memory sample from procfs.");
    var protonDirectory = Directory.CreateDirectory(Path.Combine(library.DataRoot, "Runtimes", "Proton", "GE-Test")).FullName;
    await WriteExecutableAsync(Path.Combine(protonDirectory, "proton"), "#!/bin/sh\nexit 0\n");
    Check(compatibility.FindProtonInstallations().Single().Directory == protonDirectory, "The managed Proton runtime is discovered.");

    await library.Store.SaveLinuxRuntimeAsync(copy.StableId!, new LinuxGameRuntime(LinuxRuntimeKind.Proton,
        ProtonRuntimeId: "GE-Test", WinePrefixPath: "Prefixes/test", UseGamescope: true, GamescopeArgs: "-r 60",
        EnvironmentOverrides: [new("PROTON_ENABLE_WAYLAND", "1")]));
    var configuration = await library.Store.GetLinuxRuntimeAsync(copy.StableId!)
        ?? throw new InvalidOperationException("The runtime configuration was not saved.");
    var configuredCommand = compatibility.PrepareLaunch(copy, configuration);
    Check(configuredCommand.ArgumentList.Take(4).SequenceEqual(["-f", "-r", "60", "--"])
        && configuredCommand.Environment["PROTONPATH"] == protonDirectory
        && configuredCommand.Environment["WINEPREFIX"] == Path.Combine(library.DataRoot, "Prefixes", "test")
        && configuredCommand.Environment["PROTON_ENABLE_WAYLAND"] == "1", "Persisted Linux settings shape the launch command.");

    try
    {
        await library.Store.SaveLinuxRuntimeAsync(copy.StableId!, new LinuxGameRuntime(
            EnvironmentOverrides: [new("LD_PRELOAD", "/invalid.so")]));
        throw new InvalidOperationException("A Linux launch accepted an unsupported environment override.");
    }
    catch (ArgumentException) { }

    var sessionFixture = Path.Combine(root, "forking game");
    await WriteExecutableAsync(sessionFixture, "#!/bin/sh\nsleep 2 &\nexit 0\n");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    await using var playing = await LinuxGameSession.StartAsync(library.Store, copy,
        launcher.PrepareNativeLaunch(sessionFixture, []), timeout.Token);
    var result = await playing.Completion.WaitAsync(timeout.Token);
    Check(result is { State: "Finished", DurationSeconds: >= 1 } && !await library.Store.HasRunningPlaySessionAsync(),
        "A native game session follows a child after the launcher exits and records its play time.");

    var suspendFixture = Path.Combine(root, "pausable game");
    var pidFile = Path.Combine(root, "pausable-session.pid");
    await WriteExecutableAsync(suspendFixture, "#!/bin/sh\nprintf '%s' \"$$\" > \"$1\"\nexec sleep 4\n");
    await using var pausable = await LinuxGameSession.StartAsync(library.Store, copy,
        launcher.PrepareNativeLaunch(suspendFixture, [pidFile]), timeout.Token);
    var gamePid = 0;
    while (!File.Exists(pidFile) || !int.TryParse(await File.ReadAllTextAsync(pidFile, timeout.Token), out gamePid))
        await Task.Delay(20, timeout.Token);
    await pausable.SetPausedAsync(true, timeout.Token);
    if (pausable.IsCgroupFrozen && pausable.CgroupDirectory is { } frozenCgroup)
    {
        var freezePath = Path.Combine(frozenCgroup, "cgroup.freeze");
        Check(pausable.IsPaused && File.Exists(freezePath) && File.ReadAllText(freezePath).Trim() == "1",
            "The cgroup freezer pauses the launched process.");
        await pausable.SetPausedAsync(false, timeout.Token);
        Check(!pausable.IsPaused && File.ReadAllText(freezePath).Trim() == "0",
            "Thawing the cgroup resumes the game cleanly.");
    }
    else
    {
        while (LinuxProcfs.ReadProcess(gamePid) is { State: not 'T' }) await Task.Delay(20, timeout.Token);
        Check(pausable.IsPaused && LinuxProcfs.ReadProcess(gamePid) is { State: 'T' }, "The resume guard pauses the launched process.");
        await pausable.SetPausedAsync(false, timeout.Token);
        Check(!pausable.IsPaused && LinuxProcfs.ReadProcess(gamePid) is { State: not 'T' },
            "Closing the guard pipe resumes the game and releases its process handle.");
    }
    await pausable.Completion.WaitAsync(timeout.Token);
}

[SupportedOSPlatform("linux")]
static async Task CheckPortableAsync(string root, XdgPlatformPaths installed)
{
    var appImage = Path.Combine(root, "Portable.AppImage");
    await File.WriteAllTextAsync(appImage, "");
    await File.WriteAllTextAsync(Path.Combine(root, "portable.marker"), "");
    var paths = XdgPlatformPaths.Resolve(installed.HomeDirectory, installed.PackageDirectory,
        name => name == "APPIMAGE" ? appImage : null);
    using var library = await LinuxLibrarySession.OpenAsync(paths);
    Check(library.Store.DatabasePath.StartsWith(Path.Combine(root, "Data", "profiles") + Path.DirectorySeparatorChar,
        StringComparison.Ordinal), "AppImage portable data follows the package, not its mount.");
}

[SupportedOSPlatform("linux")]
static async Task WriteExecutableAsync(string path, string script)
{
    await File.WriteAllTextAsync(path, script.ReplaceLineEndings("\n"));
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

[SupportedOSPlatform("linux")]
static async Task CheckDiscordPresenceAsync(string root)
{
    var discovered = LinuxDiscordPresence.EnumerateSocketPaths(name => name == "XDG_RUNTIME_DIR" ? "/run/user/1000" : null);
    Check(discovered.Contains("/run/user/1000/discord-ipc-0")
        && discovered.Contains("/run/user/1000/app/com.discordapp.Discord/discord-ipc-0")
        && discovered.Contains("/run/user/1000/app/dev.vencord.Vesktop/discord-ipc-0")
        && discovered.Contains("/run/user/1000/snap.discord/discord-ipc-0")
        && discovered.Contains("/tmp/discord-ipc-0"),
        "Discord IPC discovery checks native, Flatpak Discord, Flatpak Vesktop, Snap Discord and /tmp sockets.");

    var socketDir = Directory.CreateDirectory(Path.Combine(root, "discord-sock")).FullName;
    var socketPath = Path.Combine(socketDir, "discord-ipc-0");
    using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    server.Bind(new UnixDomainSocketEndPoint(socketPath));
    server.Listen(2);

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var ct = deadline.Token;
    DiscordPresenceActivity? current = new("Hades II", 1700000000, "Steam", "via LaunchLess");
    var published = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cleared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var ponged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    var serverTask = Task.Run(async () =>
    {
        using var client = await server.AcceptAsync(ct);
        await using var stream = new NetworkStream(client, ownsSocket: false);
        var handshake = await DiscordIpcProtocol.ReadFrameAsync(stream, ct);
        Check(handshake.Op == 0, "Discord client sends handshake frame (op 0).");
        await DiscordIpcProtocol.WriteFrameAsync(stream, 1,
            JsonSerializer.SerializeToUtf8Bytes(new { cmd = "DISPATCH", evt = "READY" }), ct);

        var setFrame = await DiscordIpcProtocol.ReadFrameAsync(stream, ct);
        Check(setFrame.Op == 1, "Discord client sends SET_ACTIVITY frame.");
        using (var doc = JsonDocument.Parse(setFrame.Data))
        {
            var details = doc.RootElement.GetProperty("args").GetProperty("activity").GetProperty("details").GetString() ?? "";
            published.TrySetResult(details);
        }
        await DiscordIpcProtocol.WriteFrameAsync(stream, 1,
            JsonSerializer.SerializeToUtf8Bytes(new { cmd = "SET_ACTIVITY", evt = (string?)null }), ct);

        await DiscordIpcProtocol.WriteFrameAsync(stream, 3, "ping"u8.ToArray(), ct);
        while (!ct.IsCancellationRequested)
        {
            var frame = await DiscordIpcProtocol.ReadFrameAsync(stream, ct);
            if (frame.Op == 4)
            {
                ponged.TrySetResult(true);
                break;
            }
        }

        while (!ct.IsCancellationRequested)
        {
            var frame = await DiscordIpcProtocol.ReadFrameAsync(stream, ct);
            if (frame.Op == 1)
            {
                using var doc = JsonDocument.Parse(frame.Data);
                if (doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind == JsonValueKind.Null)
                {
                    cleared.TrySetResult(true);
                    break;
                }
            }
        }
    }, ct);

    await using var presence = new LinuxDiscordPresence(() => Volatile.Read(ref current), () => [socketPath]);
    presence.Configure(true);
    var detailsText = await published.Task.WaitAsync(ct);
    Check(detailsText.Contains("Hades II", StringComparison.Ordinal), "Linux Discord presence publishes active game title.");
    Check(await ponged.Task.WaitAsync(ct), "Linux Discord presence answers IPC PING with PONG.");
    Volatile.Write(ref current, null);
    Check(await cleared.Task.WaitAsync(ct), "Linux Discord presence clears activity when the game exits.");
    await presence.DisposeAsync();
    await serverTask.WaitAsync(ct);
}

[SupportedOSPlatform("linux")]
static async Task CheckExternalImportAndDiagnosticsAsync(string root, XdgPlatformPaths paths)
{
    var fakeHome = Directory.CreateDirectory(Path.Combine(root, "ext-home")).FullName;
    var gamesDir = Directory.CreateDirectory(Path.Combine(root, "ext-games")).FullName;

    // 1. Native Heroic Epic fixture with Wine prefix
    var epicDir = Directory.CreateDirectory(Path.Combine(gamesDir, "HeroicEpic")).FullName;
    var epicExe = Path.Combine(epicDir, "Binaries", "Game.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(epicExe)!);
    await File.WriteAllTextAsync(epicExe, "MZ");
    var epicPrefix = Directory.CreateDirectory(Path.Combine(gamesDir, "Prefixes", "EpicApp")).FullName;
    var heroicNative = Directory.CreateDirectory(Path.Combine(fakeHome, ".config", "heroic")).FullName;
    Directory.CreateDirectory(Path.Combine(heroicNative, "legendaryConfig", "legendary"));
    Directory.CreateDirectory(Path.Combine(heroicNative, "GamesConfig"));
    await File.WriteAllTextAsync(Path.Combine(heroicNative, "legendaryConfig", "legendary", "installed.json"),
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["EpicApp"] = new { app_name = "EpicApp", title = "Heroic Epic Fixture", install_path = epicDir, executable = "Binaries/Game.exe", is_dlc = false }
        }));
    await File.WriteAllTextAsync(Path.Combine(heroicNative, "GamesConfig", "EpicApp.json"),
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["EpicApp"] = new { winePrefix = epicPrefix }
        }));

    // 2. Flatpak Heroic GOG native Linux fixture
    var gogDir = Directory.CreateDirectory(Path.Combine(gamesDir, "HeroicGog")).FullName;
    var gogStart = Path.Combine(gogDir, "start.sh");
    await WriteExecutableAsync(gogStart, "#!/bin/sh\nexit 0\n");
    var heroicFlatpak = Directory.CreateDirectory(Path.Combine(fakeHome, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic", "gog_store")).FullName;
    await File.WriteAllTextAsync(Path.Combine(heroicFlatpak, "library.json"),
        JsonSerializer.Serialize(new { games = new[] { new { app_name = "98765", title = "Heroic GOG Native" } } }));
    await File.WriteAllTextAsync(Path.Combine(heroicFlatpak, "installed.json"),
        JsonSerializer.Serialize(new { installed = new[] { new { appName = "98765", install_path = gogDir, platform = "linux", is_dlc = false } } }));

    // 3. Lutris SQLite fixture
    var lutrisDir = Directory.CreateDirectory(Path.Combine(gamesDir, "LutrisGame")).FullName;
    var lutrisExe = Path.Combine(lutrisDir, "run.sh");
    await WriteExecutableAsync(lutrisExe, "#!/bin/sh\nexit 0\n");
    var lutrisData = Directory.CreateDirectory(Path.Combine(fakeHome, ".local", "share", "lutris")).FullName;
    var lutrisDb = Path.Combine(lutrisData, "pga.db");
    await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = lutrisDb }.ToString()))
    {
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE games (id INTEGER PRIMARY KEY, name TEXT, slug TEXT, runner TEXT, directory TEXT, executable TEXT, installed INTEGER);
            INSERT INTO games (name, slug, runner, directory, executable, installed) VALUES ('Lutris Fixture', 'lutris-fixture', 'linux', $dir, 'run.sh', 1);
            INSERT INTO games (name, slug, runner, directory, executable, installed) VALUES ('Uninstalled Skip', 'skip', 'linux', $dir, 'run.sh', 0);
            """;
        cmd.Parameters.AddWithValue("$dir", lutrisDir);
        await cmd.ExecuteNonQueryAsync();
    }

    var discovered = LinuxExternalLauncherDiscovery.Discover(fakeHome, _ => null);
    Check(discovered.Count == 3, $"External discovery expected 3 games, found {discovered.Count}.");
    var discoveredEpic = discovered.Single(g => g.Title == "Heroic Epic Fixture");
    Check(discoveredEpic.WinePrefixPath == epicPrefix && discoveredEpic.IsWindowsExecutable, "Heroic Epic discovery preserves Wine prefix.");
    Check(discovered.Any(g => g.Title == "Heroic GOG Native" && !g.IsWindowsExecutable), "Flatpak Heroic GOG native Linux build is discovered.");
    Check(discovered.Any(g => g.Title == "Lutris Fixture" && g.Launcher == "Lutris"), "Installed Lutris game is discovered while uninstalled entries are skipped.");

    var importStore = new LibraryStore(Path.Combine(root, "external-import.db"));
    await importStore.InitializeAsync();
    var firstImport = await LinuxExternalLauncherDiscovery.ImportAsync(importStore, discovered);
    Check(firstImport.Imported == 3 && firstImport.Skipped == 0, "First external import adds all 3 discovered games.");
    var importedGames = await importStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
    var savedEpic = importedGames.Single(g => g.Title == "Heroic Epic Fixture");
    var savedRuntime = await importStore.GetLinuxRuntimeAsync(savedEpic.SourceCopies.Single().StableId!);
    Check(savedRuntime is { Kind: LinuxRuntimeKind.Proton, WinePrefixPath: var p } && p == epicPrefix,
        "Imported Heroic game persists its Proton Wine prefix.");
    var secondImport = await LinuxExternalLauncherDiscovery.ImportAsync(importStore, discovered);
    Check(secondImport.Imported == 0 && secondImport.Skipped == 3, "Second external import is idempotent with zero duplicates.");

    var osRelease = Path.Combine(root, "os-release");
    await File.WriteAllTextAsync(osRelease, "NAME=\"CachyOS\"\nPRETTY_NAME=\"CachyOS Linux\"\n");
    var fakeBin = Directory.CreateDirectory(Path.Combine(root, "diag-bin")).FullName;
    await WriteExecutableAsync(Path.Combine(fakeBin, "umu-run"), "#!/bin/sh\n");
    await WriteExecutableAsync(Path.Combine(fakeBin, "mangohud"), "#!/bin/sh\n");
    AppDiagnosticsLog.Warning("DiagCheck", "Authorization: Bearer super-secret-token-value");
    var report = LinuxDiagnosticsExporter.BuildReport("0.17.0", paths, libraryGameCount: 3,
        getEnvironment: key => key switch
        {
            "PATH" => fakeBin,
            "WAYLAND_DISPLAY" => "wayland-0",
            "GAMESCOPE_WAYLAND_DISPLAY" => "gamescope-0",
            _ => null
        },
        osReleasePath: osRelease,
        devDirectory: Path.Combine(root, "empty-dev"));
    Check(report.Contains("Distribution: CachyOS Linux", StringComparison.Ordinal)
        && report.Contains("DisplaySession: Gamescope + Wayland", StringComparison.Ordinal)
        && report.Contains("umu-run", StringComparison.Ordinal)
        && report.Contains("mangohud", StringComparison.Ordinal)
        && !report.Contains("super-secret-token-value", StringComparison.Ordinal),
        "Linux diagnostics export includes distro, session, tools and redacts secrets.");
}

[SupportedOSPlatform("linux")]
static async Task CheckShellIntegrationAsync(string root, XdgPlatformPaths paths)
{
    var shellHome = Directory.CreateDirectory(Path.Combine(root, "shell-home")).FullName;
    var shellPaths = XdgPlatformPaths.Resolve(shellHome, root, _ => null);
    Check(!LinuxShellIntegration.IsAutostartEnabled(shellPaths), "Autostart starts disabled in a clean XDG home.");

    LinuxShellIntegration.SetAutostartEnabled(shellPaths, true, startInConsole: true,
        getEnvironment: key => key == "APPIMAGE" ? "/opt/My Apps/LaunchLess.AppImage" : null,
        processPathOverride: "/usr/bin/launchless");
    Check(LinuxShellIntegration.IsAutostartEnabled(shellPaths), "Autostart writes XDG .desktop entry.");
    var desktopText = await File.ReadAllTextAsync(LinuxShellIntegration.GetAutostartDesktopPath(shellPaths));
    Check(desktopText.Contains("Exec=\"/opt/My Apps/LaunchLess.AppImage\" --console", StringComparison.Ordinal)
        && desktopText.Contains("X-GNOME-Autostart-enabled=true", StringComparison.Ordinal),
        "Autostart quotes AppImage paths and preserves console flag.");

    var flatpakExec = LinuxShellIntegration.ResolveAutostartExec(
        key => key == "FLATPAK_ID" ? "io.github.maualc.LaunchLess" : null, "/app/bin/launchless", startInConsole: false);
    Check(flatpakExec == "flatpak run io.github.maualc.LaunchLess", "Flatpak autostart uses flatpak run.");

    LinuxShellIntegration.SetAutostartEnabled(shellPaths, false);
    Check(!LinuxShellIntegration.IsAutostartEnabled(shellPaths), "Disabling autostart removes the .desktop entry.");

    // XDG Trash specification: files/, info/*.trashinfo, percent encoding, collision handling
    var trashSourceDir = Directory.CreateDirectory(Path.Combine(root, "trash-src")).FullName;
    var firstFile = Path.Combine(trashSourceDir, "save game.txt");
    await File.WriteAllTextAsync(firstFile, "first");
    var trashedFirst = LinuxShellIntegration.MoveToTrash(firstFile, shellPaths);
    Check(!File.Exists(firstFile) && File.Exists(trashedFirst), "MoveToTrash relocates the file into XDG Trash/files.");
    var firstInfo = Path.Combine(shellPaths.DataHome, "Trash", "info", Path.GetFileName(trashedFirst) + ".trashinfo");
    Check(File.Exists(firstInfo), "MoveToTrash writes the corresponding .trashinfo metadata.");
    var infoContent = await File.ReadAllTextAsync(firstInfo);
    Check(infoContent.Contains("[Trash Info]", StringComparison.Ordinal)
        && infoContent.Contains("save%20game.txt", StringComparison.Ordinal)
        && infoContent.Contains("DeletionDate=", StringComparison.Ordinal),
        ".trashinfo percent-encodes spaces and records DeletionDate.");

    await File.WriteAllTextAsync(firstFile, "second");
    var trashedSecond = LinuxShellIntegration.MoveToTrash(firstFile, shellPaths);
    Check(trashedSecond != trashedFirst && File.Exists(trashedSecond) && File.Exists(trashedFirst),
        "MoveToTrash avoids collisions when trashing a second file with the same name.");

    // D-Bus sleep inhibitor and notifications degrade cleanly when session bus is absent
    var previousBus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
    Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", null);
    try
    {
        Check(await LinuxShellIntegration.TryAcquireSleepInhibitorAsync("Check") is null,
            "Sleep inhibitor returns null cleanly without a session bus.");
        Check(!await LinuxShellIntegration.TryNotifyAsync("LaunchLess", "Test"),
            "Desktop notifications return false cleanly without a session bus.");
    }
    finally { Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", previousBus); }
}

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

internal sealed class ProtonFixtureHttpHandler(byte[] archive, string checksum) : HttpMessageHandler
{
    private const string Tag = "GE-Proton-Fixture";
    private const string BaseUrl = $"https://github.com/GloriousEggroll/proton-ge-custom/releases/download/{Tag}/";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string archiveName = Tag + "-x86_64.tar.gz";
        const string hashName = Tag + "-x86_64.sha512sum";
        HttpContent? payload = request.RequestUri?.AbsolutePath switch
        {
            "/repos/GloriousEggroll/proton-ge-custom/releases/latest" => JsonContent.Create(new
            {
                tag_name = Tag,
                assets = new[]
                {
                    new { name = archiveName, browser_download_url = BaseUrl + archiveName },
                    new { name = hashName, browser_download_url = BaseUrl + hashName }
                }
            }),
            var path when path?.EndsWith($"/{archiveName}", StringComparison.Ordinal) == true => new ByteArrayContent(archive),
            var path when path?.EndsWith($"/{hashName}", StringComparison.Ordinal) == true => new StringContent($"{checksum}  {archiveName}\n"),
            _ => null
        };
        return Task.FromResult(payload is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = payload });
    }
}

internal sealed class LudusaviFixtureHttpHandler(byte[] archive) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(request.RequestUri?.AbsolutePath.EndsWith("/ludusavi-v0.31.0-linux.tar.gz", StringComparison.Ordinal) == true
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

internal sealed class AppImageFixtureHttpHandler(byte[] image) : HttpMessageHandler
{
    private const string Version = "99.0.0";
    public const string FileName = $"LaunchLess-{Version}-x86_64.AppImage";
    private const string Download = $"https://github.com/maualc/LaunchLess/releases/download/v{Version}/{FileName}";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var windows = new { tag_name = "v100.0.0" };
        var appImage = new
        {
            tag_name = $"v{Version}",
            assets = new[] { new { name = FileName, browser_download_url = Download, size = image.Length,
                digest = $"sha256:{Convert.ToHexString(SHA256.HashData(image))}" } }
        };
        HttpContent? payload = request.RequestUri?.AbsolutePath switch
        {
            "/repos/maualc/LaunchLess/releases/latest" => JsonContent.Create(windows),
            "/repos/maualc/LaunchLess/releases" => JsonContent.Create(new object[] { windows, appImage }),
            var path when path?.EndsWith($"/{FileName}", StringComparison.Ordinal) == true => new ByteArrayContent(image),
            _ => null
        };
        return Task.FromResult(payload is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = payload });
    }
}

internal sealed class FixtureEpicSessionStore(EpicSession initial) : IEpicSessionStore
{
    private EpicSession? _session = initial;
    public Task<EpicSession?> LoadAsync(CancellationToken ct = default) => Task.FromResult(_session);
    public Task SaveAsync(EpicSession session, CancellationToken ct = default) { _session = session; return Task.CompletedTask; }
    public Task DisconnectAsync(CancellationToken ct = default) { _session = null; return Task.CompletedTask; }
}
