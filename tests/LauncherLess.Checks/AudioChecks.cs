using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;

internal static partial class Program
{
    private static async Task RunAudioChecksAsync()
    {
        var state = new AudioPlaybackStateMachine();
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.GameLaunch, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video) && state.IsInterrupted,
            "Cerrar un vídeo no reanuda música mientras continúa el lanzamiento de una partida");
        Check(state.End(AudioInterruptionReason.GameLaunch) && !state.IsInterrupted,
            "La música se reanuda al terminar la última interrupción si estaba activa antes");

        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.FocusLoss, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.FocusLoss) && state.End(AudioInterruptionReason.Video),
            "El orden de regreso de foco y cierre de vídeo no altera la reanudación pendiente");

        state.Begin(AudioInterruptionReason.GameLaunch, musicWasPlaying: true);
        state.CancelAutomaticResume();
        Check(!state.End(AudioInterruptionReason.GameLaunch),
            "Una pausa manual cancela la reanudación automática tras la partida");
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video),
            "La música no se inicia al cerrar un vídeo si antes estaba detenida");

        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: true);
        state.Begin(AudioInterruptionReason.Video, musicWasPlaying: false);
        Check(!state.End(AudioInterruptionReason.Video) && state.End(AudioInterruptionReason.Video),
            "Vídeos superpuestos liberan por separado sus pausas de audio");
        Check(AudioPlaybackCoordinator.IsSupportedMusicPath("theme.mp3")
            && AudioPlaybackCoordinator.IsSupportedMusicPath("theme.flac")
            && !AudioPlaybackCoordinator.IsSupportedMusicPath("launcher.exe"),
            "La lista local acepta formatos de audio admitidos y rechaza ejecutables");
        Check(AudioPlaybackCoordinator.NormalizeVolume(-10) == 0
            && AudioPlaybackCoordinator.NormalizeVolume(130) == 100
            && AudioPlaybackCoordinator.NormalizeVolume(double.NaN) == 50,
            "Los controles de volumen permanecen dentro del rango válido");
        Check(AudioPlaybackCoordinator.DefaultMusicVolume == 50,
            "El volumen de la música es 50 % por defecto");
        Check(Math.Abs(AmbientIntro.Level(40, AmbientIntro.Factor) - 50) < 1e-9 && AmbientIntro.Level(100, AmbientIntro.Factor) == 100
            && AmbientIntro.Level(0, AmbientIntro.Factor) == 0 && AmbientIntro.Level(40, 1) == 40,
            "Al entrar la música ambiental sube de 40 a 50 %, sin pasar de 100 ni sonar si está a 0");
        Check(AmbientIntro.FactorAt(0) == AmbientIntro.Factor && Math.Abs(AmbientIntro.FactorAt(1) - 1) < 1e-9
            && Enumerable.Range(0, 20).All(step => AmbientIntro.FactorAt(step / 20d) >= AmbientIntro.FactorAt((step + 1) / 20d))
            && Math.Abs(AmbientIntro.Level(40, AmbientIntro.FactorAt(1)) - 40) < 1e-9 && AmbientIntro.FactorAt(double.NaN) == 1,
            "El volumen baja de forma progresiva hasta el valor elegido por el usuario");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("audio.music.volume", "35");
        var firstProfile = await library.Store.GetActiveLocalProfileIdAsync();
        var secondProfile = await library.Store.CreateLocalProfileAsync("Audio settings profile");
        await library.Store.SwitchLocalProfileAsync(secondProfile.Id);
        Check(await library.Store.GetPreferenceAsync("audio.music.volume") is null,
            "Las preferencias de música pertenecen al perfil local activo");
        await library.Store.SetPreferenceAsync("audio.music.volume", "80");
        await library.Store.SetProfilePreferenceAsync(firstProfile, "audio.music.volume", "42");
        Check(await library.Store.GetPreferenceAsync("audio.music.volume") == "80",
            "Guardar el audio para un perfil concreto no modifica el perfil activo");
        await library.Store.SwitchLocalProfileAsync(firstProfile);
        var firstProfileAudio = await library.Store.GetProfilePreferencesAsync(firstProfile, ["audio.music.volume"]);
        Check(firstProfileAudio["audio.music.volume"] == "42",
            "Las lecturas por perfil recuperan sus preferencias aunque cambie el perfil activo");

        var shuffledTracks = new LocalMusicTrack[] { new("a", "A"), new("b", "B"), new("c", "C") };
        var shuffle = new MusicShuffleQueue();
        var first = shuffle.Move(shuffledTracks, "a", 1);
        var second = shuffle.Move(shuffledTracks, first, 1);
        Check(first is not null && second is not null && new[] { "a", first, second }.Distinct().Count() == 3,
            "Shuffle consumes each available track once in its first pass");
        var previous = shuffle.Move(shuffledTracks, second, -1);
        var forward = shuffle.Move(shuffledTracks, previous, 1);
        Check(previous == first && forward == second, "Previous and Next follow playback history in shuffle mode");
        var roundStart = shuffle.Move(shuffledTracks, forward, 1);
        var roundMiddle = shuffle.Move(shuffledTracks, roundStart, 1);
        var roundEnd = shuffle.Move(shuffledTracks, roundMiddle, 1);
        Check(roundStart is not null && roundStart != second && new[] { roundStart, roundMiddle, roundEnd }.Distinct().Count() == 3,
            "Shuffle avoids an immediate repeat between complete passes through the queue");

        var ambient = AmbientMusicCatalog.Options;
        Check(ambient.Count == 2 && ambient[0].Id == AmbientMusicCatalog.DefaultId && ambient[1].Id == "contemplation",
            "La música ambiental ofrece Calm Ambient como base y Contemplation como alternativa");
        Check(ambient.All(option => option.IsAvailable),
            "Las dos pistas ambientales se copian junto a la aplicación");
        Check(AmbientMusicCatalog.Resolve(null) == ambient[0] && AmbientMusicCatalog.Resolve("borrada") == ambient[0]
            && AmbientMusicCatalog.Resolve("contemplation") == ambient[1],
            "Una pista ambiental desconocida vuelve a Calm Ambient");
        Check(AmbientMusicCatalog.LoopLength(ambient[0].Path, TimeSpan.FromSeconds(208)) == TimeSpan.FromSeconds(189)
            && AmbientMusicCatalog.LoopLength(ambient[1].Path, TimeSpan.FromSeconds(120)) == TimeSpan.FromSeconds(120)
            && AmbientMusicCatalog.LoopLength(ambient[0].Path, TimeSpan.FromSeconds(100)) == TimeSpan.FromSeconds(100)
            && AmbientMusicCatalog.LoopLength("otra.mp3", TimeSpan.FromSeconds(208)) == TimeSpan.FromSeconds(208),
            "El bucle de Calm Ambient se cierra donde acaba la música, antes de su cola en silencio");
        Check(ambient.All(option => option.ToTrack().IsAmbient && AudioPlaybackCoordinator.IsSupportedMusicPath(option.Path)),
            "Las pistas ambientales se reproducen como música marcada para bucle");

        var length = TimeSpan.FromSeconds(210);
        var fade = AmbientLoop.CrossfadeLength(length);
        Check(fade == TimeSpan.FromSeconds(8) && AmbientLoop.CrossfadeLength(TimeSpan.FromSeconds(20)) == TimeSpan.FromSeconds(5)
            && AmbientLoop.CrossfadeLength(TimeSpan.Zero) == TimeSpan.Zero,
            "El fundido del bucle dura 8 s y se acorta en pistas muy cortas");
        Check(!AmbientLoop.ShouldPrepare(TimeSpan.FromSeconds(13), fade) && AmbientLoop.ShouldPrepare(TimeSpan.FromSeconds(12), fade)
            && !AmbientLoop.ShouldStart(TimeSpan.FromSeconds(9), fade) && AmbientLoop.ShouldStart(TimeSpan.FromSeconds(8), fade),
            "La siguiente copia se prepara 4 s antes de que empiece el fundido");
        var start = AmbientLoop.Gains(0);
        var middle = AmbientLoop.Gains(.5);
        var end = AmbientLoop.Gains(1);
        Check(start == (0, 1) && Math.Abs(end.Incoming - 1) < 1e-9 && Math.Abs(end.Outgoing) < 1e-9
            && Math.Abs(middle.Incoming - middle.Outgoing) < 1e-9,
            "El fundido entra desde silencio y deja salir el final por completo");
        Check(Enumerable.Range(0, 21).All(step =>
            {
                var (incoming, outgoing) = AmbientLoop.Gains(step / 20d);
                return Math.Abs(incoming * incoming + outgoing * outgoing - 1) < 1e-9;
            }) && AmbientLoop.Gains(double.NaN) == (0, 1) && AmbientLoop.Gains(7) == AmbientLoop.Gains(1),
            "La potencia total del fundido es constante y tolera valores fuera de rango");

        Check(ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "El audio considera la app en foco solo con ventana activa, visible, sin minimizar y en primer plano");
        Check(!ApplicationAudioFocus.Evaluate(false, 100, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "Sin ventana WPF visible, activa y sin minimizar el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 100, 99, 42, foregroundVisible: true, foregroundMinimized: false),
            "Si otra aplicación está en primer plano el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 0, 42, 42, foregroundVisible: true, foregroundMinimized: false),
            "Sin ventana en primer plano el audio no está en foco");
        Check(!ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: true, foregroundMinimized: true)
            && !ApplicationAudioFocus.Evaluate(true, 100, 42, 42, foregroundVisible: false, foregroundMinimized: false),
            "Una ventana minimizada u oculta en Win32 no cuenta como foco para la música");

        await RunMusicTrackDisplayNameChecksAsync();
    }

    private static async Task RunMusicTrackDisplayNameChecksAsync()
    {
        // 1. Cleaner rules: exact screenshot case, converter ads, symbols, URLs, and preserved titles.
        var screenshotExample = "Tove+Lo+-+Blood+In+Your+Eyes+(Sub+español+++Lyrics)+_+GTA+6+Soundtrack [v52ePOGcZc0]";
        Check(MusicTrackTitleCleaner.Clean(screenshotExample) == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack",
            $"El ejemplo de captura se limpia exactamente como se pidió (obtenido: '{MusicTrackTitleCleaner.Clean(screenshotExample)}')");

        var y2mate = MusicTrackTitleCleaner.Clean("y2mate.com - Daft Punk - Instant Crush (Official Video) [320kbps]");
        Check(y2mate == "Daft Punk - Instant Crush",
            $"Se eliminan anuncios de y2mate, vídeo oficial y bitrate (obtenido: '{y2mate}')");

        var ytmp3 = MusicTrackTitleCleaner.Clean("ytmp3.cc_The_Weeknd_-_Blinding_Lights_(Official_Audio)_Descarga_gratis");
        Check(ytmp3 == "The Weeknd - Blinding Lights",
            $"Se eliminan anuncios de ytmp3, guiones bajos y descarga gratis (obtenido: '{ytmp3}')");

        var converter = MusicTrackTitleCleaner.Clean("Queen - Don't Stop Me Now - MP3 Converter - YouTube to MP3");
        Check(converter == "Queen - Don't Stop Me Now",
            $"Se eliminan coletillas de convertidor MP3 preservando apóstrofes (obtenido: '{converter}')");

        var spanishAd = MusicTrackTitleCleaner.Clean("Coldplay - Clocks (Convertido con y2mate) (Free Download)");
        Check(spanishAd == "Coldplay - Clocks",
            $"Se eliminan avisos en español e inglés entre paréntesis (obtenido: '{spanishAd}')");

        var downloadedFrom = MusicTrackTitleCleaner.Clean("Downloaded from mp3juices.cc - Nirvana - Smells Like Teen Spirit");
        Check(downloadedFrom == "Nirvana - Smells Like Teen Spirit",
            $"Se eliminan prefijos de sitio de descarga (obtenido: '{downloadedFrom}')");

        var emojisAndSymbols = MusicTrackTitleCleaner.Clean("🔥🔥 Linkin Park - Numb ★ [HD 1080p] (Letra Español) 🎵");
        Check(emojisAndSymbols == "Linkin Park - Numb",
            $"Se eliminan emojis, símbolos decorativos, calidad y letra (obtenido: '{emojisAndSymbols}')");

        var dotSeparated = MusicTrackTitleCleaner.Clean("Daft.Punk.Get.Lucky.320kbps");
        Check(dotSeparated == "Daft Punk Get Lucky",
            $"Los puntos de descarga se convierten en espacios y se quita el bitrate (obtenido: '{dotSeparated}')");

        var percentEncoded = MusicTrackTitleCleaner.Clean("Jos%C3%A9%20Jos%C3%A9%20-%20El%20Triste");
        Check(percentEncoded == "José José - El Triste",
            $"Se decodifican secuencias UTF-8 con porcentaje manteniendo tildes (obtenido: '{percentEncoded}')");

        // Preserved legitimate names and descriptors
        Check(MusicTrackTitleCleaner.Clean("AC+DC - Back In Black") == "AC+DC - Back In Black",
            "Se preserva AC+DC sin romper el +");
        Check(MusicTrackTitleCleaner.Clean("AC/DC - Highway to Hell") == "AC/DC - Highway to Hell",
            "Se preserva AC/DC con barra");
        Check(MusicTrackTitleCleaner.Clean("Florence + The Machine - Dog Days Are Over") == "Florence + The Machine - Dog Days Are Over",
            "Se preserva el signo + con espacios en nombres de bandas");
        Check(MusicTrackTitleCleaner.Clean("Queen - Bohemian Rhapsody (Live)") == "Queen - Bohemian Rhapsody (Live)",
            "Se preservan descriptores musicales válidos como (Live)");
        Check(MusicTrackTitleCleaner.Clean("Nirvana - About a Girl (Acoustic)") == "Nirvana - About a Girl (Acoustic)",
            "Se preservan descriptores como (Acoustic)");
        Check(MusicTrackTitleCleaner.Clean("Daft Punk - Harder Better Faster Stronger (Remix)") == "Daft Punk - Harder Better Faster Stronger (Remix)",
            "Se preservan descriptores como (Remix)");
        Check(MusicTrackTitleCleaner.Clean("Halo: Combat Evolved") == "Halo: Combat Evolved",
            "Se preservan dos puntos en títulos de bandas sonoras");
        Check(MusicTrackTitleCleaner.Clean("P!nk - Try") == "P!nk - Try",
            "Se preservan signos de exclamación dentro de nombres artísticos");
        Check(MusicTrackTitleCleaner.Clean("100% Love") == "100% Love",
            "Un porcentaje literal no se rompe al decodificar secuencias");

        // Tag resolution & fallback rules (contributing artists / TPE1 are never prepended)
        Check(MusicTrackTitleCleaner.ResolveFromTags(new AudioTrackTags("Canal Subtítulos", "Tove Lo - Blood In Your Eyes (Sub español + Lyrics) | GTA 6 Soundtrack")) == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack",
            "Los intérpretes colaboradores no se anteponen al título limpio del archivo");
        Check(MusicTrackTitleCleaner.ResolveFromTags(new AudioTrackTags("Tove Lo", "Blood In Your Eyes (Official Audio) [y2mate.com]")) == "Blood In Your Eyes",
            "Las etiquetas de título incrustadas se limpian sin añadir intérpretes colaboradores");
        Check(MusicTrackTitleCleaner.ResolveCleanTitle(@"C:\Music\[320kbps] (Official Audio) [y2mate.com].mp3", default(AudioTrackTags))
            == "[320kbps] (Official Audio) [y2mate.com]",
            "Si la limpieza deja vacío el nombre se conserva el nombre de archivo sin extensión");

        // 2. Embedded metadata tag readers (ID3v2, ID3v1, FLAC, M4A, WAV, corrupt/missing)
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var musicDir = Path.Combine(library.Root, "music");
        Directory.CreateDirectory(musicDir);

        var id3v2Path = Path.Combine(musicDir, "track_01_y2mate.com_[abc12345678].mp3");
        File.WriteAllBytes(id3v2Path, BuildSyntheticId3v2Mp3("Canal Subtítulos", "Tove Lo - Blood In Your Eyes [y2mate.com]"));
        var id3v2Tags = AudioTagReader.Read(id3v2Path);
        Check(id3v2Tags.Artist == "Canal Subtítulos" && id3v2Tags.Title == "Tove Lo - Blood In Your Eyes [y2mate.com]",
            "AudioTagReader lee artista y título desde ID3v2.3");
        Check(MusicTrackTitleCleaner.ResolveCleanTitle(id3v2Path) == "Tove Lo - Blood In Your Eyes",
            "ResolveCleanTitle usa el título limpio ID3v2 sin añadir intérpretes colaboradores");

        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNQcGj4DwADRAHgMqq/hAAAAABJRU5ErkJggg==");
        var artPath = Path.Combine(musicDir, "embedded-cover.mp3");
        File.WriteAllBytes(artPath, BuildSyntheticId3v2Mp3("Tove Lo", "Blood In Your Eyes", image));
        var artwork = AudioTagReader.ReadArtwork(artPath);
        Check(artwork.HasFrontCover && artwork.Picture?.SequenceEqual(image) == true
            && artwork.Album == "Sample album" && artwork.Track.Title == "Blood In Your Eyes",
            "The front cover and album are read even when they follow the artist and title frames");
        Check(await MusicArtworkService.LoadAsync(new LocalMusicTrack(artPath, "Track"), online: false, CancellationToken.None)
            is { IsFrozen: true }, "Embedded artwork is decoded for the panel without a network request");
        var queryTrack = new LocalMusicTrack(screenshotExample + ".mp3", "My renamed track");
        Check(MusicArtworkService.SearchTerms(queryTrack, default) == ("Tove Lo", "Blood In Your Eyes"),
            "Artwork search uses the cleaned filename rather than the chosen display title");

        using var catalog = JsonDocument.Parse("""
            {"recordings":[
              {"id":"a","title":"Blood in Your Eyes","length":161000,"artist-credit":[{"name":"Tove Lo"}],"releases":[
                {"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","title":"Grand Theft Auto VI: The Album","status":"Official","release-group":{"id":"dddddddd-dddd-dddd-dddd-dddddddddddd"}}]},
              {"id":"b","title":"Blood in Your Eyes","length":161219,"artist-credit":[{"name":"Tove Lo"}],"releases":[
                {"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","title":"Grand Theft Auto VI: The Album (Deluxe Edition)","status":"Official"},
                {"id":"cccccccc-cccc-cccc-cccc-cccccccccccc","title":"Grand Theft Auto VI: The Album","status":"Official"}]}
            ]}
            """);
        var coverLocations = MusicArtworkService.FindCoverLocations(catalog.RootElement, "Tove Lo", "Blood In Your Eyes", null).ToArray();
        Check(coverLocations[0] == new MusicArtworkService.CoverLocation(Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"), true)
            && coverLocations.Skip(1).Select(location => location.Id)
                .SequenceEqual([Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc")]),
            "Artwork search uses the shared soundtrack when closely matching recording entries have different IDs");

        // Collaborator suffixes (ft./with) are stripped for search while legitimate subtitles like (Airlock) stay intact.
        Check(MusicArtworkService.SearchTerms(new LocalMusicTrack("French Montana - Unforgettable ft. Swae Lee.mp3", "Display"), default)
            == ("French Montana", "Unforgettable"),
            "La búsqueda de carátulas elimina 'ft.' del título para encontrar el tema original");
        Check(MusicArtworkService.SearchTerms(new LocalMusicTrack("Elderbrook - Inner Light with Bob Moses.mp3", "Display"), default)
            == ("Elderbrook", "Inner Light"),
            "La búsqueda de carátulas elimina 'with ...' del título para encontrar colaboraciones");
        Check(MusicArtworkService.SearchTerms(new LocalMusicTrack("Glass Animals - A Tear In Space (Airlock).mp3", "Display"), default)
            == ("Glass Animals", "A Tear In Space (Airlock)"),
            "La búsqueda de carátulas conserva subtítulos legítimos como (Airlock)");

        // Secondary source: iTunes Search API matching, 300x300 upgrade, remix deprioritization, and host validation.
        using var itunesJson = JsonDocument.Parse("""
            {"results":[
              {"artistName":"French Montana","trackName":"Unforgettable (feat. Swae Lee) [Slushii Remix]","collectionName":"Unforgettable Remix","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/remix/100x100bb.jpg"},
              {"artistName":"French Montana","trackName":"Unforgettable (feat. Swae Lee)","collectionName":"Jungle Rules","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/original/100x100bb.jpg"},
              {"artistName":"Karaoke Tribute","trackName":"Unforgettable (Karaoke Version)","collectionName":"Karaoke","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/karaoke/100x100bb.jpg"},
              {"artistName":"French Montana","trackName":"Unforgettable","collectionName":"Untrusted","artworkUrl100":"https://evil.example/100x100bb.jpg"}
            ]}
            """);
        var itunesUrls = MusicArtworkService.FindItunesArtworkUrls(itunesJson.RootElement, "French Montana", "Unforgettable", null).ToArray();
        Check(itunesUrls.Length >= 2
            && itunesUrls[0].AbsoluteUri == "https://is1-ssl.mzstatic.com/image/thumb/original/300x300bb.jpg"
            && itunesUrls.All(uri => uri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase)),
            "iTunes prioriza la grabación original en 300x300 frente a remixes y descarta dominios no autorizados");

        using var itunesCollab = JsonDocument.Parse("""
            {"results":[
              {"artistName":"Tove Lo","trackName":"Borderline","collectionName":"Dirt Femme","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/wrong/100x100bb.jpg"},
              {"artistName":"Elderbrook & Bob Moses","trackName":"Inner Light","collectionName":"Inner Light - Single","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/elder/100x100bb.jpg"}
            ]}
            """);
        Check(!MusicArtworkService.FindItunesArtworkUrls(itunesCollab.RootElement, "Tove Lo", "Blood In Your Eyes", null).Any(),
            "iTunes rechaza canciones distintas del mismo artista");
        Check(MusicArtworkService.FindItunesArtworkUrls(itunesCollab.RootElement, "Elderbrook", "Inner Light", null).First().AbsoluteUri
            == "https://is1-ssl.mzstatic.com/image/thumb/elder/300x300bb.jpg",
            "iTunes empareja créditos compartidos como 'Elderbrook & Bob Moses'");

        // Tertiary source: Deezer Public API matching and host validation.
        using var deezerJson = JsonDocument.Parse("""
            {"data":[
              {"title":"Blood In Your Eyes (from GTAVI: The Album)","title_short":"Blood In Your Eyes","artist":{"name":"Tove Lo"},"album":{"title":"GTAVI: The Album","cover_medium":"https://cdn-images.dzcdn.net/images/cover/tove/250x250.jpg"}},
              {"title":"Blood In Your Eyes","title_short":"Blood In Your Eyes","artist":{"name":"Tove Lo"},"album":{"title":"Bad","cover_medium":"http://insecure.dzcdn.net/cover.jpg"}}
            ]}
            """);
        var deezerUrls = MusicArtworkService.FindDeezerArtworkUrls(deezerJson.RootElement, "Tove Lo", "Blood In Your Eyes", null).ToArray();
        Check(deezerUrls.Length == 1 && deezerUrls[0].AbsoluteUri == "https://cdn-images.dzcdn.net/images/cover/tove/250x250.jpg",
            "Deezer encuentra portadas con subtítulo de banda sonora y exige HTTPS en dzcdn.net");

        // Vinyl full-bleed cover normalization: transparent bars, solid black letterbox bars, and wide images.
        var transparentPaddedPng = BuildSyntheticPng(120, 120, (x, y) => y < 24 || y >= 96 ? (0, 0, 0, 0) : (200, 120, 40, 255));
        var decodedTransparent = MusicArtworkService.Decode(transparentPaddedPng);
        Check(decodedTransparent is not null
            && decodedTransparent.PixelWidth == decodedTransparent.PixelHeight
            && decodedTransparent.PixelWidth == 72
            && SamplePixel(decodedTransparent, 36, 0).A == 255
            && SamplePixel(decodedTransparent, 36, 71).A == 255,
            "Las carátulas con márgenes transparentes arriba y abajo se recortan a un cuadrado completo");

        var letterboxedPng = BuildSyntheticPng(160, 120, (x, y) => y < 20 || y >= 100 ? (0, 0, 0, 255) : (30, 180, 90, 255));
        var decodedLetterbox = MusicArtworkService.Decode(letterboxedPng);
        Check(decodedLetterbox is not null
            && decodedLetterbox.PixelWidth == decodedLetterbox.PixelHeight
            && decodedLetterbox.PixelWidth == 80
            && SamplePixel(decodedLetterbox, 40, 0).G > 150
            && SamplePixel(decodedLetterbox, 40, 79).G > 150,
            "Las carátulas con franjas negras tipo 16:9 se recortan para cubrir el círculo completo");

        var solidCoverPng = BuildSyntheticPng(100, 100, (_, _) => (240, 240, 240, 255));
        var decodedSolid = MusicArtworkService.Decode(solidCoverPng);
        Check(decodedSolid is not null && decodedSolid.PixelWidth == 100 && decodedSolid.PixelHeight == 100,
            "Una portada minimalista de color uniforme se conserva intacta");

        var id3v1Path = Path.Combine(musicDir, "raw_id3v1.mp3");
        File.WriteAllBytes(id3v1Path, BuildSyntheticId3v1Mp3("Daft Punk", "Veridis Quo"));
        var id3v1Tags = AudioTagReader.Read(id3v1Path);
        Check(id3v1Tags.Artist == "Daft Punk" && id3v1Tags.Title == "Veridis Quo",
            "AudioTagReader lee etiquetas ID3v1 cuando no existe cabecera ID3v2");

        var flacPath = Path.Combine(musicDir, "raw_flac.flac");
        File.WriteAllBytes(flacPath, BuildSyntheticFlac("Gustav Holst", "Mars"));
        var flacTags = AudioTagReader.Read(flacPath);
        Check(flacTags.Artist == "Gustav Holst" && flacTags.Title == "Mars",
            "AudioTagReader lee comentarios Vorbis desde FLAC");

        var m4aPath = Path.Combine(musicDir, "raw_m4a.m4a");
        File.WriteAllBytes(m4aPath, BuildSyntheticM4a("Hans Zimmer", "Time"));
        var m4aTags = AudioTagReader.Read(m4aPath);
        Check(m4aTags.Artist == "Hans Zimmer" && m4aTags.Title == "Time",
            "AudioTagReader lee átomos ilst desde M4A");

        var wavPath = Path.Combine(musicDir, "raw_wav.wav");
        File.WriteAllBytes(wavPath, BuildSyntheticWav("Martin O'Donnell", "Halo Theme"));
        var wavTags = AudioTagReader.Read(wavPath);
        Check(wavTags.Artist == "Martin O'Donnell" && wavTags.Title == "Halo Theme",
            "AudioTagReader lee metadatos LIST/INFO desde WAV");

        var corruptPath = Path.Combine(musicDir, "corrupt.mp3");
        File.WriteAllBytes(corruptPath, [0x49, 0x44, 0x33, 0x03, 0x00, 0x00]); // truncated ID3 header
        Check(AudioTagReader.Read(corruptPath) == default(AudioTrackTags)
            && AudioTagReader.Read(Path.Combine(musicDir, "missing.mp3")) == default(AudioTrackTags),
            "AudioTagReader tolera archivos truncados o inexistentes sin lanzar excepciones");

        // 3. Coordinator end-to-end: default clean name, per-track mode switching, persistence, game link, legacy reload, removal.
        var messyFilePath = Path.Combine(musicDir, screenshotExample + ".mp3");
        File.WriteAllBytes(messyFilePath, [0x00, 0x01, 0x02, 0x03]); // no tags -> falls back to cleaned filename

        await RunOnDispatcherThreadAsync(async dispatcher =>
        {
            using (var coordinator = new AudioPlaybackCoordinator(library.Store, dispatcher))
            {
                await coordinator.LoadAsync();
                await coordinator.AddMusicFilesAsync([messyFilePath, id3v2Path]);

                Check(!coordinator.OnlineArtworkEnabled && !coordinator.ShuffleEnabled && coordinator.CanShuffle,
                    "The queue allows shuffle with two tracks and online cover lookup starts disabled");
                coordinator.ShuffleEnabled = true;
                coordinator.OnlineArtworkEnabled = true;
                coordinator.ShuffleEnabled = false;
                coordinator.ShuffleEnabled = true;

                Check(coordinator.MusicTracks.Count == 2,
                    "Se importan las pistas de música sin bloqueo");
                var messyTrack = coordinator.MusicTracks.First(item => string.Equals(item.Path, messyFilePath, StringComparison.OrdinalIgnoreCase));
                var taggedTrack = coordinator.MusicTracks.First(item => string.Equals(item.Path, id3v2Path, StringComparison.OrdinalIgnoreCase));

                Check(messyTrack.DisplayNameMode == MusicTrackDisplayNameMode.Clean
                    && messyTrack.Title == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack"
                    && messyTrack.ResolvedFileNameTitle == screenshotExample,
                    "Por defecto se muestra el nombre limpio y se conserva el nombre real del archivo");
                Check(taggedTrack.DisplayNameMode == MusicTrackDisplayNameMode.Clean
                    && taggedTrack.Title == "Tove Lo - Blood In Your Eyes",
                    "Una pista con etiquetas válidas muestra el título limpio sin intérpretes colaboradores");

                // Assign track to game and verify label follows display-name changes while preserving file path identity
                coordinator.SelectedTrack = messyTrack;
                coordinator.SelectGame(77);
                await coordinator.AssignCurrentTrackToGameAsync(77);
                Check(coordinator.SelectedGameMusicLabel == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack",
                    "La música asignada al juego usa el nombre limpio de la pista");
                Check(!coordinator.CanShuffle && coordinator.ActiveQueue.Count == 1 && coordinator.ShuffleEnabled,
                    "Game-specific playback keeps its single-track queue without losing the shuffle preference");


                var asFileName = await coordinator.UpdateTrackDisplayNameAsync(messyTrack, MusicTrackDisplayNameMode.FileName);
                Check(asFileName is not null
                    && asFileName.DisplayNameMode == MusicTrackDisplayNameMode.FileName
                    && asFileName.Title == screenshotExample
                    && coordinator.SelectedTrack?.Title == screenshotExample
                    && coordinator.SelectedGameMusicLabel == screenshotExample,
                    "Cambiar a nombre del archivo actualiza la pista, la selección y la etiqueta del juego");

                var asCustom = await coordinator.UpdateTrackDisplayNameAsync(asFileName, MusicTrackDisplayNameMode.Custom, "  Mi tema GTA 6  ");
                Check(asCustom is not null
                    && asCustom.DisplayNameMode == MusicTrackDisplayNameMode.Custom
                    && asCustom.Title == "Mi tema GTA 6"
                    && coordinator.SelectedGameMusicLabel == "Mi tema GTA 6",
                    "Cambiar a nombre personalizado aplica el recorte y actualiza todas las etiquetas");
            }

            // Reload in a fresh coordinator to verify persistence across restart
            using (var reloaded = new AudioPlaybackCoordinator(library.Store, dispatcher))
            {
                await reloaded.LoadAsync();
                Check(reloaded.ShuffleEnabled && reloaded.OnlineArtworkEnabled,
                    "Shuffle and online artwork preferences survive a coordinator reload");
                reloaded.SelectGame(77);
                var persisted = reloaded.MusicTracks.First(item => string.Equals(item.Path, messyFilePath, StringComparison.OrdinalIgnoreCase));
                Check(persisted.DisplayNameMode == MusicTrackDisplayNameMode.Custom
                    && persisted.Title == "Mi tema GTA 6"
                    && reloaded.SelectedGameMusicLabel == "Mi tema GTA 6",
                    "El modo elegido y el nombre personalizado persisten tras recargar la app");

                // Switching back to Clean removes override
                var backToClean = await reloaded.UpdateTrackDisplayNameAsync(persisted, MusicTrackDisplayNameMode.Clean);
                Check(backToClean is not null
                    && backToClean.DisplayNameMode == MusicTrackDisplayNameMode.Clean
                    && backToClean.Title == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack",
                    "Volver a nombre limpio restaura el título calculado");

                // Switch to FileName and then remove track to verify override cleanup
                var toRemove = await reloaded.UpdateTrackDisplayNameAsync(backToClean, MusicTrackDisplayNameMode.FileName);
                await reloaded.RemoveMusicTrackAsync(toRemove);
                var rawNamesPref = await library.Store.GetPreferenceAsync("audio.music.trackNames");
                Check(string.IsNullOrWhiteSpace(rawNamesPref) || !rawNamesPref.Contains(Path.GetFileName(messyFilePath), StringComparison.OrdinalIgnoreCase),
                    "Al eliminar una pista también se limpia su preferencia de nombre mostrado");
            }

            // Legacy audio.music.tracks without audio.music.trackNames defaults to Clean and preserves missing-file suffix
            var missingPath = Path.Combine(musicDir, "Daft+Punk+-+Around+The+World+(Official+Video)+[320kbps].mp3");
            var legacyProfile = await library.Store.CreateLocalProfileAsync("Legacy music profile");
            await library.Store.SwitchLocalProfileAsync(legacyProfile.Id);
            await library.Store.SetPreferenceAsync("audio.music.tracks", JsonSerializer.Serialize(new[] { messyFilePath, missingPath }));
            using (var legacyCoordinator = new AudioPlaybackCoordinator(library.Store, dispatcher))
            {
                await legacyCoordinator.LoadAsync();
                Check(legacyCoordinator.MusicTracks.Count == 2
                    && legacyCoordinator.MusicTracks[0].DisplayNameMode == MusicTrackDisplayNameMode.Clean
                    && legacyCoordinator.MusicTracks[0].Title == "Tove Lo - Blood In Your Eyes GTA 6 Soundtrack",
                    "Las pistas guardadas previamente sin preferencia de nombre se muestran en modo limpio por defecto");

                var missingTrack = legacyCoordinator.MusicTracks[1];
                var missingSuffix = " · " + LocalizationService.TranslateKey("AudioMissingFile");
                Check(!missingTrack.IsAvailable
                    && missingTrack.Title == "Daft Punk - Around The World"
                    && missingTrack.AvailabilityLabel == "Daft Punk - Around The World" + missingSuffix,
                    "Una pista no encontrada conserva el sufijo de archivo no disponible junto al nombre limpio");
            }
        });
    }

    private static Task RunOnDispatcherThreadAsync(Func<Dispatcher, Task> work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await work(dispatcher); completion.TrySetResult(); }
                catch (Exception error) { completion.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static byte[] BuildSyntheticId3v2Mp3(string artist, string title, byte[]? cover = null)
    {
        static byte[] BuildFrame(string id, string text)
        {
            var textBytes = Encoding.UTF8.GetBytes(text);
            var payloadLength = 1 + textBytes.Length;
            var frame = new byte[10 + payloadLength];
            Encoding.ASCII.GetBytes(id, frame.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), payloadLength);
            frame[10] = 3; // UTF-8
            textBytes.CopyTo(frame, 11);
            return frame;
        }

        var tpe1 = BuildFrame("TPE1", artist);
        var tit2 = BuildFrame("TIT2", title);
        var album = cover is null ? [] : BuildFrame("TALB", "Sample album");
        byte[] picture = [];
        if (cover is not null)
        {
            byte[] prefix = [0, .. Encoding.ASCII.GetBytes("image/png"), 0, 3, 0];
            picture = new byte[10 + prefix.Length + cover.Length];
            Encoding.ASCII.GetBytes("APIC", picture.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32BigEndian(picture.AsSpan(4, 4), prefix.Length + cover.Length);
            prefix.CopyTo(picture, 10);
            cover.CopyTo(picture, 10 + prefix.Length);
        }
        var tagSize = tpe1.Length + tit2.Length + album.Length + picture.Length;
        var output = new byte[10 + tagSize];
        Encoding.ASCII.GetBytes("ID3", output.AsSpan(0, 3));
        output[3] = 3; // v2.3
        output[6] = (byte)((tagSize >> 21) & 0x7F);
        output[7] = (byte)((tagSize >> 14) & 0x7F);
        output[8] = (byte)((tagSize >> 7) & 0x7F);
        output[9] = (byte)(tagSize & 0x7F);
        tpe1.CopyTo(output, 10);
        tit2.CopyTo(output, 10 + tpe1.Length);
        album.CopyTo(output, 10 + tpe1.Length + tit2.Length);
        picture.CopyTo(output, 10 + tpe1.Length + tit2.Length + album.Length);
        return output;
    }

    private static byte[] BuildSyntheticId3v1Mp3(string artist, string title)
    {
        var output = new byte[160];
        var tagOffset = output.Length - 128;
        Encoding.ASCII.GetBytes("TAG", output.AsSpan(tagOffset, 3));
        Encoding.Latin1.GetBytes(title, output.AsSpan(tagOffset + 3, Math.Min(30, title.Length)));
        Encoding.Latin1.GetBytes(artist, output.AsSpan(tagOffset + 33, Math.Min(30, artist.Length)));
        return output;
    }

    private static byte[] BuildSyntheticFlac(string artist, string title)
    {
        using var comment = new MemoryStream();
        static void WriteLeString(Stream s, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
            s.Write(len);
            s.Write(bytes);
        }

        WriteLeString(comment, "LauncherLess");
        Span<byte> count = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(count, 2);
        comment.Write(count);
        WriteLeString(comment, $"ARTIST={artist}");
        WriteLeString(comment, $"TITLE={title}");
        var payload = comment.ToArray();

        using var output = new MemoryStream();
        output.Write(Encoding.ASCII.GetBytes("fLaC"));
        output.WriteByte(0x84); // last block + VorbisComment (4)
        output.WriteByte((byte)((payload.Length >> 16) & 0xFF));
        output.WriteByte((byte)((payload.Length >> 8) & 0xFF));
        output.WriteByte((byte)(payload.Length & 0xFF));
        output.Write(payload);
        return output.ToArray();
    }

    private static byte[] BuildSyntheticM4a(string artist, string title)
    {
        static byte[] Box(string type, byte[] payload)
        {
            var box = new byte[8 + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(box.AsSpan(0, 4), box.Length);
            Encoding.Latin1.GetBytes(type, box.AsSpan(4, 4));
            payload.CopyTo(box, 8);
            return box;
        }

        static byte[] DataItem(string atom, string text)
        {
            var textBytes = Encoding.UTF8.GetBytes(text);
            var dataPayload = new byte[8 + textBytes.Length];
            dataPayload[3] = 1; // UTF-8
            textBytes.CopyTo(dataPayload, 8);
            return Box(atom, Box("data", dataPayload));
        }

        var nam = DataItem("\u00A9nam", title);
        var art = DataItem("\u00A9ART", artist);
        var ilstPayload = new byte[nam.Length + art.Length];
        nam.CopyTo(ilstPayload, 0);
        art.CopyTo(ilstPayload, nam.Length);
        var ilst = Box("ilst", ilstPayload);

        var metaPayload = new byte[4 + ilst.Length]; // 4-byte FullBox version+flags
        ilst.CopyTo(metaPayload, 4);
        var meta = Box("meta", metaPayload);
        var udta = Box("udta", meta);
        var moov = Box("moov", udta);
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0"));

        var output = new byte[ftyp.Length + moov.Length];
        ftyp.CopyTo(output, 0);
        moov.CopyTo(output, ftyp.Length);
        return output;
    }

    private static byte[] BuildSyntheticWav(string artist, string title)
    {
        static byte[] SubChunk(string id, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text + "\0");
            var pad = (bytes.Length & 1) == 1 ? 1 : 0;
            var chunk = new byte[8 + bytes.Length + pad];
            Encoding.ASCII.GetBytes(id, chunk.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4, 4), bytes.Length);
            bytes.CopyTo(chunk, 8);
            return chunk;
        }

        var inam = SubChunk("INAM", title);
        var iart = SubChunk("IART", artist);
        var listSize = 4 + inam.Length + iart.Length;
        using var ms = new MemoryStream();
        Span<byte> len = stackalloc byte[4];

        ms.Write(Encoding.ASCII.GetBytes("RIFF"));
        BinaryPrimitives.WriteInt32LittleEndian(len, 4 + 8 + listSize);
        ms.Write(len);
        ms.Write(Encoding.ASCII.GetBytes("WAVE"));
        ms.Write(Encoding.ASCII.GetBytes("LIST"));
        BinaryPrimitives.WriteInt32LittleEndian(len, listSize);
        ms.Write(len);
        ms.Write(Encoding.ASCII.GetBytes("INFO"));
        ms.Write(inam);
        ms.Write(iart);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticPng(int width, int height, Func<int, int, (int R, int G, int B, int A)> pixel)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                var offset = y * stride + x * 4;
                pixels[offset] = (byte)b;
                pixels[offset + 1] = (byte)g;
                pixels[offset + 2] = (byte)r;
                pixels[offset + 3] = (byte)a;
            }
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(BitmapSource bitmap, int x, int y)
    {
        var source = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        source.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return (pixel[2], pixel[1], pixel[0], pixel[3]);
    }
}
