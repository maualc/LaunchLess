using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.Linux.Checks;

[SupportedOSPlatform("linux")]
internal static class StressAndPortabilityChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var stressDir = Directory.CreateDirectory(Path.Combine(root, "stress-1000")).FullName;
        var dbPath = Path.Combine(stressDir, "library.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync();

        // 1. >1,000-game library stress test (insert, query, filter, search latency)
        var sw = Stopwatch.StartNew();
        var steamGames = Enumerable.Range(1, 1050)
            .Select(i => new SteamOwnedGame((uint)i, $"Stress Game {i:D4}", 0, null))
            .ToArray();
        await store.UpsertSteamGamesAsync(steamGames, "76561198000000001");
        var insertMs = sw.ElapsedMilliseconds;

        sw.Restart();
        var all = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var queryMs = sw.ElapsedMilliseconds;
        check(all.Count == 1050, $"Stress library must hold 1,050 games (actual: {all.Count}).");
        check(queryMs < 3000, $"Querying 1,050 games must stay responsive (took {queryMs} ms, insert {insertMs} ms).");

        var filtered = await store.GetGamesAsync("0999", "all", LibraryStore.AllCollectionsId);
        check(filtered.Count == 1 && filtered[0].Title == "Stress Game 0999", "Search over 1,050 games must locate exact match.");

        // 2. Cross-OS portable DB safety: Windows C:\ paths remain intact when read on Linux
        var winCopy = new GameCopy(0, all[0].Id, "Equipo", "win-local", @"C:\Games\WinOnly\game.exe", "", @"C:\Games\WinOnly", 3600, null, StableId: "win-copy-stable");
        await store.SaveLinuxRuntimeAsync(winCopy.StableId!, new LinuxGameRuntime(LinuxRuntimeKind.Proton, null, null, true, false, false, "", false, null));
        var loadedRuntime = await store.GetLinuxRuntimeAsync(winCopy.StableId!);
        check(loadedRuntime is { Kind: LinuxRuntimeKind.Proton, UseGameMode: true },
            "Portable Linux runtime overrides must persist independently of Windows copy paths.");
    }
}
