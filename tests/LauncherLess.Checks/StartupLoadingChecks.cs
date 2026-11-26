using System.Diagnostics;

using System.Reflection;

using System.Windows;

using System.Windows.Controls;

using System.Windows.Media;

using System.Windows.Media.Imaging;

using System.Windows.Threading;

using LauncherLess.Desktop;

using LauncherLess.Desktop.Infrastructure;

using LauncherLess.Desktop.Models.Friends;

using LauncherLess.Desktop.Presentation;

using LauncherLess.Desktop.Services;

using LauncherLess.Desktop.Services.Friends;

using LauncherLess.Desktop.ViewModels;

using System.IO;



internal static partial class Program

{

    private static async Task CheckStartupLoadingAsync(TemporaryLibrary library, MainViewModel vm)

    {

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

        await vm.LoadForStartupAsync(CancellationToken.None);

        await library.Store.SetPreferenceAsync(ConsoleAccessibilitySettings.EntryAnimationKey, "false");

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { });

        try

        {

            window.Show(); window.UpdateLayout();
            Check(window.Width <= 680 && window.Height <= 350, "La carga comienza en una ventana compacta centrada");

            CaptureLoading(window, "console-loading");

            Check(ControllerDescendants(window).OfType<Grid>().Any(grid => Equals(grid.Tag, "console-loading")), "La carga existe desde el primer diseÃ±o");

            await window.LoadingPresented;

            await WaitUntilAsync(() => Task.FromResult(window.EntryOutcome != ControllerWindow.PreparationOutcome.Preparing), TimeSpan.FromSeconds(11));

            Check(window.EntryOutcome == ControllerWindow.PreparationOutcome.Complete, "La biblioteca local se prepara sin red");

            Check(window.EntryProgress.Percent == 100, "El 100% requiere completar todas las etapas");

            Check(window.EntryProgress.Elapsed.TotalSeconds < 10, "La preparaciÃ³n local respeta el lÃ­mite");

            var profiles = ControllerDescendants(window).OfType<Button>().Where(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true).ToArray();

            Check(profiles.Length > 0, "El selector sucede a la carga");

            var profileId = (await library.Store.GetActiveLocalProfileIdAsync());

            var enter = (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", flags)!.Invoke(window, [profileId, false])!;

            await enter;

            Check(window.FirstHomeReady.IsCompletedSuccessfully, "Inicio seÃ±ala que ha terminado su llegada");
            var homeCovers = HomeRailField<List<Button>>(window, "_covers");
            Check(homeCovers[0].IsKeyboardFocused, "Al desaparecer el selector, la primera portada ya tiene el foco");
            System.Windows.Input.Keyboard.ClearFocus();
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
            Check(homeCovers[1].IsKeyboardFocused, "La barra recupera el foco y responde al mando si se pierde el foco de teclado");

        }

        finally { window.Close(); }



        // Simulate an entry whose construction has already exhausted its monotonic budget.

        var expired = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, entryRequestedAt: Stopwatch.GetTimestamp() - 11 * Stopwatch.Frequency);

        try

        {

            expired.Show();

            await WaitUntilAsync(() => Task.FromResult(expired.EntryOutcome == ControllerWindow.PreparationOutcome.Failed), TimeSpan.FromSeconds(2));

            await Task.Delay(80);

            var buttons = ControllerDescendants(expired).OfType<Button>().Where(button => button.IsVisible).ToArray();

            Check(buttons.Length >= 2, "El presupuesto agotado muestra recuperaciÃ³n en lugar de mantener la carga");

            Check(expired.EntryProgress.Percent < 100, "Un timeout no finge una carga completa");

            var retry = buttons.First(button => (button.Content as string) == LocalizationService.TranslateKey("ConsoleRetry"));

            retry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            await WaitUntilAsync(() => Task.FromResult(expired.EntryOutcome == ControllerWindow.PreparationOutcome.Complete), TimeSpan.FromSeconds(11));

            Check(expired.EntryOutcome == ControllerWindow.PreparationOutcome.Complete, "Reintentar inicia una preparaciÃ³n nueva");

        }

        finally { expired.Close(); }

        var closed = new ControllerWindow(library.Store, vm, _ => { }, _ => { });

        closed.Show(); closed.Close(); await Task.Delay(100);

        Check(!closed.IsVisible && typeof(ControllerWindow).GetField("_entryOverlay", flags)!.GetValue(closed) is null, "Cerrar durante la carga no abre la animaciÃ³n despuÃ©s");



        await CheckOptionalPreloadTimeoutAsync(library, vm);

        await CheckPreparedImagesAsync(library.Root);

        await CheckDirectStartupLoadingAsync(library.Store);

        await CheckStartupPickerAsync(library.Store);
        await CheckMaximizedDesktopProfileSwitchAsync(library.Root);

        var desktop = new MainWindow(library.DatabasePath, library.Store) { DeferStartupPresentation = true, ShowInTaskbar = false, ShowActivated = false };

        try

        {

            desktop.Show();

            await desktop.StartupReady.WaitAsync(TimeSpan.FromSeconds(12));

            Check(!desktop.Initialization.IsCompleted, "La interfaz lista no espera servicios secundarios");

        }

        finally { desktop.AbortStartup(); }

        try { await desktop.Initialization; } catch (OperationCanceledException) { }



    }



    private static async Task CheckMaximizedDesktopProfileSwitchAsync(string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var registry = typeof(App).GetField("_profiles", BindingFlags.Static | BindingFlags.NonPublic)!;
        var before = registry.GetValue(null);
        var dataRoot = AppDataPaths.ProfileDataRoot;
        var app = Application.Current;
        var previousMain = app.MainWindow;
        var profiles = new ProfileDirectory(Path.Combine(root, "desktop-switch"));
        MainWindow? desktop = null;
        try
        {
            await profiles.InitializeAsync();
            registry.SetValue(null, profiles);
            var store = await App.OpenProfileStoreAsync(await profiles.GetActiveProfileIdAsync(), default);
            var second = await store.CreateLocalProfileAsync("Second");
            desktop = new MainWindow(store.DatabasePath, store)
            { DeferStartupPresentation = true, ShowActivated = false, IsEnabled = false };
            app.MainWindow = desktop;
            await App.PrepareStartupDestinationAsync(desktop, default);
            desktop.ActivatePresentation();
            desktop.WindowState = WindowState.Maximized;

            var open = typeof(MainWindow).GetMethod("OpenLocalProfilesWindowAsync", flags)!;
            foreach (var switchProfile in new[] { false, true })
            {
                var interact = app.Dispatcher.InvokeAsync(async () =>
                {
                    var picker = (StartupProfileWindow)app.MainWindow;
                    try
                    {
                        if (switchProfile)
                        {
                            var cards = (List<Button>)typeof(StartupProfileWindow).GetField("_cards", flags)!.GetValue(picker)!;
                            await WaitUntilAsync(() => Task.FromResult(cards.Any(card => ((LocalProfileInfo)card.Tag).Id == second.Id)), TimeSpan.FromSeconds(5));
                            await ((Task)typeof(StartupProfileWindow).GetMethod("SelectAsync", flags)!.Invoke(picker, [second.Id])!);
                        }
                    }
                    finally { if (picker.IsVisible) picker.Close(); }
                }, DispatcherPriority.Background).Task.Unwrap();
                await (Task)open.Invoke(desktop, [false])!;
                await interact;
                if (!switchProfile)
                    Check(desktop.IsVisible && desktop.WindowState == WindowState.Maximized, "Cancelar recupera el escritorio maximizado");
            }
            Check(app.MainWindow is MainWindow next && next != desktop && next.IsVisible && next.DesktopLoaded.IsCompletedSuccessfully
                && await next.Store.GetActiveLocalProfileIdAsync() == second.Id && !desktop.IsVisible,
                "Cambiar desde el escritorio maximizado abre la biblioteca del segundo perfil");
        }
        finally
        {
            if (app.MainWindow is MainWindow active && active != previousMain && active.IsLoaded) active.AbortStartup();
            if (desktop is { IsLoaded: true } && desktop != app.MainWindow) desktop.AbortStartup();
            app.MainWindow = previousMain;
            registry.SetValue(null, before);
            AppDataPaths.ProfileDataRoot = dataRoot;
        }
    }

    private static async Task CheckOptionalPreloadTimeoutAsync(TemporaryLibrary library, MainViewModel vm)

    {

        var path = Path.Combine(library.Root, "slow-cover.png");

        var encoder = new PngBitmapEncoder();

        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, new byte[4096], 128)));

        using (var output = File.Create(path)) encoder.Save(output);

        await library.SqlAsync("UPDATE Games SET CoverPath='" + path.Replace("'", "''") + "';");

        var gate = (SemaphoreSlim)typeof(PreparedImageCache).GetField("Decoders", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

        await gate.WaitAsync(); await gate.WaitAsync();

        var clock = Stopwatch.StartNew();

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { });

        try

        {

            window.Show();

            await WaitUntilAsync(() => Task.FromResult(window.EntryOutcome == ControllerWindow.PreparationOutcome.Partial), TimeSpan.FromSeconds(11));

            Check(clock.Elapsed.TotalSeconds < 10.5, "Una decodificación bloqueada no mantiene la carga más de diez segundos");

            Check(window.EntryProgress.Percent < 100, "La precarga parcial conserva el porcentaje real");

            var progress = window.EntryProgress;

            gate.Release(2);

            await Task.Delay(120);

            Check(window.EntryProgress == progress, "Las tareas canceladas no actualizan progreso después del timeout");

        }

        finally

        {

            if (gate.CurrentCount == 0) gate.Release(2);

            window.Close();

            await library.SqlAsync("UPDATE Games SET CoverPath=NULL;");

        }

    }



    private static async Task CheckPreparedImagesAsync(string root)

    {

        var path = Path.Combine(root, "preload.png");

        var bitmap = BitmapSource.Create(128, 128, 96, 96, PixelFormats.Bgra32, null, new byte[128 * 128 * 4], 128 * 4);

        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using (var output = File.Create(path)) encoder.Save(output);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PreparedImageCache.PreloadAsync(path, 64, CancellationToken.None)));

        var cached = PreparedImageCache.Get(path, 64);

        Check(cached is { IsFrozen: true }, "Las imÃ¡genes preparadas estÃ¡n congeladas");

        var converter = new FileImageConverter();

        Check(ReferenceEquals(cached, converter.Convert(path, typeof(ImageSource), 64, System.Globalization.CultureInfo.InvariantCulture)), "El control reutiliza el bitmap preparado");

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        Check(PreparedImageCache.Get(path, 64) is null, "Modificar el archivo invalida la imagen preparada");

        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        var canceled = false;

        try { await PreparedImageCache.PreloadAsync(path, 64, cancellation.Token); } catch (OperationCanceledException) { canceled = true; }

        Check(canceled, "La precarga respeta cancelaciÃ³n");

        await File.WriteAllTextAsync(path, "corrupt image");

        await PreparedImageCache.PreloadAsync(path, 64, CancellationToken.None);

        Check(PreparedImageCache.Get(path, 64) is null, "Una imagen corrupta permite continuar con la alternativa");

        var remote = new FileImageConverter { LocalOnly = true };

        Check(remote.Convert("https://example.invalid/image.png", typeof(ImageSource), 64, System.Globalization.CultureInfo.InvariantCulture) is null, "La preparaciÃ³n no inicia imÃ¡genes de red");

        Check(PreparedImageCache.RetainedBytes <= PreparedImageCache.Budget, "La retenciÃ³n respeta 64 MiB");

    }



    private static async Task CheckDirectStartupLoadingAsync(LibraryStore store)
    {
        Check(!App.ShouldShowProfilePicker(true, 1) && !App.ShouldShowProfilePicker(false, 1),
            "Con un solo perfil no se muestra el selector de perfiles al iniciar");
        Check(App.ShouldShowStartupLoadingWindow(false, 1, launchToTray: false, startConsole: false)
            && App.ShouldShowStartupLoadingWindow(true, 1, launchToTray: false, startConsole: false),
            "Con un solo perfil en escritorio se muestra directamente la pantalla de carga");
        Check(!App.ShouldShowProfilePicker(false, 2)
            && App.ShouldShowStartupLoadingWindow(false, 2, launchToTray: false, startConsole: false),
            "Con varios perfiles sin selector al inicio se muestra directamente la pantalla de carga");
        Check(App.ShouldShowProfilePicker(true, 2)
            && App.ShouldShowStartupLoadingWindow(true, 2, launchToTray: false, startConsole: false),
            "Con varios perfiles y selector activo se muestra el selector de perfiles");
        Check(!App.ShouldShowStartupLoadingWindow(false, 1, launchToTray: true, startConsole: false),
            "El arranque en bandeja con un perfil no muestra la pantalla de carga");
        Check(!App.ShouldShowStartupLoadingWindow(false, 1, launchToTray: false, startConsole: true),
            "El arranque directo en Consola con un perfil usa la carga propia de Consola");

        var profiles = await store.GetLocalProfilesAsync();
        Check(profiles.Count == 1, "La biblioteca de prueba comienza con un solo perfil");
        var singleProfile = profiles[0];
        await store.SetPreferenceAsync("sync.paused", "true");
        await store.SetPreferenceAsync("offers.country", "JP");
        await store.SetPreferenceAsync("offers.autoRefresh", "false");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

        var loader = new StartupProfileWindow(store, directProfile: singleProfile, reducedMotion: false);
        var profilePanel = (Border)typeof(StartupProfileWindow).GetField("_profilePanel", flags)!.GetValue(loader)!;
        var welcome = (StackPanel)typeof(StartupProfileWindow).GetField("_welcome", flags)!.GetValue(loader)!;
        var ask = (CheckBox)typeof(StartupProfileWindow).GetField("_ask", flags)!.GetValue(loader)!;
        var ambient = (ConsoleAmbientBackground)typeof(StartupProfileWindow).GetField("_ambient", flags)!.GetValue(loader)!;
        var selectionLayer = (Grid?)typeof(StartupProfileWindow).GetField("_selectionLayer", flags)!.GetValue(loader);
        Check(!profilePanel.IsVisible && !welcome.IsVisible && !ask.IsVisible && selectionLayer is not null
            && ambient.StyleId == ConsoleAmbientBackground.DefaultStyle,
            "La carga directa oculta la lista de perfiles y abre directamente sobre starry black");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var friendSource = new StartupFriendSource();
        MainWindow? destination = null;
        loader.PrepareDestinationAsync = async (profileId, token) =>
        {
            Check(profileId == singleProfile.Id, "La carga directa prepara el perfil activo");
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            destination = new MainWindow(store.DatabasePath, store)
            { DeferStartupPresentation = true, Opacity = 0, IsEnabled = false, ShowActivated = false, ShowInTaskbar = false };
            var vm = (MainViewModel)typeof(MainWindow).GetField("_viewModel", flags)!.GetValue(destination)!;
            vm.Friends.AddSource(friendSource);
            await App.PrepareStartupDestinationAsync(destination, token);
            Check(loader.IsVisible && destination.StartupReady.IsCompletedSuccessfully && destination.DesktopLoaded.IsCompleted,
                "La carga directa mantiene la pantalla de carga hasta que el escritorio esta listo");
            var syncPause = (CheckBox)destination.FindName("SyncPauseToggle");
            Check(destination.IsEnabled && syncPause.IsChecked == true && vm.CurrentOfferCountry == "JP" && !vm.OffersAutoRefreshEnabled,
                "El escritorio recibe los ajustes y el catalogo local antes de que se cierre la carga");
            var friends = (ItemsControl)destination.FindName("DesktopFriendsCollapsedList");
            Check(friends.Items.OfType<FriendEntry>().Any(friend => friend.Name == "Startup friend" && friend.IsOnline),
                "La carga directa entrega el escritorio con los amigos ya cargados");
        };

        Exception? failure = null;
        loader.Loaded += async (_, _) =>
        {
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
                Check(loader.IsVisible && !profilePanel.IsVisible && !welcome.IsVisible && !ask.IsVisible,
                    "Durante la carga directa no se muestra el selector de perfiles");
                var texts = ControllerDescendants(selectionLayer!).OfType<TextBlock>().Select(block => block.Text).ToArray();
                Check(texts.Contains(LocalizationService.TranslateKey("StartupPreparing")) && texts.Contains(singleProfile.Name),
                    "La carga directa muestra el estado de preparacion y el perfil activo");
                CaptureLoading(loader, "single-profile-loading");
                release.TrySetResult();
                await friendSource.Reading.Task.WaitAsync(TimeSpan.FromSeconds(12));
                var desktopLoaded = destination!.DesktopLoaded;
                await Task.WhenAny(desktopLoaded, Task.Delay(500));
                Check(loader.IsVisible && !desktopLoaded.IsCompleted,
                    "La pantalla de carga directa espera a que termine la lectura inicial de amigos");
                friendSource.Release.TrySetResult();
            }
            catch (Exception error) { failure = error; release.TrySetResult(); friendSource.Release.TrySetResult(); loader.Close(); }
        };

        var result = loader.ShowDialog();
        var destinationVisible = destination is { IsVisible: true, Opacity: 1 };
        destination?.AbortStartup();
        if (failure is not null) throw failure;
        Check(result == true && loader.StartupFailure is null && destinationVisible,
            "La carga directa cierra la pantalla de carga al mostrar el escritorio completo");

        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelLoader = new StartupProfileWindow(store, directProfile: singleProfile, reducedMotion: true);
        cancelLoader.PrepareDestinationAsync = async (_, token) =>
        {
            cancelStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
        };
        cancelLoader.Loaded += async (_, _) =>
        {
            await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            cancelLoader.Close();
        };
        var cancelResult = cancelLoader.ShowDialog();
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Check(cancelResult != true && cancelLoader.StartupFailure is null,
            "Cerrar la pantalla de carga directa cancela el arranque limpiamente");

        var failedLoader = new StartupProfileWindow(store, directProfile: singleProfile, reducedMotion: true);
        failedLoader.PrepareDestinationAsync = (_, _) => Task.FromException(new InvalidOperationException("Synthetic startup error"));
        var failedResult = failedLoader.ShowDialog();
        Check(failedResult != true && failedLoader.StartupFailure?.SourceException is InvalidOperationException { Message: "Synthetic startup error" },
            "Un fallo durante la carga directa cierra la pantalla y conserva el error de arranque");

        // Verify batched preference reading matches single-key lookups across library and profile-scoped preferences.
        await store.SetPreferenceAsync("library.coverSize", "large");
        await store.SetPreferenceAsync("desktop.sidebarCollapsed", "true");
        var allPrefs = await store.GetAllPreferencesAsync();
        Check(allPrefs.GetValueOrDefault("library.coverSize") == await store.GetPreferenceAsync("library.coverSize")
            && allPrefs.GetValueOrDefault("desktop.sidebarCollapsed") == await store.GetPreferenceAsync("desktop.sidebarCollapsed"),
            "La lectura agrupada de preferencias coincide con las consultas individuales");

        // Verify a slow provider (e.g. headless GOG WebView2) does not stall startup while fast providers still appear before reveal.
        var fastSource = new StartupFriendSource(FriendProviders.Steam, "76561198000000201", "Fast startup friend");
        fastSource.Release.TrySetResult();
        var slowSource = new StartupFriendSource(FriendProviders.Gog, "gog-slow-202", "Slow startup friend");
        var slowElapsed = System.Diagnostics.Stopwatch.StartNew();
        MainWindow? boundedDestination = null;
        var boundedLoader = new StartupProfileWindow(store, directProfile: singleProfile, reducedMotion: true);
        boundedLoader.PrepareDestinationAsync = async (_, token) =>
        {
            boundedDestination = new MainWindow(store.DatabasePath, store)
            { DeferStartupPresentation = true, Opacity = 0, IsEnabled = false, ShowActivated = false, ShowInTaskbar = false };
            var vm = (MainViewModel)typeof(MainWindow).GetField("_viewModel", flags)!.GetValue(boundedDestination)!;
            vm.Friends.AddSource(fastSource);
            vm.Friends.AddSource(slowSource);
            await App.PrepareStartupDestinationAsync(boundedDestination, token);
            slowElapsed.Stop();
            var friends = (ItemsControl)boundedDestination.FindName("DesktopFriendsCollapsedList");
            Check(friends.Items.OfType<FriendEntry>().Any(friend => friend.Name == "Fast startup friend" && friend.IsOnline),
                "Los proveedores rapidos de amigos se muestran antes de revelar aunque otro proveedor tarde");
            Check(slowElapsed.Elapsed < TimeSpan.FromSeconds(5),
                "Un proveedor lento de amigos no bloquea la pantalla de carga indefinidamente");
        };
        var boundedResult = boundedLoader.ShowDialog();
        Check(boundedResult == true && boundedLoader.StartupFailure is null && boundedDestination is { IsVisible: true, Opacity: 1 },
            "La pantalla de carga se cierra en tiempo acotado aunque un proveedor lento siga en curso");
        if (boundedDestination is not null)
        {
            slowSource.Release.TrySetResult();
            var lateDeadline = DateTime.UtcNow.AddSeconds(4);
            var lateFriends = (ItemsControl)boundedDestination.FindName("DesktopFriendsCollapsedList");
            while (!lateFriends.Items.OfType<FriendEntry>().Any(friend => friend.Name == "Slow startup friend" && friend.IsOnline)
                && DateTime.UtcNow < lateDeadline)
            {
                await Task.Delay(50);
            }
            Check(lateFriends.Items.OfType<FriendEntry>().Any(friend => friend.Name == "Slow startup friend" && friend.IsOnline),
                "El proveedor lento actualiza los amigos en segundo plano al terminar");
            boundedDestination.AbortStartup();
        }
    }

    private static async Task CheckStartupPickerAsync(LibraryStore store)

    {

        var active = await store.GetActiveLocalProfileIdAsync();

        await store.SetPreferenceAsync("controller.reducedMotion", "true");

        Check((await store.GetControllerPreferencesAsync())["controller.reducedMotion"] == "true", "La lectura conjunta utiliza el ajuste del perfil activo");

        var profiles = await store.GetLocalProfilesAsync();

        if (profiles.Count < 2) await store.CreateLocalProfileAsync("Loading test");

        var other = (await store.GetLocalProfilesAsync()).First(profile => profile.Id != active);

        await store.SwitchLocalProfileAsync(other.Id);

        Check(!(await store.GetControllerPreferencesAsync()).ContainsKey("controller.reducedMotion"), "Los ajustes de otro perfil no se reutilizan");

        await store.SwitchLocalProfileAsync(active);

        await store.SetPreferenceAsync("controller.reducedMotion", "false");

        var picker = new StartupProfileWindow(store);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var friendSource = new StartupFriendSource();
        MainWindow? destination = null;
        picker.PrepareDestinationAsync = async (_, token) =>
        {
            prepared.TrySetResult(); await release.Task.WaitAsync(token);
            destination = new MainWindow(store.DatabasePath, store)
            { DeferStartupPresentation = true, Opacity = 0, IsEnabled = false, ShowActivated = false, ShowInTaskbar = false };
            var vm = (MainViewModel)typeof(MainWindow).GetField("_viewModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(destination)!;
            vm.Friends.AddSource(friendSource);
            await App.PrepareStartupDestinationAsync(destination, token);
            Check(picker.IsVisible && destination.StartupReady.IsCompletedSuccessfully, "El selector modal espera a la aplicacion real");
            Check(destination.DesktopLoaded.IsCompleted, "El selector no entrega el escritorio hasta que ha cargado todo");
            var friends = (ItemsControl)destination.FindName("DesktopFriendsCollapsedList");
            Check(friends.Items.OfType<FriendEntry>().Any(friend => friend.Name == "Startup friend" && friend.IsOnline),
                "El escritorio se presenta con los amigos y su estado ya visibles en el panel");
        };

        Task? selection = null;

        Exception? failure = null;

        picker.Loaded += async (_, _) =>

        {

            try

            {

                await Task.Delay(100);

                var cards = ((List<Button>)typeof(StartupProfileWindow).GetField("_cards", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(picker)!).ToArray();

                var method = typeof(StartupProfileWindow).GetMethod("SelectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

                var id = ((LocalProfileInfo)cards[0].Tag).Id;

                selection = (Task)method.Invoke(picker, [id])!;

                await prepared.Task.WaitAsync(TimeSpan.FromSeconds(4));

                Check(picker.IsVisible && !selection.IsCompleted, "El selector permanece abierto mientras se prepara el destino");

                CaptureLoading(picker, "startup-profile-loading");

                var duplicate = (Task)method.Invoke(picker, [id])!;

                await duplicate;

                Check(!selection.IsCompleted, "Una selecciÃ³n repetida no cierra ni duplica el arranque");

                release.TrySetResult();

                await friendSource.Reading.Task.WaitAsync(TimeSpan.FromSeconds(12));
                var desktopLoaded = destination!.DesktopLoaded;
                await Task.WhenAny(desktopLoaded, Task.Delay(500));
                Check(picker.IsVisible && !desktopLoaded.IsCompleted && !selection.IsCompleted,
                    "El selector sigue cargando mientras espera la primera lectura de amigos");
                friendSource.Release.TrySetResult();

                await selection.WaitAsync(TimeSpan.FromSeconds(12));
                Check(!picker.IsVisible, "El selector termina al recibir la lista inicial de amigos");

            }

            catch (Exception error) { failure = error; friendSource.Release.TrySetResult(); picker.Close(); }

        };

        var result = picker.ShowDialog();
        var destinationVisible = destination is { IsVisible: true, Opacity: 1 };
        destination?.AbortStartup();

        if (failure is not null) throw failure;

        Check(destinationVisible, "La aplicacion permanece abierta tras cerrar el selector");
        Check(result == true, "El selector se cierra al preparar el destino");

        if (selection is not null) await selection;

    }

    private sealed class StartupFriendSource(
        string provider = FriendProviders.Steam,
        string friendId = "76561198000000101",
        string friendName = "Startup friend") : IFriendSource
    {
        public string Provider => provider;
        public bool Experimental => provider != FriendProviders.Steam;
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
        {
            Reading.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(Provider, "synthetic-owner-" + provider, FriendListState.Complete,
                [new(Provider, friendId, friendName, null)], [new(Provider, friendId, FriendAvailability.Online)], true);
        }
    }



    private static void CaptureLoading(Window window, string name)

    {

        window.UpdateLayout();

        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);

        bitmap.Render(window);

        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));

        Directory.CreateDirectory("work/startup-loading");

        using var output = File.Create($"work/startup-loading/{name}.png"); encoder.Save(output);

    }

}
