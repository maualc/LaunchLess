using System.IO;
using System.Net.Http;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Friends;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    // A manual check of the friends of the connected accounts of the active profile, against the real services. It works on a copy
    // of the profile's library (the installed app keeps its own) and prints counts and states only: no names, ids or tokens. An
    // expired Steam web access is renewed from the saved Steam sign-in, as the app does; Epic is never renewed here, since a
    // renewed Epic token would replace the one the installed app holds.
    private static int RunFriendsLiveChecks()
    {
        System.Windows.Application? app = null;
        try
        {
            app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var task = CheckFriendsLiveAsync();
            while (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.GetType().Name + ": " + error.Message); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckFriendsLiveAsync()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess");
        if (!File.Exists(Path.Combine(root, "profiles.db")))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");
        string active;
        await using (var registry = new SqliteConnection($"Data Source={Path.Combine(root, "profiles.db")};Mode=ReadOnly;Pooling=False"))
        {
            await registry.OpenAsync();
            await using var command = registry.CreateCommand();
            command.CommandText = "SELECT Value FROM Preferences WHERE Key=$key;";
            command.Parameters.AddWithValue("$key", LibraryStore.ActiveLocalProfilePreference);
            active = (string?)await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("No active profile.");
        }
        var temp = Path.Combine(Path.GetTempPath(), "LaunchLessFriendsLive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var copy = Path.Combine(temp, "library.db");
            await using (var source = new SqliteConnection($"Data Source={Path.Combine(root, "profiles", active, "library.db")};Mode=ReadOnly;Pooling=False"))
            await using (var target = new SqliteConnection($"Data Source={copy};Pooling=False"))
            {
                await source.OpenAsync();
                await target.OpenAsync();
                source.BackupDatabase(target);
            }
            var store = new LibraryStore(copy);
            await store.InitializeAsync();

            // Steam, with the session or key the app saved; no renewal
            using var steamApi = new SteamWebApiClient();
            var host = new System.Windows.Window { Width = 1, Height = 1, ShowInTaskbar = false, WindowStyle = System.Windows.WindowStyle.None };
            var handle = new System.Windows.Interop.WindowInteropHelper(host).EnsureHandle();
            var reader = new SavedStoreSessionReader(() => handle, Path.Combine(root, "profiles", active, "WebProfiles"));
            Func<SteamWebSessionCandidate, CancellationToken, Task<SteamWebSessionValidation>> renew = (candidate, ct) => reader.RenewSteamAsync(candidate, steamApi, ct);
            var steam = new SteamFriendSource(steamApi, new SteamWebSessionStore(store), new SteamCredentialStore(store), () => renew);
            var method = await store.GetPreferenceAsync("steam.libraryAuth.method") ?? "none";
            // step by step first: which call answers, with codes only
            var saved = await new SteamWebSessionStore(store).GetAsync();
            if (saved is not null)
            {
                string token = saved.AuthorizationToken;
                await Attempt("Steam list (saved web access)", async () => (await steamApi.GetFriendListAsync(token, null, saved.AccountId)).Count + " friends");
                await Attempt("Steam renewal", async () => { var renewed = await renew(saved, CancellationToken.None); token = renewed.Candidate.AuthorizationToken; return "renewed"; });
                await Attempt("Steam list (renewed web access)", async () => (await steamApi.GetFriendListAsync(token, null, saved.AccountId)).Count + " friends");
                await Attempt("Steam summaries (renewed web access)", async () =>
                {
                    var ids = (await steamApi.GetFriendListAsync(token, null, saved.AccountId)).Select(entry => entry.SteamId).ToArray();
                    var summaries = await steamApi.GetPlayerSummariesAsync(token, null, ids);
                    return summaries.Count + " profiles";
                });
            }
            var steamFull = await steam.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Report("Steam (" + method + ")", steamFull);
            if (steamFull.State == FriendListState.Complete) await store.ApplyFriendListAsync("Steam", steamFull.OwnerAccountId!, steamFull.Friends);
            Report("Steam states only", await steam.ReadAsync(FriendReadMode.Presence,
                (await store.GetFriendPeopleAsync()).SelectMany(person => person.Accounts).ToArray(), CancellationToken.None));

            if (steamFull.State == FriendListState.Complete)
            {
                using var pictures = new HttpClient();
                var cache = new FriendAvatarCache(Path.Combine(temp, "Friends"), pictures);
                var downloaded = 0;
                foreach (var url in steamFull.Friends.Select(friend => friend.AvatarUrl).Where(url => url is not null).Take(3))
                    if (await cache.EnsureAsync(url, CancellationToken.None) is not null) downloaded++;
                Console.WriteLine($"Steam pictures downloaded: {downloaded} of 3");
            }

            // GOG, with the access of its saved sign-in
            if (await store.GetStorefrontAccountAsync("GOG") is not { } gogAccount) Console.WriteLine("GOG: not connected");
            else
            {
                using var sessions = new LaunchLess.Desktop.Services.Storefronts.StorefrontSessionManager(store);
                var gogProfile = (await sessions.GetAsync("GOG")).ProfileId;
                using var gogHttp = new HttpClient();
                var gog = new GogFriendSource(ct => reader.ReadGogWebAccessAsync(gogAccount.AccountId, ct, gogProfile)!, gogHttp);
                Report("GOG", await gog.ReadAsync(FriendReadMode.Full, [], CancellationToken.None));
            }

            // EA, with the access of its saved sign-in
            if (await store.GetStorefrontAccountAsync("EA") is not { } eaAccount) Console.WriteLine("EA: not connected");
            else
            {
                using var eaHttp = new HttpClient();
                var ea = new EaFriendSource(ct => reader.ReadEaWebAccessAsync(eaAccount.AccountId, ct)!, eaHttp);
                Report("EA", await ea.ReadAsync(FriendReadMode.Full, [], CancellationToken.None));
            }

            // Ubisoft Connect, with the saved web session
            if (await store.GetStorefrontAccountAsync("Ubisoft") is not { } ubiAccount) Console.WriteLine("Ubisoft: not connected");
            else
            {
                using var ubiHttp = new HttpClient();
                var ubi = new UbisoftFriendSource(ct => reader.ReadUbisoftSessionAsync(ubiAccount.AccountId, ct)!, ubiHttp);
                Report("Ubisoft", await ubi.ReadAsync(FriendReadMode.Full, [], CancellationToken.None));
            }

            // Epic, only while the saved access is still valid
            using var epicApi = new EpicApiClient();
            var session = await new EpicSessionStore(store).LoadAsync();
            if (session is null) Console.WriteLine("Epic: not connected");
            else if (session.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(1)) Console.WriteLine("Epic: saved access expired (not renewed here)");
            else
            {
                await Attempt("Epic friends", async () => (await epicApi.GetFriendsAsync(session)).Count + " friends");
                var friends = await epicApi.GetFriendsAsync(session);
                await Attempt("Epic names", async () =>
                {
                    var names = await epicApi.GetAccountNamesAsync(session, friends.Select(friend => friend.AccountId).ToArray());
                    return names.Count + " names, " + names.Values.Count(value => value.Avatar is not null) + " pictures of linked accounts";
                });
                await Attempt("Epic presence", async () =>
                {
                    var states = await epicApi.GetFriendPresenceAsync(session);
                    return states.Count + " states: " + string.Join(", ", states.GroupBy(state => EpicFriendSource.ToPresence(state, null).Availability).Select(group => group.Key + " " + group.Count()))
                        + ", " + states.Count(state => state.GameTitle is not null) + " with a game";
                });
                await Attempt("Epic last online", async () => (await epicApi.GetFriendLastOnlineAsync(session)).Count + " dates");
            }
            Console.WriteLine("Xbox, PlayStation, Rockstar: sign in from Settings › Friends to read them.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void Report(string name, FriendSourceResult result)
    {
        Console.WriteLine($"{name}: {result.State}" + (result.State == FriendListState.Complete
            ? $", {result.Friends.Count} friends, {result.Friends.Count(friend => friend.AvatarUrl is not null)} pictures, states: "
              + string.Join(", ", result.Presence.GroupBy(state => state.Availability).Select(group => group.Key + " " + group.Count()))
              + $", {result.Presence.Count(state => state.GameTitle is not null)} with a game"
            : ""));
    }

    private static async Task Attempt(string name, Func<Task<string>> read)
    {
        try { Console.WriteLine(name + ": " + await read()); }
        catch (Exception error) { Console.WriteLine(name + ": " + error.GetType().Name + (error is LaunchLess.Desktop.Models.Epic.EpicApiException epic ? " " + epic.Failure : "") + (error is HttpRequestException http ? " HTTP " + (int?)http.StatusCode : "") + " " + error.Message); }
    }
}
