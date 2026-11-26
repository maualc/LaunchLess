using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using LauncherLess.Desktop.Services.Downloads;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services.Media;
using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunStartupChecks(bool localizationOnly = false, bool mediaSettingsOnly = false)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            // Use the real resource dictionary without invoking App.OnStartup, whose
            // single-instance and production-library behavior must not run in fixtures.
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckStartupAsync(localizationOnly, mediaSettingsOnly);
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones de arranque.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app.Shutdown(); }
    }

    private static async Task CheckStartupAsync(bool localizationOnly, bool mediaSettingsOnly)
    {
        foreach (var language in LocalizationService.Languages)
        {
            LocalizationService.SetLanguage(language.Code);
            var downloads = new DownloadsView();
            Check(downloads.Content is not null, "Descargas carga sus recursos en " + language.Code);
        }
        LocalizationService.SetLanguage("en-US");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        var window = new MainWindow(library.DatabasePath) { ShowActivated = false };
        window.Show();
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
        var vm = (MainViewModel)window.DataContext;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (vm.IsLoading && DateTime.UtcNow < deadline) await Task.Delay(50);
        Check(window.IsVisible && !vm.IsLoading, "La ventana principal se muestra con una biblioteca vacía");
        if (!localizationOnly && !mediaSettingsOnly) await CheckDesktopMusicControlsAsync(window, vm);
        vm.SelectedPageIndex = 2;
        var settingsPages = (System.Windows.Controls.StackPanel)window.FindName("SettingsCategoryPages");
        if (!localizationOnly && !mediaSettingsOnly)
        {
            var fetchedAt = DateTimeOffset.UtcNow;
            vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], fetchedAt, false, "Fixture source status", Sources:
            [new("SteamStore", "Steam", "steam", 1200, fetchedAt, null, false, null),
             new("IsThereAnyDeal", "Descuentos", null, null, null, null, false, null)]));
            foreach (FrameworkElement page in settingsPages.Children)
                page.Visibility = Equals(page.Tag, "offers") ? Visibility.Visible : Visibility.Collapsed;
            var cards = (ItemsControl)window.FindName("DesktopOfferSourceCards");
            cards.BringIntoView();
            window.UpdateLayout();
            var values = Descendants(cards).OfType<TextBlock>().Where(text => text.IsVisible).Select(text => text.Text).ToArray();
            Check(cards.IsVisible && cards.Items.Count == 2 && values.Contains("Steam") && values.Contains(1200.ToString("N0"))
                && values.Contains(LocalizationService.TranslateKey("OfferSourceNeedsKey"))
                && !vm.OffersStatus.Contains("Fixture source status", StringComparison.Ordinal),
                "Fuentes de ofertas muestra tarjetas de recuento y estado en lugar del resumen concatenado");
        }
        foreach (FrameworkElement page in settingsPages.Children)
            page.Visibility = Equals(page.Tag, "media") ? Visibility.Visible : Visibility.Collapsed;
        var mediaFolder = (System.Windows.Controls.TextBox)window.FindName("MediaFolderInput");
        var mediaDescription = (System.Windows.Controls.TextBlock)window.FindName("MediaFolderDescription");
        var copyMedia = (System.Windows.Controls.Button)window.FindName("CopyExistingMediaButton");
        var cancelMedia = (System.Windows.Controls.Button)window.FindName("CancelMediaCopyButton");
        var mediaCopyStatus = (System.Windows.Controls.TextBlock)window.FindName("MediaRelocationStatus");
        Directory.CreateDirectory("artifacts/media-settings");
        foreach (var (language, width, height) in new[] { ("en-US", 1080, 700), ("es-ES", 1440, 900) })
        {
            LocalizationService.SetLanguage(language);
            window.Width = width; window.Height = height;
            window.UpdateLayout(); mediaFolder.BringIntoView();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
            Check(mediaFolder.IsVisible && mediaFolder.IsReadOnly && !string.IsNullOrWhiteSpace(mediaFolder.Text)
                && mediaDescription.IsVisible && mediaDescription.Text.Length > 0 && copyMedia.IsVisible && copyMedia.IsEnabled
                && cancelMedia.Visibility == Visibility.Collapsed,
                "La carpeta de medios y su explicación están disponibles en " + language);
            var root = (FrameworkElement)window.Content;
            var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            image.Render(root);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var output = File.Create($"artifacts/media-settings/{language}-{width}.png"); encoder.Save(output);
            if (language == "en-US")
            {
                cancelMedia.Visibility = Visibility.Visible; mediaCopyStatus.Visibility = Visibility.Visible;
                mediaCopyStatus.Text = LocalizationService.Translate("Copiando medios existentes…");
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                Check(cancelMedia.IsVisible && cancelMedia.IsTabStop && mediaCopyStatus.IsVisible,
                    "La copia muestra una acción de cancelación accesible por teclado");
                var copyingImage = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                copyingImage.Render(root);
                var copyingEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); copyingEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(copyingImage));
                using var copyingOutput = File.Create("artifacts/media-settings/copying-en-US.png"); copyingEncoder.Save(copyingOutput);
                cancelMedia.Visibility = Visibility.Collapsed; mediaCopyStatus.Visibility = Visibility.Collapsed;
            }
        }
        var settingsCategories = (System.Windows.Controls.ListBox)window.FindName("SettingsCategoryList");
        settingsCategories.SelectedItem = settingsCategories.Items.OfType<System.Windows.Controls.ListBoxItem>()
            .Single(item => Equals(item.Tag, "media"));
        Check(window.FindName("MediaImageNetworkModeCombo") is null
            && window.FindName("MediaTrailerNetworkModeCombo") is null
            && window.FindName("MediaMusicNetworkModeCombo") is null
            && window.FindName("MediaPauseHeavyDuringGameToggle") is null,
            "La página de medios omite los controles innecesarios de red y música");
        var defaultMediaPolicy = await vm.MediaPolicy.LoadAsync();
        Check(defaultMediaPolicy.Images.NetworkMode == MediaNetworkMode.OnSelection
            && defaultMediaPolicy.Images.AllowPersistentDownloads
            && defaultMediaPolicy.Trailers.NetworkMode == MediaNetworkMode.OnSelection
            && defaultMediaPolicy.Trailers.AllowStreaming
            && defaultMediaPolicy.Trailers.AllowPersistentDownloads
            && defaultMediaPolicy.PauseHeavyWorkWhileGameRuns,
            "Imágenes y tráilers quedan habilitados de base con pausa automática durante el juego");
        var mediaUsage = (System.Windows.Controls.TextBlock)window.FindName("MediaStorageUsageText");
        var mediaJobsEmpty = (System.Windows.Controls.TextBlock)window.FindName("MediaJobsEmptyText");
        foreach (var (language, width, height) in new[] { ("en-US", 1080, 700), ("es-ES", 1440, 900) })
        {
            LocalizationService.SetLanguage(language);
            window.Width = width; window.Height = height;
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var usagePrefix = language == "es-ES" ? "Carpeta actual:" : "Current folder:";
            for (var attempt = 0; attempt < 40 && !mediaUsage.Text.StartsWith(usagePrefix, StringComparison.Ordinal); attempt++)
            {
                await Task.Delay(50);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            window.UpdateLayout();
            Check(mediaUsage.IsVisible && !string.IsNullOrWhiteSpace(mediaUsage.Text)
                && mediaUsage.Text.StartsWith(usagePrefix, StringComparison.Ordinal)
                && !mediaUsage.Text.Contains("Calculating", StringComparison.OrdinalIgnoreCase)
                && !mediaUsage.Text.Contains("Calculando", StringComparison.OrdinalIgnoreCase)
                && mediaJobsEmpty.IsVisible && mediaJobsEmpty.Text.Length > 0,
                "La página de medios muestra el almacenamiento y la cola vacía en " + language);
            var mediaImage = new System.Windows.Media.Imaging.RenderTargetBitmap((int)((FrameworkElement)window.Content).ActualWidth,
                (int)((FrameworkElement)window.Content).ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            mediaImage.Render((FrameworkElement)window.Content);
            var mediaEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            mediaEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(mediaImage));
            using var mediaOutput = File.Create($"artifacts/media-settings/media-{language}-{width}.png"); mediaEncoder.Save(mediaOutput);
        }
        if (!localizationOnly) await CheckMediaJobProgressAsync(window, vm);
        if (mediaSettingsOnly)
        {
            await vm.Downloads.DisposeAsync();
            return;
        }
        LocalizationService.SetLanguage("en-US");
        foreach (var page in new[] { 0, 1, 4 })
        {
            vm.SelectedPageIndex = page;
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var selectors = ControllerDescendants(window).OfType<System.Windows.Controls.ComboBox>()
                .Where(combo => combo.IsVisible && combo.ItemsSource is System.Collections.Generic.IEnumerable<LocalizedOption>)
                .ToArray();
            Check(selectors.Length > 0, $"La pantalla {page} contiene selectores localizados");
            foreach (var selector in selectors)
                selector.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedIndexProperty, selector.Items.Count - 1);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var selections = selectors.Select(combo => (Combo: combo, Items: combo.ItemsSource,
                Id: ((LocalizedOption)combo.SelectedItem).Id)).ToArray();
            foreach (var language in new[] { "es-ES", "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(language);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                window.UpdateLayout();
                Check(vm.CoverSizeOptions.Single(option => option.Id == "large").Label == LocalizationService.Translate("Grande")
                    && vm.Filters.Single(option => option.Id == "hidden").Label == LocalizationService.Translate("Ocultos"),
                    "Las etiquetas de preferencias y categorías se traducen al idioma activo");
                foreach (var selection in selections)
                {
                    Check(ReferenceEquals(selection.Items, selection.Combo.ItemsSource)
                        && selection.Combo.SelectedItem is LocalizedOption option && option.Id == selection.Id,
                        "El cambio de idioma conserva la lista y la opción seleccionada");
                    selection.Combo.IsDropDownOpen = true;
                    Check(selection.Combo.Items.Count > 0 && selection.Combo.IsEnabled,
                        "El selector traducido sigue disponible y puede desplegarse");
                    selection.Combo.IsDropDownOpen = false;
                    selection.Combo.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedIndexProperty, 0);
                    selection.Combo.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedIndexProperty, selection.Combo.Items.Count - 1);
                    Check(selection.Combo.SelectedItem is LocalizedOption chosen && chosen.Id == selection.Id,
                        "Después de traducir se pueden elegir otras opciones y volver a la anterior");
                }
            }
        }
        LocalizationService.SetLanguage("en-US");
        if (localizationOnly)
        {
            await vm.Downloads.DisposeAsync();
            return;
        }
        vm.SelectedPageIndex = 6;
        window.UpdateLayout();
        Check(window.IsVisible, "La pestaña Descargas se presenta sin errores de recursos o enlaces");
        var download = new LauncherLess.Desktop.Models.DownloadJob("download-ui", 1, 1, "Epic", "fixture", "Download fixture",
            library.Root, Path.Combine(library.Root, "game"), "en-US", state: "Downloading", progressPercent: 25,
            totalBytes: 1000, bytesDownloaded: 250, speedBytesPerSecond: 100);
        vm.DownloadJobs.Add(download);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var progress = ControllerDescendants(window).OfType<System.Windows.Controls.ProgressBar>()
            .Single(control => ReferenceEquals(control.DataContext, download));
        Check(progress.Value == 25, "La primera descarga muestra su progreso sin cerrar la aplicación");
        await Task.Run(() => typeof(LauncherLess.Desktop.Models.DownloadJob).GetProperty("ProgressPercent")!.SetValue(download, 60d));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(progress.Value == 60 && window.IsVisible, "El progreso del motor se actualiza desde un hilo de trabajo sin cerrar la ventana");
        Check(System.Windows.Data.BindingOperations.GetBinding(progress, System.Windows.Controls.Primitives.RangeBase.ValueProperty)?.Mode
            == System.Windows.Data.BindingMode.OneWay, "La barra solo lee el progreso gestionado por el motor");
        await vm.Downloads.DisposeAsync();
        var closingWindow = new MainWindow(library.DatabasePath) { ShowActivated = false };
        closingWindow.Show();
        await closingWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(MainWindow).GetField("_allowExit", flags)!.SetValue(closingWindow, true);
        typeof(MainWindow).GetField("_sessionsStopped", flags)!.SetValue(closingWindow, true);
        closingWindow.Close();
        try { await closingWindow.Initialization.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) { }
        Check(!closingWindow.IsVisible, "Cerrar durante el arranque cancela la inicialización sin usar recursos liberados");
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'GOG fixture','Windows','','2026-01-01'); INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'GOG','fixture','');");
        var game = (await library.Store.GetGamesAsync("", "all", "")).Single();
        var copy = game.Copies.Single() with { InstallBackend = "Gogdl", InstallState = "Installed", WorkingDirectory = library.Root };
        using var api = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => throw new Exception("Unexpected network call"))));
        await using var queue = new DownloadQueueManager(library.Store, new EpicSessionManager(api, new EpicSessionStore(library.Store)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await queue.LaunchAsync(game, copy, timeout.Token);
            throw new Exception("GOG launch accepted without credentials");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("recibo verificable", StringComparison.OrdinalIgnoreCase))
        {
            Check(!timeout.IsCancellationRequested, "Una copia gestionada sin recibo verificable se rechaza antes de iniciar el motor externo");
        }
    }

    private static async Task CheckDesktopMusicControlsAsync(MainWindow window, MainViewModel vm)
    {
        var opener = (Button)window.FindName("AudioControlsButton");
        var settings = (Button)window.FindName("DesktopSettingsButton");
        var popup = (Popup)window.FindName("AudioControlsPopup");
        var play = (Button)window.FindName("AudioPlayPauseButton");
        var next = (Button)window.FindName("AudioNextButton");
        var stop = (Button)window.FindName("AudioStopButton");
        var volume = (Slider)window.FindName("AudioMusicVolumeSlider");
        var mute = (ToggleButton)window.FindName("AudioMuteButton");
        var video = (Border)window.FindName("AudioExternalVideoPanel");
        var shuffle = (ToggleButton)window.FindName("AudioShuffleButton");
        var queue = (ListBox)window.FindName("AudioQueueList");
        var keyboardFocus = (Style)window.FindResource("KeyboardFocus");
        var systemFocus = (Style)window.FindResource(SystemParameters.FocusVisualStyleKey);
        var focusTemplate = (ControlTemplate)keyboardFocus.Setters.OfType<Setter>().Single(setter => setter.Property == Control.TemplateProperty).Value;
        Check(ReferenceEquals(opener.FocusVisualStyle, keyboardFocus) && ReferenceEquals(systemFocus.BasedOn, keyboardFocus)
            && focusTemplate.LoadContent() is Border { BorderThickness: { Left: > 0 } },
            "El foco de teclado usa el mismo borde continuo para los controles de la aplicación y los de WPF");

        var accent = window.FindResource("AccentBrush");
        var muted = window.FindResource("MutedBrush");
        settings.Command.Execute(settings.CommandParameter);
        Check(vm.SelectedPageIndex == 2 && Equals(settings.Foreground, accent) && Equals(opener.Foreground, muted) && !popup.IsOpen,
            "Abrir Ajustes resalta solo su botón y deja cerrado el panel de música");

        window.Activate();
        opener.Focus();
        opener.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var panel = (Border)popup.Child;
        panel.UpdateLayout();
        Check(popup.IsOpen && Equals(opener.Foreground, accent) && play.IsKeyboardFocused && video.Visibility == Visibility.Collapsed,
            "Al abrir música se enfoca reproducir y se ocultan los controles de vídeo inactivos");
        ButtonBase[] actions = [(Button)window.FindName("AudioPreviousButton"), play, next, stop, mute, (Button)video.Child];
        Check(actions.All(action => action.Content is System.Windows.Shapes.Path { Data: not null } && action.ToolTip is null
            && !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(action))),
            "Las acciones de música solo muestran iconos y conservan sus nombres accesibles");
        Check(opener.Content is Grid && Math.Abs(panel.ActualWidth - 425) < 1 && Math.Abs(panel.ActualHeight - 260) < 1
            && queue.TranslatePoint(new Point(), panel).Y > stop.TranslatePoint(new Point(), panel).Y
            && shuffle.Content is System.Windows.Shapes.Path
            && shuffle.IsEnabled == vm.Audio.CanShuffle,
            "The music panel shows the equalizer host, shuffle and a queue below the controls");
        var equalizer = (StackPanel)window.FindName("AudioEqualizer");
        var note = (FrameworkElement)window.FindName("AudioNoteIcon");
        var vinyl = (FrameworkElement)window.FindName("AudioVinyl");
        var playing = vm.Audio.GetType().GetProperty(nameof(vm.Audio.IsPlaying))!;
        playing.SetValue(vm.Audio, true);
        Check(equalizer.IsVisible && note.Visibility == Visibility.Collapsed
            && ((System.Windows.Media.RotateTransform)vinyl.RenderTransform).HasAnimatedProperties == SystemParameters.ClientAreaAnimation,
            "Playback switches the toolbar icon to an equalizer and rotates the record if motion is enabled");
        playing.SetValue(vm.Audio, false);
        Check(equalizer.Visibility == Visibility.Collapsed && note.IsVisible
            && !((System.Windows.Media.RotateTransform)vinyl.RenderTransform).HasAnimatedProperties,
            "Pausing restores the note and stops the record");
        Check(stop.TranslatePoint(new Point(), panel).Y == play.TranslatePoint(new Point(), panel).Y,
            "Detener y reproducir están en la misma fila");
        Check(play.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && next.IsKeyboardFocused,
            "Tab recorre los controles de música");

        var seek = (Slider)window.FindName("AudioSeekSlider");
        var elapsed = (TextBlock)window.FindName("AudioElapsedText");
        var duration = (TextBlock)window.FindName("AudioDurationText");
        Check(!seek.IsEnabled && elapsed.Text == "0:00" && duration.Text == "--:--",
            "La barra indica que aun no hay una duracion disponible");
        Check(volume.LayoutTransform is System.Windows.Media.RotateTransform { Angle: -90 } && !volume.Focusable,
            "El volumen se despliega en vertical y el foco de teclado permanece en el boton de silencio");
        var originalVolume = vm.Audio.MusicVolume;
        volume.Value = 55;
        Check(vm.Audio.MusicVolume == 55, "El control integrado aplica los cambios de volumen");
        volume.Value = originalVolume;
        var originalMute = vm.Audio.IsMuted;
        mute.SetCurrentValue(ToggleButton.IsCheckedProperty, !originalMute);
        Check(vm.Audio.IsMuted != originalMute, "El botón de silencio actualiza el estado de música");
        mute.SetCurrentValue(ToggleButton.IsCheckedProperty, originalMute);

        var externalPlayback = typeof(YouTubeTrailerService).GetProperty(nameof(YouTubeTrailerService.IsExternalPlaybackActive))!;
        externalPlayback.SetValue(vm.YouTubeTrailers, true);
        Check(video.IsVisible, "El panel ofrece terminar el vídeo mientras la reproducción externa está activa");
        externalPlayback.SetValue(vm.YouTubeTrailers, false);

        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(next), 0, Key.Escape)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        next.RaiseEvent(escape);
        Check(escape.Handled && !popup.IsOpen && opener.IsKeyboardFocused && Equals(opener.Foreground, muted) && Equals(settings.Foreground, accent),
            "Escape cierra música, devuelve el foco a su botón y conserva el resaltado de Ajustes");
    }

    private static async Task CheckMediaJobProgressAsync(MainWindow window, MainViewModel vm)
    {
        var categories = (System.Windows.Controls.ListBox)window.FindName("SettingsCategoryList");
        var mediaCategory = categories.Items.OfType<System.Windows.Controls.ListBoxItem>()
            .Single(item => Equals(item.Tag, "media"));
        var jobs = (System.Windows.Controls.ItemsControl)window.FindName("MediaJobsList");
        var empty = (System.Windows.Controls.TextBlock)window.FindName("MediaJobsEmptyText");
        categories.SelectedIndex = 0;
        window.UpdateLayout();

        var started = new TaskCompletionSource<IProgress<MediaWorkProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticket = await vm.MediaJobs.EnqueueAsync("Media settings progress fixture", GameMediaKind.Trailer,
            MediaNetworkOperation.LocalProcessing, MediaRequestTrigger.Manual, MediaWorkClass.HeavyMedia,
            async (progress, token) =>
            {
                progress.Report(new MediaWorkProgress(25, 100));
                started.TrySetResult(progress);
                await finish.Task.WaitAsync(token);
                progress.Report(new MediaWorkProgress(100, 100));
                return true;
            });
        try
        {
            var reporter = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            categories.SelectedItem = mediaCategory;
            await FlushLayoutAsync();
            Check(window.IsVisible && jobs.IsVisible && empty.Visibility == Visibility.Collapsed,
                "Abrir Ajustes de medios con una tarea en curso conserva la ventana y muestra la cola");
            CheckProgress(25, MediaJobState.Running);

            await Task.Run(() => reporter.Report(new MediaWorkProgress(60, 100)));
            await FlushLayoutAsync();
            CheckProgress(60, MediaJobState.Running);

            finish.TrySetResult();
            await ticket.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            await FlushLayoutAsync();
            CheckProgress(100, MediaJobState.Completed);

            categories.SelectedIndex = 0;
            window.UpdateLayout();
            categories.SelectedItem = mediaCategory;
            await FlushLayoutAsync();
            Check(window.IsVisible && jobs.IsVisible, "Volver a Ajustes de medios con tareas completadas conserva la ventana");
            CheckProgress(100, MediaJobState.Completed);
        }
        finally
        {
            finish.TrySetResult();
            await ticket.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        async Task FlushLayoutAsync()
        {
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }

        void CheckProgress(double expected, MediaJobState state)
        {
            var progress = ControllerDescendants(jobs).OfType<System.Windows.Controls.ProgressBar>().Single();
            Check(progress.Value == expected && progress.DataContext is MediaJobSnapshot snapshot
                && snapshot.Id == ticket.Id && snapshot.State == state,
                $"La cola de medios muestra el progreso {expected}% en estado {state} sin errores de enlace");
        }
    }
}
