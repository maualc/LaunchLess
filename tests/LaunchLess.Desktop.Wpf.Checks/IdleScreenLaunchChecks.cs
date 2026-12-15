using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static int RunIdleScreenLaunchChecks()
    {
        var before = _checks;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previousContext = SynchronizationContext.Current;
            Application? createdApp = null;
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var app = Application.Current;
                if (app is null)
                {
                    createdApp = app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
                    var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
                    app.Resources = (ResourceDictionary)XamlReader.Parse(
                        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                        + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
                }
                var task = RunIdleScreenLaunchChecksCoreAsync();
                while (!task.IsCompleted)
                {
                    var frame = new DispatcherFrame();
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                }
                task.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                createdApp?.Shutdown();
                SynchronizationContext.SetSynchronizationContext(previousContext);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            Console.Error.WriteLine($"FAIL [idle screen launch]: {failure}");
            return 1;
        }
        Console.WriteLine($"PASS [idle screen launch]: {_checks - before} comprobaciones");
        return 0;
    }

    private static async Task RunIdleScreenLaunchChecksCoreAsync()
    {
        var temp = Path.Combine(Path.GetTempPath(), "LaunchLess-idle-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var goodPic = Path.Combine(temp, "idle-hero.png");
            WriteIdleLaunchPicture(goodPic, 800, 450);

            var sampleGame = new Game(1, "Idle Sample", "Steam", "", "", "", null, "", false, false, 0, null, "",
                [new GameCopy(1, 1, "Steam", "10", "", "", "", 0, null, InstallState: "Installed", OwnershipStatus: "CurrentAccount")]);
            var slides = new[] { new ConsoleIdleSlide(goodPic, null, "Idle Sample", ["Steam"], "0 min", null, sampleGame) };

            // 1. Contextual footer adapts to Xbox, PlayStation, Keyboard and Mouse
            var screen = new ConsoleIdleScreen(slides, motion: false, highContrast: false, new CultureInfo("es-ES"),
                inputMode: ConsoleInputMode.Gamepad, controllerFamily: ControllerFamily.Xbox);
            Check(await screen.PrepareAsync(), "ConsoleIdleScreen decodifica imagen válida en una sola lectura");
            screen.Begin();
            Check(screen.Current?.Source?.Id == 1, "ConsoleIdleScreen.Current expone el juego visible actualmente");
            Check(screen.HintSummaryText.Contains("A ", StringComparison.Ordinal)
                && screen.HintSummaryText.Contains("X ", StringComparison.Ordinal)
                && screen.HintSummaryText.Contains("B ", StringComparison.Ordinal),
                "El pie contextual muestra glifos Xbox (A / X / B)");

            screen.UpdateControlHints(ConsoleInputMode.Gamepad, ControllerFamily.PlayStation);
            Check(screen.HintSummaryText.Contains("✕ ", StringComparison.Ordinal)
                && screen.HintSummaryText.Contains("□ ", StringComparison.Ordinal)
                && screen.HintSummaryText.Contains("○ ", StringComparison.Ordinal),
                "El pie contextual muestra glifos PlayStation (✕ / □ / ○)");

            screen.UpdateControlHints(ConsoleInputMode.Keyboard, ControllerFamily.Xbox);
            Check(screen.HintSummaryText.Contains("Esc", StringComparison.Ordinal),
                "El pie contextual muestra teclas en modo teclado");

            screen.UpdateControlHints(ConsoleInputMode.Mouse, ControllerFamily.Xbox);
            Check(!string.IsNullOrWhiteSpace(screen.HintSummaryText),
                "El pie contextual ofrece guía en modo ratón");
            screen.Stop(immediately: true);

            // 2. Full Console window interaction: Confirm -> detail, Context -> confirmation modal, Back -> pure wake
            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            var exePath = Path.Combine(library.Root, "idle-game.exe");
            await File.WriteAllTextAsync(exePath, "stub");
            var picOne = Path.Combine(library.Root, "bg-one.png");
            var picTwo = Path.Combine(library.Root, "bg-two.png");
            WriteIdleLaunchPicture(picOne, 800, 450);
            WriteIdleLaunchPicture(picTwo, 800, 450);

            var gameOneId = await library.Store.SaveGameAsync(new GameDraft("Idle Alpha", "Equipo", exePath, "", library.Root, null, "", ""));
            var gameTwoId = await library.Store.SaveGameAsync(new GameDraft("Idle Beta Hidden", "Equipo", exePath, "", library.Root, null, "", ""));
            await library.SqlAsync($"UPDATE Games SET IsHidden=1 WHERE Id={gameTwoId}; UPDATE ProfileGameState SET IsHidden=1 WHERE GameId={gameTwoId};");
            static string Sql(string path) => path.Replace("'", "''", StringComparison.Ordinal);
            await library.SqlAsync(
                $"UPDATE GameCopies SET BackgroundCachePath='{Sql(picOne)}', InstallState='Installed' WHERE GameId={gameOneId}; "
                + $"UPDATE GameCopies SET BackgroundCachePath='{Sql(picTwo)}', InstallState='Installed' WHERE GameId={gameTwoId}; "
                + $"INSERT OR REPLACE INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES({gameOneId},'Background','{Sql(picOne)}','Manual',1,'2026-12-03T12:00:00Z'); "
                + $"INSERT OR REPLACE INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES({gameTwoId},'Background','{Sql(picTwo)}','Manual',1,'2026-12-03T12:00:00Z');");

            using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
            using var steam = new SteamWebApiClient(steamHttp);
            var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
                new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
            await vm.RefreshAsync();
            vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));

            var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
                { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
            window.Show();
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                T Field<T>(string name) => (T)typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
                await WaitUntilAsync(() => Task.FromResult(Field<object?>("_loadingScreen") is null && Field<object?>("_entryOverlay") is null), TimeSpan.FromSeconds(45));
                await Task.Delay(500);
                var modalField = typeof(ControllerWindow).GetField("_modal", flags)!;
                if (modalField.GetValue(window) is FrameworkElement chooser)
                {
                    var profileButton = FindVisualButtons(chooser).FirstOrDefault(b => b.Tag is string t && t.StartsWith("quick-profile-", StringComparison.Ordinal));
                    if (profileButton is not null)
                    {
                        ((IInvokeProvider)new ButtonAutomationPeer(profileButton).GetPattern(PatternInterface.Invoke)!).Invoke();
                        await WaitUntilAsync(() => Task.FromResult(modalField.GetValue(window) is null), TimeSpan.FromSeconds(15));
                    }
                }
                await WaitUntilAsync(() => Task.FromResult(window.IdleScreenAllowedHere()), TimeSpan.FromSeconds(15));
                window.Activate();
                await WaitUntilAsync(() => Task.FromResult(window.IsActive), TimeSpan.FromSeconds(10));

                // Even if _games is empty (e.g. restrictive active filter), idle screen feeds from full non-hidden library
                typeof(ControllerWindow).GetField("_games", flags)!.SetValue(window, new List<Game>());

                var clock = new ManualClock();
                typeof(ControllerWindow).GetField("_idleMonitor", flags)!.SetValue(window, new ConsoleIdleMonitor(clock));
                var check = typeof(ControllerWindow).GetMethod("CheckIdleScreen", flags)!;
                var input = typeof(ControllerWindow).GetMethod("Input", flags)!;
                var back = typeof(ControllerWindow).GetMethod("Back", flags)!;
                var root = Field<Grid>("_root");
                ConsoleIdleScreen? ActiveIdle() => root.Children.OfType<ConsoleIdleScreen>().FirstOrDefault();

                async Task ShowIdleAsync()
                {
                    await WaitUntilAsync(() => Task.FromResult(window.IdleScreenAllowedHere()), TimeSpan.FromSeconds(15));
                    if (!window.IsActive)
                    {
                        window.Activate();
                        await WaitUntilAsync(() => Task.FromResult(window.IsActive), TimeSpan.FromSeconds(10));
                    }
                    clock.Advance(TimeSpan.FromMinutes(6));
                    check.Invoke(window, null);
                    await WaitUntilAsync(() =>
                    {
                        if (window.IdleScreenShowing && ActiveIdle()?.Current is not null) return Task.FromResult(true);
                        if (!window.IdleScreenShowing && !Field<bool>("_idleBuilding") && window.IdleScreenAllowedHere())
                        {
                            if (!window.IsActive) window.Activate();
                            clock.Advance(TimeSpan.FromMinutes(6));
                            check.Invoke(window, null);
                        }
                        return Task.FromResult(false);
                    }, TimeSpan.FromSeconds(20));
                }

                // Feed comes from full non-hidden library (Alpha included, Beta Hidden excluded)
                await ShowIdleAsync();
                Check(ActiveIdle()?.Current?.Source?.Id == gameOneId,
                    "La pantalla de reposo usa la biblioteca completa no oculta aunque haya filtros activos en Console");

                // Back wakes without changing view or opening modal
                input.Invoke(window, [ControllerAction.Back]);
                Check(!window.IdleScreenShowing && Field<Game?>("_detail") is null && modalField.GetValue(window) is null
                    && vm.GameLauncher.ActiveGameLaunch is null,
                    "Pulsar Atrás (B) despierta limpiamente sin abrir ficha, modal ni lanzar");

                // Confirm (A) wakes and opens game detail directly without launching
                await ShowIdleAsync();
                input.Invoke(window, [ControllerAction.Confirm]);
                Check(!window.IdleScreenShowing && Field<Game?>("_detail")?.Id == gameOneId
                    && modalField.GetValue(window) is null && vm.GameLauncher.ActiveGameLaunch is null,
                    "Pulsar Confirmar (A) desde reposo abre la ficha del título visible sin lanzar accidentalmente");

                // Return from detail to Home before testing Context (X)
                back.Invoke(window, null);
                Check(Field<Game?>("_detail") is null, "Volver desde la ficha deja Console listo en inicio");

                // Context (X) wakes and opens native ShowModal confirmation without launching immediately
                await ShowIdleAsync();
                input.Invoke(window, [ControllerAction.Context]);
                var confirmModal = modalField.GetValue(window) as FrameworkElement;
                Check(!window.IdleScreenShowing && confirmModal is not null
                    && Equals(confirmModal.Tag, "idle-launch-confirm")
                    && vm.GameLauncher.ActiveGameLaunch is null,
                    "Pulsar Contexto (X) desde reposo abre confirmación modal nativa antes de lanzar");

                var modalButtons = LogicalDescendants(confirmModal!).OfType<Button>().ToArray();
                Check(modalButtons.Any(b => Equals(b.Tag, "idle-confirm-play"))
                    && modalButtons.Any(b => Equals(b.Tag, "idle-confirm-detail"))
                    && modalButtons.Any(b => Equals(b.Tag, "idle-confirm-cancel")),
                    "El modal de confirmación ofrece Jugar ahora, Abrir ficha y Cancelar");

                // Back/Esc closes modal without launching
                back.Invoke(window, null);
                Check(modalField.GetValue(window) is null && vm.GameLauncher.ActiveGameLaunch is null,
                    "Cancelar o pulsar Atrás cierra el modal de reposo sin lanzar el juego");

                // Keyboard Space also opens confirmation modal, and clicking 'Abrir ficha' opens detail
                await ShowIdleAsync();
                var source = PresentationSource.FromVisual(window)!;
                var spaceArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                };
                window.RaiseEvent(spaceArgs);
                var spaceModal = modalField.GetValue(window) as FrameworkElement;
                Check(spaceArgs.Handled && !window.IdleScreenShowing && Equals(spaceModal?.Tag, "idle-launch-confirm"),
                    "Pulsar Espacio en teclado desde reposo abre el modal de confirmación");
                var detailBtn = LogicalDescendants(spaceModal!).OfType<Button>().First(b => Equals(b.Tag, "idle-confirm-detail"));
                detailBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Check(modalField.GetValue(window) is null && Field<Game?>("_detail")?.Id == gameOneId && vm.GameLauncher.ActiveGameLaunch is null,
                    "Elegir Abrir ficha en el modal navega a la ficha del juego sin lanzar");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static IEnumerable<Button> FindVisualButtons(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button) yield return button;
            foreach (var nested in FindVisualButtons(child)) yield return nested;
        }
    }

    private static void WriteIdleLaunchPicture(string path, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 48;
            pixels[i + 1] = 84;
            pixels[i + 2] = 140;
            pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
