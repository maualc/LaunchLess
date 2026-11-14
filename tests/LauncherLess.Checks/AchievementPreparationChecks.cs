using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Achievements;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task RunAchievementPreparationChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
                (1,'Prepared game','Steam','steam://run/100','2026-01-01'),(2,'Next game','Steam','steam://run/200','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
                (1,1,'Steam','100','steam://run/100'),(2,2,'Steam','200','steam://run/200');
            """);
        var account = new AchievementAccount("Steam", "fixture", "Synthetic");
        await library.Store.EnsureAchievementAccountAsync(account);
        var now = DateTimeOffset.UtcNow;
        foreach (var scope in new[] { "100", "200" })
            await library.Store.SaveAchievementSnapshotAsync(new(
                new("Steam", scope, "es-ES", [new("one", null, "Saved achievement " + scope, "Saved achievement " + scope, "Saved description", "Saved description", null, null, false, true)], true, now),
                new("Steam", scope, account, [new("one", null, AchievementState.Unlocked, null, null, now)], [], true, "Current", now)));
        var games = (await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).OrderBy(game => game.Id).ToArray();
        var copies = games.Select(game => game.Copies.Single()).ToArray();
        var reads = new PreparationReadService(new LibraryAchievementReadService(library.Store));
        var provider = new BlockingPreparationProvider();
        using var http = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var api = new SteamWebApiClient(http);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, api),
            new SteamCredentialStore(library.Store), library.DatabasePath) { DeferAchievementPreparation = true };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetField("_achievementRead", flags)!.SetValue(vm, reads);
        typeof(MainViewModel).GetField("_achievementSync", flags)!.SetValue(vm, new AchievementSyncService(library.Store, [provider]));
        var controller = new ControllerWindow(library.Store, vm, _ => { }, _ => { });
        var host = new Window { Width = 1280, Height = 300, Content = new ListBox
        {
            ItemsSource = vm.VisibleAchievements,
            ItemTemplate = (DataTemplate)typeof(ControllerWindow).GetMethod("AchievementRowTemplate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!
        } };
        void Call(string method) => typeof(ControllerWindow).GetMethod(method, flags)!.Invoke(controller, null);
        try
        {
            host.Show();
            vm.SelectedGame = games[0];
            await vm.ReloadSelectedAchievementCacheAsync();
            Check(vm.SelectedAchievements.Single().Name == "Saved achievement 100" && vm.SelectedAchievementsUnlocked == 1,
                "Saved achievement rows and counts render without waiting for network localization");
            Check(provider.Requests == 0, "Opening achievements does not start provider work during Console transitions");

            using var preparationCancellation = new CancellationTokenSource();
            var preparation = vm.PrepareAchievementViewsAsync(copies, preparationCancellation.Token);
            await WaitUntilAsync(() => Task.FromResult(provider.Requests == 1), TimeSpan.FromSeconds(5));
            Check(reads.ReadCopies.Contains(1) && reads.ReadCopies.Contains(2), "All visible local catalogs prepare before a slow provider starts");
            Check(!preparation.IsCompleted && vm.VisibleAchievements.Single().Name == "Saved achievement 100",
                "A slow provider leaves the saved rows visible");

            // Freeze the next DB read: the second game's prepared view must appear synchronously.
            reads.BlockReads = true;
            var selectionTimer = System.Diagnostics.Stopwatch.StartNew();
            vm.SelectedGame = games[1];
            var nextRead = vm.ReloadSelectedAchievementCacheAsync();
            Check(vm.SelectedAchievements.Single().Name == "Saved achievement 200" && vm.SelectedAchievementsUnlocked == 1,
                "Opening the next prepared game has no empty/loading frame even when its DB read is blocked");
            Console.WriteLine($"Prepared selection displayed in {selectionTimer.Elapsed.TotalMilliseconds:0.0} ms while DB and provider work were blocked.");
            await Task.Delay(60);
            host.UpdateLayout();
            var output = System.IO.Path.GetFullPath("artifacts/achievement-preparation");
            System.IO.Directory.CreateDirectory(output);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)host.ActualWidth, (int)host.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(host);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var file = System.IO.File.Create(System.IO.Path.Combine(output, "prepared-game-with-network-blocked.png"))) encoder.Save(file);
            preparationCancellation.Cancel();
            try { await preparation; } catch (OperationCanceledException) { }
            reads.ReleaseReads();
            await nextRead;
            Check(vm.SelectedAchievements.Single().Name == "Saved achievement 200", "Cancelled work for the previous page cannot replace the selected game");

            typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(controller, "Logros");
            typeof(ControllerWindow).GetField("_consoleProfileEntryRequired", flags)!.SetValue(controller, false);
            typeof(ControllerWindow).GetField("_consoleProfileSigningIn", flags)!.SetValue(controller, false);
            var pageCopies = (List<GameCopy>)typeof(ControllerWindow).GetField("_trophyPageCopies", flags)!.GetValue(controller)!;
            pageCopies.AddRange(copies);
            var before = reads.ReadCopies.Count;
            typeof(ControllerWindow).GetField("_achievementTransitionRunning", flags)!.SetValue(controller, true);
            Call("ScheduleConsoleAchievementPreparation");
            await Task.Delay(600);
            Check(reads.ReadCopies.Count == before, "A transition blocks all page preparation, even after 500 ms");
            typeof(ControllerWindow).GetField("_achievementTransitionRunning", flags)!.SetValue(controller, false);
            Call("ScheduleConsoleAchievementPreparation");
            await Task.Delay(200);
            Call("CancelConsoleAchievementPreparation");
            await Task.Delay(400);
            Check(reads.ReadCopies.Count == before, "Navigating before the idle delay cancels preparation without reading games");
            Call("ScheduleConsoleAchievementPreparation");
            await Task.Delay(200);
            Check(reads.ReadCopies.Count == before, "Visible games are not prepared before the idle delay");
            await WaitUntilAsync(() => Task.FromResult(reads.ReadCopies.Count >= before + 2), TimeSpan.FromSeconds(5));
            Check(reads.ReadCopies.Skip(before).All(id => id is 1 or 2), "Idle preparation only reads the games on the visible page");
            Call("CancelConsoleAchievementPreparation");
        }
        finally { Call("CancelConsoleAchievementPreparation"); reads.ReleaseReads(); host.Close(); controller.Close(); vm.Dispose(); }
    }

    private sealed class BlockingPreparationProvider : IAchievementProvider
    {
        public string Provider => "Steam";
        public int Requests;
        public bool CanHandle(GameCopy copy) => copy.Store == Provider;
        public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Unreachable");
        }
    }

    private sealed class PreparationReadService(IAchievementReadService inner) : IAchievementReadService
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<long> ReadCopies = new();
        public bool BlockReads;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseReads() { BlockReads = false; _release.TrySetResult(); }
        public async Task<AchievementCopyView> GetCopyViewAsync(long id, string mode = AchievementMode.Default, CancellationToken ct = default)
        {
            ReadCopies.Enqueue(id);
            if (BlockReads) await _release.Task.WaitAsync(ct);
            return await inner.GetCopyViewAsync(id, mode, ct);
        }
        public Task<AchievementCopyView> GetTitleViewAsync(string provider, string title, string platform, string mode = AchievementMode.Default, CancellationToken ct = default) => inner.GetTitleViewAsync(provider, title, platform, mode, ct);
        public Task<Dictionary<long, (int Unlocked, int Total, double Percent)>> GetCardSummariesAsync(CancellationToken ct = default) => inner.GetCardSummariesAsync(ct);
        public Task<IReadOnlyList<AchievementTitleHistoryItem>> GetTitleHistoryAsync(string? provider = null, string mode = AchievementMode.Default, CancellationToken ct = default) => inner.GetTitleHistoryAsync(provider, mode, ct);
    }
}
