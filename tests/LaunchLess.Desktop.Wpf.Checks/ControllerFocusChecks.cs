using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunControllerHomeFocusChecks(bool navigationOnly = false, bool accessibilityOnly = false, bool entryAnimationOnly = false, bool backgroundOnly = false, bool browserLifecycleOnly = false, bool screenshotsOnly = false, bool transitionsOnly = false, bool loadingOnly = false, bool launchOnly = false, bool idleOnly = false)
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunControllerHomeFocusChecksAsync(navigationOnly, accessibilityOnly, entryAnimationOnly, backgroundOnly, browserLifecycleOnly, screenshotsOnly, transitionsOnly, loadingOnly, launchOnly, idleOnly);
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones de {(idleOnly ? "pantalla de reposo" : launchOnly ? "pantalla de lanzamiento" : loadingOnly ? "arranque y precarga" : screenshotsOnly ? "capturas en Inicio" : browserLifecycleOnly ? "ciclo de vida del navegador" : backgroundOnly ? "fondos de consola" : entryAnimationOnly ? "animación de entrada en consola" : accessibilityOnly ? "accesibilidad en consola" : navigationOnly ? "navegación entre Perfil y Ajustes" : "foco de carátulas en Inicio")}.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task RunControllerHomeFocusChecksAsync(bool navigationOnly, bool accessibilityOnly, bool entryAnimationOnly, bool backgroundOnly, bool browserLifecycleOnly, bool screenshotsOnly, bool transitionsOnly, bool loadingOnly, bool launchOnly, bool idleOnly)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        if (accessibilityOnly) await library.Store.SetPreferenceAsync(ConsoleAccessibilitySettings.TextScaleKey, "150");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Focus One','Windows','','2026-01-01'),(2,'Focus Two','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Equipo','focus-one',''),(2,2,'Equipo','focus-two','');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.focus-one','Full'),('controller.override.Equipo.focus-two','Full');
            """);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        if (idleOnly)
        {
            RunConsoleIdleLogicChecks();
            await CheckConsoleIdleScreenPicturesAsync();
            await CheckGameTitleLogosAsync(library, vm);
            await CheckConsoleIdleScreenAsync(library, vm);
            return;
        }
        if (launchOnly)
        {
            await CheckGameLaunchSceneAsync(library, vm);
            return;
        }
        if (loadingOnly)
        {
            await CheckStartupLoadingAsync(library, vm);
            return;
        }
        if (screenshotsOnly)
        {
            await CheckConsoleManualGamesAsync();
            await CheckConsoleHomeScreenshotsAsync(library, vm);
            await CheckConsoleEpicScreenshotsAsync(library, vm);
            await CheckConsoleHomeRailAsync(library, vm);
            CheckGameOfferSimilarity();
            await CheckConsoleGamePageAsync(library, vm);
            CheckOfferStoreApps();
            await CheckSteamOfferScreenshotsAsync(library);
            await CheckSteamOfferLogosAsync(library);
            await CheckConsoleOfferDetailAsync(library, vm);
            return;
        }
        if (entryAnimationOnly)
        {
            await CheckControllerEntryAnimationAsync(library.Store, vm);
            return;
        }
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { });
        if (accessibilityOnly)
        {
            var shell = (FrameworkElement)typeof(ControllerWindow).GetField("_shell",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            Check(shell.Visibility == Visibility.Hidden, "La consola espera las preferencias antes de mostrar texto");
            shell.IsVisibleChanged += (_, _) =>
            {
                if (shell.IsVisible) Check(window.FontSize == 36,
                    "El primer contenido visible ya tiene el tamaño guardado al 150%");
            };
        }
        window.Show();
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (browserLifecycleOnly)
            {
                await CheckControllerBrowserLifecycleAsync(window, library.Root);
                return;
            }
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(10));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            profile.Focus();
            await Task.Delay(190);
            var profileAction = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("console-profile-action:") == true);
            profileAction.Focus();
            await Task.Delay(35);
            var profileFrame = (Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
            Check(profileFrame.CornerRadius.TopLeft >= Math.Min(profileFrame.Width, profileFrame.Height) / 2,
                "El foco conserva extremos circulares durante el movimiento del avatar a las acciones");
            var shell = (FrameworkElement)typeof(ControllerWindow).GetField("_shell", flags)!.GetValue(window)!;
            var opacity = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, shell.GetType());
            var observedArrival = false;
            EventHandler arrival = (_, _) =>
            {
                if (shell.Opacity != 1) return;
                observedArrival = true;
                Check(profile.Opacity < .01 || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast,
                    "El perfil desaparece sobre su fondo antes de comenzar la entrada de Inicio");
            };
            opacity.AddValueChanged(shell, arrival);
            var enter = (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", flags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await Task.Delay(350);
            CaptureConsole("profile-selected");
            await Task.Delay(550);
            CaptureConsole("profile-arrival");
            await enter;
            opacity.RemoveValueChanged(shell, arrival);
            Check(observedArrival, "Se observa la entrada de Inicio después de seleccionar el perfil");
            await Task.Delay(950);
            CaptureConsole("profile-ready");
            var coversField = typeof(ControllerWindow).GetField("_covers", flags)!;
            await WaitUntilAsync(() => Task.FromResult(((System.Collections.IList)coversField.GetValue(window)!).Count == 2), TimeSpan.FromSeconds(10));
            await Task.Delay(180);

            if (transitionsOnly)
            {
                await CheckControllerTransitionsAsync(window, flags);
                return;
            }

            if (backgroundOnly)
            {
                await CheckControllerBackgroundAsync(window, library.Store, vm, library.DatabasePath);
                return;
            }

            if (accessibilityOnly)
            {
                await CheckControllerAccessibilityAsync(window, flags);
                return;
            }

            if (navigationOnly)
            {
                await CheckControllerNavigationFocusAsync(window, flags);
                return;
            }

            void CaptureConsole(string name)
            {
                window.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                    (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                Directory.CreateDirectory("work/console-motion");
                using var file = File.Create($"work/console-motion/{name}.png");
                encoder.Save(file);
            }
            var covers = ((System.Collections.IList)coversField.GetValue(window)!).Cast<Button>().ToArray();
            covers[0].Focus();
            await Task.Delay(150);
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
            var scale = ((TransformGroup)covers[1].RenderTransform).Children.OfType<ScaleTransform>().Single();
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                return Task.FromResult(scale.ScaleX < 1.25);
            }, TimeSpan.FromMilliseconds(500));
            window.UpdateLayout();

            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[1]),
                "Mover a la derecha enfoca la portada siguiente");
            Check(scale.HasAnimatedProperties && scale.ScaleX is > 1 and < 1.25,
                "La portada de destino se observa a mitad de la animación de selección");
            CheckFocusFrameMatches(covers[1], window, flags, "durante la ampliación");

            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                return Task.FromResult(Math.Abs(scale.ScaleX - 1.25) < .001
                    && !(bool)typeof(ControllerWindow).GetField("_homeCoverFocusFollowActive", flags)!.GetValue(window)!);
            }, TimeSpan.FromSeconds(2));
            window.UpdateLayout();
            Check(Math.Abs(scale.ScaleX - 1.25) < .001, "La portada alcanza su escala seleccionada");
            CheckFocusFrameMatches(covers[1], window, flags, "al terminar la ampliación");
            Check(!(bool)typeof(ControllerWindow).GetField("_homeCoverFocusFollowActive", flags)!.GetValue(window)!,
                "El seguimiento del marco termina junto con la animación de la portada");

            var logoPath = Path.Combine(library.Root, "test-logo.png");
            var logoBitmap = System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96,
                PixelFormats.Bgra32, null, Enumerable.Repeat((byte)255, 16).ToArray(), 8);
            var logoEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            logoEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(logoBitmap));
            using (var file = File.Create(logoPath)) logoEncoder.Save(file);
            var games = (IEnumerable<LaunchLess.Desktop.Models.Game>)typeof(ControllerWindow).GetField("_games", flags)!.GetValue(window)!;
            var gameWithLogo = games.First() with { MetadataLogoPath = logoPath };
            var preview = typeof(ControllerWindow).GetMethod("PreviewGame", flags)!;
            preview.Invoke(window, [gameWithLogo]);
            preview.Invoke(window, [games.Last()]);
            GC.Collect(); GC.WaitForPendingFinalizers();
            preview.Invoke(window, [gameWithLogo]);
            var info = (StackPanel)typeof(ControllerWindow).GetField("_homeInfo", flags)!.GetValue(window)!;
            var titleSlot = (Grid)info.Children[0];
            Check(titleSlot.Children.OfType<TextBlock>().Single().Visibility == Visibility.Collapsed
                && titleSlot.Children.OfType<Image>().Single() is { Opacity: 1, HasAnimatedProperties: false },
                "Volver a un juego muestra directamente el logotipo guardado");
            Check(titleSlot.HasAnimatedProperties, "El titulo preparado anima su entrada sin mostrar el texto de reserva");
            await WaitUntilAsync(() => Task.FromResult(!titleSlot.HasAnimatedProperties || titleSlot.Opacity == 1), TimeSpan.FromSeconds(2));
            Check(!titleSlot.HasAnimatedProperties || titleSlot.Opacity == 1,
                "El titulo termina visible al acabar su animacion");

            var deferred = typeof(ControllerWindow).GetMethod("PreviewDeferredAsync", flags)!;
            var stableTitle = info.Children[0];
            var pendingPreviews = new List<Task>();
            for (var index = 0; index < 6; index++)
            {
                pendingPreviews.Add((Task)deferred.Invoke(window, [index % 2 == 0 ? games.Last() : gameWithLogo])!);
                await Task.Delay(60);
                Check(ReferenceEquals(stableTitle, info.Children[0]),
                    "Recorrer la fila conserva el titulo anterior sin construir informacion intermedia");
            }
            await Task.WhenAll(pendingPreviews);
            Check(((LaunchLess.Desktop.Models.Game)typeof(ControllerWindow).GetField("_previewGame", flags)!.GetValue(window)!).Id == gameWithLogo.Id,
                "Al detenerse se muestra el ultimo destino de la secuencia");
            stableTitle = info.Children[0];
            var finalPreview = (Task)deferred.Invoke(window, [games.Last()])!;
            await Task.Delay(150);
            Check(ReferenceEquals(stableTitle, info.Children[0]), "La informacion espera a que el usuario se detenga");
            await finalPreview;
            Check(!ReferenceEquals(stableTitle, info.Children[0]), "Solo el destino estable actualiza la informacion");

            typeof(ControllerWindow).GetField("_homeBackgroundMode", flags)!.SetValue(window, "game");
            var background = (Image)typeof(ControllerWindow).GetField("_background", flags)!.GetValue(window)!;
            preview.Invoke(window, [gameWithLogo with { MetadataBackgroundPath = logoPath }]);
            await Task.Delay(400);
            var previousSource = background.Source;
            preview.Invoke(window, [games.Last() with { MetadataBackgroundPath = logoPath }]);
            var outgoing = (Image)typeof(ControllerWindow).GetField("_outgoingGameBackground", flags)!.GetValue(window)!;
            await WaitUntilAsync(() => Task.FromResult(background.Opacity < 1), TimeSpan.FromSeconds(1));
            Check(ReferenceEquals(outgoing.Source, previousSource) && outgoing.Visibility == Visibility.Visible
                && background.HasAnimatedProperties && background.Opacity < 1,
                $"El fondo anterior permanece durante el fundido del nuevo: previous={previousSource is not null}, outgoing={outgoing.Source is not null}, visible={outgoing.Visibility}, animated={background.HasAnimatedProperties}, opacity={background.Opacity}, same={ReferenceEquals(outgoing.Source, previousSource)}");
            await WaitUntilAsync(() => Task.FromResult(outgoing.Source is null), TimeSpan.FromSeconds(2));
            Check(outgoing.Source is null && background.Opacity == 1,
                "El fundido libera el fondo anterior y deja visible el nuevo");
            typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
            preview.Invoke(window, [gameWithLogo with { MetadataBackgroundPath = logoPath }]);
            Check(!background.HasAnimatedProperties && outgoing.Source is null
                && !((Grid)info.Children[0]).HasAnimatedProperties,
                "Reducir movimiento presenta fondo y titulo sin animacion");

            using var input = new ControllerInputService(new ControllerFixtureBackend());
            input.FastHorizontalNavigation = () => true;
            var received = new List<ControllerAction>();
            input.Action += received.Add;
            var now = DateTime.UtcNow;
            input.Process([], true, now);
            input.Process([ControllerAction.Right], true, now);
            input.Process([ControllerAction.Right], true, now.AddMilliseconds(280));
            input.Process([ControllerAction.Right], true, now.AddMilliseconds(340));
            Check(received.Count == 3, "La fila avanza cada 60 ms tras la primera repeticion");
            input.NavigationRepeat = ControllerNavigationRepeat.None;
            input.Process([], true, now.AddSeconds(1));
            var before = received.Count;
            input.Process([ControllerAction.Right], true, now.AddSeconds(1));
            input.Process([ControllerAction.Right], true, now.AddSeconds(2));
            Check(received.Count == before + 1, "La fila respeta la opcion sin repeticion");

        }
        finally
        {
            window.Close();
            await vm.Downloads.DisposeAsync();
        }
    }

    private static async Task CheckControllerNavigationFocusAsync(ControllerWindow window,
        System.Reflection.BindingFlags flags)
    {
        var navigation = (Dictionary<string, Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
        var quickMenuButton = (Button)typeof(ControllerWindow).GetField("_quickMenuButton", flags)!.GetValue(window)!;
        var screen = typeof(ControllerWindow).GetField("_screen", flags)!;
        var scroll = (ScrollViewer)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!;
        for (var round = 0; round < 3; round++)
        {
            foreach (var (destination, quickTag) in new[] { ("Perfil", "quick-menu-icon:QuickProfile"), ("Ajustes", "quick-menu-icon:QuickSettings") })
            {
                var previousOffset = scroll.VerticalOffset;
                Check(navigation["Inicio"].Focus(), "La barra superior recibe foco antes de abrir el menú rápido");
                if (Equals(screen.GetValue(window), "Perfil"))
                    Check(Math.Abs(scroll.VerticalOffset - previousOffset) < .01,
                        "Enfocar la navegación superior no desplaza el contenido de Perfil");
                Check(quickMenuButton.Focus(), $"El botón Menú recibe foco antes de ir a {destination}");
                quickMenuButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Task.Delay(80);
                window.UpdateLayout();
                var targetButton = ControllerDescendants(window).OfType<Button>()
                    .Single(button => Equals(button.Tag, quickTag));
                Check(targetButton.Focus(), $"El botón {destination} recibe foco en el menú rápido");
                targetButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await WaitUntilAsync(() => Task.FromResult(Equals(screen.GetValue(window), destination)
                    && !(bool)typeof(ControllerWindow).GetField("_screenTransitionPending", flags)!.GetValue(window)!), TimeSpan.FromSeconds(5));
                await Task.Delay(180);
                window.UpdateLayout();
                Check(Equals(screen.GetValue(window), destination) && window.IsVisible,
                    $"La navegación con foco abre {destination} sin cerrar la ventana (vuelta {round + 1})");

                if (destination == "Perfil")
                {
                    if (round == 0 && scroll.ScrollableHeight > 0)
                    {
                        var wheelPreview = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
                        { RoutedEvent = UIElement.PreviewMouseWheelEvent, Source = scroll };
                        scroll.RaiseEvent(wheelPreview);
                        if (!wheelPreview.Handled)
                            scroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
                            { RoutedEvent = UIElement.MouseWheelEvent, Source = scroll });
                        window.UpdateLayout();
                        Check(!wheelPreview.Handled && scroll.VerticalOffset > 0, "La rueda del ratón desplaza el contenido de Perfil");
                        scroll.ScrollToTop();
                        window.UpdateLayout();
                    }
                    var search = (Button)typeof(ControllerWindow).GetField("_searchButton", flags)!.GetValue(window)!;
                    Check(search.Focus(), "Buscar recibe foco fuera del contenido desplazable de Perfil");
                }
            }
        }
    }

    private static void CheckFocusFrameMatches(Button cover, ControllerWindow window,
        System.Reflection.BindingFlags flags, string phase)
    {
        var root = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
        var expected = cover.TransformToAncestor(root).TransformBounds(new Rect(cover.RenderSize));
        expected.Inflate(3, 3);
        var actual = (Rect)typeof(ControllerWindow).GetField("_focusRect", flags)!.GetValue(window)!;
        var focusTarget = typeof(ControllerWindow).GetField("_focusTarget", flags)!.GetValue(window);
        var frame = (Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        var rendered = new Rect(Canvas.GetLeft(frame), Canvas.GetTop(frame), frame.Width, frame.Height);
        Check(ReferenceEquals(focusTarget, cover), "El destino del marco es la portada enfocada " + phase);
        Check(Math.Abs(actual.Left - expected.Left) < .75 && Math.Abs(actual.Top - expected.Top) < .75
            && Math.Abs(actual.Width - expected.Width) < .75 && Math.Abs(actual.Height - expected.Height) < .75,
            "La geometría calculada del marco coincide con la portada " + phase);
        Check(Math.Abs(rendered.Left - expected.Left) < .75 && Math.Abs(rendered.Top - expected.Top) < .75
            && Math.Abs(rendered.Width - expected.Width) < .75 && Math.Abs(rendered.Height - expected.Height) < .75,
            $"El marco visible coincide con la portada {phase}: expected {expected}, got {rendered}");
    }

}
