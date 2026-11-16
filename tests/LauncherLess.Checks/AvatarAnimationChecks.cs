using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    // One frame of a synthetic GIF: a solid colour (index into the palette) over a rectangle of the canvas.
    private sealed record GifFrame(int Color, int Left, int Top, int Width, int Height, int DelayCentiseconds, int Disposal);

    // A tiny GIF writer for the checks: every pixel is its own LZW code with a clear code every two codes, so the code width
    // never grows and no compressor is needed. The palette is red, green, blue, white.
    private static byte[] BuildGif(int canvasWidth, int canvasHeight, params GifFrame[] frames)
    {
        using var output = new MemoryStream();
        void Bytes(params int[] values) { foreach (var value in values) output.WriteByte((byte)value); }
        void Short(int value) => Bytes(value & 255, value >> 8);
        output.Write("GIF89a"u8);
        Short(canvasWidth); Short(canvasHeight);
        Bytes(0x81, 0, 0); // global colour table of 4 colours
        Bytes(255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255);
        Bytes(0x21, 0xFF, 0x0B); output.Write("NETSCAPE2.0"u8); Bytes(3, 1, 0, 0, 0); // loop forever
        foreach (var frame in frames)
        {
            Bytes(0x21, 0xF9, 4, frame.Disposal << 2); Short(frame.DelayCentiseconds); Bytes(0, 0);
            Bytes(0x2C); Short(frame.Left); Short(frame.Top); Short(frame.Width); Short(frame.Height); Bytes(0);
            Bytes(2);
            var codes = new List<int> { 4 }; // clear
            for (var pixel = 0; pixel < frame.Width * frame.Height; pixel++)
            {
                codes.Add(frame.Color);
                if (pixel % 2 == 1 && pixel < frame.Width * frame.Height - 1) codes.Add(4);
            }
            codes.Add(5); // end of information
            var data = new List<byte>();
            int accumulator = 0, bits = 0;
            foreach (var code in codes)
            {
                accumulator |= code << bits;
                bits += 3;
                while (bits >= 8) { data.Add((byte)(accumulator & 255)); accumulator >>= 8; bits -= 8; }
            }
            if (bits > 0) data.Add((byte)accumulator);
            for (var offset = 0; offset < data.Count; offset += 255)
            {
                var length = Math.Min(255, data.Count - offset);
                output.WriteByte((byte)length);
                output.Write(data.GetRange(offset, length).ToArray());
            }
            output.WriteByte(0);
        }
        output.WriteByte(0x3B);
        return output.ToArray();
    }

    private static (byte B, byte G, byte R, byte A) PixelAt(BitmapSource image, int x, int y)
    {
        var pixels = new byte[4];
        new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixels, 4, 0);
        return (pixels[0], pixels[1], pixels[2], pixels[3]);
    }

    private static async Task RunAvatarAnimationChecksAsync()
    {
        using var folder = new TemporaryLibrary();
        var simple = Path.Combine(folder.Root, "simple.gif");
        await File.WriteAllBytesAsync(simple, BuildGif(8, 8,
            new GifFrame(0, 0, 0, 8, 8, 0, 1), new GifFrame(1, 0, 0, 8, 8, 5, 1), new GifFrame(2, 0, 0, 8, 8, 20, 1)));
        Check(AnimatedGifDecoder.HasGifHeader(await File.ReadAllBytesAsync(simple)) && !AnimatedGifDecoder.HasGifHeader("PNG not a gif"u8)
            && !AnimatedGifDecoder.HasGifHeader("GIF"u8),
            "Un GIF se reconoce por su cabecera y no por su nombre");
        var frames = AnimatedGifDecoder.Decode(simple, 8);
        Check(frames is { Count: 3 }, "El GIF sintético tiene tres fotogramas");
        Check(frames![0].Delay == TimeSpan.FromMilliseconds(100) && frames[1].Delay == TimeSpan.FromMilliseconds(50) && frames[2].Delay == TimeSpan.FromMilliseconds(200),
            "Los retardos de 0 y 1 centésimas se reproducen como 100 ms y los demás se respetan");
        Check(PixelAt(frames[0].Image, 3, 3) is { R: 255, G: 0, B: 0, A: 255 } && PixelAt(frames[1].Image, 3, 3) is { R: 0, G: 255, B: 0 }
            && PixelAt(frames[2].Image, 3, 3) is { R: 0, G: 0, B: 255 },
            "Cada fotograma pinta su color");

        var partial = Path.Combine(folder.Root, "partial.gif");
        await File.WriteAllBytesAsync(partial, BuildGif(8, 8,
            new GifFrame(0, 0, 0, 8, 8, 10, 1), new GifFrame(2, 4, 4, 4, 4, 10, 1)));
        var kept = AnimatedGifDecoder.Decode(partial, 8)!;
        Check(PixelAt(kept[1].Image, 1, 1) is { R: 255, A: 255 } && PixelAt(kept[1].Image, 6, 6) is { B: 255, R: 0 },
            "Un fotograma parcial se pinta sobre el anterior (el método de eliminación 1 lo conserva)");
        var restored = Path.Combine(folder.Root, "restored.gif");
        await File.WriteAllBytesAsync(restored, BuildGif(8, 8,
            new GifFrame(0, 0, 0, 8, 8, 10, 2), new GifFrame(2, 4, 4, 4, 4, 10, 1)));
        var cleared = AnimatedGifDecoder.Decode(restored, 8)!;
        Check(PixelAt(cleared[1].Image, 1, 1).A == 0 && PixelAt(cleared[1].Image, 6, 6) is { B: 255 },
            "El método de eliminación 2 devuelve el lienzo al fondo antes del siguiente fotograma");

        var scaled = AnimatedGifDecoder.Decode(simple, 4)!;
        Check(scaled[0].Image.PixelWidth == 4 && scaled[0].Image.PixelHeight == 4, "Los fotogramas se reducen al tamaño con el que se muestran");
        var larger = AnimatedGifDecoder.Decode(simple, 64)!;
        Check(larger[0].Image.PixelWidth == 8, "Un GIF pequeño nunca se amplía al decodificarlo");

        var long_ = Path.Combine(folder.Root, "long.gif");
        await File.WriteAllBytesAsync(long_, BuildGif(2, 2, Enumerable.Range(0, 250).Select(index => new GifFrame(index % 3, 0, 0, 2, 2, 4, 1)).ToArray()));
        var thinned = AnimatedGifDecoder.Decode(long_, 2)!;
        Check(thinned.Count <= AnimatedGifDecoder.MaximumFrames && thinned.Count >= 60
            && Math.Abs((thinned.Sum(frame => frame.Delay.TotalMilliseconds)) - 250 * 40) < 1,
            "Un GIF con demasiados fotogramas se aligera sin cambiar la duración total");

        var single = Path.Combine(folder.Root, "single.gif");
        await File.WriteAllBytesAsync(single, BuildGif(4, 4, new GifFrame(1, 0, 0, 4, 4, 5, 1)));
        var broken = Path.Combine(folder.Root, "broken.gif");
        await File.WriteAllBytesAsync(broken, "GIF89a-not-really"u8.ToArray());
        Check(AnimatedGifDecoder.Decode(single, 4) is null && AnimatedGifDecoder.Decode(broken, 4) is null
            && AnimatedGifDecoder.Decode(Path.Combine(folder.Root, "missing.gif"), 4) is null,
            "Un GIF de un solo fotograma, dañado o inexistente no se reproduce");
        var brush = AnimatedAvatar.CreateBrush(simple, 8, animate: false);
        Check(brush?.ImageSource is BitmapSource { PixelWidth: 8 } && AnimatedAvatar.CreateBrush(broken, 8, false) is null,
            "Sin animación, el avatar muestra el primer fotograma y un archivo dañado no da pincel");
        var play = AnimatedAvatar.Animation(frames);
        Check(play.KeyFrames.Count == 3 && play.Duration.TimeSpan == TimeSpan.FromMilliseconds(350),
            "La animación reproduce los fotogramas durante la suma de sus retardos");

        // storage: where an avatar lives and how it travels in a backup
        var profileId = "0123456789abcdef0123456789abcdef";
        var profile = new LocalProfileInfo(profileId, "Ana", null, DateTimeOffset.UtcNow);
        Check(LocalProfileAvatarStorage.ResolveRelativePath(profile with { AvatarPath = LocalProfileAvatarStorage.AnimatedRelativePathFor(profileId) }) == $"profiles/{profileId}/avatar.gif"
            && LocalProfileAvatarStorage.ResolveRelativePath(profile with { AvatarPath = $"profiles/{profileId}/avatar.png" }) == $"profiles/{profileId}/avatar.png"
            && LocalProfileAvatarStorage.ResolveRelativePath(profile with { AvatarPath = "profiles/otro/avatar.gif" }) is null
            && LocalProfileAvatarStorage.ResolveRelativePath(profile with { AvatarPath = $"profiles/{profileId}/avatar.webp" }) is null,
            "El avatar de un perfil solo puede ser su PNG o su GIF");

        using var source = new TemporaryLibrary();
        await source.Store.InitializeAsync();
        var active = await source.Store.GetActiveLocalProfileAsync();
        var gifBytes = await File.ReadAllBytesAsync(simple);
        var gifPath = Path.Combine(source.Root, "profiles", active.Id, "avatar.gif");
        Directory.CreateDirectory(Path.GetDirectoryName(gifPath)!);
        await File.WriteAllBytesAsync(gifPath, gifBytes);
        var pngPath = Path.Combine(source.Root, "profiles", active.Id, "avatar.png");
        await File.WriteAllBytesAsync(pngPath, [1, 2, 3]);
        await source.Store.UpdateLocalProfileIdentityAsync(active.Id, "Ana", LocalProfileAvatarStorage.AnimatedRelativePathFor(active.Id));
        var withGif = await source.Store.GetActiveLocalProfileAsync();
        Check(withGif.AvatarPath == $"profiles/{active.Id}/avatar.gif", "Se guarda el GIF como avatar del perfil");
        LocalProfileAvatarStorage.DeleteOtherFormat(source.Store.DatabasePath, withGif, withGif.AvatarPath!);
        Check(File.Exists(gifPath) && !File.Exists(pngPath), "Guardar un avatar elimina el archivo del otro formato");
        var invalid = false;
        try { await source.Store.UpdateLocalProfileIdentityAsync(active.Id, "Ana", $"profiles/{active.Id}/avatar.webp"); }
        catch (ArgumentException) { invalid = true; }
        Check(invalid, "Un avatar con otra ruta o extensión se rechaza");

        var backup = Path.Combine(source.Root, "avatar.llbackup");
        await new LibraryBackupService(source.Store).ExportAsync(backup);
        using (var archive = ZipFile.OpenRead(backup))
            Check(archive.GetEntry($"profiles/{active.Id}/avatar.gif")?.Length == gifBytes.Length,
                "La copia de seguridad incluye el GIF original del avatar");
        using var restoredLibrary = new TemporaryLibrary();
        await restoredLibrary.Store.InitializeAsync();
        await new LibraryBackupService(restoredLibrary.Store).RestoreReplaceAsync(backup);
        var restoredProfile = (await restoredLibrary.Store.GetLocalProfilesAsync()).Single(candidate => candidate.Id == active.Id);
        Check(restoredProfile.AvatarPath == $"profiles/{active.Id}/avatar.gif"
            && (await File.ReadAllBytesAsync(Path.Combine(restoredLibrary.Root, "profiles", active.Id, "avatar.gif"))).SequenceEqual(gifBytes),
            "Restaurar la copia repone el GIF del avatar sin cambiarlo");
    }
}
