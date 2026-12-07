using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop;
using System.IO;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task RunMetadataChecksAsync()
    {
        const string inlineMarkup = """
            <p>Before</p><img src="https://shared.akamai.steamstatic.com/example.avif" width="616" onerror="bad()">
            <video autoplay poster="https://shared.fastly.steamstatic.com/example.webp"><source src="https://shared.fastly.steamstatic.com/example.webm"></video>
            <script>bad()</script><img src="https://example.com/untrusted"><p>After</p>
            """;
        var posters = SteamDescriptionMarkup.Build(inlineMarkup, videos: false);
        Check(posters.IndexOf("Before", StringComparison.Ordinal) < posters.IndexOf("example.avif", StringComparison.Ordinal)
            && posters.IndexOf("example.avif", StringComparison.Ordinal) < posters.IndexOf("example.webp", StringComparison.Ordinal)
            && posters.IndexOf("example.webp", StringComparison.Ordinal) < posters.IndexOf("After", StringComparison.Ordinal)
            && !posters.Contains("bad()", StringComparison.Ordinal) && !posters.Contains("example.com", StringComparison.Ordinal)
            && !posters.Contains("width=", StringComparison.Ordinal),
            "La ficha mantiene el orden de texto e imagenes de Steam y descarta contenido no permitido");
        var clips = SteamDescriptionMarkup.Build(inlineMarkup, videos: true);
        Check(clips.Contains("autoplay muted loop playsinline", StringComparison.Ordinal)
            && clips.Contains("disablepictureinpicture", StringComparison.Ordinal)
            && clips.Contains("example.webm", StringComparison.Ordinal)
            && !clips.Contains("controls", StringComparison.Ordinal),
            "La ficha reproduce los clips en bucle silencioso sin controles de reproductor");
        var extraMarkup = SteamDescriptionMarkup.Build(
            """<p><img data-src="https://clan.akamai.steamstatic.com/images/banner.webp"><span class="bb_strike">cash</span></p>""",
            videos: true);
        Check(extraMarkup.Contains("https://clan.akamai.steamstatic.com/images/banner.webp", StringComparison.Ordinal)
            && extraMarkup.Contains("<s>cash</s>", StringComparison.Ordinal),
            "La ficha admite imágenes diferidas de Steam CDN y texto tachado bb_strike");
        Check(MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: true, isUserInitiated: false, isRedirected: false, "data:text/html;charset=utf-8;base64,PGh0bWw+")
            && MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: true, isUserInitiated: false, isRedirected: false, "about:blank")
            && !MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: false, isUserInitiated: false, isRedirected: false, "data:text/html;charset=utf-8;base64,PGh0bWw+")
            && !MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: true, isUserInitiated: true, isRedirected: false, "data:text/html;charset=utf-8;base64,PGh0bWw+")
            && !MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: true, isUserInitiated: false, isRedirected: true, "about:blank")
            && !MainWindow.ShouldAllowDescriptionNavigation(allowInitialDocument: true, isUserInitiated: false, isRedirected: false, "https://store.steampowered.com/")
            && MainWindow.IsTrustedDescriptionMessageSource("about:blank")
            && MainWindow.IsTrustedDescriptionMessageSource("data:text/html;charset=utf-8;base64,PGh0bWw+")
            && !MainWindow.IsTrustedDescriptionMessageSource("https://store.steampowered.com/"),
            "El visor de descripción de Steam permite solo la carga inicial de NavigateToString y bloquea el resto de navegaciones");
        using var playtime = System.Text.Json.JsonDocument.Parse("""
            {"response":{"games":[{"appid":3241660,"playtime_forever":72},{"appid":570,"playtime_forever":0}]}}
            """);
        Check(SteamWebApiClient.ReadFriendPlaytime(playtime, 3241660) == 72
            && SteamWebApiClient.ReadFriendPlaytime(playtime, 570) == 0
            && SteamWebApiClient.ReadFriendPlaytime(playtime, 42) is null,
            "Steam distingue el tiempo comprobado del historial desconocido");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES('Sample game','Windows','sample.exe','2026-01-01T00:00:00Z');");
        var gameId = await library.ScalarAsync("SELECT Id FROM Games WHERE Title='Sample game';");
        var identity = await library.Store.GetMetadataLibraryIdentityAsync();

        var manual = new GameMetadataEdit(gameId,
            new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.UserRating] = new(MetadataChangeAction.Set, "8.5")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>());
        var firstPreview = await library.Store.CreateMetadataPreviewAsync([manual]);
        var firstSave = await library.Store.SaveMetadataPreviewItemAsync(firstPreview.Items[0], identity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(firstSave.State == MetadataApplyState.Applied, "Edición manual de metadatos aplicada");

        var remote = new GameMetadataEdit(gameId,
            new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.UserRating] = new(MetadataChangeAction.Set, "94", MetadataFieldSource.Igdb, "igdb-1"),
                [GameMetadataField.Description] = new(MetadataChangeAction.Set, "Una descripción de prueba.", MetadataFieldSource.Igdb, "igdb-1")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>());
        var remotePreview = await library.Store.CreateMetadataPreviewAsync([remote]);
        Check(remotePreview.Items[0].Fields.Single(field => field.Field == GameMetadataField.UserRating).Action == MetadataChangeAction.Keep,
            "La vista previa conserva la edición manual frente al proveedor");
        var remoteSave = await library.Store.SaveMetadataPreviewItemAsync(remotePreview.Items[0], identity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(remoteSave.State == MetadataApplyState.Applied, "Metadatos remotos completan campos sin edición manual");
        var snapshot = await library.Store.GetMetadataSnapshotAsync(gameId);
        Check(snapshot.GetValue(GameMetadataField.UserRating) == "8.5" && snapshot.Fields[GameMetadataField.UserRating].IsManualOverride,
            "Una actualización remota mantiene la valoración personal");
        Check(snapshot.GetValue(GameMetadataField.Description) == "Una descripción de prueba." && snapshot.Fields[GameMetadataField.Description].Source == MetadataFieldSource.Igdb,
            "Procedencia del valor remoto persistida");

        var oldPreview = await library.Store.CreateMetadataPreviewAsync([
            new GameMetadataEdit(gameId, new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.Genres] = new(MetadataChangeAction.Set, "Aventura; Rol")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>())
        ]);
        var ratingEdit = await library.Store.CreateMetadataPreviewAsync([
            new GameMetadataEdit(gameId, new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.UserRating] = new(MetadataChangeAction.Set, "9")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>())
        ]);
        await library.Store.SaveMetadataPreviewItemAsync(ratingEdit.Items[0], ratingEdit.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        var stale = await library.Store.SaveMetadataPreviewItemAsync(oldPreview.Items[0], oldPreview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(stale.State == MetadataApplyState.Conflict, "La revisión detecta una edición concurrente");

        var newIdentity = Guid.NewGuid().ToString("N");
        await library.Store.SetPreferenceAsync("metadata.libraryIdentity", newIdentity);
        var restoredConflict = await library.Store.SaveMetadataPreviewItemAsync(oldPreview.Items[0], oldPreview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(restoredConflict.State == MetadataApplyState.Conflict, "La identidad detecta restauración entre vista previa y aplicación");

        var credentials = new IgdbCredentialStore(library.Store);
        await credentials.SaveAsync("client-id-test", "secret-do-not-export");
        var protectedSecret = await library.Store.GetPreferenceAsync("metadata.igdb.clientSecret.protected");
        Check(!string.IsNullOrWhiteSpace(protectedSecret) && !protectedSecret.Contains("secret-do-not-export", StringComparison.Ordinal), "El secreto de IGDB se almacena cifrado con DPAPI");
        using (var readCredentials = await credentials.GetAsync())
            Check(readCredentials is not null && new string(readCredentials.ClientSecret) == "secret-do-not-export", "Las credenciales DPAPI se recuperan para el usuario actual");

        var providerHandler = new MetadataFixtureHandler();
        using var providerHttp = new HttpClient(providerHandler);
        using var provider = new IgdbMetadataProvider(credentials, providerHttp);
        var query = new MetadataSearchQuery("Sample game", "Windows", 2020);
        var matches = await provider.SearchAsync(query);
        Check(matches.Count == 1 && matches[0].ExternalId == "101" && matches[0].Title == "Sample game" && matches[0].ReleaseDate?.Year == 2020,
            "IGDB convierte la identidad numérica en texto y normaliza título, plataforma y fecha");
        Check(matches[0].Images.ContainsKey(MetadataImageRole.Cover) && matches[0].Fields[GameMetadataField.Developers] == "Studio Test",
            "IGDB normaliza imágenes y desarrolladoras");
        Check(matches[0].BackgroundImageCandidates.Count == 3
              && matches[0].Images[MetadataImageRole.Background] == matches[0].BackgroundImageCandidates[0],
            "IGDB conserva varios fondos como candidatos y el primero solo es una propuesta inicial");
        var coverOnlyGame = new Game(99, "Cover only", "Windows", "", "", "", "vertical-cover.png", "", false, false, 0, null, "");
        Check(coverOnlyGame.ArtworkSource == "vertical-cover.png" && !coverOnlyGame.HeroArtworkCandidates.Any(),
            "La portada vertical permanece en las tarjetas y no se usa como panorámica");
        var selectedPreviewUrl = "";
        var imageReview = new CandidateImageReview(MetadataImageRole.Background, "Fondo", "Sin imagen", false,
            [new CandidateImageOption("Fondo 1", "https://images.igdb.com/one.jpg"), new CandidateImageOption("Fondo 2", "https://images.igdb.com/two.jpg")],
            MetadataImagePresentation.Standard, () => { }, url => selectedPreviewUrl = url);
        Check(imageReview.IsBackgroundChooser && imageReview.SelectedBackgroundCandidate is null,
            "Varios fondos no quedan escogidos hasta que el usuario los revise");
        imageReview.SelectedBackgroundCandidate = imageReview.BackgroundCandidates[1];
        Check(imageReview.IsBackgroundChooser && selectedPreviewUrl.EndsWith("two.jpg", StringComparison.Ordinal),
            "El selector de fondos expone varias opciones y notifica cuál se revisa");
        var requestCount = providerHandler.RequestCount;
        await provider.SearchAsync(query);
        Check(providerHandler.RequestCount == requestCount, "La búsqueda repetida usa caché local en memoria");
        var screenshotContext = new MediaQueryContext("library", gameId, null, "IGDB", "101", 1);
        var screenshots = await provider.FindCandidatesAsync(screenshotContext, CancellationToken.None);
        Check(screenshots.Count == 6 && screenshots.All(candidate => candidate.Kind == GameMediaKind.PromotionalScreenshot
                && candidate.Provider == "IGDB" && candidate.ExternalProductId == "101"
                && candidate.SourceUri?.Host == "images.igdb.com" && candidate.SourceUri.AbsolutePath.Contains("t_screenshot_huge", StringComparison.Ordinal)),
            "IGDB expone hasta seis capturas del juego asociado y construye URL válida t_screenshot_huge, no de artworks");
        try
        {
            await provider.FindCandidatesAsync(screenshotContext with { ExternalProductId = "102" }, CancellationToken.None);
            throw new Exception("IGDB devolvió capturas de una identidad distinta");
        }
        catch (MetadataProviderException error)
        {
            Check(error.Failure == MetadataProviderFailure.InvalidResponse, "IGDB rechaza capturas que no pertenecen a la asociación confirmada");
        }

        var rateLimitHandler = new MetadataRateLimitHandler();
        using (var rateLimitHttp = new HttpClient(rateLimitHandler))
        using (var rateLimitProvider = new IgdbMetadataProvider(credentials, rateLimitHttp))
        {
            try
            {
                await rateLimitProvider.SearchAsync(new MetadataSearchQuery("Rate limited title"));
                throw new Exception("IGDB no informó del límite de solicitudes");
            }
            catch (MetadataProviderException exception)
            {
                Check(exception.Failure == MetadataProviderFailure.RateLimited && rateLimitHandler.RequestCount == 2,
                    "Un Retry-After largo se devuelve como límite sin reintentar antes del plazo indicado");
            }
        }

        var missingValueCandidate = new MetadataCandidate("IGDB", "empty-1", "Sample game", [], null,
            new Dictionary<GameMetadataField, string?> { [GameMetadataField.Description] = null },
            new Dictionary<MetadataImageRole, string?>());
        using var serviceImages = new MetadataImageStore(library.Root);
        var service = new GameMetadataService(library.Store, provider, serviceImages, new LibraryOperationGate(), credentials);
        var selectedBackgroundUrl = matches[0].BackgroundImageCandidates[2];
        var selectedBackgroundCandidate = matches[0] with
        {
            Images = new Dictionary<MetadataImageRole, string?>(matches[0].Images)
            {
                [MetadataImageRole.Background] = selectedBackgroundUrl
            }
        };
        var igdbPresentation = new MetadataImagePresentation(.62, .28, 1.4, .5);
        var selectedBackgroundPreview = await service.CreateCandidatePreviewAsync(gameId, selectedBackgroundCandidate, [], [MetadataImageRole.Background],
            new Dictionary<MetadataImageRole, MetadataImagePresentation> { [MetadataImageRole.Background] = igdbPresentation });
        Check(selectedBackgroundPreview.Items[0].Edit.Images[MetadataImageRole.Background].ProviderUrl == selectedBackgroundUrl,
            "La vista previa de IGDB conserva el fondo que seleccionó explícitamente el usuario");
        Check(selectedBackgroundPreview.Items[0].Edit.Images[MetadataImageRole.Background].Presentation == igdbPresentation,
            "El encuadre de la vista previa se aplicará junto con el fondo seleccionado");
        Check(new MetadataImagePresentation(0, 1, 3, .8).Validate().Zoom == 3,
            "El encuadre acepta los límites documentados");
        try
        {
            new MetadataImagePresentation(double.NaN, .5, 1, .35).Validate();
            throw new Exception("El encuadre aceptó valores no finitos");
        }
        catch (ArgumentOutOfRangeException)
        {
            Check(true, "El encuadre rechaza valores no finitos");
        }
        var emptyCandidatePreview = await service.CreateCandidatePreviewAsync(gameId, missingValueCandidate, [GameMetadataField.Description], []);
        Check(emptyCandidatePreview.Items[0].Edit.Fields.Count == 0,
            "Una respuesta remota vacía no crea una acción de vaciado ni borra valores existentes");
        var resetCandidate = new MetadataCandidate("IGDB", "101", "Sample game", ["PC (Microsoft Windows)"], null,
            new Dictionary<GameMetadataField, string?> { [GameMetadataField.UserRating] = "7.5", [GameMetadataField.Genres] = "Aventura" },
            new Dictionary<MetadataImageRole, string?>());
        var resetPreview = await service.CreateCandidatePreviewAsync(gameId, resetCandidate,
            [GameMetadataField.UserRating, GameMetadataField.Genres], []);
        Check(resetPreview.Items[0].Edit.Fields[GameMetadataField.Genres].ResetManualOverride
              && !resetPreview.Items[0].Edit.Fields.ContainsKey(GameMetadataField.UserRating),
            "La revisión deja elegir campos del candidato y reserva la valoración personal a la edición manual");
        var resetReport = await service.ApplyPreviewAsync(resetPreview);
        var resetSnapshot = await library.Store.GetMetadataSnapshotAsync(gameId);
        Check(resetReport.Applied == 1 && resetSnapshot.GetDisplayValue(GameMetadataField.Genres) == "Aventura"
              && resetSnapshot.GetValue(GameMetadataField.UserRating) == "9"
              && resetSnapshot.Fields[GameMetadataField.UserRating].IsManualOverride,
            "La acción explícita aplica el valor de IGDB y conserva la valoración personal");

        var retroCandidate = resetCandidate with
        {
            Provider = "ScreenScraper",
            Fields = new Dictionary<GameMetadataField, string?>
            {
                [GameMetadataField.Developers] = "Retro Studio",
                [GameMetadataField.Publishers] = "Editorial de prueba"
            }
        };
        service.SetExtraBuiltInProviders([new FixedMetadataCatalog(retroCandidate)]);
        var retroPreview = await service.CreateCandidatePreviewAsync(gameId, retroCandidate, [GameMetadataField.Developers], [],
            pinnedFields: new HashSet<GameMetadataField> { GameMetadataField.Developers });
        var retroReport = await service.ApplyPreviewAsync(retroPreview);
        var mixed = await library.Store.GetMetadataSnapshotAsync(gameId);
        Check(retroReport.Applied == 1 && mixed.Associations["IGDB"].ExternalId == "101" && mixed.Associations["ScreenScraper"].ExternalId == "101"
              && mixed.Fields[GameMetadataField.Genres].SourceLabel == "IGDB"
              && mixed.Fields[GameMetadataField.Developers] is { Source: MetadataFieldSource.ScreenScraper, PinnedProvider: "ScreenScraper" },
            "Dos fuentes pueden usar el mismo ID y conservan sus asociaciones, procedencia y fuente fijada");

        var rules = MetadataSourceRules.Empty();
        rules.Pc[nameof(GameMetadataField.Publishers)] = ["ScreenScraper", "IGDB"];
        await library.Store.SaveMetadataSourceRulesAsync(rules);
        var target = (await library.Store.GetGamesAsync("Sample game", "all", "")).Single();
        var undoPreview = await service.CreateSourceBatchPreviewAsync([target],
            new HashSet<string> { nameof(GameMetadataField.Publishers) }, fillOnly: true, progress: null, CancellationToken.None);
        var batchApplied = await service.ApplyPreviewAsync(undoPreview);
        var undoReport = await service.UndoSourceBatchAsync(undoPreview.Items[0].UndoBatchId!, undoPreview.LibraryIdentity, CancellationToken.None);
        Check(batchApplied.Applied == 1 && undoPreview.Items[0].Fields.Single().ProposedSource == "ScreenScraper"
              && undoReport.Applied == 1 && (await library.Store.GetMetadataSnapshotAsync(gameId)).GetValue(GameMetadataField.Publishers) is null,
            "El lote se prepara con la fuente preferida y deshacerlo repone el estado anterior");
        rules.Pc[nameof(GameMetadataField.Developers)] = ["Steam", "ScreenScraper", "IGDB"];
        await library.Store.SaveMetadataSourceRulesAsync(rules);
        var mismatchedPolicy = await library.Store.SaveMetadataPreviewItemAsync(undoPreview.Items[0],
            undoPreview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(mismatchedPolicy.State == MetadataApplyState.Conflict
              && mismatchedPolicy.Message?.Contains("prioridades", StringComparison.Ordinal) == true
              && !MetadataSourceRules.AllowsReplacement(rules.Pc[nameof(GameMetadataField.Developers)], "Steam",
                  "ScreenScraper", "ScreenScraper", hasValue: true, defaultAllows: true),
            "La prioridad nueva invalida una revisión anterior y una fuente fijada prevalece sobre la regla del perfil");

        var pngPath = Path.Combine(library.Root, "sample.png");
        await WritePngAsync(pngPath);
        using var imageStore = new MetadataImageStore(library.Root);
        var prepared = await imageStore.PrepareAsync(MetadataImageRole.Cover,
            new MetadataImageEdit(MetadataChangeAction.Set, LocalPath: pngPath));
        Check(File.Exists(prepared.LocalPath) && imageStore.IsManagedMetadataPath(prepared.LocalPath), "La imagen manual validada se copia al almacén de LaunchLess");
        imageStore.DeletePrepared(prepared);

        await library.SqlAsync("UPDATE Games SET CoverPath='legacy-cover.png' WHERE Id=" + gameId + ";");
        var staleCoverPreview = await service.CreateManualPreviewAsync([gameId], new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Cover] = new(MetadataChangeAction.Set, LocalPath: pngPath)
            });
        await library.SqlAsync("UPDATE Games SET CoverPath='changed-cover.png' WHERE Id=" + gameId + ";");
        var staleCover = await library.Store.SaveMetadataPreviewItemAsync(staleCoverPreview.Items[0], staleCoverPreview.LibraryIdentity,
            new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(staleCover.State == MetadataApplyState.Conflict, "La vista previa detecta cambios concurrentes en la portada existente");
        await library.SqlAsync("UPDATE Games SET CoverPath='legacy-cover.png' WHERE Id=" + gameId + ";");

        var imagePreview = await service.CreateManualPreviewAsync([gameId], new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Cover] = new(MetadataChangeAction.Set, LocalPath: pngPath)
            });
        var imageReport = await service.ApplyPreviewAsync(imagePreview);
        Check(imageReport.Applied == 1, "La vista previa aplica una imagen manual usando la compuerta de biblioteca");
        Check(await library.ScalarAsync("SELECT CoverPath IS NULL FROM Games WHERE Id=" + gameId + ";") == 1
              && (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single(game => game.Id == gameId).MetadataCoverPath is { } selectedMetadataCover && File.Exists(selectedMetadataCover),
            "Una portada elegida reemplaza explícitamente la portada manual antigua y pasa a mostrarse desde metadatos");

        var backgroundPresentation = new MetadataImagePresentation(.18, .74, 1.65, .58);
        var backgroundPreview = await service.CreateManualPreviewAsync([gameId], new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Background] = new(MetadataChangeAction.Set, LocalPath: pngPath, Presentation: backgroundPresentation)
            });
        var backgroundReport = await service.ApplyPreviewAsync(backgroundPreview);
        var backgroundSnapshot = await library.Store.GetMetadataSnapshotAsync(gameId);
        var gameWithPresentation = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single(game => game.Id == gameId);
        Check(backgroundReport.Applied == 1 && backgroundSnapshot.Images[MetadataImageRole.Background].Presentation == backgroundPresentation
              && gameWithPresentation.MetadataBackgroundPresentation == backgroundPresentation,
            "La elección y el encuadre del fondo persisten y se cargan en la ficha del juego");
        backgroundPresentation = backgroundPresentation with { FocusX = .32, Scrim = .22 };
        var frameOnlyPreview = await service.CreateManualPreviewAsync([gameId], new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Background] = new(MetadataChangeAction.Keep, Presentation: backgroundPresentation)
            });
        var frameOnlyReport = await service.ApplyPreviewAsync(frameOnlyPreview);
        Check(frameOnlyReport.Applied == 1
              && (await library.Store.GetMetadataSnapshotAsync(gameId)).Images[MetadataImageRole.Background].Presentation == backgroundPresentation,
            "El encuadre puede cambiarse sin volver a descargar ni reemplazar el fondo");

        var redirectHandler = new MetadataRedirectHandler();
        using var redirectHttp = new HttpClient(redirectHandler);
        using var safeImageStore = new MetadataImageStore(library.Root, redirectHttp);
        try { await safeImageStore.LoadPreviewAsync("https://images.igdb.com/igdb/image/upload/t_thumb/test.jpg"); throw new Exception("Se aceptó una redirección de imagen no confiable"); }
        catch (InvalidDataException) { Check(redirectHandler.RequestCount == 1, "Las imágenes remotas no siguen redirecciones fuera del host permitido"); }

        using var backupTarget = new TemporaryLibrary();
        await backupTarget.Store.InitializeAsync();
        var backupService = new LibraryBackupService(library.Store);
        var backupPath = Path.Combine(library.Root, "metadata.llbackup");
        await backupService.ExportAsync(backupPath);
        var sameLibraryMerge = await backupService.InspectMergeAsync(backupPath);
        Check(sameLibraryMerge.MetadataConflicts == 0,
            "La comparación de imágenes manuales usa la entrada metadata/ del archivo de respaldo y detecta contenido idéntico");
        using (var archive = System.IO.Compression.ZipFile.OpenRead(backupPath))
        {
            Check(archive.Entries.Any(entry => entry.FullName.StartsWith("metadata/", StringComparison.Ordinal)), "El respaldo incluye medios manuales de metadatos");
            var databaseEntry = archive.GetEntry("database/library.db")!;
            var stagedDb = Path.Combine(library.Root, "snapshot.db");
            await using (var input = databaseEntry.Open())
            await using (var output = File.Create(stagedDb)) await input.CopyToAsync(output);
            await using var snapshotDb = new SqliteConnection($"Data Source={stagedDb};Mode=ReadOnly;Pooling=False");
            await snapshotDb.OpenAsync();
            await using var checkSecrets = snapshotDb.CreateCommand();
            checkSecrets.CommandText = "SELECT COUNT(*) FROM Preferences WHERE lower(Key) LIKE 'metadata.igdb.%' OR Key='metadata.libraryIdentity';";
            Check(Convert.ToInt64(await checkSecrets.ExecuteScalarAsync()) == 0, "Los respaldos excluyen credenciales e identidad local de metadatos");
        }
        var mergeIdentityBefore = await library.Store.GetMetadataLibraryIdentityAsync();
        var preMergePreview = await library.Store.CreateMetadataPreviewAsync([
            new GameMetadataEdit(gameId, new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.Genres] = new(MetadataChangeAction.Set, "Pendiente")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>())
        ]);
        await backupService.RestoreMergeAsync(backupPath);
        var mergeIdentityAfter = await library.Store.GetMetadataLibraryIdentityAsync();
        Check(mergeIdentityAfter != mergeIdentityBefore, "La combinación de un respaldo cambia la identidad de biblioteca");
        var preMergeSave = await library.Store.SaveMetadataPreviewItemAsync(preMergePreview.Items[0], preMergePreview.LibraryIdentity,
            new Dictionary<MetadataImageRole, PreparedMetadataImage>());
        Check(preMergeSave.State == MetadataApplyState.Conflict, "Una combinación invalida vistas previas de metadatos abiertas");

        var targetService = new LibraryBackupService(backupTarget.Store);
        var targetIdentityBefore = await backupTarget.Store.GetMetadataLibraryIdentityAsync();
        await targetService.RestoreReplaceAsync(backupPath);
        var targetIdentityAfter = await backupTarget.Store.GetMetadataLibraryIdentityAsync();
        Check(targetIdentityAfter != targetIdentityBefore, "La restauración completa cambia la identidad de la biblioteca");
        Check(await backupTarget.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE Role='Cover' AND IsManual=1 AND LocalPath LIKE '%\\Media\\Metadata\\%';") == 1,
            "La restauración reconstruye referencias a imágenes personalizadas");
        var restoredImage = await backupTarget.Store.GetMetadataSnapshotAsync(gameId);
        Check(restoredImage.Images.TryGetValue(MetadataImageRole.Cover, out var cover) && File.Exists(cover.LocalPath),
            "El archivo de imagen restaurado existe en la biblioteca local");
        var restoredBackground = await backupTarget.Store.GetMetadataSnapshotAsync(gameId);
        Check(restoredBackground.Images.TryGetValue(MetadataImageRole.Background, out var restoredHero)
              && restoredHero.Presentation == backgroundPresentation,
            "La copia de seguridad restaura también el encuadre y el sombreado del fondo");

        await RunNonSteamSteamMetadataChecksAsync();
        await RunIgdbEnrichmentChecksAsync();
        await RunMetadataSourcesAndBatchChecksAsync();
    }

    private static async Task RunNonSteamSteamMetadataChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'The Witcher® 3: Wild Hunt - Complete Edition','Windows','','2026-01-01T00:00:00Z'),
              (2,'Cyberpunk 2077','Windows','','2026-01-01T00:00:00Z'),
              (3,'Alan Wake 2','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES
              (1,1,'Epic','epic-witcher3','','The Witcher® 3: Wild Hunt - Complete Edition'),
              (2,2,'GOG','1423049311','','Cyberpunk 2077'),
              (3,3,'Epic','epic-aw2','','Alan Wake 2');
            INSERT INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES(1,1,'2026-01-01T00:00:00Z');
            INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride) VALUES
              (1,'Description','Resumen breve de Epic','Epic','epic-witcher3','2026-01-01T00:00:00Z',0),
              (1,'Genres','["Rol personal"]','Manual',NULL,'2026-01-01T00:00:00Z',1),
              (1,'Publishers','["IGDB Publisher"]','Igdb','igdb-1942','2026-01-01T00:00:00Z',0);
            """);

        int searchRequests = 0, detailRequests = 0;
        using var steamHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            HttpResponseMessage Respond(string json) => new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (uri.AbsolutePath.Contains("storesearch", StringComparison.Ordinal))
            {
                searchRequests++;
                var query = Uri.UnescapeDataString(uri.Query);
                Check(!query.Contains('®'), "La búsqueda en Steam limpia símbolos de marca registrada");
                if (query.Contains("term=the witcher 3 wild hunt&", StringComparison.OrdinalIgnoreCase))
                    return Respond("""{"total":2,"items":[{"type":"app","id":292030,"name":"The Witcher 3: Wild Hunt - Remastered"},{"type":"app","id":1229320,"name":"The Witcher 3: Wild Hunt - Remastered Soundtrack"}]}""");
                if (query.Contains("term=Cyberpunk 2077&", StringComparison.OrdinalIgnoreCase))
                    return Respond("""{"total":1,"items":[{"type":"app","id":1091500,"name":"Cyberpunk 2077"}]}""");
                return Respond("""{"total":0,"items":[]}""");
            }
            if (uri.AbsolutePath.Contains("appdetails", StringComparison.Ordinal))
            {
                detailRequests++;
                if (uri.Query.Contains("appids=292030", StringComparison.Ordinal))
                    return Respond("""
                        {"292030":{"success":true,"data":{
                            "type":"game",
                            "about_the_game":"<p>Descripción completa de Steam para The Witcher 3.</p>",
                            "release_date":{"date":"18 May, 2015"},
                            "genres":[{"description":"RPG"}],
                            "developers":["CD PROJEKT RED"],
                            "publishers":["CD PROJEKT RED"],
                            "metacritic":{"score":93},
                            "categories":[{"id":28}]
                        }}}
                        """);
                if (uri.Query.Contains("appids=1091500", StringComparison.Ordinal))
                    return Respond("""
                        {"1091500":{"success":true,"data":{
                            "type":"game",
                            "about_the_game":"<p>Night City en Steam.</p>",
                            "release_date":{"date":"10 Dec, 2020"},
                            "genres":[{"description":"RPG"}],
                            "developers":["CD PROJEKT RED"],
                            "publishers":["CD PROJEKT RED"],
                            "metacritic":{"score":86}
                        }}}
                        """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        }));
        using var steamClient = new SteamWebApiClient(steamHttp);
        var integration = new SteamIntegrationService(library.Store, steamClient);
        var games = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        var epicGame = games.Single(g => g.Id == 1);
        var gogGame = games.Single(g => g.Id == 2);
        var exclusiveGame = games.Single(g => g.Id == 3);

        var (epicAppId, epicUpdated) = await integration.EnsureSteamStoreMetadataForGameAsync(epicGame, epicGame.Copies.Single());
        Check(epicAppId == 292030 && epicUpdated,
            "Un juego de Epic encuentra su ficha de Steam aunque el título incluya edición y marca registrada");
        var epicSnapshot = await library.Store.GetMetadataSnapshotAsync(epicGame.Id);
        Check(epicSnapshot.GetDisplayValue(GameMetadataField.Description).Contains("Descripción completa de Steam", StringComparison.Ordinal)
              && epicSnapshot.Fields[GameMetadataField.Description].Source == MetadataFieldSource.Steam
              && epicSnapshot.Fields[GameMetadataField.Description].ProviderId == "292030"
              && epicSnapshot.GetDisplayValue(GameMetadataField.Developers) == "CD PROJEKT RED"
              && epicSnapshot.GetValue(GameMetadataField.ProviderRating) == "93",
            "La información de Steam enriquece la ficha de un juego de Epic sin copia de Steam");
        Check(epicSnapshot.GetDisplayValue(GameMetadataField.Genres) == "Rol personal"
              && epicSnapshot.Fields[GameMetadataField.Genres].IsManualOverride
              && epicSnapshot.GetDisplayValue(GameMetadataField.Publishers) == "IGDB Publisher"
              && epicSnapshot.Fields[GameMetadataField.Publishers].Source == MetadataFieldSource.Igdb,
            "La importación automática de Steam para juegos no Steam respeta ediciones manuales y metadatos elegidos de IGDB");
        Check(await library.Store.GetResolvedSteamAppIdAsync(epicGame.Id) == 292030
              && MainWindow.ResolveDesktopSteamAppId(epicGame, epicGame.Copies.Single(), epicSnapshot) == 292030,
            "La ficha de escritorio reconoce el AppID de Steam resuelto para mostrar descripción rica y noticias en juegos de Epic");

        var searchBeforeRepeat = searchRequests;
        var detailBeforeRepeat = detailRequests;
        var (repeatAppId, repeatUpdated) = await integration.EnsureSteamStoreMetadataForGameAsync(epicGame, epicGame.Copies.Single());
        Check(repeatAppId == 292030 && !repeatUpdated && searchRequests == searchBeforeRepeat && detailRequests == detailBeforeRepeat,
            "Volver a abrir un juego de Epic ya enriquecido reutiliza la caché sin nuevas consultas a Steam");

        var (missAppId, missUpdated) = await integration.EnsureSteamStoreMetadataForGameAsync(exclusiveGame, exclusiveGame.Copies.Single());
        var searchAfterMiss = searchRequests;
        var (missAgainAppId, _) = await integration.EnsureSteamStoreMetadataForGameAsync(exclusiveGame, exclusiveGame.Copies.Single());
        Check(missAppId is null && !missUpdated && missAgainAppId is null && searchRequests == searchAfterMiss,
            "Un juego que no existe en Steam guarda el descarte temporal y evita repetir búsquedas");

        var enriched = await integration.EnrichLibraryMetadataAsync(new SteamSyncReport(0, 0, 0, 0), batchSize: 10);
        var gogSnapshot = await library.Store.GetMetadataSnapshotAsync(gogGame.Id);
        Check(enriched.MetadataGamesUpdated == 1
              && gogSnapshot.GetDisplayValue(GameMetadataField.Description).Contains("Night City en Steam", StringComparison.Ordinal)
              && gogSnapshot.Fields[GameMetadataField.Description].ProviderId == "1091500"
              && MainWindow.ResolveDesktopSteamAppId(gogGame, gogGame.Copies.Single(), gogSnapshot) == 1091500,
            "El enriquecimiento en segundo plano también importa información de Steam para juegos de GOG y otras tiendas");
    }

    private static async Task RunIgdbEnrichmentChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Portal 2','Windows','','2026-01-01T00:00:00Z'),
              (2,'Cyberpunk 2077','Windows','','2026-01-01T00:00:00Z'),
              (3,'Alan Wake® 2 - Deluxe Edition','Windows','','2026-01-01T00:00:00Z'),
              (4,'Super Mario World (USA) [!]','SNES','','2026-01-01T00:00:00Z'),
              (5,'Delisted Steam Gem','Windows','','2026-01-01T00:00:00Z'),
              (6,'Doom','Windows','','2026-01-01T00:00:00Z'),
              (7,'Completely Unknown Indie 9999','Equipo','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES
              (1,1,'Steam','620','','Portal 2'),
              (2,2,'GOG','1423049311','','Cyberpunk 2077'),
              (3,3,'Epic','epic-aw2','','Alan Wake 2'),
              (4,4,'Emulador','smw.sfc','','Super Mario World (USA) [!]'),
              (5,5,'Steam','999999','','Delisted Steam Gem'),
              (6,6,'GOG','gog-doom','','Doom'),
              (7,7,'Equipo','unknown.exe','','Completely Unknown Indie 9999');
            INSERT INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES
              (1,1,'2026-01-01T00:00:00Z'),
              (2,1,'2026-01-01T00:00:00Z'),
              (4,1,'2026-01-01T00:00:00Z');
            INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride) VALUES
              (1,'Description','Steam desc for Portal 2','Steam','620','2026-01-01T00:00:00Z',0),
              (2,'Description','Steam desc for Cyberpunk','Steam','1091500','2026-01-01T00:00:00Z',0),
              (4,'Genres','["Plataformas clásicas"]','Manual',NULL,'2026-01-01T00:00:00Z',1);
            INSERT INTO GameStoreMetadataSync(GameId,Store,ExternalId,LastAttemptAtUtc,NextAttemptAtUtc,LastSuccessAtUtc,LastErrorCategory) VALUES
              (1,'Steam','620','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z','2026-01-01T00:00:00Z',NULL),
              (2,'Steam','1091500','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z','2026-01-01T00:00:00Z',NULL),
              (3,'SteamMatch','alan wake 2','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z',NULL,'NoSteamMatch'),
              (4,'SteamMatch','super mario world usa','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z',NULL,'NoSteamMatch'),
              (5,'Steam','999999','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z',NULL,'NoStoreData'),
              (6,'SteamMatch','doom','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z',NULL,'NoSteamMatch'),
              (7,'SteamMatch','completely unknown indie 9999','2026-01-01T00:00:00Z','2099-01-01T00:00:00Z',NULL,'NoSteamMatch');
            """);

        var credentials = new IgdbCredentialStore(library.Store);
        await credentials.SaveAsync("igdb-auto-client", "igdb-auto-secret");

        var samplePngBytes = CreatePngBytes();
        var igdbSearches = 0;
        var tokenRequests = 0;
        var simulatedExpiredOnce = false;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var host = request.RequestUri!.IdnHost;
            if (host == "id.twitch.tv")
            {
                tokenRequests++;
                var token = tokenRequests == 1 ? "token-v1" : "token-v2";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent($"{{\"access_token\":\"{token}\",\"expires_in\":3600}}", Encoding.UTF8, "application/json")
                };
            }
            if (host == "images.igdb.com")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(samplePngBytes)
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return response;
            }
            if (host == "api.igdb.com")
            {
                if (!simulatedExpiredOnce && request.Headers.Authorization?.Parameter == "token-v1" && igdbSearches >= 1)
                {
                    simulatedExpiredOnce = true;
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
                }
                igdbSearches++;
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Contains("Alan Wake 2", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent("""
                            [
                              {"id":2002,"name":"Alan Wake 2: Night Springs","game_type":1,"summary":"DLC"},
                              {"id":2001,"name":"Alan Wake 2","game_type":0,"storyline":"Storyline fallback for Alan Wake 2.","first_release_date":1698364800,"total_rating":89.2,"platforms":[{"name":"PC (Microsoft Windows)","abbreviation":"PC"}],"themes":[{"name":"Horror"}],"involved_companies":[{"developer":true,"publisher":false,"company":{"name":"Remedy Entertainment"}},{"developer":false,"publisher":true,"company":{"name":"Epic Games Publishing"}}],"cover":{"image_id":"aw2_cover"},"screenshots":[{"image_id":"aw2_shot1"}]}
                            ]
                            """, Encoding.UTF8, "application/json")
                    };
                }
                if (body.Contains("Super Mario World", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent("""
                            [
                              {"id":3001,"name":"Super Mario World","game_type":0,"version_parent":{"summary":"Classic SNES platformer.","first_release_date":659145600,"aggregated_rating":94.0,"genres":[{"name":"Platform"}],"involved_companies":[{"developer":true,"publisher":true,"company":{"name":"Nintendo"}}],"cover":{"image_id":"smw_cover"},"artworks":[{"image_id":"smw_art1"}]},"platforms":[{"name":"Super Nintendo Entertainment System","abbreviation":"SNES"}]}
                            ]
                            """, Encoding.UTF8, "application/json")
                    };
                }
                if (body.Contains("Delisted Steam Gem", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent("""
                            [
                              {"id":4001,"name":"Delisted Steam Gem","game_type":0,"summary":"Preserved by IGDB.","first_release_date":1420070400,"rating":81.5,"platforms":[{"name":"PC (Microsoft Windows)"}],"genres":[{"name":"Indie"}],"cover":{"image_id":"delisted_cover"}}
                            ]
                            """, Encoding.UTF8, "application/json")
                    };
                }
                if (body.Contains("\"Doom\"", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent("""
                            [
                              {"id":5001,"name":"Doom","game_type":0,"first_release_date":755481600,"platforms":[{"name":"PC (Microsoft Windows)"}]},
                              {"id":5002,"name":"Doom","game_type":0,"first_release_date":1463097600,"platforms":[{"name":"PC (Microsoft Windows)"}]}
                            ]
                            """, Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        }));

        using var provider = new IgdbMetadataProvider(credentials, http);
        using var imageStore = new MetadataImageStore(library.Root, http);
        using var enrichment = new IgdbEnrichmentService(library.Store, provider, imageStore, credentials, new LibraryOperationGate());

        Check(await library.Store.HasSteamStoreInfoAsync(1) && await library.Store.HasSteamStoreInfoAsync(2)
              && !await library.Store.HasSteamStoreInfoAsync(3) && !await library.Store.HasSteamStoreInfoAsync(4)
              && !await library.Store.HasSteamStoreInfoAsync(5),
            "La tienda distingue juegos con información de Steam de los juegos que Steam no pudo completar");

        var targets = await library.Store.GetIgdbEnrichmentTargetsAsync(20);
        Check(!targets.Any(t => t.GameId is 1 or 2)
              && targets.Any(t => t.GameId == 3 && t.NeedsCover && t.NeedsBackground && t.NeedsFields)
              && targets.Any(t => t.GameId == 4 && t.NeedsCover && t.NeedsBackground && t.NeedsFields)
              && targets.Any(t => t.GameId == 5 && t.NeedsFields),
            "La cola automática de IGDB selecciona únicamente juegos sin información de Steam (incluyendo Steam retirados sin datos) y omite juegos con ficha Steam");

        var report = await enrichment.EnrichLibraryMetadataAsync(batchSize: 10);
        Check(report.Updated == 3 && report.ImagesUpdated == 3 && report.NotMatched == 2 && tokenRequests == 2,
            $"El enriquecimiento automático de IGDB completa juegos sin info de Steam, refresca un token caducado (401) y omite coincidencias ambiguas o inexistentes (actual={report}, tokens={tokenRequests})");

        var aw2 = await library.Store.GetMetadataSnapshotAsync(3);
        Check(aw2.AssociatedProvider == "IGDB" && aw2.AssociatedExternalId == "2001"
              && aw2.GetDisplayValue(GameMetadataField.Description) == "Storyline fallback for Alan Wake 2."
              && aw2.GetDisplayValue(GameMetadataField.Genres) == "Horror"
              && aw2.GetValue(GameMetadataField.ProviderRating) == "89.2"
              && aw2.Images.TryGetValue(MetadataImageRole.Cover, out var aw2Cover) && File.Exists(aw2Cover.LocalPath)
              && aw2Cover.ProviderUrl!.Contains("t_cover_big_2x", StringComparison.Ordinal)
              && aw2.Images.TryGetValue(MetadataImageRole.Background, out var aw2Bg) && File.Exists(aw2Bg.LocalPath)
              && aw2Bg.ProviderUrl!.Contains("t_screenshot_huge", StringComparison.Ordinal)
              && aw2.Images.TryGetValue(MetadataImageRole.Icon, out var aw2Icon) && File.Exists(aw2Icon.LocalPath),
            "IGDB importa portada 2x, fondo desde captura si faltan artworks, icono, storyline, themes, total_rating y asociación IGDB en juegos sin Steam");

        var smw = await library.Store.GetMetadataSnapshotAsync(4);
        Check(smw.AssociatedProvider == "IGDB" && smw.AssociatedExternalId == "3001"
              && smw.GetDisplayValue(GameMetadataField.Description) == "Classic SNES platformer."
              && smw.GetDisplayValue(GameMetadataField.Developers) == "Nintendo"
              && smw.GetValue(GameMetadataField.ProviderRating) == "94"
              && smw.GetDisplayValue(GameMetadataField.Genres) == "Plataformas clásicas"
              && smw.Fields[GameMetadataField.Genres].IsManualOverride
              && smw.Images.TryGetValue(MetadataImageRole.Cover, out var smwCover) && File.Exists(smwCover.LocalPath)
              && smw.Images.TryGetValue(MetadataImageRole.Background, out var smwBg) && File.Exists(smwBg.LocalPath),
            "IGDB limpia etiquetas ROM y alias SNES, hereda datos de version_parent y respeta ediciones manuales");

        var delisted = await library.Store.GetMetadataSnapshotAsync(5);
        Check(delisted.AssociatedProvider == "IGDB" && delisted.AssociatedExternalId == "4001"
              && delisted.GetDisplayValue(GameMetadataField.Description) == "Preserved by IGDB.",
            "Un juego de Steam sin ficha en la tienda (NoStoreData) recibe información de respaldo desde IGDB");

        var doom = await library.Store.GetMetadataSnapshotAsync(6);
        Check(doom.AssociatedExternalId is null && string.IsNullOrWhiteSpace(doom.GetValue(GameMetadataField.Description)),
            "Una coincidencia ambigua de IGDB (mismo título en años distintos) no se asigna automáticamente");

        var searchesBeforeRepeat = igdbSearches;
        var repeatReport = await enrichment.EnrichLibraryMetadataAsync(batchSize: 10);
        Check(repeatReport.Processed == 0 && igdbSearches == searchesBeforeRepeat,
            "La repetición respeta el intervalo guardado en GameStoreMetadataSync sin repetir búsquedas en IGDB");

        var allGames = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var portal2 = allGames.Single(g => g.Id == 1);
        var skippedOutcome = await enrichment.EnsureIgdbMetadataForGameAsync(portal2);
        Check(!skippedOutcome.Updated && igdbSearches == searchesBeforeRepeat,
            "EnsureIgdbMetadataForGameAsync no consulta IGDB cuando Steam ya tiene información del juego");
    }

    private static async Task RunMetadataSourcesAndBatchChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Alpha Quest','Windows','','2026-01-01T00:00:00Z'),
              (2,'Beta Chronicles','Windows','','2026-01-01T00:00:00Z'),
              (3,'Unmatched Retro','SNES','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES
              (1,1,'Steam','1001','','Alpha Quest'),
              (2,2,'Steam','1002','','Beta Chronicles'),
              (3,3,'Emulador','unmatched.sfc','retroarch.exe','Unmatched Retro');
            """);

        var credentials = new IgdbCredentialStore(library.Store);
        using var handler = new MetadataFixtureHandler();
        using var http = new HttpClient(handler);
        using var igdb = new IgdbMetadataProvider(credentials, http);
        using var images = new MetadataImageStore(library.Root, http);
        var service = new GameMetadataService(library.Store, igdb, images, new LibraryOperationGate(), credentials);
        var ssCandidate1 = new MetadataCandidate("ScreenScraper", "501", "Alpha Quest", ["Windows"], null,
            new Dictionary<GameMetadataField, string?>
            {
                [GameMetadataField.Description] = "Descripción de ScreenScraper para Alpha",
                [GameMetadataField.Developers] = "Estudio Retro",
                [GameMetadataField.Publishers] = "Editora SS Alpha"
            }, new Dictionary<MetadataImageRole, string?>());
        var ssCandidate2 = new MetadataCandidate("ScreenScraper", "502", "Beta Chronicles", ["Windows"], null,
            new Dictionary<GameMetadataField, string?>
            {
                [GameMetadataField.Publishers] = "Editora SS Beta"
            }, new Dictionary<MetadataImageRole, string?>());
        service.SetExtraBuiltInProviders([new MultiCandidateCatalog("ScreenScraper", [ssCandidate1, ssCandidate2])]);

        // 1) Approve ScreenScraper on Alpha & Beta, pin Developers on Alpha, and verify approved-association query
        var approve1 = await service.CreateCandidatePreviewAsync(1, ssCandidate1,
            [GameMetadataField.Description, GameMetadataField.Developers], [],
            pinnedFields: new HashSet<GameMetadataField> { GameMetadataField.Developers });
        var approve2 = await service.CreateCandidatePreviewAsync(2, ssCandidate2, [], []);
        Check((await service.ApplyPreviewAsync(approve1)).Applied == 1
              && (await service.ApplyPreviewAsync(approve2)).Applied == 1,
            "Las asociaciones de ScreenScraper se aprueban por juego con campos fijados");
        var approvedIds = await library.Store.GetGameIdsWithApprovedAssociationAsync();
        Check(approvedIds.Contains(1) && approvedIds.Contains(2) && !approvedIds.Contains(3),
            "La consulta de asociaciones aprobadas distingue las fichas con coincidencia de las fichas sin coincidencia");

        // 2) Profile source rules precedence during automatic store sync: ScreenScraper > Steam blocks Steam, then Steam > ScreenScraper replaces unpinned but keeps pinned
        var rules = MetadataSourceRules.Empty();
        rules.Pc[nameof(GameMetadataField.Description)] = ["ScreenScraper", "Steam", "IGDB"];
        rules.Pc[nameof(GameMetadataField.Developers)] = ["Steam", "ScreenScraper", "IGDB"];
        rules.Pc[nameof(GameMetadataField.Publishers)] = ["ScreenScraper", "Steam"];
        await library.Store.SaveMetadataSourceRulesAsync(rules);

        var steamMeta = new SteamStoreMetadata(1001, new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = "Descripción de Steam para Alpha",
            [GameMetadataField.Developers] = "Estudio Steam"
        });
        await library.Store.SaveSteamStoreMetadataAsync(1, steamMeta);
        var afterFirstSteam = await library.Store.GetMetadataSnapshotAsync(1);
        Check(afterFirstSteam.GetDisplayValue(GameMetadataField.Description) == "Descripción de ScreenScraper para Alpha"
              && afterFirstSteam.GetDisplayValue(GameMetadataField.Developers) == "Estudio Retro"
              && afterFirstSteam.Fields[GameMetadataField.Developers].PinnedProvider == "ScreenScraper",
            "La regla del perfil impide que Steam sobrescriba una fuente prioritaria y la fuente fijada prevalece incluso cuando la regla favorece a Steam");

        // Flip rule so Steam > ScreenScraper on Description, and test "Volver a automático" on pinned Developers + manual image
        rules.Pc[nameof(GameMetadataField.Description)] = ["Steam", "ScreenScraper", "IGDB"];
        await library.Store.SaveMetadataSourceRulesAsync(rules);
        var pngPath = Path.Combine(library.Root, "manual-art.png");
        await WritePngAsync(pngPath);
        var setManualCover = await service.CreateManualPreviewAsync([1], new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Cover] = new(MetadataChangeAction.Set, LocalPath: pngPath)
            });
        Check((await service.ApplyPreviewAsync(setManualCover)).Applied == 1, "Se aplica una portada manual de prueba");

        var autoPreview = await service.CreateManualPreviewAsync([1],
            new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.Developers] = new(MetadataChangeAction.Keep) { UseAutomaticSource = true }
            },
            new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [MetadataImageRole.Cover] = new(MetadataChangeAction.Keep) { UseAutomaticSource = true }
            });
        var devFieldPreview = autoPreview.Items[0].Fields.Single(f => f.Field == GameMetadataField.Developers);
        var coverImagePreview = autoPreview.Items[0].Images.Single(i => i.Role == MetadataImageRole.Cover);
        Check(autoPreview.ChangedGameCount == 1
              && devFieldPreview.ProposedSource == "Automático"
              && coverImagePreview.ProposedSource == "Automático"
              && devFieldPreview.SummaryText.Contains(devFieldPreview.FieldLabel, StringComparison.Ordinal)
              && coverImagePreview.SummaryText.Contains(coverImagePreview.RoleLabel, StringComparison.Ordinal),
            "Volver a automático aparece con etiquetas legibles y origen Automático en la vista previa");
        Check((await service.ApplyPreviewAsync(autoPreview)).Applied == 1, "Volver a automático limpia el bloqueo manual y la fuente fijada");

        await library.Store.SaveSteamStoreMetadataAsync(1, steamMeta);
        var afterAutoSteam = await library.Store.GetMetadataSnapshotAsync(1);
        Check(afterAutoSteam.GetDisplayValue(GameMetadataField.Description) == "Descripción de Steam para Alpha"
              && afterAutoSteam.Fields[GameMetadataField.Description].Source == MetadataFieldSource.Steam
              && afterAutoSteam.GetDisplayValue(GameMetadataField.Developers) == "Estudio Steam"
              && afterAutoSteam.Fields[GameMetadataField.Developers].PinnedProvider is null
              && !afterAutoSteam.Images[MetadataImageRole.Cover].IsManual,
            "Al volver a automático y reordenar el perfil, la actualización automática de Steam reemplaza los campos e imágenes liberados");

        // 3) Batch undo with post-batch conflict on one game + clean restore on another, plus cancel & resume pending
        var games = (await library.Store.GetGamesAsync("", "all", "")).Where(g => g.Id is 1 or 2).OrderBy(g => g.Id).ToArray();
        var batchPreview = await service.CreateSourceBatchPreviewAsync(games,
            new HashSet<string> { nameof(GameMetadataField.Publishers) }, fillOnly: true, progress: null, CancellationToken.None);
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var cancelledReport = await service.ApplyPreviewAsync(batchPreview, preCancelled.Token);
        Check(cancelledReport.Pending == 2 && cancelledReport.Applied == 0,
            "Cancelar un lote antes de escribir deja las fichas pendientes sin tocar la biblioteca");

        var pendingIds = cancelledReport.Items.Where(i => i.State == MetadataApplyState.Cancelled).Select(i => i.GameId).ToHashSet();
        var resumedPreview = batchPreview with { Items = batchPreview.Items.Where(i => pendingIds.Contains(i.GameId)).ToArray() };
        var resumedReport = await service.ApplyPreviewAsync(resumedPreview);
        Check(resumedReport.Applied == 2, "Reanudar las fichas pendientes aplica todo el lote restante");

        // Edit game 1 manually after batch, then undo batch: game 1 must conflict and keep manual edit, game 2 must revert to null
        var manualPostBatch = await service.CreateManualPreviewAsync([1],
            new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.Publishers] = new(MetadataChangeAction.Set, "Editorial manual posterior")
            }, new Dictionary<MetadataImageRole, MetadataImageEdit>());
        Check((await service.ApplyPreviewAsync(manualPostBatch)).Applied == 1, "Se guarda una edición manual posterior al lote");

        var undoReport = await service.UndoSourceBatchAsync(resumedPreview.Items[0].UndoBatchId!, resumedPreview.LibraryIdentity, CancellationToken.None);
        var snap1AfterUndo = await library.Store.GetMetadataSnapshotAsync(1);
        var snap2AfterUndo = await library.Store.GetMetadataSnapshotAsync(2);
        Check(undoReport.Conflicts == 1 && undoReport.Applied == 1
              && snap1AfterUndo.GetDisplayValue(GameMetadataField.Publishers) == "Editorial manual posterior"
              && snap2AfterUndo.GetValue(GameMetadataField.Publishers) is null,
            "Deshacer un lote respeta las ediciones posteriores (conflicto) y restaura las fichas sin cambios posteriores");

        // 4) Backup export & restore preserves source rules, multi-provider associations, ProviderKey and PinnedProvider
        var rePin = await service.CreateCandidatePreviewAsync(1, ssCandidate1, [GameMetadataField.Developers], [],
            pinnedFields: new HashSet<GameMetadataField> { GameMetadataField.Developers });
        Check((await service.ApplyPreviewAsync(rePin)).Applied == 1, "Se vuelve a fijar ScreenScraper antes de exportar el respaldo");
        var backupPath = Path.Combine(library.Root, "sources-backup.llbackup");
        await new LibraryBackupService(library.Store).ExportAsync(backupPath);

        using var restoredLibrary = new TemporaryLibrary();
        await restoredLibrary.Store.InitializeAsync();
        await new LibraryBackupService(restoredLibrary.Store).RestoreReplaceAsync(backupPath);
        var restoredRules = await restoredLibrary.Store.GetMetadataSourceRulesAsync();
        var restoredSnap = await restoredLibrary.Store.GetMetadataSnapshotAsync(1);
        Check(restoredRules.GetOrder(false, nameof(GameMetadataField.Description)).SequenceEqual(["Steam", "ScreenScraper", "IGDB"])
              && restoredSnap.Associations["ScreenScraper"].ExternalId == "501"
              && restoredSnap.Fields[GameMetadataField.Developers] is { Source: MetadataFieldSource.ScreenScraper, PinnedProvider: "ScreenScraper" },
            "La copia de seguridad y restauración conservan las prioridades por campo, las asociaciones por proveedor y las fuentes fijadas");
    }

    private sealed class MultiCandidateCatalog(string provider, IReadOnlyList<MetadataCandidate> items) : IGameMetadataProvider
    {
        public string Name => provider;
        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(items);
        public Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(items.Single(item => item.ExternalId == externalId));
    }

    private static byte[] CreatePngBytes()
    {
        var pixels = new byte[40 * 40 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 40; pixels[i + 1] = 120; pixels[i + 2] = 210; pixels[i + 3] = 255; }
        var bitmap = BitmapSource.Create(40, 40, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static Task WritePngAsync(string path)
    {
        var pixels = new byte[40 * 40 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 40; pixels[i + 1] = 120; pixels[i + 2] = 210; pixels[i + 3] = 255; }
        var bitmap = BitmapSource.Create(40, 40, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
        return Task.CompletedTask;
    }

    private sealed class FixedMetadataCatalog(MetadataCandidate candidate) : IGameMetadataProvider
    {
        public string Name => candidate.Provider;
        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MetadataCandidate>>([candidate]);
        public Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(candidate);
    }

    private sealed class MetadataFixtureHandler : HttpMessageHandler
    {
        private const string ResultJson = """
            [{"id":101,"name":"Sample game","version_title":"Standard Edition","summary":"Test summary","first_release_date":1577836800,"rating":82.4,"platforms":[{"name":"PC (Microsoft Windows)"}],"genres":[{"name":"Adventure"}],"involved_companies":[{"developer":true,"publisher":false,"company":{"name":"Studio Test"}}],"cover":{"image_id":"cover_test"},"artworks":[{"image_id":"art_test"},{"image_id":"art_second"},{"image_id":"art_third"}]}]
            """;
        public int RequestCount { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.RequestUri?.Host == "id.twitch.tv")
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (!form.Contains("client_secret=secret-do-not-export", StringComparison.Ordinal)) throw new InvalidOperationException("IGDB no recibió el secreto de la prueba para autenticarse.");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"test-token\",\"expires_in\":3600}", Encoding.UTF8, "application/json") };
            }
            if (request.RequestUri?.Host != "api.igdb.com" || request.Headers.Authorization?.Parameter != "test-token" || request.Headers.GetValues("Client-ID").Single() != "client-id-test")
                throw new InvalidOperationException("Los encabezados de IGDB no coinciden con el contrato.");
            var query = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (query.Contains("screenshots.id", StringComparison.Ordinal))
            {
                if (!query.Contains("fields id,screenshots.id,screenshots.image_id", StringComparison.Ordinal)
                    || query.Contains("artworks", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("La consulta de capturas incluye campos no permitidos.");
                var items = string.Join(",", Enumerable.Range(1, 8).Select(index => $"{{\"id\":{index},\"image_id\":\"shot_{index}\"}}"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"[{{\"id\":101,\"screenshots\":[{items}],\"artworks\":[{{\"image_id\":\"art_only\"}}]}}]", Encoding.UTF8, "application/json")
                };
            }
            if (!query.Contains("fields id,name", StringComparison.Ordinal) || query.Contains("client_secret", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("La búsqueda de IGDB contiene una consulta o credencial no válida.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ResultJson, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MetadataRedirectHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.invalid/image.png") } });
        }
    }

    private sealed class MetadataRateLimitHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.RequestUri?.Host == "id.twitch.tv")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"test-token\",\"expires_in\":3600}", Encoding.UTF8, "application/json")
                });
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        }
    }
}
