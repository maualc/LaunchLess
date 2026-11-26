using LauncherLess.Desktop;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private const BindingFlags InputFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    // Console follows the device in use: pad (Xbox or PlayStation labels), keyboard or mouse. The first block needs no window.
    private static int RunConsoleInputChecks()
    {
        Application? app = null;
        try
        {
            CheckConsoleInputRules();
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckConsoleInputWindowAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console input checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static void CheckConsoleInputRules()
    {
        // the device in use: keys, the pad and the mouse each take over, and a pointer that only seems to move does not
        var now = DateTime.UtcNow;
        var tracker = new ConsoleInputModeTracker();
        Check(tracker.Mode == ConsoleInputMode.Gamepad, "Console empieza en modo mando");
        Check(!tracker.ObserveKey(Key.LeftShift) && tracker.Mode == ConsoleInputMode.Gamepad, "Una tecla modificadora sola no cambia de dispositivo");
        Check(tracker.ObserveKey(Key.A) && tracker.Mode == ConsoleInputMode.Keyboard, "Pulsar una tecla pasa a modo teclado");
        Check(!tracker.ObservePointer(new Point(100, 100), now, false), "La primera posición del ratón solo se recuerda");
        Check(!tracker.ObservePointer(new Point(103, 102), now, false) && tracker.Mode == ConsoleInputMode.Keyboard, "Un temblor del puntero de pocos píxeles no cambia de dispositivo");
        Check(tracker.ObservePointer(new Point(140, 100), now, false) && tracker.Mode == ConsoleInputMode.Mouse, "Mover el ratón pasa a modo ratón");
        tracker.ObserveGamepad();
        Check(tracker.Mode == ConsoleInputMode.Gamepad, "Una pulsación del mando vuelve al modo mando");
        tracker.Quiet(now);
        Check(!tracker.ObservePointer(new Point(300, 300), now.AddMilliseconds(100), false) && tracker.Mode == ConsoleInputMode.Gamepad,
            "Un movimiento del puntero justo tras un cambio de pantalla no cuenta");
        Check(tracker.ObservePointer(new Point(500, 300), now.AddMilliseconds(600), false) && tracker.Mode == ConsoleInputMode.Mouse, "Pasada la ventana de silencio el ratón vuelve a contar");
        tracker.ObserveGamepad();
        Check(!tracker.ObservePointer(new Point(700, 300), now.AddSeconds(2), true) && tracker.Mode == ConsoleInputMode.Gamepad,
            "El puntero que mueve un stick (Steam Input) no cambia de dispositivo");
        tracker.Quiet(now.AddSeconds(3));
        Check(tracker.ObserveMouseButton() && tracker.Mode == ConsoleInputMode.Mouse, "Un clic cuenta aunque el puntero esté en silencio");

        // the buttons each device names
        Check(ConsoleButtonGlyphs.Label(ConsoleControl.Confirm, ConsoleInputMode.Gamepad, ControllerFamily.Xbox) == "A"
            && ConsoleButtonGlyphs.Label(ConsoleControl.Confirm, ConsoleInputMode.Gamepad, ControllerFamily.PlayStation) == "✕",
            "Aceptar es A en Xbox y ✕ en PlayStation");
        Check(ConsoleButtonGlyphs.Label(ConsoleControl.Previous, ConsoleInputMode.Gamepad, ControllerFamily.Xbox) == "LB"
            && ConsoleButtonGlyphs.Label(ConsoleControl.Previous, ConsoleInputMode.Gamepad, ControllerFamily.PlayStation) == "L1"
            && ConsoleButtonGlyphs.Label(ConsoleControl.RightTrigger, ConsoleInputMode.Gamepad, ControllerFamily.Xbox) == "RT"
            && ConsoleButtonGlyphs.Label(ConsoleControl.RightTrigger, ConsoleInputMode.Gamepad, ControllerFamily.PlayStation) == "R2",
            "Los hombros y gatillos usan LB/RT en Xbox y L1/R2 en PlayStation");
        Check(ConsoleButtonGlyphs.Label(ConsoleControl.LeftStickClick, ConsoleInputMode.Gamepad, ControllerFamily.Xbox) == "LS"
            && ConsoleButtonGlyphs.Label(ConsoleControl.RightStickClick, ConsoleInputMode.Gamepad, ControllerFamily.PlayStation) == "R3",
            "Las pulsaciones de stick son LS/RS en Xbox y L3/R3 en PlayStation");
        Check(ConsoleButtonGlyphs.Label(ConsoleControl.Back, ConsoleInputMode.Keyboard, ControllerFamily.Xbox) == "Esc"
            && ConsoleButtonGlyphs.Label(ConsoleControl.Search, ConsoleInputMode.Keyboard, ControllerFamily.Xbox) == "Ctrl+F"
            && ConsoleButtonGlyphs.Label(ConsoleControl.Menu, ConsoleInputMode.Keyboard, ControllerFamily.Xbox) == "F10",
            "El teclado nombra Esc, Ctrl+F y F10");
        Check(ConsoleButtonGlyphs.Create(ConsoleControl.RightStick, ConsoleInputMode.Keyboard, ControllerFamily.Xbox) is null,
            "Un control sin equivalente en el teclado no dibuja aviso");
        Check(ConsoleButtonGlyphs.Create(ConsoleControl.Confirm, ConsoleInputMode.Mouse, ControllerFamily.Xbox) is not null
            && ConsoleButtonGlyphs.ToAction(ConsoleControl.RightStick) is null && ConsoleButtonGlyphs.ToAction(ConsoleControl.Menu) == ControllerAction.Menu,
            "El ratón tiene glifo para aceptar y cada aviso con botón sabe qué acción lanza");

        // keys that do what a pad button does
        Check(ConsoleKeyMap.Translate(Key.PageDown, ModifierKeys.None) == ControllerAction.Next
            && ConsoleKeyMap.Translate(Key.PageUp, ModifierKeys.None) == ControllerAction.Previous, "RePág y AvPág cambian de sección");
        Check(ConsoleKeyMap.Translate(Key.Apps, ModifierKeys.None) == ControllerAction.Context
            && ConsoleKeyMap.Translate(Key.F10, ModifierKeys.Shift) == ControllerAction.Context
            && ConsoleKeyMap.Translate(Key.F10, ModifierKeys.None) is null, "Mayús+F10 y la tecla Menú abren las opciones; F10 solo conserva el menú rápido");
        Check(ConsoleKeyMap.Translate(Key.Back, ModifierKeys.None) == ControllerAction.Back
            && ConsoleKeyMap.Translate(Key.PageDown, ModifierKeys.Control) is null, "Retroceso vuelve y Ctrl+AvPág queda para la página web");
        Check(ConsoleKeyMap.BelongsToFocusedSurface(Key.Back, textFocused: true, webSurface: false)
            && ConsoleKeyMap.BelongsToFocusedSurface(Key.PageDown, textFocused: false, webSurface: true)
            && !ConsoleKeyMap.BelongsToFocusedSurface(Key.Back, textFocused: false, webSurface: false),
            "Retroceso y RePág/AvPág son de un cuadro de texto o una página web que tenga el foco");
    }

    private static void CheckOnScreenKeyboardInput(ControllerWindow window)
    {
        var source = PresentationSource.FromVisual(window)!;
        KeyEventArgs KeyPress(Key key) => new(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        static void Type(FrameworkElement target, string text) =>
            target.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, target, text))
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
        static ConsoleSearchOverlay.SearchTile FindKey(FrameworkElement keyboard, string label) =>
            ControllerDescendants(keyboard).OfType<ConsoleSearchOverlay.SearchTile>()
                .Single(key => System.Windows.Automation.AutomationProperties.GetName(key) == label);
        static void ClickKey(ConsoleSearchOverlay.SearchTile tile) =>
            tile.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });

        const string typedQuery = "hello";
        string? openedQuery = null;
        typeof(ControllerWindow).GetMethod("OpenConsoleSearch", InputFlags)!.Invoke(window, [new ConsoleSearchOptions
        {
            Find = query => [new ConsoleSearchHit(query, 60, 60, () => new TextBlock(), () => openedQuery = query)]
        }]);
        var search = HomeRailField<ConsoleSearchOverlay>(window, "_searchOverlay");
        search.RaiseEvent(KeyPress(Key.Right));
        search.RaiseEvent(KeyPress(Key.Enter));
        ClickKey(FindKey(search, "e"));
        Check(search.Query == "we", "Intro escribe la tecla seleccionada y el ratón escribe la tecla pulsada en la búsqueda");
        Type(search, typedQuery);
        search.RaiseEvent(KeyPress(Key.Enter));
        Check(openedQuery == "we" + typedQuery, "Intro abre el resultado de todo el texto recién escrito con el teclado físico");
        typeof(ControllerWindow).GetMethod("Dismiss", InputFlags)!.Invoke(window, null);

        var keyboard = new ConsoleVirtualKeyboard();
        keyboard.Open("Search", "Go", playStation: false);
        var text = "";
        var submitted = 0;
        keyboard.TextEntered += value => text += value;
        keyboard.SubmitRequested += () => submitted++;
        keyboard.HandleNavigationKey(KeyPress(Key.Right));
        keyboard.HandleNavigationKey(KeyPress(Key.Enter));
        var clickedKey = FindKey(keyboard, "e");
        keyboard.ShowBadges = false;
        Check(ReferenceEquals(clickedKey, FindKey(keyboard, "e")), "Cambiar al ratón conserva las teclas que reciben el clic");
        ClickKey(clickedKey);
        keyboard.HandleNavigationKey(KeyPress(Key.Enter));
        Check(text == "wee", "Intro vuelve a escribir la tecla que seleccionó el ratón");
        var address = new TextBox();
        keyboard.TrackPhysicalTyping(address);
        Type(address, "m");
        keyboard.HandleNavigationKey(KeyPress(Key.Enter));
        Check(submitted == 1 && text == "wee", "Al escribir en la barra de direcciones, Intro envía la búsqueda");
        keyboard.HandleNavigationKey(KeyPress(Key.Left));
        keyboard.HandleNavigationKey(KeyPress(Key.Enter));
        Check(submitted == 1 && text == "weew", "Las flechas vuelven a activar la entrada con las teclas en pantalla");
        keyboard.UsePhysicalTyping();
        var pageEnter = KeyPress(Key.Enter);
        Check(!keyboard.HandleNavigationKey(pageEnter, submitInHost: false) && !pageEnter.Handled && submitted == 1,
            "Si se escribe en una página web, Intro llega al campo web");
    }

    private static async Task CheckConsoleInputWindowAsync()
    {
        LocalizationService.SetLanguage("en-US");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = Path.Combine(library.Root, "input-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Skyline Run','Windows','','2026-01-01'),(2,'Nova Drift','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Steam','1111','{launcherSql}'),(2,2,'Equipo','nova-drift','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Steam.1111','Full'),('controller.override.Equipo.nova-drift','Full');
            """);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", InputFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 2), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            window.UpdateLayout();

            var tracker = HomeRailField<ConsoleInputModeTracker>(window, "_inputMode");
            var hints = HomeRailField<WrapPanel>(window, "_hints");
            var labelsField = typeof(ControllerWindow).GetField("_labels", InputFlags)!;
            var input = typeof(ControllerWindow).GetMethod("Input", InputFlags)!;
            var keyInput = typeof(ControllerWindow).GetMethod("KeyInput", InputFlags)!;
            string Screen() => HomeRailField<string>(window, "_screen");
            object? Modal() => HomeRailField<FrameworkElement?>(window, "_modal")?.Tag;
            string[] HintTexts() => ControllerDescendants(hints).OfType<TextBlock>().Select(text => text.Text).ToArray();
            async Task Press(ControllerAction action) { input.Invoke(window, [action]); await Task.Delay(500); window.UpdateLayout(); }
            async Task PressKey(System.Windows.Input.Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = window };
                keyInput.Invoke(window, [window, args]);
                await Task.Delay(500); window.UpdateLayout();
            }
            Button HomeCover() => HomeRailField<List<Button>>(window, "_covers").First(cover => cover.IsEnabled && cover.IsVisible);
            Check(Screen() == "Inicio", "Console abre en Inicio");
            CheckOnScreenKeyboardInput(window);
            var trailerVisibility = typeof(ControllerWindow).GetMethod("HomeTrailerPreviewVisibilityChanged", InputFlags)!;
            var trailerFocus = HomeCover();
            trailerFocus.Focus();
            trailerVisibility.Invoke(window, [true]);
            await Press(ControllerAction.RightStickClick);
            Check(HomeRailField<bool>(window, "_homeTrailerAudioEnabled") && trailerFocus.IsKeyboardFocused,
                "Pulsar el stick derecho activa el sonido del tráiler sin mover el foco");
            await PressKey(Key.M);
            Check(!HomeRailField<bool>(window, "_homeTrailerAudioEnabled") && trailerFocus.IsKeyboardFocused,
                "M silencia el tráiler sin mover el foco");
            trailerVisibility.Invoke(window, [false]);

            // the hints name the buttons of the pad: PlayStation symbols, then Xbox letters, never a mix
            tracker.ObserveGamepad();
            labelsField.SetValue(window, "playstation"); HomeCover().Focus();
            typeof(ControllerWindow).GetMethod("RefreshInputPresentation", InputFlags)!.Invoke(window, null);
            var playStation = HintTexts();
            Check(hints.Children.Count >= 4 && ControllerDescendants(hints).OfType<System.Windows.Shapes.Path>().Any()
                && playStation.Contains(LocalizationService.TranslateKey("ConsoleHintOptions")) && playStation.Contains(LocalizationService.TranslateKey("ConsoleHintMenu")),
                "Con mando PlayStation Inicio muestra símbolos, Opciones y Menú");
            Check(!playStation.Contains("A") && !playStation.Contains("LB"), "Con mando PlayStation no aparece ninguna letra de Xbox");
            SaveTileShot(window, "input-1-playstation");
            labelsField.SetValue(window, "xbox");
            typeof(ControllerWindow).GetMethod("RefreshInputPresentation", InputFlags)!.Invoke(window, null);
            SaveTileShot(window, "input-2-xbox");
            var xbox = HintTexts();
            Check(xbox.Contains("A") && xbox.Contains("B") && xbox.Contains("X") && xbox.Contains("Y") && !xbox.Contains("✕"),
                "Con mando Xbox los avisos son A, B, X e Y");
            var shoulderTexts = new[] { "_leftNavigationShoulder", "_rightNavigationShoulder" }
                .Select(name => ((TextBlock)((Border)HomeRailField<FrameworkElement>(window, name)).Child).Text).ToArray();
            Check(shoulderTexts.SequenceEqual(["LB", "RB"]), $"Las flechas de sección dicen LB y RB con un mando Xbox ({string.Join("/", shoulderTexts)})");

            // the keyboard: key-shaped hints, no pad buttons
            tracker.ObserveKey(System.Windows.Input.Key.Down);
            await Task.Delay(100);
            var keyboard = HintTexts();
            Check(keyboard.Contains(LocalizationService.TranslateKey("ConsoleKeyEnter")) && keyboard.Contains("Esc") && keyboard.Contains("Ctrl+F")
                && !keyboard.Contains("A") && !keyboard.Contains("✕"), "Con teclado los avisos son Intro, Esc y Ctrl+F");
            shoulderTexts = new[] { "_leftNavigationShoulder", "_rightNavigationShoulder" }
                .Select(name => ((TextBlock)((Border)HomeRailField<FrameworkElement>(window, name)).Child).Text).ToArray();
            Check(shoulderTexts.SequenceEqual([LocalizationService.TranslateKey("ConsoleKeyPageUp"), LocalizationService.TranslateKey("ConsoleKeyPageDown")]),
                "Las flechas de sección dicen RePág y AvPág con teclado");

            SaveTileShot(window, "input-3-keyboard");
            // keyboard actions
            await PressKey(System.Windows.Input.Key.PageDown);
            Check(Screen() == "Biblioteca", $"AvPág pasa a la sección siguiente ({Screen()})");
            await PressKey(System.Windows.Input.Key.PageUp);
            Check(Screen() == "Inicio", $"RePág vuelve a la sección anterior ({Screen()})");
            HomeCover().Focus(); await Task.Delay(200);
            await PressKey(System.Windows.Input.Key.F10);
            Check(Modal() is "console-quick-menu", $"F10 abre el menú rápido ({Modal()})");
            HomeRailField<Button>(window, "_quickMenuSoundButton").Focus();
            await Press(ControllerAction.Left);
            var volume = HomeRailField<Slider>(window, "_quickAudioVolumeSlider");
            var output = HomeRailField<ComboBox>(window, "_quickAudioOutputSelector");
            var updating = typeof(ControllerWindow).GetField("_quickAudioUpdating", InputFlags)!;
            updating.SetValue(window, true);
            try
            {
                volume.Value = 50;
                output.ItemsSource = new[] { new WindowsAudioOutput("fixture", "Fixture output") };
                output.SelectedIndex = 0;
                output.IsEnabled = true;
                volume.Focus();
                await Press(ControllerAction.Left);
                Check(output.IsKeyboardFocused && volume.Value == 50, "Izquierda con mando llega a la salida sin cambiar el volumen");
                await PressKey(Key.Right);
                Check(volume.IsKeyboardFocused && volume.Value == 50, "Derecha con teclado vuelve al volumen sin ajustarlo");
                await PressKey(Key.Return);
                await PressKey(Key.Left);
                Check(volume.IsKeyboardFocused && volume.Value == 48, "Intro activa el deslizador y permite ajustar el volumen con las flechas");
                await Press(ControllerAction.Back);
                await PressKey(Key.Left);
                Check(output.IsKeyboardFocused && volume.Value == 48, "Volver sale del ajuste y las flechas vuelven a navegar");
                await Press(ControllerAction.Confirm);
                Check(output.IsDropDownOpen, "El mando abre el selector de salidas");
                await Press(ControllerAction.Back);
                Check(!output.IsDropDownOpen && output.IsKeyboardFocused, "Volver cierra solo la lista de salidas");
            }
            finally { updating.SetValue(window, false); }
            await PressKey(System.Windows.Input.Key.Escape);
            var railTags = HomeRailField<List<Button>>(window, "_quickMenuRailButtons")
                .Select(button => button.Tag as string).ToArray();
            var soundRailIndex = Array.IndexOf(railTags, "quick-menu-icon:QuickSound");
            var musicRailIndex = Array.IndexOf(railTags, "quick-menu-icon:QuickMusic");
            var desktopRailIndex = Array.IndexOf(railTags, "quick-menu-icon:QuickDesktop");
            Check(soundRailIndex >= 0 && musicRailIndex == soundRailIndex + 1 && desktopRailIndex == musicRailIndex + 1,
                "El icono de Música aparece en la barra lateral entre Sonido y Escritorio");

            var trackOptions = LauncherLess.Desktop.Services.Media.AmbientMusicCatalog.Options.Select(option => option.Path).ToArray();
            vm.Audio.SetApplicationFocusProbe(() => true);
            vm.Audio.SetApplicationFocused(true);
            await vm.Audio.AddMusicFilesAsync(trackOptions);
            HomeRailField<Button>(window, "_quickMenuMusicButton").Focus();
            await Press(ControllerAction.Left);
            await Task.Delay(120);
            window.UpdateLayout();

            var musicPopup = HomeRailField<Border>(window, "_quickMenuPopup");
            var vinyl = HomeRailField<Grid>(window, "_quickMusicVinyl");
            var prevBtn = HomeRailField<Button>(window, "_quickMusicPreviousButton");
            var playPauseBtn = HomeRailField<Button>(window, "_quickMusicPlayPauseButton");
            var nextBtn = HomeRailField<Button>(window, "_quickMusicNextButton");
            var stopBtn = HomeRailField<Button>(window, "_quickMusicStopButton");
            var shuffleBtn = HomeRailField<System.Windows.Controls.Primitives.ToggleButton>(window, "_quickMusicShuffleButton");
            var muteBtn = HomeRailField<System.Windows.Controls.Primitives.ToggleButton>(window, "_quickMusicMuteButton");
            var musicVolSlider = HomeRailField<Slider>(window, "_quickMusicVolumeSlider");
            var seekSlider = HomeRailField<Slider>(window, "_quickMusicSeekSlider");
            var trackButtons = HomeRailField<List<Button>>(window, "_quickMusicTrackButtons");

            Check(musicPopup is not null && vinyl is not null && prevBtn is not null && playPauseBtn is not null
                    && nextBtn is not null && stopBtn is not null && shuffleBtn is not null && muteBtn is not null
                    && musicVolSlider is not null && seekSlider is not null && trackButtons.Count == trackOptions.Length,
                "El panel rápido de Música muestra el disco giratorio, todos los botones de control, barras y selector de canciones");

            // Select second track from the queue selector.
            trackButtons[1].Focus();
            await Press(ControllerAction.Confirm);
            await Task.Delay(150);
            Check(vm.Audio.IsPlaying && string.Equals(vm.Audio.CurrentTrack?.Path, trackOptions[1], StringComparison.OrdinalIgnoreCase),
                "Elegir una canción en el selector del modo consola inicia su reproducción");
            if (SystemParameters.ClientAreaAnimation)
                Check(((System.Windows.Media.RotateTransform)vinyl!.RenderTransform).HasAnimatedProperties,
                    "El disco gira mientras suena la música en modo consola");

            // Toggle shuffle and mute via controller confirm.
            shuffleBtn!.Focus();
            var initialShuffle = vm.Audio.ShuffleEnabled;
            await Press(ControllerAction.Confirm);
            Check(vm.Audio.ShuffleEnabled != initialShuffle && shuffleBtn.IsChecked == vm.Audio.ShuffleEnabled,
                "El botón de aleatorio alterna el modo aleatorio en consola");

            muteBtn!.Focus();
            await Press(ControllerAction.Confirm);
            Check(vm.Audio.IsMuted && muteBtn.IsChecked == true,
                "El botón de silenciar música alterna el estado de silencio");
            await Press(ControllerAction.Confirm);
            Check(!vm.Audio.IsMuted && muteBtn.IsChecked == false,
                "Volver a pulsar silenciar restaura el audio de la música");

            // Adjust music volume using controller edit mode on the slider.
            vm.Audio.MusicVolume = 50;
            musicVolSlider!.Focus();
            await Press(ControllerAction.Confirm);
            await Press(ControllerAction.Right);
            Check(Math.Abs(vm.Audio.MusicVolume - 52) < 0.1,
                "El deslizador de volumen de música se ajusta con el mando");
            await Press(ControllerAction.Back);

            // Pause and stop via transport buttons.
            playPauseBtn!.Focus();
            await Press(ControllerAction.Confirm);
            Check(!vm.Audio.IsPlaying, "El botón de pausa detiene temporalmente la reproducción");
            await Press(ControllerAction.Confirm);
            Check(vm.Audio.IsPlaying, "El botón de reproducción reanuda la música");
            stopBtn!.Focus();
            await Press(ControllerAction.Confirm);
            Check(!vm.Audio.IsPlaying, "El botón de detener para la música por completo");

            await PressKey(System.Windows.Input.Key.Escape);
            Check(HomeRailField<Button>(window, "_quickMenuMusicButton").IsKeyboardFocused,
                "Esc desde el panel de Música devuelve el foco al icono de Música en la barra lateral");
            await PressKey(System.Windows.Input.Key.Escape);
            Check(Modal() is null, "Esc cierra el menú rápido");

            await PressKey(Key.F10);
            var settings = HomeRailField<List<Button>>(window, "_quickMenuRailButtons").Single(button =>
                System.Windows.Automation.AutomationProperties.GetName(button) == LocalizationService.TranslateKey("QuickSettings"));
            settings.Focus();
            await Press(ControllerAction.Confirm);
            var menu = HomeRailField<Button>(window, "_quickMenuButton");
            Check(Screen() == "Ajustes" && Keyboard.FocusedElement is Button { Tag: "category-accessibility" }, "El engranaje abre Ajustes en su primera categoría");
            var categoryIcons = ControllerDescendants(window).OfType<Button>()
                .Where(button => button.Tag is string tag && tag.StartsWith("category-", StringComparison.Ordinal))
                .Select(button => ControllerDescendants(button).OfType<System.Windows.Shapes.Path>().First().Data.ToString()).ToArray();
            Check(categoryIcons.Length == 11 && categoryIcons.Distinct().Count() == categoryIcons.Length,
                "Cada categoría de Ajustes tiene un icono distinto");
            await Press(ControllerAction.Up);
            Check(Keyboard.FocusedElement is Button { Tag: "settings-search" }, "Arriba desde la primera categoría llega al buscador de Ajustes");
            await Press(ControllerAction.Up);
            Check(menu.IsKeyboardFocused, "Arriba con mando desde Ajustes enfoca las tres barras");
            await PressKey(Key.Down);
            Check(Keyboard.FocusedElement is Button { Tag: "category-accessibility" }, "Abajo desde las tres barras devuelve el foco a Ajustes");
            await PressKey(Key.Up);
            await PressKey(Key.Up);
            Check(menu.IsKeyboardFocused, "Arriba con teclado desde Ajustes también llega a las tres barras");
            var audioCategory = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "category-audio"));
            audioCategory.Focus();
            await Press(ControllerAction.Confirm);
            var volumeSliders = ControllerDescendants(window).OfType<Slider>().Where(slider =>
                slider.Tag is "audio-music-volume" or "audio-ui-volume").ToArray();
            Check(volumeSliders.Length == 2 && volumeSliders.All(slider => slider.Style == window.FindResource("AudioVolumeSlider")),
                "Los dos volúmenes usan las barras del tema de LauncherLess");
            var music = volumeSliders.Single(slider => Equals(slider.Tag, "audio-music-volume"));
            vm.Audio.MusicVolume = 50;
            music.Focus();
            await Press(ControllerAction.Right);
            await PressKey(Key.Right);
            Check(music.Value == 54 && vm.Audio.MusicVolume == 54, "El mando y el teclado actualizan el volumen de música");
            await PressKey(Key.Down);
            Check(Keyboard.FocusedElement is CheckBox { Tag: "audio-muted" }, "Abajo sale del volumen y navega al siguiente ajuste");
            await Press(ControllerAction.Back);
            await Press(ControllerAction.Back);
            Check(Screen() == "Inicio", "Volver desde Ajustes devuelve a Inicio");

            // the pad: Menu is the quick menu, X the options of the game, View the captures
            HomeCover().Focus(); await Task.Delay(200);
            await Press(ControllerAction.Menu);
            Check(Modal() is "console-quick-menu", $"Menú abre el menú rápido incluso con un juego enfocado ({Modal()})");
            await Press(ControllerAction.Menu);
            Check(Modal() is null, "Menú cierra el menú rápido");
            HomeCover().Focus(); await Task.Delay(200);
            await Press(ControllerAction.Context);
            Check(Modal() is not null && Modal() is not "console-quick-menu", $"X abre las opciones del juego enfocado ({Modal()})");
            await Press(ControllerAction.Back);
            await Press(ControllerAction.View);
            Check(Screen() == "Capturas", $"Vista/Create abre Capturas ({Screen()})");

            // the mouse: hints can be clicked, the right button does nothing
            tracker.ObserveMouseButton();
            await Task.Delay(100);
            SaveTileShot(window, "input-4-mouse");
            var backHint = hints.Children.OfType<StackPanel>().First(panel => panel.Tag is ConsoleHint { Control: ConsoleControl.Back });
            Check(ConsoleButtonGlyphs.Label(ConsoleControl.Back, ConsoleInputMode.Mouse, ControllerFamily.Xbox) == "←"
                && hints.Children.OfType<StackPanel>().Any(panel => panel.Tag is ConsoleHint { Control: ConsoleControl.Confirm }),
                "Con ratón la barra ofrece Aceptar y Volver como avisos que se pueden pulsar");
            backHint.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = backHint });
            await Task.Delay(700);
            Check(Screen() == "Inicio", $"Pulsar el aviso Volver con el ratón vuelve a Inicio ({Screen()})");
            HomeCover().Focus(); await Task.Delay(200);
            var rightDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseDownEvent, Source = HomeCover() };
            HomeCover().RaiseEvent(rightDown);
            var rightUp = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseUpEvent, Source = HomeCover() };
            HomeCover().RaiseEvent(rightUp);
            Check(rightDown.Handled && rightUp.Handled && Modal() is null && Screen() == "Inicio", $"El clic derecho no hace nada en Console (down {rightDown.Handled}, up {rightUp.Handled}, modal {Modal()}, pantalla {Screen()})");
        }
        finally { window.Close(); }
    }
}
