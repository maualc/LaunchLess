using System.Buffers.Binary;
using System.IO;
using System.Text;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

public static class Block3MusicChecks
{
    private static readonly byte[] MinimalPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, 0xDE
    ];

    private static readonly byte[] MinimalJpeg =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9
    ];

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "launchless-block3-music-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckId3v2AndArtwork(root);
            CheckId3v22Legacy(root);
            CheckId3v1Fallback(root);
            CheckFlacVorbisAndPicture(root);
            CheckMp4IlstAndCover(root);
            CheckTrackTitleCleanup();
            await CheckArtworkServiceAsync(root);
            await CheckLibraryAndQueueModesAsync(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void CheckId3v2AndArtwork(string root)
    {
        var mp3Path = Path.Combine(root, "id3v23.mp3");
        File.WriteAllBytes(mp3Path, BuildId3v23Mp3("City of Tears", "Christopher Larkin", "Hollow Knight OST", MinimalPng));

        var tags = CoreAudioTagReader.Read(mp3Path);
        Assert(tags.Title == "City of Tears", $"Expected ID3v2.3 title, got '{tags.Title}'.");
        Assert(tags.Artist == "Christopher Larkin", $"Expected ID3v2.3 artist, got '{tags.Artist}'.");
        Assert(tags.Album == "Hollow Knight OST", $"Expected ID3v2.3 album, got '{tags.Album}'.");

        var art = CoreAudioTagReader.ReadArtwork(mp3Path);
        Assert(art.HasFrontCover, "Expected ID3v2.3 APIC front cover.");
        Assert(art.Picture is not null && art.Picture.SequenceEqual(MinimalPng), "Expected exact PNG bytes from ID3v2.3 APIC.");
        Assert(art.PictureMimeType == "image/png", $"Expected image/png mime, got '{art.PictureMimeType}'.");
    }

    private static void CheckId3v22Legacy(string root)
    {
        var mp3Path = Path.Combine(root, "id3v22.mp3");
        File.WriteAllBytes(mp3Path, BuildId3v22Mp3("Greenpath", "Christopher Larkin", "Hollow Knight", MinimalJpeg));

        var art = CoreAudioTagReader.ReadArtwork(mp3Path);
        Assert(art.Track.Title == "Greenpath", $"Expected ID3v2.2 TT2 title, got '{art.Track.Title}'.");
        Assert(art.Track.Artist == "Christopher Larkin", $"Expected ID3v2.2 TP1 artist, got '{art.Track.Artist}'.");
        Assert(art.Album == "Hollow Knight", $"Expected ID3v2.2 TAL album, got '{art.Album}'.");
        Assert(art.Picture is not null && art.Picture.SequenceEqual(MinimalJpeg), "Expected JPEG bytes from ID3v2.2 PIC.");
    }

    private static void CheckId3v1Fallback(string root)
    {
        var mp3Path = Path.Combine(root, "id3v1.mp3");
        var data = new byte[256];
        var tagOffset = data.Length - 128;
        Encoding.ASCII.GetBytes("TAG").CopyTo(data, tagOffset);
        Encoding.Latin1.GetBytes("Dirtmouth").CopyTo(data, tagOffset + 3);
        Encoding.Latin1.GetBytes("Larkin").CopyTo(data, tagOffset + 33);
        Encoding.Latin1.GetBytes("Hallownest").CopyTo(data, tagOffset + 63);
        File.WriteAllBytes(mp3Path, data);

        var tags = CoreAudioTagReader.Read(mp3Path);
        Assert(tags.Title == "Dirtmouth", $"Expected ID3v1 title, got '{tags.Title}'.");
        Assert(tags.Artist == "Larkin", $"Expected ID3v1 artist, got '{tags.Artist}'.");
        Assert(tags.Album == "Hallownest", $"Expected ID3v1 album, got '{tags.Album}'.");
    }

    private static void CheckFlacVorbisAndPicture(string root)
    {
        var flacPath = Path.Combine(root, "track.flac");
        File.WriteAllBytes(flacPath, BuildFlac("First Steps", "Lena Raine", "Celeste OST", MinimalPng));

        var art = CoreAudioTagReader.ReadArtwork(flacPath);
        Assert(art.Track.Title == "First Steps", $"Expected FLAC title, got '{art.Track.Title}'.");
        Assert(art.Track.Artist == "Lena Raine", $"Expected FLAC artist, got '{art.Track.Artist}'.");
        Assert(art.Album == "Celeste OST", $"Expected FLAC album, got '{art.Album}'.");
        Assert(art.HasFrontCover && art.Picture is not null && art.Picture.SequenceEqual(MinimalPng), "Expected FLAC METADATA_BLOCK_PICTURE PNG.");
    }

    private static void CheckMp4IlstAndCover(string root)
    {
        var m4aPath = Path.Combine(root, "track.m4a");
        File.WriteAllBytes(m4aPath, BuildMp4("Resurrections", "Lena Raine", "Celeste", MinimalJpeg));

        var art = CoreAudioTagReader.ReadArtwork(m4aPath);
        Assert(art.Track.Title == "Resurrections", $"Expected M4A ©nam title, got '{art.Track.Title}'.");
        Assert(art.Track.Artist == "Lena Raine", $"Expected M4A ©ART artist, got '{art.Track.Artist}'.");
        Assert(art.Album == "Celeste", $"Expected M4A ©alb album, got '{art.Album}'.");
        Assert(art.Picture is not null && art.Picture.SequenceEqual(MinimalJpeg), "Expected M4A covr JPEG.");
    }

    private static void CheckTrackTitleCleanup()
    {
        Assert(CoreAudioTagReader.CleanTrackTitle("01 - City_of_Tears (Official Audio).mp3") == "City of Tears",
            "Should strip track number, underscores, noise tag, and extension.");
        Assert(CoreAudioTagReader.CleanTrackTitle("1-04. Scattered_and_Lost [FLAC]") == "Scattered and Lost",
            "Should strip disc-track number, underscores, and [FLAC].");
        Assert(CoreAudioTagReader.CleanTrackTitle("CD2 - 12 - Reach for the Summit - Original Game Soundtrack") == "Reach for the Summit",
            "Should strip CD prefix and trailing soundtrack noise.");
        Assert(CoreAudioTagReader.CleanTrackTitle(null, @"C:\Music\03_Main_Theme_[320kbps].ogg") == "Main Theme",
            "Should clean fallback filename when raw title is null.");
    }

    private static async Task CheckArtworkServiceAsync(string root)
    {
        var cacheDir = Path.Combine(root, "profile-cache");
        var service = new CoreMusicArtworkService(cacheDir);

        // 1. Embedded artwork extraction & caching
        var embeddedDir = Path.Combine(root, "embedded");
        Directory.CreateDirectory(embeddedDir);
        var mp3Path = Path.Combine(embeddedDir, "01_Track.mp3");
        File.WriteAllBytes(mp3Path, BuildId3v23Mp3("Track", "Artist", "Album", MinimalPng));

        var cachedPath = await service.ResolveArtworkPathAsync(mp3Path);
        Assert(!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath), "Embedded artwork must be cached to disk.");
        Assert(cachedPath!.StartsWith(service.CacheDirectory, StringComparison.OrdinalIgnoreCase), "Cached artwork must reside under profile cache dir.");
        Assert(File.ReadAllBytes(cachedPath).SequenceEqual(MinimalPng), "Cached artwork bytes must match embedded PNG.");

        // 2. Sibling cover.jpg / front.png fallback
        var siblingDir = Path.Combine(root, "sibling");
        Directory.CreateDirectory(siblingDir);
        var plainTrack = Path.Combine(siblingDir, "02_Plain.mp3");
        File.WriteAllBytes(plainTrack, new byte[64]);
        var frontPng = Path.Combine(siblingDir, "front.png");
        File.WriteAllBytes(frontPng, MinimalPng);

        var resolvedSibling = service.ResolveArtworkPath(plainTrack);
        Assert(string.Equals(resolvedSibling, frontPng, StringComparison.OrdinalIgnoreCase),
            $"Expected sibling front.png fallback, got '{resolvedSibling}'.");
    }

    private static async Task CheckLibraryAndQueueModesAsync(string root)
    {
        var dbPath = Path.Combine(root, "library.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync();

        var musicDir = Path.Combine(root, "Music");
        var ostDir = Path.Combine(root, "GameOst");
        Directory.CreateDirectory(musicDir);
        Directory.CreateDirectory(ostDir);

        var t1Path = Path.Combine(musicDir, "01_Alpha_Track.mp3");
        var t2Path = Path.Combine(musicDir, "02_Beta_Track.flac");
        var t3Path = Path.Combine(musicDir, "03_Gamma_Track.m4a");
        var ostPath = Path.Combine(ostDir, "01_Boss_Theme.mp3");

        File.WriteAllBytes(t1Path, BuildId3v23Mp3("01 - Alpha_Track (Official Audio)", "Composer A", "Vol 1", MinimalPng));
        File.WriteAllBytes(t2Path, BuildFlac("Beta Track", "Composer B", "Vol 1", MinimalPng));
        File.WriteAllBytes(t3Path, BuildMp4("Gamma Track", "Composer C", "Vol 1", MinimalJpeg));
        File.WriteAllBytes(ostPath, BuildId3v23Mp3("Boss Theme", "OST Composer", "Bosses", MinimalPng));

        var artworkService = new CoreMusicArtworkService(Path.Combine(root, "cache"));
        var lib = new CoreLocalMusicLibraryService(store, artworkService, new Random(42));
        await lib.AddMusicFolderAsync(musicDir);
        await lib.AssignGameSoundtrackAsync(77, ostDir);

        var scanned = await lib.ScanLibraryAsync();
        Assert(scanned.Count == 3, $"Expected 3 scanned tracks, got {scanned.Count}.");
        Assert(scanned[0].Title == "Alpha Track", $"Expected cleaned title 'Alpha Track', got '{scanned[0].Title}'.");
        Assert(!string.IsNullOrWhiteSpace(scanned[0].ArtworkPath), "Expected resolved artwork path on scanned track.");

        // Custom title persistence
        var renamed = await lib.SetCustomTitleAsync(t1Path, "My Custom Alpha", MusicTrackDisplayNameMode.Custom);
        Assert(renamed?.Title == "My Custom Alpha", "Custom title should update immediately.");

        // Reload from LibraryStore to verify persistence
        var reloaded = new CoreLocalMusicLibraryService(store, artworkService, new Random(42));
        await reloaded.LoadAsync();
        Assert(reloaded.MusicFolders.Count == 1, "Music folder must persist in LibraryStore.");
        Assert(reloaded.GetGameSoundtrackFolder(77) is not null, "Per-game soundtrack mapping must persist.");
        var reloadedTracks = await reloaded.ScanLibraryAsync();
        Assert(reloadedTracks[0].Title == "My Custom Alpha", $"Expected persisted custom title, got '{reloadedTracks[0].Title}'.");

        var ostTracks = await reloaded.GetGameSoundtrackTracksAsync(77);
        Assert(ostTracks.Count == 1 && ostTracks[0].GameId == 77, "Per-game soundtrack scan must return game tracks.");

        // Queue + RepeatMode.Off / All / One
        reloaded.SetQueue(reloadedTracks);
        reloaded.SetShuffleEnabled(false);
        reloaded.SetRepeatMode(MusicRepeatMode.Off);
        Assert(reloaded.CurrentIndex == 0, "Queue should start at index 0.");
        Assert(reloaded.Next()?.Path == reloadedTracks[1].Path, "Next should move to index 1.");
        Assert(reloaded.Next()?.Path == reloadedTracks[2].Path, "Next should move to index 2.");
        Assert(reloaded.Next() is null, "RepeatMode.Off must return null past end of queue.");

        reloaded.SetRepeatMode(MusicRepeatMode.All);
        Assert(reloaded.Next()?.Path == reloadedTracks[0].Path, "RepeatMode.All must wrap to index 0.");
        Assert(reloaded.Previous()?.Path == reloadedTracks[2].Path, "Previous with RepeatMode.All must wrap to last track.");

        reloaded.SetRepeatMode(MusicRepeatMode.One);
        var currentBefore = reloaded.CurrentTrack!.Path;
        Assert(reloaded.Next(userInitiated: false)?.Path == currentBefore, "RepeatMode.One auto-advance must repeat current track.");
        Assert(reloaded.Next(userInitiated: true)?.Path != currentBefore, "RepeatMode.One user Next must advance.");

        // Shuffle + Previous history
        reloaded.SetRepeatMode(MusicRepeatMode.All);
        reloaded.SetShuffleEnabled(true);
        var startPath = reloaded.CurrentTrack!.Path;
        var nextShuffled = reloaded.Next(userInitiated: true);
        Assert(nextShuffled is not null && nextShuffled.Path != startPath, "Shuffle Next should pick a different track.");
        var backShuffled = reloaded.Previous();
        Assert(backShuffled?.Path == startPath, "Shuffle Previous must navigate back through shuffle history.");
    }

    // ---- Binary Fixture Builders ----

    private static byte[] BuildId3v23Mp3(string title, string artist, string album, byte[] picture)
    {
        using var frames = new MemoryStream();
        WriteId3v23TextFrame(frames, "TIT2", title);
        WriteId3v23TextFrame(frames, "TPE1", artist);
        WriteId3v23TextFrame(frames, "TALB", album);

        using var apic = new MemoryStream();
        apic.WriteByte(0); // Latin1
        apic.Write(Encoding.ASCII.GetBytes("image/png"));
        apic.WriteByte(0);
        apic.WriteByte(3); // Front cover
        apic.WriteByte(0); // Empty description
        apic.Write(picture);
        WriteId3v23Frame(frames, "APIC", apic.ToArray());

        var body = frames.ToArray();
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("ID3"));
        ms.WriteByte(3); // v2.3
        ms.WriteByte(0);
        ms.WriteByte(0);
        WriteSynchsafe(ms, body.Length);
        ms.Write(body);
        ms.Write(new byte[32]); // dummy audio padding
        return ms.ToArray();
    }

    private static void WriteId3v23TextFrame(Stream target, string id, string text)
    {
        var textBytes = Encoding.UTF8.GetBytes(text);
        var payload = new byte[1 + textBytes.Length];
        payload[0] = 3; // UTF-8
        textBytes.CopyTo(payload, 1);
        WriteId3v23Frame(target, id, payload);
    }

    private static void WriteId3v23Frame(Stream target, string id, byte[] payload)
    {
        target.Write(Encoding.ASCII.GetBytes(id));
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        target.Write(len);
        target.WriteByte(0);
        target.WriteByte(0);
        target.Write(payload);
    }

    private static byte[] BuildId3v22Mp3(string title, string artist, string album, byte[] jpeg)
    {
        using var frames = new MemoryStream();
        WriteId3v22TextFrame(frames, "TT2", title);
        WriteId3v22TextFrame(frames, "TP1", artist);
        WriteId3v22TextFrame(frames, "TAL", album);

        using var pic = new MemoryStream();
        pic.WriteByte(0); // Latin1
        pic.Write(Encoding.ASCII.GetBytes("JPG"));
        pic.WriteByte(3); // Front cover
        pic.WriteByte(0); // Empty description
        pic.Write(jpeg);
        WriteId3v22Frame(frames, "PIC", pic.ToArray());

        var body = frames.ToArray();
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("ID3"));
        ms.WriteByte(2); // v2.2
        ms.WriteByte(0);
        ms.WriteByte(0);
        WriteSynchsafe(ms, body.Length);
        ms.Write(body);
        ms.Write(new byte[16]);
        return ms.ToArray();
    }

    private static void WriteId3v22TextFrame(Stream target, string id, string text)
    {
        var textBytes = Encoding.Latin1.GetBytes(text);
        var payload = new byte[1 + textBytes.Length];
        payload[0] = 0; // Latin1
        textBytes.CopyTo(payload, 1);
        WriteId3v22Frame(target, id, payload);
    }

    private static void WriteId3v22Frame(Stream target, string id, byte[] payload)
    {
        target.Write(Encoding.ASCII.GetBytes(id));
        target.WriteByte((byte)((payload.Length >> 16) & 0xFF));
        target.WriteByte((byte)((payload.Length >> 8) & 0xFF));
        target.WriteByte((byte)(payload.Length & 0xFF));
        target.Write(payload);
    }

    private static byte[] BuildFlac(string title, string artist, string album, byte[] png)
    {
        using var vorbis = new MemoryStream();
        WriteLeUInt32(vorbis, 4);
        vorbis.Write(Encoding.UTF8.GetBytes("test"));
        var comments = new[] { $"TITLE={title}", $"ARTIST={artist}", $"ALBUM={album}" };
        WriteLeUInt32(vorbis, (uint)comments.Length);
        foreach (var c in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(c);
            WriteLeUInt32(vorbis, (uint)bytes.Length);
            vorbis.Write(bytes);
        }

        using var pic = new MemoryStream();
        WriteBeUInt32(pic, 3); // Front cover
        var mime = Encoding.ASCII.GetBytes("image/png");
        WriteBeUInt32(pic, (uint)mime.Length);
        pic.Write(mime);
        WriteBeUInt32(pic, 0); // description
        WriteBeUInt32(pic, 1); // width
        WriteBeUInt32(pic, 1); // height
        WriteBeUInt32(pic, 24); // depth
        WriteBeUInt32(pic, 0); // colors
        WriteBeUInt32(pic, (uint)png.Length);
        pic.Write(png);

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("fLaC"));
        WriteFlacBlock(ms, blockType: 4, isLast: false, vorbis.ToArray());
        WriteFlacBlock(ms, blockType: 6, isLast: true, pic.ToArray());
        return ms.ToArray();
    }

    private static void WriteFlacBlock(Stream target, byte blockType, bool isLast, byte[] payload)
    {
        target.WriteByte((byte)(blockType | (isLast ? 0x80 : 0)));
        target.WriteByte((byte)((payload.Length >> 16) & 0xFF));
        target.WriteByte((byte)((payload.Length >> 8) & 0xFF));
        target.WriteByte((byte)(payload.Length & 0xFF));
        target.Write(payload);
    }

    private static byte[] BuildMp4(string title, string artist, string album, byte[] jpeg)
    {
        var ftyp = BuildMp4Atom("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0"));
        var nam = BuildMp4IlstItem(0xA9, 'n', 'a', 'm', type: 1, Encoding.UTF8.GetBytes(title));
        var art = BuildMp4IlstItem(0xA9, 'A', 'R', 'T', type: 1, Encoding.UTF8.GetBytes(artist));
        var alb = BuildMp4IlstItem(0xA9, 'a', 'l', 'b', type: 1, Encoding.UTF8.GetBytes(album));
        var covr = BuildMp4IlstItem((byte)'c', 'o', 'v', 'r', type: 13, jpeg);

        var ilst = BuildMp4Atom("ilst", Concat(nam, art, alb, covr));
        var meta = BuildMp4Atom("meta", Concat(new byte[4], ilst));
        var udta = BuildMp4Atom("udta", meta);
        var moov = BuildMp4Atom("moov", udta);
        return Concat(ftyp, moov);
    }

    private static byte[] BuildMp4IlstItem(byte b0, char c1, char c2, char c3, uint type, byte[] payload)
    {
        using var dataAtom = new MemoryStream();
        WriteBeUInt32(dataAtom, (uint)(16 + payload.Length));
        dataAtom.Write(Encoding.ASCII.GetBytes("data"));
        WriteBeUInt32(dataAtom, type);
        WriteBeUInt32(dataAtom, 0);
        dataAtom.Write(payload);
        var inner = dataAtom.ToArray();

        using var item = new MemoryStream();
        WriteBeUInt32(item, (uint)(8 + inner.Length));
        item.WriteByte(b0);
        item.WriteByte((byte)c1);
        item.WriteByte((byte)c2);
        item.WriteByte((byte)c3);
        item.Write(inner);
        return item.ToArray();
    }

    private static byte[] BuildMp4Atom(string fourCc, byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteBeUInt32(ms, (uint)(8 + payload.Length));
        ms.Write(Encoding.ASCII.GetBytes(fourCc));
        ms.Write(payload);
        return ms.ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var p in parts) ms.Write(p);
        return ms.ToArray();
    }

    private static void WriteSynchsafe(Stream target, int value)
    {
        target.WriteByte((byte)((value >> 21) & 0x7F));
        target.WriteByte((byte)((value >> 14) & 0x7F));
        target.WriteByte((byte)((value >> 7) & 0x7F));
        target.WriteByte((byte)(value & 0x7F));
    }

    private static void WriteLeUInt32(Stream target, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        target.Write(buf);
    }

    private static void WriteBeUInt32(Stream target, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        target.Write(buf);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Block3MusicChecks failed: " + message);
    }
}
