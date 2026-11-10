using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

internal static partial class Program
{
    private const string OneLibrary = "{\"records\":[{\"namespace\":\"ns\",\"catalogItemId\":\"cat\",\"appName\":\"app\"}],\"responseMetadata\":{}}";
    private static EpicApiOptions FastOptions => new(){RetryBaseDelay=TimeSpan.Zero};

    private static async Task RunResilienceChecksAsync()
    {
        var brokenRequests=0;
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>{brokenRequests++;throw new IOException("access-test");})),FastOptions))
            await RejectAsync(()=>api.GetLibraryAsync(TestSession()),EpicFailure.Service);
        Check(brokenRequests==3,"Lectura de red interrumpida se reintenta como fallo de servicio");
        var requests=0;
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,n)=>{requests++;return n<3?new(HttpStatusCode.ServiceUnavailable):Json(OneLibrary);})),FastOptions))
            Check((await api.GetLibraryAsync(TestSession())).Count==1 && requests==3,"GET transitorio se reintenta de forma acotada");
        requests=0;
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>{requests++;return new(HttpStatusCode.Forbidden);})),FastOptions))
            await RejectAsync(()=>api.GetLibraryAsync(TestSession()),EpicFailure.Permission);
        Check(requests==1,"No reintenta permisos permanentes");
        requests=0;
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>{requests++;return new(HttpStatusCode.ServiceUnavailable);})),FastOptions))
            await RejectAsync(()=>api.ExchangeCodeAsync("abcdefghijklmnop"),EpicFailure.Service);
        Check(requests==1,"No repite canje de código de un solo uso");
        requests=0;
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,n)=>
        {
            requests++; if(n>1)return Json(OneLibrary);
            var response=new HttpResponseMessage(HttpStatusCode.TooManyRequests); response.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.Zero); return response;
        })),FastOptions)) Check((await api.GetLibraryAsync(TestSession())).Count==1 && requests==2,"Retry-After y recuperación de límite temporal");
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>
        {var response=new HttpResponseMessage(HttpStatusCode.TooManyRequests);response.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));return response;})),FastOptions))
            await RejectAsync(()=>api.GetLibraryAsync(TestSession()),EpicFailure.RateLimited);
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json(OneLibrary))),new(){MaxResponseBytes=16,RetryBaseDelay=TimeSpan.Zero}))
            await RejectAsync(()=>api.GetLibraryAsync(TestSession()),EpicFailure.Protocol);
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("{\"records\":[],\"responseMetadata\":{\"nextCursor\":123}}"))),FastOptions))
            await RejectAsync(()=>api.GetLibraryAsync(TestSession()),EpicFailure.Protocol);
        using(var cancellation=new CancellationTokenSource(TimeSpan.FromMilliseconds(30)))
        using(var api=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>new(HttpStatusCode.ServiceUnavailable)))))
        {
            try{await api.GetLibraryAsync(TestSession(),ct:cancellation.Token);throw new Exception("No se canceló la espera");}
            catch(OperationCanceledException){Check(true,"La cancelación interrumpe el reintento");}
        }
        using(var library=new TemporaryLibrary())
        {
            await library.Store.InitializeAsync();
            var renewals=0;
            using var api=new EpicApiClient(new HttpClient(new FakeHandler((request,_)=>
            {
                if(request.RequestUri!.AbsolutePath.EndsWith("/account/api/oauth/token",StringComparison.Ordinal))
                {
                    renewals++;return Json("{\"account_id\":\"account-test\",\"access_token\":\"new-access\",\"refresh_token\":\"new-refresh\",\"expires_at\":\"2050-01-01T00:00:00Z\"}");
                }
                if(request.Method==HttpMethod.Post)
                    return Json("{\"data\":{\"Product\":{\"sandbox\":{\"configuration\":{\"tags\":[]}}}}}");
                if(request.RequestUri!.AbsolutePath.EndsWith("/items") && !request.RequestUri.AbsolutePath.Contains("/bulk/"))
                    return request.Headers.Authorization?.Parameter=="access-test"?new(HttpStatusCode.Unauthorized):Json(OneLibrary);
                if(request.RequestUri.AbsolutePath.Contains("/bulk/"))return Json("{\"cat\":{\"title\":\"Game\",\"categories\":[{\"path\":\"applications\"}]}}");
                return Json("[]");
            })),FastOptions);
            var sessions=new EpicSessionManager(api,new(library.Store)); await sessions.SaveAsync(TestSession());
            using var sync=new EpicLibrarySyncService(api,sessions,library.Store,new EmptyEpicScanner());
            var report=await sync.SyncAsync(false);
            Check(renewals==1 && report.Added==1,$"401 renueva una vez y repite inventario · renovaciones {renewals} · añadidos {report.Added}");
            Check(report.PlaytimeUnavailable==1,"Contador ausente se distingue de error");
            Check((await library.Store.GetEpicSessionAsync())?.Account.DisplayName=="Cuenta de prueba","Renovación conserva nombre de cuenta");
            var vault=new EpicSessionStore(library.Store);
            Check((await vault.LoadAsync())?.RefreshToken=="new-refresh","Persiste rotación antes de continuar");
            var log=await File.ReadAllTextAsync(Path.Combine(library.Root,"Logs","epic.log"));
            Check(log.Contains("Completed") && !log.Contains("access-test") && !log.Contains("new-refresh") && !log.Contains("account-test"),"Diagnóstico sin credenciales ni identidad");
            await sessions.SaveAsync(TestSession()); renewals=0;
            await Task.WhenAll(Enumerable.Range(0,6).Select(_=>sessions.GetValidAsync(true,rejectedAccessToken:"access-test")));
            Check(renewals==1,"Renovación concurrente se realiza una vez");
            using var steamApi=new SteamWebApiClient();
            var vm=new MainViewModel(library.Store,new(library.Store),new(library.Store,steamApi),new(library.Store),library.DatabasePath);
            await vm.LoadAsync();
            var epic=vm.Games.Single().Copies.Single(); vm.SelectedGameCopy=epic;
            Check(vm.Games.Single().PlaytimeLabel==LocalizationService.Translate("Horas sin datos"),"No presenta una sesión desconocida como cero ni como nunca jugada");
            Check(vm.IsEpicInstallAction && vm.SelectedLaunchLabel==LocalizationService.Translate("Descargar con LauncherLess"),"Copia Epic propia no instalada ofrece la descarga integrada");
            var installed=epic with{InstallState="Installed",WorkingDirectory=library.Root}; vm.SelectedGameCopy=installed;
            Check(!vm.IsEpicInstallAction && vm.SelectedLaunchLabel==LocalizationService.Translate("Jugar"),"Copia instalada ofrece jugar");
            vm.Dispose();
            await library.Store.ReconcileEpicInstallationsAsync(new([new("Epic","app","Game","com.epicgames.launcher://apps/app","",library.Root)],true));
            await library.Store.ReconcileEpicInstallationsAsync(new([],false,1));
            Check((await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single().Copies.Single().IsInstalled,"Escaneo incompleto no invalida instalación");
            await library.Store.ReconcileEpicInstallationsAsync(new([],true));
            Check(!(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single().Copies.Single().IsInstalled,"Escaneo completo detecta desinstalación");
        }
        using(var library=new TemporaryLibrary())
        {
            await library.Store.InitializeAsync();
            using var api=new EpicApiClient(new HttpClient(new FakeHandler((request,_)=> request.RequestUri!.Query.Contains("cursor=")?new(HttpStatusCode.ServiceUnavailable):Json("{\"records\":[{\"namespace\":\"ns\",\"catalogItemId\":\"cat\",\"appName\":\"app\"}],\"responseMetadata\":{\"nextCursor\":\"more\"}}"))),FastOptions);
            var sessions=new EpicSessionManager(api,new(library.Store));await sessions.SaveAsync(TestSession());
            using var sync=new EpicLibrarySyncService(api,sessions,library.Store,new EmptyEpicScanner());
            await RejectAsync(()=>sync.SyncAsync(false),EpicFailure.Service);
            Check(!sync.LastInventoryCommitted && (await library.Store.GetProfileAsync()).GamesTotal==0,"Fallo de página no publica inventario parcial");
        }
        using(var newer=new TemporaryLibrary())
        {
            await newer.SqlAsync($"PRAGMA user_version={DatabaseMigrations.CurrentVersion + 1};");
            try{await newer.Store.InitializeAsync();throw new Exception("Se permitió esquema futuro");}catch(InvalidOperationException){Check(await newer.ScalarAsync("PRAGMA user_version;")==DatabaseMigrations.CurrentVersion + 1,"No degrada esquema futuro");}
        }
        using(var cancelled=new TemporaryLibrary())
        {
            await cancelled.Store.InitializeAsync();
            using var api=new EpicApiClient(new HttpClient(new FakeHandler((request,_)=>request.RequestUri!.AbsolutePath.Contains("/bulk/")
                ?Json("{\"cat\":{\"title\":\"Game\",\"categories\":[{\"path\":\"applications\"}]}}")
                :Json(OneLibrary))),FastOptions);
            var sessions=new EpicSessionManager(api,new(cancelled.Store));await sessions.SaveAsync(TestSession());
            using var sync=new EpicLibrarySyncService(api,sessions,cancelled.Store,new EmptyEpicScanner());
            using var cancellation=new CancellationTokenSource();
            var progress=new InlineProgress(message=>{if(message.StartsWith("Guardando la biblioteca"))cancellation.Cancel();});
            try{await sync.SyncAsync(false,progress,cancellation.Token);throw new Exception("Se ignoró cancelar antes de guardar");}
            catch(OperationCanceledException){Check(!sync.LastInventoryCommitted && (await cancelled.Store.GetProfileAsync()).GamesTotal==0,"Cancelación previa no publica cambios parciales");}
        }
        using(var busy=new TemporaryLibrary())
        {
            await busy.Store.InitializeAsync();
            var entered=new TaskCompletionSource();
            using var api=new EpicApiClient(new HttpClient(new BlockingHandler(entered)),FastOptions);
            var sessions=new EpicSessionManager(api,new(busy.Store));await sessions.SaveAsync(TestSession());
            using var sync=new EpicLibrarySyncService(api,sessions,busy.Store,new EmptyEpicScanner());
            using var cancellation=new CancellationTokenSource();
            var first=sync.SyncAsync(false,ct:cancellation.Token);await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try{await sync.SyncAsync(false);throw new Exception("Se permitió una sincronización simultánea");}catch(InvalidOperationException){Check(true,"Impide sincronizaciones simultáneas");}
            cancellation.Cancel();try{await first;}catch(OperationCanceledException){Check(true,"Libera la operación cancelada");}
        }
        using(var concurrent=new TemporaryLibrary())
        {
            await concurrent.SqlAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Fixtures","v2.sql")));
            await Task.WhenAll(concurrent.Store.InitializeAsync(),new LibraryStore(concurrent.DatabasePath).InitializeAsync());
                Check(await concurrent.ScalarAsync("PRAGMA user_version;")==LauncherLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion && Directory.GetFiles(Path.Combine(concurrent.Root,"Backups")).Length==1,"Inicializaciones concurrentes migran una vez");
        }
        using(var broken=new TemporaryLibrary())
        {
            await broken.SqlAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Fixtures","v2.sql")));
            await broken.SqlAsync("ALTER TABLE GameCopies ADD COLUMN ManagedBy TEXT;");
            try{await broken.Store.InitializeAsync();throw new Exception("No se rechazó migración incompatible");}catch(Microsoft.Data.Sqlite.SqliteException)
            {
                Check(await broken.ScalarAsync("PRAGMA user_version;")==2 && await broken.ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('GameCopies') WHERE name='ProviderNamespace';")==0,"Fallo de DDL revierte migración entera");
            }
        }
    }

    private sealed class EmptyEpicScanner:IEpicInstalledGameScanner { public EpicInstalledScan Scan()=>new([],true); }
    private sealed class InlineProgress(Action<string> report):IProgress<string>{public void Report(string value)=>report(value);}
    private sealed class BlockingHandler(TaskCompletionSource entered):HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {entered.TrySetResult();await Task.Delay(Timeout.Infinite,ct);return Json(OneLibrary);}
    }
}
