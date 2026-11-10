using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services.Media;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task RunMediaChecksAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var original = Path.Combine(library.Root, "personal.png");
        await WritePngAsync(original);
        var storageRoot = Path.Combine(library.Root, "managed-media");
        var storage = new MediaFileStore(new MediaStorageOptions(storageRoot, 1024 * 1024, 1024 * 1024));
        var reference = await storage.ImportLocalAsync(original, GameMediaKind.PersonalScreenshot, MediaStorageKind.ExternalReference);
        var managed = await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        var repeated = await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        Check(reference.LocalPath == original && File.Exists(original), "La referencia personal conserva su archivo original");
        Check(managed.LocalPath == repeated.LocalPath && managed.ContentHash == repeated.ContentHash && File.Exists(managed.LocalPath),
            "Las copias gestionadas se publican por hash y reutilizan el archivo");
        var thumbnail = await storage.GetThumbnailAsync(reference, 32);
        using (var thumbnailStream = File.OpenRead(thumbnail))
        {
            var frame = BitmapDecoder.Create(thumbnailStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Check(frame.PixelWidth <= 32 && frame.PixelHeight <= 32 && File.Exists(original),
                "La miniatura se genera al tamaño solicitado sin modificar el original");
        }
        Check(await storage.GetThumbnailAsync(reference, 32) == thumbnail, "La miniatura se reutiliza por contenido y tamaño");
        var limited = new MediaFileStore(new MediaStorageOptions(Path.Combine(library.Root, "limited-media"), 1024 * 1024, 1));
        try { await limited.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se ignoró la cuota"); }
        catch (IOException) { Check(true, "La cuota impide publicar archivos sin espacio permitido"); }
        Check(Directory.GetFiles(Path.Combine(library.Root, "limited-media", "Temporary")).Length == 0, "El fallo de cuota limpia el archivo temporal");
        var brokenImage = Path.Combine(library.Root, "broken.png"); await File.WriteAllTextAsync(brokenImage, "not an image");
        try { await storage.ImportLocalAsync(brokenImage, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed); throw new Exception("Se aceptó un archivo corrupto"); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or System.IO.FileFormatException)
        { Check(true, "La importación rechaza imágenes corruptas"); }
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await storage.ImportLocalAsync(original, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed, cancelled.Token); throw new Exception("Se ignoró la cancelación"); }
            catch (OperationCanceledException) { Check(true, "La importación admite cancelación"); }
        }
        var candidate = new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Fixture", "product", "image", new Uri("https://cdn.test/image.png"), 0);
        using (var download = new MediaDownloadService(storage, ["cdn.test"], new FakeHandler((request, _) =>
        {
            Check(request.Headers.Authorization is null, "La descarga no envía credenciales de tiendas");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(original)) };
        })))
        {
            var downloaded = await download.PrepareAsync(candidate, CancellationToken.None);
            Check(downloaded.LocalPath == managed.LocalPath && downloaded.SourceUri is null, "La descarga valida y reutiliza el contenido sin guardar URL temporal");
        }
        using (var redirect = new MediaDownloadService(storage, ["cdn.test"], new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://outside.test/image.png") } })))
        {
            try { await redirect.PrepareAsync(candidate, CancellationToken.None); throw new Exception("Se aceptó una redirección externa"); }
            catch (InvalidDataException) { Check(true, "La descarga rechaza redirecciones fuera de la lista autorizada"); }
        }
        using (var cancelTransfer = new CancellationTokenSource())
        using (var download = new MediaDownloadService(storage, ["cdn.test"], new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancelOnReadStream(cancelTransfer)) })))
        {
            try { await download.PrepareAsync(candidate, cancelTransfer.Token); throw new Exception("Se ignoró la cancelación durante la descarga"); }
            catch (OperationCanceledException) { Check(true, "La cancelación interrumpe una transferencia en curso"); }
        }
        Check(Directory.GetFiles(Path.Combine(storageRoot, "Temporary")).Length == 0, "La transferencia cancelada limpia sus archivos temporales");
        var session = TestSession(); var vault = new EpicSessionStore(library.Store); await vault.SaveAsync(session);
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Shared','Windows','steam://rungameid/1','2026-01-01T00:00:00Z'); INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(1,'Steam','1','steam://rungameid/1',300);");
        var item = new EpicLibraryItem("ns","cat","app","PUBLIC",null);
        var owned = new EpicOwnedGame(item,"Shared",null);
        var snapshot = new EpicLibrarySnapshot(session.AccountId,[item],[owned],new([],true),0,0);
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        var imported = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        Check(imported.Count == 2, "Las copias de tiendas distintas se conservan separadas hasta agruparlas");
        await library.Store.MergeGamesAsync(1, imported.Single(g => g.Copies.Any(c => c.Store == "Epic")).Id);
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,new Dictionary<string,long>{{"app",900}},[]);
        var game = (await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.PlaytimeSeconds == 1200, "Suma contadores Steam y Epic");
        await library.Store.ApplyEpicSnapshotAsync(snapshot);
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,new Dictionary<string,long>{{"app",900}},[]);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds == 1200, "Sincronización repetida no suma dos veces");
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,null,[]);
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.PlaytimeSeconds==1200 && game.Copies.Single(c=>c.Store=="Epic").PlaytimeState=="Stale", "Fallo de horas conserva contador conocido");
        await vault.SaveAsync(TestSession("account-two"));
        await library.Store.ApplyEpicSnapshotAsync(snapshot with { AccountId="account-two" });
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==300, "Cuenta nueva no hereda contador Epic ajeno");
        await library.Store.ApplyEpicEnrichmentAsync("account-two",new Dictionary<string,long>{{"app",100}},[]);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==400, "Contador de cuenta actual");
        await vault.SaveAsync(session); await library.Store.ApplyEpicSnapshotAsync(snapshot);
        Check((await library.Store.GetProfileAsync()).PlaytimeSeconds==1200, "Volver a cuenta anterior restaura sus horas");
        Check((await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single().LastPlayedLabel==LocalizationService.Translate("Última partida no disponible"), "Sin fecha no afirma que nunca se ha jugado");

        var png=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==");
        var requests=0;
        using var http=new HttpClient(new FakeHandler((request,_)=>
        {
            Check(request.Headers.Authorization is null,"Medios sin credenciales de cuenta"); requests++;
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(png)};
        }));
        using var cache=new EpicCatalogCache(Path.Combine(library.Root,"media"),http);
        var catalog=new EpicCatalogItem("Shared",["applications"],false,null,[new("DieselGameBoxTall","https://images.test/cover.png"),new("OfferImageWide","https://images.test/background.png")]);
        var media=await cache.GetMediaAsync(owned with { Catalog=catalog },CancellationToken.None);
        Check(media.CoverPath is not null && media.BackgroundPath is not null && File.Exists(media.CoverPath),"Medios validados y guardados");
        var before=requests; await cache.GetMediaAsync(owned with { Catalog=catalog },CancellationToken.None);
        Check(requests==before,"Caché evita descargas repetidas");
        await library.Store.ApplyEpicEnrichmentAsync(session.AccountId,null,[media]);
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.ArtworkSource==media.CoverPath && game.HeroArtworkSource==media.BackgroundPath,"Biblioteca y cabecera usan medios Epic");
        await library.SqlAsync("UPDATE Games SET CoverPath='manual-cover.png' WHERE Id=1;");
        game=(await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single();
        Check(game.ArtworkSource=="manual-cover.png" && game.HeroArtworkSource==media.BackgroundPath,"El fondo panorámico no se sustituye por cubierta manual");
        using var badHttp=new HttpClient(new FakeHandler((_,_)=>new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("<html>not an image</html>")}));
        using var badCache=new EpicCatalogCache(Path.Combine(library.Root,"bad-media"),badHttp);
        Check((await badCache.GetMediaAsync(owned with{Catalog=catalog},CancellationToken.None)).CoverPath is null,"Rechaza HTML como imagen");
        using var clockApi=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"accountId\":\"account-test\",\"artifactId\":\"app\",\"totalTime\":900}]"))));
        Check((await clockApi.GetPlaytimeAsync(session))["app"]==900,"Lee segundos por artefacto");
        using var negative=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"artifactId\":\"app\",\"totalTime\":-1}]"))));
        await RejectAsync(()=>negative.GetPlaytimeAsync(session),EpicFailure.Protocol);
        using var wrongAccount=new EpicApiClient(new HttpClient(new FakeHandler((_,_)=>Json("[{\"accountId\":\"wrong\",\"artifactId\":\"app\",\"totalTime\":900}]"))));
        await RejectAsync(()=>wrongAccount.GetPlaytimeAsync(session),EpicFailure.Protocol);
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel(); buffer.Span[0] = 42; return ValueTask.FromResult(1);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
