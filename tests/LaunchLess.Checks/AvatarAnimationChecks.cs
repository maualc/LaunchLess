using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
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
        Check(frames!.All(frame => frame.Image.IsFrozen && frame.Image is not RenderTargetBitmap),
            "Los fotogramas decodificados son BitmapSource congelados sin retener superficies RenderTargetBitmap");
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

        // Verify partial-rect disposal=2 clears only the previous frame's rect while keeping untouched pixels.
        var partialDispose2 = Path.Combine(folder.Root, "partial-dispose2.gif");
        await File.WriteAllBytesAsync(partialDispose2, BuildGif(8, 8,
            new GifFrame(0, 0, 0, 8, 8, 10, 1),
            new GifFrame(1, 0, 0, 4, 4, 10, 2),
            new GifFrame(2, 4, 4, 4, 4, 10, 1)));
        var disposedPartial = AnimatedGifDecoder.Decode(partialDispose2, 8)!;
        Check(PixelAt(disposedPartial[2].Image, 1, 1).A == 0
            && PixelAt(disposedPartial[2].Image, 6, 1) is { R: 255, A: 255 }
            && PixelAt(disposedPartial[2].Image, 6, 6) is { B: 255, A: 255 },
            "El método de eliminación 2 en un fotograma parcial limpia solo su rectángulo y conserva el resto");

        // Verify AvatarGifCropper preserves frame delays and writes NETSCAPE2.0 infinite looping on cropped GIFs.
        var croppedGif = AvatarGifCropper.CropGifToTempFile(simple, new System.Windows.Rect(-20, -20, 300, 300), 260, outputSize: 32);
        try
        {
            var croppedBytes = await File.ReadAllBytesAsync(croppedGif);
            var hasNetscapeLoop = croppedBytes.AsSpan().IndexOf("NETSCAPE2.0"u8) >= 0;
            var croppedFrames = AnimatedGifDecoder.Decode(croppedGif, 32);
            Check(hasNetscapeLoop
                && croppedFrames is { Count: 3 }
                && croppedFrames[0].Delay == TimeSpan.FromMilliseconds(100)
                && croppedFrames[1].Delay == TimeSpan.FromMilliseconds(50)
                && croppedFrames[2].Delay == TimeSpan.FromMilliseconds(200),
                "AvatarGifCropper conserva el bucle infinito NETSCAPE2.0 y los retardos reales de cada fotograma al recortar un GIF");
        }
        finally
        {
            if (File.Exists(croppedGif)) File.Delete(croppedGif);
        }

        // Verify AvatarGifCropper preserves uncropped square GIFs untouched.
        var passthroughGif = AvatarGifCropper.CropGifToTempFile(simple, new System.Windows.Rect(0, 0, 260, 260), 260, outputSize: 32);
        try
        {
            var passthroughBytes = await File.ReadAllBytesAsync(passthroughGif);
            var originalBytes = await File.ReadAllBytesAsync(simple);
            Check(passthroughBytes.SequenceEqual(originalBytes),
                "AvatarGifCropper conserva el GIF original intacto cuando no hay recorte ni zoom");
        }
        finally
        {
            if (File.Exists(passthroughGif)) File.Delete(passthroughGif);
        }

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

        // Verify live frame stepping of AnimatedAvatar.Fill on a visible Ellipse (including starting when window becomes visible).
        Exception? liveError = null;
        var changed = false;
        var sta = new Thread(() =>
        {
            try
            {
                var liveWindow = new System.Windows.Window
                {
                    Width = 80,
                    Height = 80,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                var liveShape = new System.Windows.Shapes.Ellipse { Width = 32, Height = 32 };
                AnimatedAvatar.Fill(liveShape, simple, 8, () => true);
                liveWindow.Content = liveShape;
                liveWindow.Show();
                try
                {
                    var initialFrame = ((ImageBrush)liveShape.Fill).ImageSource;
                    var deadline = DateTime.UtcNow.AddMilliseconds(600);
                    while (DateTime.UtcNow < deadline)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                        if (!ReferenceEquals(((ImageBrush)liveShape.Fill).ImageSource, initialFrame))
                        {
                            changed = true;
                            break;
                        }
                        Thread.Sleep(20);
                    }
                }
                finally
                {
                    liveWindow.Close();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            catch (Exception error)
            {
                liveError = error;
            }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join(TimeSpan.FromSeconds(10));
        if (liveError is not null) throw liveError;
        Check(changed, "AnimatedAvatar.Fill avanza los fotogramas del GIF mientras la elipse está visible en pantalla");

        // Verify live frame stepping of AnimatedAvatar.AnimateImage on a visible Image control (used in Console Profile and crop dialog).
        Exception? imageLiveError = null;
        var imageChanged = false;
        var imageSta = new Thread(() =>
        {
            try
            {
                var liveWindow = new System.Windows.Window
                {
                    Width = 80,
                    Height = 80,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                var liveImage = new System.Windows.Controls.Image { Width = 32, Height = 32 };
                AnimatedAvatar.AnimateImage(liveImage, frames, () => true);
                liveWindow.Content = liveImage;
                liveWindow.Show();
                try
                {
                    var initialFrame = liveImage.Source;
                    var deadline = DateTime.UtcNow.AddMilliseconds(600);
                    while (DateTime.UtcNow < deadline)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                        if (!ReferenceEquals(liveImage.Source, initialFrame))
                        {
                            imageChanged = true;
                            break;
                        }
                        Thread.Sleep(20);
                    }
                    AnimatedAvatar.StopImageAnimation(liveImage);
                }
                finally
                {
                    liveWindow.Close();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            catch (Exception error)
            {
                imageLiveError = error;
            }
        }) { IsBackground = true };
        imageSta.SetApartmentState(ApartmentState.STA);
        imageSta.Start();
        imageSta.Join(TimeSpan.FromSeconds(10));
        if (imageLiveError is not null) throw imageLiveError;
        Check(imageChanged, "AnimatedAvatar.AnimateImage avanza los fotogramas del GIF en controles Image visibles");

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
        LocalProfileAvatarStorage.DeleteOtherFormat(source.Store.AppDataRoot, withGif, withGif.AvatarPath!);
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

        // Verify ProfileAvatarIcon animates both header icon and TabControl Profile hero avatar, survives repeated refreshes, and resumes after tab switches.
        Exception? desktopAvatarError = null;
        var headerAnimated = false;
        var heroPreservedOnRefresh = false;
        var heroAnimated = false;
        var heroResumedAfterTabSwitch = false;
        var desktopSta = new Thread(() =>
        {
            try
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
                var headerHost = new System.Windows.Controls.Grid { Width = 23, Height = 23 };
                var heroHost = new System.Windows.Controls.Grid { Width = 86, Height = 86 };
                var tabs = new System.Windows.Controls.TabControl();
                tabs.Items.Add(new System.Windows.Controls.TabItem { Header = "Library", Content = new System.Windows.Controls.TextBlock { Text = "Library" } });
                tabs.Items.Add(new System.Windows.Controls.TabItem
                {
                    Header = "Profile",
                    Content = new System.Windows.Controls.Button { Content = heroHost }
                });
                tabs.SelectedIndex = 0;

                var root = new System.Windows.Controls.DockPanel();
                var headerButton = new System.Windows.Controls.Button { Content = headerHost };
                System.Windows.Controls.DockPanel.SetDock(headerButton, System.Windows.Controls.Dock.Top);
                root.Children.Add(headerButton);
                root.Children.Add(tabs);

                var liveWindow = new System.Windows.Window
                {
                    Width = 240,
                    Height = 240,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Content = root
                };
                liveWindow.Show();
                try
                {
                    void PumpOnce()
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                    }
                    void WaitTask(Task task)
                    {
                        while (!task.IsCompleted) { PumpOnce(); Thread.Sleep(5); }
                        task.GetAwaiter().GetResult();
                    }
                    bool WaitFrameAdvance(System.Windows.Controls.Grid host)
                    {
                        if (host.Children.Count != 1 || host.Children[0] is not System.Windows.Shapes.Ellipse { Fill: ImageBrush brush }) return false;
                        if (!brush.HasAnimatedProperties) return false;
                        var initial = brush.ImageSource;
                        var deadline = DateTime.UtcNow.AddMilliseconds(700);
                        while (DateTime.UtcNow < deadline)
                        {
                            PumpOnce();
                            if (!ReferenceEquals(brush.ImageSource, initial)) return true;
                            Thread.Sleep(20);
                        }
                        return false;
                    }

                    WaitTask(ProfileAvatarIcon.RefreshAsync(headerHost, source.Store, () => true));
                    WaitTask(ProfileAvatarIcon.RefreshHeroAsync(heroHost, source.Store, size: 86, () => true));
                    headerAnimated = WaitFrameAdvance(headerHost);

                    var originalHeroEllipse = heroHost.Children[0];
                    tabs.SelectedIndex = 1;
                    PumpOnce();
                    WaitTask(ProfileAvatarIcon.RefreshAsync(headerHost, source.Store, () => true));
                    WaitTask(ProfileAvatarIcon.RefreshHeroAsync(heroHost, source.Store, size: 86, () => true));
                    heroPreservedOnRefresh = ReferenceEquals(heroHost.Children[0], originalHeroEllipse);
                    heroAnimated = WaitFrameAdvance(heroHost);

                    tabs.SelectedIndex = 0;
                    PumpOnce();
                    tabs.SelectedIndex = 1;
                    PumpOnce();
                    heroResumedAfterTabSwitch = WaitFrameAdvance(heroHost);
                }
                finally
                {
                    liveWindow.Close();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            catch (Exception error)
            {
                desktopAvatarError = error;
            }
        }) { IsBackground = true };
        desktopSta.SetApartmentState(ApartmentState.STA);
        desktopSta.Start();
        desktopSta.Join(TimeSpan.FromSeconds(15));
        if (desktopAvatarError is not null) throw desktopAvatarError;
        Check(headerAnimated && heroPreservedOnRefresh && heroAnimated && heroResumedAfterTabSwitch,
            "ProfileAvatarIcon anima el avatar GIF en la barra superior y en la pestaña de Perfil sin reiniciar al refrescar y reanuda al volver a la pestaña");

        // Verify connected Steam ID resolution for Steam Web Session, API key, and ProviderAccounts fallback.
        using var steamLibrary = new TemporaryLibrary();
        await steamLibrary.Store.InitializeAsync();
        var steamCredentials = new SteamCredentialStore(steamLibrary.Store);
        var steamSessions = new LaunchLess.Desktop.Services.Authentication.SteamWebSessionStore(steamLibrary.Store);
        Check(await steamCredentials.GetConnectedSteamIdAsync() is null, "Sin cuenta Steam conectada no se devuelve SteamID");

        await steamLibrary.SqlAsync("INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Steam','76561198000000003','Cuenta',1);");
        Check(await steamCredentials.GetConnectedSteamIdAsync() == "76561198000000003",
            "Se resuelve el SteamID desde ProviderAccounts cuando no hay preferencia steam.id");

        var webCandidate = new LaunchLess.Desktop.Services.Authentication.SteamWebSessionCandidate(
            "76561198000000002", "WebUser", "tok_test_value_1234567890", "steam-profile-1", []);
        var webValidation = new LaunchLess.Desktop.Services.Authentication.SteamWebSessionValidation(webCandidate, []);
        await steamSessions.SaveAsync(webValidation);
        Check(await steamCredentials.GetConnectedSteamIdAsync() == "76561198000000002",
            "Con sesión web de Steam se resuelve el SteamID de la sesión web aunque steam.id no esté definido");

        await steamCredentials.SaveAsync("synthetic-api-key", "76561198000000001");
        await steamLibrary.Store.SetPreferenceAsync("steam.libraryAuth.method", "web");
        Check(await steamCredentials.GetConnectedSteamIdAsync() == "76561198000000002",
            "Cuando el método activo es web, tiene prioridad el SteamID de la sesión web");
        await steamLibrary.Store.SetPreferenceAsync("steam.libraryAuth.method", "api");
        Check(await steamCredentials.GetConnectedSteamIdAsync() == "76561198000000001",
            "Cuando el método activo es API, tiene prioridad el SteamID de la clave API");
    }
}
