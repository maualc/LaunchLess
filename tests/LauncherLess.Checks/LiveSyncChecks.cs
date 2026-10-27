using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunLiveSyncCopyAsync(bool prepareRender=false)
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");
        var pending = Path.Combine(data,"Epic","pending-session.bin");
        if (!File.Exists(pending)) throw new EpicApiException(EpicFailure.Authentication,"Completa primero la ventana de comprobación de Epic.");
        using var library = new TemporaryLibrary();
        await using (var original = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=Path.Combine(data,"library.db"),Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString()))
        await using (var destination = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            await original.OpenAsync(); await destination.OpenAsync(); original.BackupDatabase(destination);
        }
        await library.Store.InitializeAsync();
        var originalGames=(await library.Store.GetProfileAsync()).GamesTotal;
        var originalSteam=await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam';");
        using var api=new EpicApiClient();
        var sessions=new EpicSessionManager(api,new EpicSessionStore(library.Store));
        await sessions.SaveAsync(EpicSessionProtector.Unprotect(await File.ReadAllBytesAsync(pending)));
        var session=await sessions.GetValidAsync();
        await SavePendingAsync(pending,session);
        using var cache=new EpicCatalogCache(Path.Combine(data,"Media","Epic"));
        using var sync=new EpicLibrarySyncService(api,sessions,library.Store,cache:cache);
        try
        {
            var report=await sync.SyncAsync(false,new Progress<string>(Console.WriteLine));
            var profile=await library.Store.GetProfileAsync();
            var copiesBefore=await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;");
            var repeat=await sync.SyncAsync(false);
            if((await library.Store.GetProfileAsync()).GamesTotal!=profile.GamesTotal || await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;")!=copiesBefore || repeat.Added!=0)throw new Exception("La sincronización repetida duplicó juegos");
            var unchangedSteam=await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam';");
            if(unchangedSteam!=originalSteam)throw new Exception("Se alteraron las copias de Steam");
            var result=new { Success=true,VerifiedAtUtc=DateTimeOffset.UtcNow,OriginalGames=originalGames,FinalGames=profile.GamesTotal,
                EpicCopies=await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Epic';"),PreservedSteamCopies=unchangedSteam,
                report.TotalItems,report.Added,report.Updated,report.Linked,report.Installed,report.Excluded,report.Pending,report.PlaytimeUpdated,report.MediaUpdated,report.EnrichmentPending,report.PlaytimeUnavailable,RepeatIdempotent=true };
            await File.WriteAllTextAsync("artifacts/epic-live-sync-validation.json",JsonSerializer.Serialize(result));
            Console.WriteLine(JsonSerializer.Serialize(result));
            if(prepareRender)
            {
                Directory.CreateDirectory("artifacts/epic-ui");
                await library.Store.SetPreferenceAsync("appearance","Oscuro");
                await using var original=new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
                await using var destination=new SqliteConnection("Data Source=artifacts/epic-ui/library.db;Pooling=False");
                await original.OpenAsync();await destination.OpenAsync();original.BackupDatabase(destination);
            }
        }
        finally { await SavePendingAsync(pending,await sessions.GetValidAsync()); }
    }

    private static async Task SavePendingAsync(string path,EpicSession session)
    {
        await File.WriteAllBytesAsync(path+".tmp",EpicSessionProtector.Protect(session));
        File.Move(path+".tmp",path,true);
    }
}
