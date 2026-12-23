using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Platform.Linux;

namespace LaunchLess.Linux.Checks;

internal static class Phase0ParityChecks
{
    /// <summary>
    /// Cross-platform checks for Phase 0 Linux backend components that do not depend on Linux kernel syscalls
    /// (Xbox loopback OAuth &amp; TitleHub/UserStats/session persistence, Epic selective DLC argument builders,
    /// and launch session log ring buffer).
    /// </summary>
    public static async Task RunPortableAsync(string root, Action<bool, string> check)
    {
        var phase0Root = Directory.CreateDirectory(Path.Combine(root, "phase0-portable")).FullName;
        await CheckXboxOAuthHelpersAndPersistenceAsync(phase0Root, check).ConfigureAwait(false);
        CheckEpicSelectiveDlcArgumentsAndLogs(check);
        Console.WriteLine("PASS: Phase 0 portable checks (Xbox loopback OAuth/PKCE/TitleHub/encrypted session, Epic selective DLC args, launch tool log store).");
    }

    private static async Task CheckXboxOAuthHelpersAndPersistenceAsync(string root, Action<bool, string> check)
    {
        // 1. PKCE S256 pair & authorize URI builder
        var (verifier, challenge) = LinuxXboxAccountClient.CreatePkcePair();
        var expectedChallenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        check(verifier.Length >= 32 && challenge == expectedChallenge,
            "LinuxXboxAccountClient.CreatePkcePair must generate a valid S256 verifier/challenge pair.");

        var loopback = new Uri("http://127.0.0.1:45981/xbox/callback");
        var authUri = LinuxXboxAccountClient.BuildAuthorizeUri(loopback, challenge, "state-xyz");
        check(authUri.Host == "login.live.com"
            && authUri.Query.Contains("code_challenge_method=S256", StringComparison.Ordinal)
            && authUri.Query.Contains("state=state-xyz", StringComparison.Ordinal)
            && authUri.Query.Contains(Uri.EscapeDataString(loopback.AbsoluteUri), StringComparison.Ordinal),
            "Xbox authorize URI must include PKCE challenge, state, and loopback redirect URI.");

        // 2. Callback code extraction (loopback + desktop redirect accepted; evil host rejected)
        check(LinuxXboxAccountClient.TryGetAuthorizationCode(new Uri("http://127.0.0.1:45981/xbox/callback?code=M.R3_BAY.abc123&state=state-xyz"), out var loopCode)
            && loopCode == "M.R3_BAY.abc123",
            "Xbox callback parser must accept loopback redirect URIs.");
        check(LinuxXboxAccountClient.TryGetAuthorizationCode(new Uri("https://login.live.com/oauth20_desktop.srf?code=M.R3_BAY.desktop99"), out var deskCode)
            && deskCode == "M.R3_BAY.desktop99",
            "Xbox callback parser must accept desktop redirect URIs.");
        check(!LinuxXboxAccountClient.TryGetAuthorizationCode(new Uri("https://evil.example/callback?code=stolen"), out _),
            "Xbox callback parser must reject untrusted redirect hosts.");

        // 3. TitleHub PC filtering + PC Game Pass tagging + UserStats playtime parser
        using (var titleDoc = JsonDocument.Parse("""
            {
              "titles": [
                {
                  "titleId": "1717113201",
                  "name": "Forza Horizon 5",
                  "type": "Game",
                  "devices": ["PC", "XboxSeries"],
                  "pfn": "Microsoft.624F8B84B80_8wekyb3d8bbwe!Forza",
                  "detail": { "productId": "9NNX1VBB3CD8" },
                  "titleHistory": { "lastTimePlayed": "2026-04-01T15:00:00Z" },
                  "images": [
                    { "type": "Poster", "url": "https://store-images.s-microsoft.com/poster.jpg" },
                    { "type": "SuperHeroArt", "url": "https://store-images.s-microsoft.com/hero.jpg" }
                  ]
                },
                {
                  "titleId": "999999999",
                  "name": "Console Exclusive",
                  "type": "Game",
                  "devices": ["XboxOne"]
                }
              ]
            }
            """))
        {
            var gpIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "9NNX1VBB3CD8" };
            var parsed = LinuxXboxAccountClient.ParseTitleHub(titleDoc.RootElement, gpIds);
            check(parsed.Count == 1
                && parsed[0].Id == "xbox:1717113201"
                && parsed[0].ManagedBy == "PC Game Pass"
                && parsed[0].EvidenceKind == CopyEvidenceKind.SubscriptionCatalog
                && parsed[0].CoverUrl == "https://store-images.s-microsoft.com/poster.jpg"
                && parsed[0].BackgroundUrl == "https://store-images.s-microsoft.com/hero.jpg",
                "Xbox TitleHub parser must keep PC titles, skip console-only titles, and tag PC Game Pass items.");
        }

        using (var statsDoc = JsonDocument.Parse("""
            {
              "statlistscollection": [
                {
                  "stats": [
                    { "name": "MinutesPlayed", "titleid": "1717113201", "value": "245" }
                  ]
                }
              ]
            }
            """))
        {
            var minutes = LinuxXboxAccountClient.ParseMinutesPlayed(statsDoc.RootElement);
            check(minutes.TryGetValue("1717113201", out var m) && m == 245,
                "Xbox UserStats parser must extract MinutesPlayed per titleId.");
        }

        // 4. Encrypted session save/load/disconnect round-trip
        var dbPath = Path.Combine(root, "xbox.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync().ConfigureAwait(false);
        var protector = new CefAndStorefrontChecks.InMemoryTestSecretProtector();
        using var http = new HttpClient();
        var client = new LinuxXboxAccountClient(http, store, protector);

        var session = new LinuxXboxSession("2535412345678901", "LinuxSpartan", "uhs123", "xsts-tok", DateTimeOffset.UtcNow.AddHours(4), "msa-refresh-secret");
        await client.SaveSessionAsync(session).ConfigureAwait(false);
        var rawPref = await store.GetPreferenceAsync(LinuxXboxAccountClient.PreferenceKey).ConfigureAwait(false);
        check(!string.IsNullOrWhiteSpace(rawPref) && !rawPref.Contains("msa-refresh-secret", StringComparison.Ordinal),
            "Xbox session must be persisted encrypted under xbox.accountSession.protected.v1.");
        var loaded = await client.GetSavedSessionAsync().ConfigureAwait(false);
        check(loaded is { Xuid: "2535412345678901", Gamertag: "LinuxSpartan", RefreshToken: "msa-refresh-secret" },
            "Xbox encrypted session must round-trip cleanly via ISecretProtector.");
        await client.DisconnectAsync().ConfigureAwait(false);
        check(!await client.HasSavedSessionAsync().ConfigureAwait(false),
            "Xbox DisconnectAsync must delete saved session credentials.");
    }

    private static void CheckEpicSelectiveDlcArgumentsAndLogs(Action<bool, string> check)
    {
        var selectiveJob = new DownloadJob(
            "job-dlc-1", 1, 1, "Epic", "BaseApp", "Base Game", "/games", "/games/base",
            "engine-default", "Install",
            dlcSelectionMode: DownloadDlcSelectionMode.SelectedOnly,
            selectedDlcIds: ["DlcAppAlpha", "DlcAppBeta"])
        {
            TargetPlatform = DownloadTargetPlatform.LinuxProton
        };
        check(DownloadContentInspector.ShouldInstallLegendaryDlcsSeparately(selectiveJob),
            "Selected DLC mode on Epic must install selected DLCs via separate Legendary passes.");
        var dlcArgs = DownloadContentInspector.BuildLegendarySelectedDlcArguments(selectiveJob, "DlcAppAlpha");
        check(dlcArgs.Contains("install") && dlcArgs.Contains("DlcAppAlpha") && dlcArgs.Contains("--skip-sdl"),
            "BuildLegendarySelectedDlcArguments must target the selected DLC app name cleanly.");

        // Launch tool session ring buffer
        var logStore = new LinuxGameLaunchSessionLogStore();
        for (var i = 0; i < 25; i++)
        {
            logStore.Record($"launch-{i}", 10, "Hades", new GameLaunchToolExecutionEvent(
                DateTimeOffset.UtcNow, $"tool-{i}", $"Tool {i}", GameLaunchToolPhase.PreLaunch, true, 0, "ok"));
        }
        check(logStore.GetLogsForGame(10).Count == 20 && logStore.GetLatestLogForGame(10)?.LaunchId == "launch-24",
            "LinuxGameLaunchSessionLogStore must bound history to the latest 20 sessions.");
    }

    /// <summary>
    /// Full Linux OS checks for Phase 0 features: Quick Resume anti-cheat filter, Epic DLC selective queue +
    /// queue priority/reorder, ROM folder watcher + inotify limit degradation, and Launch Tool Runner execution.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static async Task RunLinuxAsync(string root, XdgPlatformPaths paths, Action<bool, string> check)
    {
        var phase0Root = Directory.CreateDirectory(Path.Combine(root, "phase0-linux")).FullName;
        CheckQuickResumeAntiCheatFilter(check);
        await CheckQueuePriorityReorderAndSelectiveDlcAsync(phase0Root, paths, check).ConfigureAwait(false);
        await CheckRomFolderWatcherAsync(phase0Root, check).ConfigureAwait(false);
        await CheckLaunchToolRunnerAsync(phase0Root, check).ConfigureAwait(false);
        Console.WriteLine("PASS: Phase 0 Linux checks (Quick Resume anti-cheat filter, Epic DLC selective install & queue priority/reorder, ROM folder watcher, launch tool runner).");
    }

    [SupportedOSPlatform("linux")]
    private static void CheckQuickResumeAntiCheatFilter(Action<bool, string> check)
    {
        check(LinuxSuspensionGuard.IsQuickResumeBlockedCommand("EasyAntiCheat_EOS.exe"),
            "Anti-cheat filter must block EasyAntiCheat.");
        check(LinuxSuspensionGuard.IsQuickResumeBlockedCommand("/mnt/games/start_protected_game.exe"),
            "Anti-cheat filter must block start_protected_game.exe.");
        check(LinuxSuspensionGuard.IsQuickResumeBlockedCommand("BEService.exe"),
            "Anti-cheat filter must block BattlEye service.");
        check(LinuxSuspensionGuard.IsQuickResumeBlockedCommand("EAAntiCheat.GameService.exe"),
            "Anti-cheat filter must block EA AntiCheat.");
        check(LinuxSuspensionGuard.IsQuickResumeBlockedCommand("vgk.sys"),
            "Anti-cheat filter must block Vanguard.");
        check(!LinuxSuspensionGuard.IsQuickResumeBlockedCommand("/games/Hades.exe"),
            "Anti-cheat filter must allow standard single-player games.");

        var blockedTree = new[]
        {
            new LinuxProcessInfo(100, 1, 100, 1, 'S', "wine64-preloader", "/usr/bin/wine64", "EldenRing.exe"),
            new LinuxProcessInfo(101, 100, 100, 2, 'S', "start_protected", "/games/start_protected_game.exe", "start_protected_game.exe")
        };
        check(LinuxSuspensionGuard.HasQuickResumeBlockingProcess(blockedTree, out var detected) && detected is not null,
            "HasQuickResumeBlockingProcess must detect anti-cheat anywhere in the game process tree.");

        var cleanTree = new[]
        {
            new LinuxProcessInfo(200, 1, 200, 1, 'S', "celeste", "/games/Celeste", "/games/Celeste")
        };
        check(!LinuxSuspensionGuard.HasQuickResumeBlockingProcess(cleanTree, out _),
            "HasQuickResumeBlockingProcess must permit clean process trees.");
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckQueuePriorityReorderAndSelectiveDlcAsync(string root, XdgPlatformPaths paths, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var dbPath = Path.Combine(root, "queue-phase0.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync(ct).ConfigureAwait(false);
        var protector = new LinuxSecretProtector(Path.Combine(root, "queue-secrets"), keyring: null);
        var auth = new EpicSession
        {
            AccountId = "epic-dlc-acc",
            DisplayName = "EpicTester",
            AccessToken = "tok",
            RefreshToken = "ref",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
        };
        await new ProtectedEpicSessionStore(store, protector).SaveAsync(auth, ct).ConfigureAwait(false);

        var itemA = new EpicLibraryItem("ns", "cat-a", "AppA", "PUBLIC", "Game Alpha");
        var itemB = new EpicLibraryItem("ns", "cat-b", "AppB", "PUBLIC", "Game Beta");
        var itemC = new EpicLibraryItem("ns", "cat-c", "AppC", "PUBLIC", "Game Gamma");
        await store.ApplyEpicSnapshotAsync(new(auth.AccountId, [itemA, itemB, itemC],
            [new(itemA, "Game Alpha", null), new(itemB, "Game Beta", null), new(itemC, "Game Gamma", null)],
            new([], false), 0, 0), ct).ConfigureAwait(false);

        var games = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
        var copyA = games.Single(g => g.Title == "Game Alpha").SourceCopies.Single();
        var copyB = games.Single(g => g.Title == "Game Beta").SourceCopies.Single();
        var copyC = games.Single(g => g.Title == "Game Gamma").SourceCopies.Single();

        var toolsDir = Directory.CreateDirectory(Path.Combine(root, "dlc-tools")).FullName;
        var installLog = Path.Combine(root, "legendary-calls.log");
        var legendaryScript = Path.Combine(toolsDir, "legendary");
        await File.WriteAllTextAsync(legendaryScript, $$$"""
            #!/bin/sh
            set -eu
            if [ "$1" = "-y" ]; then shift; fi
            test "$1" = install
            app="$2"; shift 2
            printf '%s\n' "$app" >> "{{{installLog}}}"
            while [ "$#" -gt 0 ]; do
              case "$1" in
                --base-path) base="$2"; shift ;;
                --game-folder) folder="$2"; shift ;;
              esac
              shift
            done
            dest="$base/$folder"
            case "$app" in
              AppA)
                mkdir -p "$dest"
                printf 'bin' > "$dest/game.exe"
                printf '{"%s":{"install_path":"%s","executable":"game.exe"}}' "$app" "$dest" > "$LEGENDARY_CONFIG_PATH/installed.json"
                ;;
              DlcOne)
                # The DLC shares the base installation and must preserve its manifest entry.
                test -f "$dest/game.exe"
                ;;
              *) exit 2 ;;
            esac
            """.ReplaceLineEndings("\n"), ct).ConfigureAwait(false);
        File.SetUnixFileMode(legendaryScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await using var queue = new LinuxDownloadQueue(store, new StaticEpicSessionStore(auth), protector,
            paths.RuntimeDirectory, new DownloadEngineProcessRunner(toolsDir));
        await queue.InitializeAsync(ct).ConfigureAwait(false);
        await queue.SetQueuePausedAsync(true, ct).ConfigureAwait(false);

        var installRoot = Path.Combine(root, "installs");
        await queue.EnqueueAsync(copyA, "Game Alpha", installRoot, DownloadTargetPlatform.LinuxProton, ct: ct,
            dlcSelectionMode: DownloadDlcSelectionMode.SelectedOnly, selectedDlcIds: ["DlcOne"], priority: DownloadPriority.Normal).ConfigureAwait(false);
        await queue.EnqueueAsync(copyB, "Game Beta", installRoot, DownloadTargetPlatform.LinuxProton, ct: ct, priority: DownloadPriority.Normal).ConfigureAwait(false);
        await queue.EnqueueAsync(copyC, "Game Gamma", installRoot, DownloadTargetPlatform.LinuxProton, ct: ct, priority: DownloadPriority.Low).ConfigureAwait(false);

        var jobs = await queue.GetJobsAsync(ct).ConfigureAwait(false);
        var jobA = jobs.Single(j => j.Title == "Game Alpha");
        var jobB = jobs.Single(j => j.Title == "Game Beta");
        var jobC = jobs.Single(j => j.Title == "Game Gamma");

        // Reorder within Normal priority and promote jobC via DownloadNextAsync
        await queue.MoveQueuedAsync(jobB.Id, -1, ct).ConfigureAwait(false);
        await queue.DownloadNextAsync(jobC.Id, ct).ConfigureAwait(false);

        var ordered = (await queue.GetJobsAsync(ct).ConfigureAwait(false))
            .OrderByDescending(j => j.Priority)
            .ThenBy(j => j.QueueOrder)
            .ToArray();
        check(ordered[0].Id == jobC.Id && ordered[0].Priority == DownloadPriority.High,
            "DownloadNextAsync must promote job to High priority at front of queue.");
        check(ordered[1].Id == jobB.Id && ordered[2].Id == jobA.Id,
            "MoveQueuedAsync must reorder sibling jobs cleanly.");
        check(jobA.DlcSelectionMode == DownloadDlcSelectionMode.SelectedOnly && jobA.SelectedDlcIds.SequenceEqual(["DlcOne"]),
            "Epic selective DLC selection must be persisted on the queued DownloadJob.");

        // Cancel B & C, unpause queue, and verify A executes both base game + selected DLC pass
        await queue.CancelAsync(jobB.Id, ct).ConfigureAwait(false);
        await queue.CancelAsync(jobC.Id, ct).ConfigureAwait(false);
        await queue.SetQueuePausedAsync(false, ct).ConfigureAwait(false);

        DownloadJob finalA;
        do
        {
            await Task.Delay(30, ct).ConfigureAwait(false);
            finalA = (await queue.GetJobsAsync(ct).ConfigureAwait(false)).Single(j => j.Id == jobA.Id);
        } while (finalA.State is "Queued" or "Downloading");

        check(finalA.State == "Completed", $"Selective DLC Epic job must complete (actual: {finalA.State}, code: {finalA.FailureCode}).");
        var installedApps = await File.ReadAllLinesAsync(installLog, ct).ConfigureAwait(false);
        check(installedApps.SequenceEqual(["AppA", "DlcOne"]),
            "LinuxDownloadQueue must install the base app followed by only the selected DLC.");
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckRomFolderWatcherAsync(string root, Action<bool, string> check)
    {
        var dir1 = Directory.CreateDirectory(Path.Combine(root, "roms-1")).FullName;
        var dir2 = Directory.CreateDirectory(Path.Combine(root, "roms-2")).FullName;

        using var watcher = new LinuxRomFolderWatchService(
            debounceDelay: TimeSpan.FromMilliseconds(80),
            pollingFallbackInterval: TimeSpan.FromMinutes(5),
            watchLimit: 1);

        var changedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.DirtyFoldersChanged += () => changedTcs.TrySetResult(true);

        watcher.UpdateWatchedFolders([
            new RomScanFolder(1, dir1, "snes", 1, 1, false, "", true, null),
            new RomScanFolder(2, dir2, "gba", 2, 1, false, "", true, null)
        ]);

        check(watcher.IsWatcherDegraded && watcher.IsFolderPollingFallback(2) && !watcher.IsFolderPollingFallback(1),
            "LinuxRomFolderWatchService must degrade excess folders past watchLimit into polling fallback.");

        await File.WriteAllTextAsync(Path.Combine(dir1, "SuperMetroid.sfc"), "rom").ConfigureAwait(false);
        var notified = await Task.WhenAny(changedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false) == changedTcs.Task;
        check(notified && watcher.IsFolderDirty(1),
            "LinuxRomFolderWatchService must mark folder dirty after file changes within debounce window.");
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckLaunchToolRunnerAsync(string root, Action<bool, string> check)
    {
        var dbPath = Path.Combine(root, "launch-tools.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync().ConfigureAwait(false);

        var gameBin = Path.Combine(root, "game.sh");
        await File.WriteAllTextAsync(gameBin, "#!/bin/sh\nexit 0\n").ConfigureAwait(false);
        File.SetUnixFileMode(gameBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await store.SaveGameAsync(new GameDraft("Tool Runner Game", "Linux", gameBin, "", "", null, "", "")).ConfigureAwait(false);
        var game = (await store.GetGamesAsync("Tool Runner Game", "all", LibraryStore.AllCollectionsId).ConfigureAwait(false)).Single();
        var copy = game.SourceCopies.Single();

        // Environment parsing, placeholder expansion, override application
        var envEntries = LinuxGameLaunchToolRunner.ParseEnvironmentLines("MANGOHUD=1\n# comment\nPROTON_LOG=1", out var envErr);
        check(envErr is null && envEntries.Count == 2 && envEntries[0].Key == "MANGOHUD",
            "ParseEnvironmentLines must parse valid KEY=VALUE lines and skip comments.");
        var expanded = LinuxGameLaunchToolRunner.ExpandPlaceholders("--dir \"{GameDir}\" --title \"{GameTitle}\"", game, copy);
        check(expanded.Contains(root, StringComparison.Ordinal) && expanded.Contains("Tool Runner Game", StringComparison.Ordinal),
            "ExpandPlaceholders must expand {GameDir} and {GameTitle}.");

        var psi = new ProcessStartInfo(gameBin) { UseShellExecute = false };
        LinuxGameLaunchToolRunner.ApplyOverridesToStartInfo(psi, new GameLaunchOverrides(
            game.Id, "--fullscreen --vsync", envEntries, DateTimeOffset.UtcNow));
        check(psi.ArgumentList.SequenceEqual(["--fullscreen", "--vsync"]) && psi.Environment["MANGOHUD"] == "1",
            "ApplyOverridesToStartInfo must append extra arguments and allowed environment variables.");

        // Pre-launch + Post-exit script execution
        var markerFile = Path.Combine(root, "tool-marker.txt");
        var preScript = Path.Combine(root, "pre.sh");
        var postScript = Path.Combine(root, "post.sh");
        await File.WriteAllTextAsync(preScript, $"#!/bin/sh\nprintf 'pre\\n' >> \"{markerFile}\"\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(postScript, $"#!/bin/sh\nprintf 'post\\n' >> \"{markerFile}\"\n").ConfigureAwait(false);
        File.SetUnixFileMode(preScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(postScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await store.SaveGameLaunchToolAsync(
            new GameLaunchTool("t-pre", game.Id, null, "PreHook", preScript, Phase: GameLaunchToolPhase.PreLaunch, WaitForExit: true)).ConfigureAwait(false);
        await store.SaveGameLaunchToolAsync(
            new GameLaunchTool("t-post", game.Id, null, "PostHook", postScript, Phase: GameLaunchToolPhase.PostExit, WaitForExit: true)).ConfigureAwait(false);

        var logs = new LinuxGameLaunchSessionLogStore();
        var runner = new LinuxGameLaunchToolRunner(store, logs);
        var warnings = await runner.RunPreLaunchAndCompanionsAsync("run-1", game, copy).ConfigureAwait(false);
        await runner.CompleteSessionAsync("run-1", runPostExit: true).ConfigureAwait(false);
        check(warnings.Count == 0,
            "Pre-launch and post-exit hooks must execute cleanly with zero warnings.");
        var marker = await File.ReadAllTextAsync(markerFile).ConfigureAwait(false);
        check(marker.Contains("pre", StringComparison.Ordinal) && marker.Contains("post", StringComparison.Ordinal),
            "Both pre-launch and post-exit scripts must run in order.");
        check(logs.GetLatestLogForGame(game.Id)?.Events.Count == 2,
            "LinuxGameLaunchToolRunner must record pre-launch and post-exit events in session logs.");
    }

    private sealed class StaticEpicSessionStore(EpicSession session) : IEpicSessionStore
    {
        public Task<EpicSession?> LoadAsync(CancellationToken ct = default) => Task.FromResult<EpicSession?>(session);
        public Task SaveAsync(EpicSession updated, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
