using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static int RunSpeedTestChecks(string? captureDir = null) =>
        RunDesktopSettingsChecks(() => CheckInternetSpeedTestAsync(captureDir), "internet speed test");

    private static async Task CheckInternetSpeedTestAsync(string? captureDir)
    {
        CheckSpeedTestMathAndRatings();
        await CheckSpeedTestServiceEndToEndAsync();
        await CheckSpeedTestServiceCancellationAndFailureAsync();
        await CheckSpeedTestViewsAsync();
        await CheckDesktopSettingsSpeedTestIntegrationAsync(captureDir);
        await CheckConsoleSettingsSpeedTestIntegrationAsync(captureDir);
    }

    private static void CheckSpeedTestMathAndRatings()
    {
        Check(InternetSpeedTestService.DefaultPhaseDuration == TimeSpan.FromSeconds(12),
            "La duración predeterminada de cada fase (bajada y subida) es de 12 segundos");

        var ticks = InternetSpeedTestService.GaugeTicks;
        Check(ticks.SequenceEqual([0d, 5d, 10d, 50d, 100d, 250d, 500d, 750d, 1000d]),
            "La escala del velocímetro coincide con las marcas 0-1000 Mbps");

        for (var i = 0; i < ticks.Length; i++)
        {
            var expected = (double)i / (ticks.Length - 1);
            var actual = InternetSpeedTestService.SpeedToGaugeFraction(ticks[i]);
            Check(Math.Abs(actual - expected) < 0.0001,
                $"La marca {ticks[i]} Mbps se mapea a la fracción exacta {expected:F3}");
        }

        var midpoint = InternetSpeedTestService.SpeedToGaugeFraction(75);
        Check(Math.Abs(midpoint - 3.5 / 8.0) < 0.0001,
            "Los valores intermedios interpolan linealmente entre marcas adyacentes");
        Check(InternetSpeedTestService.SpeedToGaugeFraction(-10) == 0,
            "Las velocidades negativas se acotan a 0");
        Check(InternetSpeedTestService.SpeedToGaugeFraction(1359.88) == 1.0,
            "Las velocidades superiores a 1000 Mbps saturan el arco sin desbordar");

        var fast = InternetSpeedTestService.EvaluateRatings(600, 300, 13, 15, 16);
        Check(fast.WebBrowsing == 5 && fast.Gaming == 5 && fast.VideoStreaming == 5 && fast.VideoCalls == 5,
            "Una conexión de fibra rápida con baja latencia obtiene 5/5 en los 4 indicadores");

        var slow = InternetSpeedTestService.EvaluateRatings(2, 1, 180, 220, 250);
        Check(slow.WebBrowsing <= 2 && slow.Gaming <= 2 && slow.VideoStreaming <= 2 && slow.VideoCalls <= 2,
            "Una conexión lenta con alta latencia obtiene puntuaciones bajas");

        var empty = InternetSpeedTestService.EvaluateRatings(null, null, null, null, null);
        Check(empty == SpeedTestQualityRatings.Empty,
            "Sin datos medidos las puntuaciones permanecen vacías");
    }

    private static int RunSpeedTestLiveChecks()
    {
        try
        {
            RunSpeedTestLiveChecksAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} live speed test checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunSpeedTestLiveChecksAsync()
    {
        using var service = new InternetSpeedTestService();
        var lastSecond = -1;
        SpeedTestPhase lastPhase = SpeedTestPhase.Idle;
        double maxLiveDownload = 0;
        double maxLiveUpload = 0;
        var zeroDropAfterRampDownload = 0;
        var zeroDropAfterRampUpload = 0;
        var sawDownloadDuringPhase = false;
        var sawUploadDuringPhase = false;

        var progress = new SynchronousProgress<InternetSpeedTestSnapshot>(s =>
        {
            if (s.Phase != lastPhase)
            {
                lastPhase = s.Phase;
                lastSecond = -1;
                Console.WriteLine($"[Phase -> {s.Phase}] idlePing={s.IdlePingMs:F1}ms dl={s.DownloadMbps?.ToString("F2") ?? "--"} ul={s.UploadMbps?.ToString("F2") ?? "--"}");
            }

            if (s.Phase == SpeedTestPhase.MeasuringDownload && s.PhaseElapsedSeconds < s.PhaseDurationSeconds - 0.01)
            {
                if (s.DownloadMbps.HasValue) sawDownloadDuringPhase = true;
                maxLiveDownload = Math.Max(maxLiveDownload, s.CurrentMbps);
                if (s.PhaseElapsedSeconds >= 2.0 && s.CurrentMbps < 1.0) zeroDropAfterRampDownload++;
            }
            else if (s.Phase == SpeedTestPhase.MeasuringUpload && s.PhaseElapsedSeconds < s.PhaseDurationSeconds - 0.01)
            {
                if (s.UploadMbps.HasValue) sawUploadDuringPhase = true;
                maxLiveUpload = Math.Max(maxLiveUpload, s.CurrentMbps);
                if (s.PhaseElapsedSeconds >= 2.0 && s.CurrentMbps < 1.0) zeroDropAfterRampUpload++;
            }

            var sec = (int)Math.Floor(s.PhaseElapsedSeconds);
            if (s.Phase is SpeedTestPhase.MeasuringDownload or SpeedTestPhase.MeasuringUpload && sec > lastSecond)
            {
                lastSecond = sec;
                Console.WriteLine($"  [{s.Phase} {s.PhaseElapsedSeconds,5:F1}s/{s.PhaseDurationSeconds:F0}s] live={s.CurrentMbps,8:F2} Mbps | topDL={s.DownloadMbps?.ToString("F2") ?? "--"} | topUL={s.UploadMbps?.ToString("F2") ?? "--"} | dlPing={s.DownloadPingMs?.ToString("F1") ?? "--"} | ulPing={s.UploadPingMs?.ToString("F1") ?? "--"}");
            }
        });

        var final = await service.RunAsync(progress, CancellationToken.None);
        Console.WriteLine($"[FINAL] Phase={final.Phase} IdlePing={final.IdlePingMs:F1}ms DownloadPing={final.DownloadPingMs:F1}ms UploadPing={final.UploadPingMs:F1}ms Download={final.DownloadMbps:F2} Mbps (maxLive={maxLiveDownload:F2}) Upload={final.UploadMbps:F2} Mbps (maxLive={maxLiveUpload:F2})");

        Check(final.Phase == SpeedTestPhase.Completed, "La prueba en vivo completa todas las fases");
        Check(!sawDownloadDuringPhase, "El indicador superior de descarga permanece vacío durante los 12s de descarga");
        Check(!sawUploadDuringPhase, "El indicador superior de subida permanece vacío durante los 12s de subida");
        Check(final.DownloadMbps is > 0 && final.DownloadMbps.Value + 0.01 >= maxLiveDownload,
            "La descarga final coincide con el máximo registrado durante los 12s");
        Check(final.UploadMbps is > 0 && final.UploadMbps.Value + 0.01 >= maxLiveUpload,
            "La subida final coincide con el máximo registrado durante los 12s");
        Check(zeroDropAfterRampDownload == 0, "La descarga no cae a 0 Mbps a mitad de los 12s");
        Check(zeroDropAfterRampUpload == 0, "La subida no cae a 0 Mbps a mitad de los 12s");
    }

    private static async Task CheckSpeedTestServiceEndToEndAsync()
    {
        var handler = new SyntheticSpeedTestHandler(downloadChunkBytes: 256 * 1024, delayMs: 8);
        using var client = new HttpClient(handler);
        using var service = new InternetSpeedTestService(
            client,
            baseUri: new Uri("https://speedtest.local/"),
            phaseDuration: TimeSpan.FromMilliseconds(450),
            parallelStreams: 2);

        var phasesSeen = new List<SpeedTestPhase>();
        double maxDownloadElapsed = 0;
        double maxUploadElapsed = 0;
        double maxLiveDownload = 0;
        double maxLiveUpload = 0;
        var downloadHiddenMidPhase = true;
        var uploadHiddenMidPhase = true;
        var downloadLockedDuringUpload = true;

        var progress = new SynchronousProgress<InternetSpeedTestSnapshot>(snapshot =>
        {
            if (phasesSeen.Count == 0 || phasesSeen[^1] != snapshot.Phase)
                phasesSeen.Add(snapshot.Phase);
            if (snapshot.Phase == SpeedTestPhase.MeasuringDownload)
            {
                maxDownloadElapsed = Math.Max(maxDownloadElapsed, snapshot.PhaseElapsedSeconds);
                if (snapshot.PhaseElapsedSeconds < snapshot.PhaseDurationSeconds - 0.001)
                {
                    if (snapshot.DownloadMbps.HasValue || snapshot.UploadMbps.HasValue)
                        downloadHiddenMidPhase = false;
                    maxLiveDownload = Math.Max(maxLiveDownload, snapshot.CurrentMbps);
                }
            }
            if (snapshot.Phase == SpeedTestPhase.MeasuringUpload)
            {
                maxUploadElapsed = Math.Max(maxUploadElapsed, snapshot.PhaseElapsedSeconds);
                if (!snapshot.DownloadMbps.HasValue)
                    downloadLockedDuringUpload = false;
                if (snapshot.PhaseElapsedSeconds < snapshot.PhaseDurationSeconds - 0.001)
                {
                    if (snapshot.UploadMbps.HasValue)
                        uploadHiddenMidPhase = false;
                    maxLiveUpload = Math.Max(maxLiveUpload, snapshot.CurrentMbps);
                }
            }
        });

        var result = await service.RunAsync(progress, CancellationToken.None);

        Check(result.Phase == SpeedTestPhase.Completed,
            "La prueba de velocidad completa todas las fases correctamente");
        Check(phasesSeen.Contains(SpeedTestPhase.MeasuringPing)
              && phasesSeen.Contains(SpeedTestPhase.MeasuringDownload)
              && phasesSeen.Contains(SpeedTestPhase.MeasuringUpload),
            "La prueba recorre en orden ping, descarga y subida");
        Check(downloadHiddenMidPhase,
            "El número superior de descarga permanece vacío hasta terminar la fase de descarga");
        Check(downloadLockedDuringUpload && uploadHiddenMidPhase,
            "Durante la subida se muestra el pico final de descarga y el número superior de subida permanece vacío");
        Check(result.DownloadMbps is > 0 && result.DownloadMbps.Value + 0.001 >= maxLiveDownload,
            "La descarga final refleja el máximo registrado durante la fase");
        Check(result.UploadMbps is > 0 && result.UploadMbps.Value + 0.001 >= maxLiveUpload,
            "La subida final refleja el máximo registrado durante la fase");
        Check(result.IdlePingMs is > 0 && result.DownloadPingMs is > 0 && result.UploadPingMs is > 0,
            "La prueba registra ping en reposo, ping en descarga y ping en subida");
        Check(maxDownloadElapsed > 0.1 && maxUploadElapsed > 0.1,
            "La prueba reporta progreso temporal durante descarga y subida");
        Check(result.Ratings.WebBrowsing >= 1 && result.Ratings.Gaming >= 1 && result.Ratings.VideoStreaming >= 1 && result.Ratings.VideoCalls >= 1,
            "La prueba calcula puntuaciones de calidad de actividad al completarse");
        Check(handler.DownloadRequests >= 4 && handler.UploadRequests >= 2,
            "La prueba realiza tráfico real de descarga y subida contra el servicio");
    }

    private static async Task CheckSpeedTestServiceCancellationAndFailureAsync()
    {
        var slowHandler = new SyntheticSpeedTestHandler(downloadChunkBytes: 64 * 1024, delayMs: 25);
        using var cancelClient = new HttpClient(slowHandler);
        using var cancelService = new InternetSpeedTestService(
            cancelClient,
            baseUri: new Uri("https://speedtest.local/"),
            phaseDuration: TimeSpan.FromSeconds(5),
            parallelStreams: 2);

        using var cts = new CancellationTokenSource();
        var cancelProgress = new SynchronousProgress<InternetSpeedTestSnapshot>(snapshot =>
        {
            if (snapshot.Phase == SpeedTestPhase.MeasuringDownload)
                cts.Cancel();
        });
        var canceled = await cancelService.RunAsync(cancelProgress, cts.Token);
        Check(canceled.Phase == SpeedTestPhase.Canceled,
            "Cancelar durante la descarga detiene la prueba limpiamente con estado Canceled");

        var failHandler = new SyntheticSpeedTestHandler(failAll: true);
        using var failClient = new HttpClient(failHandler);
        using var failService = new InternetSpeedTestService(
            failClient,
            baseUri: new Uri("https://speedtest.local/"),
            phaseDuration: TimeSpan.FromMilliseconds(300),
            parallelStreams: 1);

        var failed = await failService.RunAsync(null, CancellationToken.None);
        Check(failed.Phase == SpeedTestPhase.Failed && !string.IsNullOrWhiteSpace(failed.ErrorMessage),
            "Un fallo de red devuelve estado Failed con mensaje descriptivo");
    }

    private static async Task CheckSpeedTestViewsAsync()
    {
        LocalizationService.SetLanguage("es-ES");

        InternetSpeedTestService CreateFastService()
        {
            var client = new HttpClient(new SyntheticSpeedTestHandler(downloadChunkBytes: 256 * 1024, delayMs: 6));
            return new InternetSpeedTestService(
                client,
                baseUri: new Uri("https://speedtest.local/"),
                phaseDuration: TimeSpan.FromMilliseconds(350),
                parallelStreams: 2);
        }

        using var desktopView = new InternetSpeedTestView(consoleMode: false, reducedMotion: true, serviceFactory: CreateFastService);
        using var consoleView = new InternetSpeedTestView(consoleMode: true, reducedMotion: true, serviceFactory: CreateFastService);

        Check(!desktopView.IsRunning && desktopView.CurrentSnapshot.Phase == SpeedTestPhase.Idle,
            "La vista de escritorio arranca en reposo sin lanzar tráfico hasta que el usuario pulsa iniciar");
        Check(Equals(desktopView.PrimaryActionButton.Tag, "speedtest-action")
              && Equals(consoleView.PrimaryActionButton.Tag, "speedtest-action"),
            "El botón principal expone la etiqueta speedtest-action en escritorio y consola");
        Check(consoleView.PrimaryActionButton.FocusVisualStyle is null,
            "El botón del modo consola desactiva el marco de foco punteado nativo de WPF");

        Check(Equals(desktopView.Background, Brushes.Transparent) && Equals(consoleView.Background, Brushes.Transparent),
            "El detector de velocidad usa fondo transparente integrado en cada interfaz");
        Check(!Descendants(desktopView).OfType<System.Windows.Shapes.Ellipse>().Any()
              && !Descendants(consoleView).OfType<System.Windows.Shapes.Ellipse>().Any(),
            "Se han eliminado los iconos de actividad y puntos de puntuación");

        desktopView.Measure(new Size(1000, 1000));
        consoleView.Measure(new Size(1200, 1200));
        Check(desktopView.DesiredSize.Width >= 480 && desktopView.DesiredSize.Height >= 400,
            "La vista de escritorio tiene un tamaño válido para el velocímetro y métricas");
        Check(consoleView.DesiredSize.Width > desktopView.DesiredSize.Width,
            "La vista de consola escala el velocímetro para lectura a distancia");

        // Snapshot exceeding 1000 Mbps (matches reference screenshot scenario 1,359.88 Mbps)
        desktopView.ApplySnapshot(new InternetSpeedTestSnapshot(
            SpeedTestPhase.MeasuringDownload,
            CurrentMbps: 1359.88,
            DownloadMbps: null,
            UploadMbps: null,
            IdlePingMs: 13,
            DownloadPingMs: 13,
            UploadPingMs: null,
            PhaseElapsedSeconds: 6,
            PhaseDurationSeconds: 12,
            Ratings: SpeedTestQualityRatings.Empty));
        desktopView.Measure(new Size(1000, 1000));
        desktopView.Arrange(new Rect(0, 0, desktopView.DesiredSize.Width, desktopView.DesiredSize.Height));

        await desktopView.StartTestAsync();
        Check(!desktopView.IsRunning
              && desktopView.CurrentSnapshot.Phase == SpeedTestPhase.Completed
              && desktopView.CurrentSnapshot.CurrentMbps == 0
              && desktopView.CurrentSnapshot.DownloadMbps is > 0
              && desktopView.CurrentSnapshot.UploadMbps is > 0,
            "La vista de escritorio ejecuta la prueba completa, mantiene los picos arriba y vuelve el velocímetro a 0");
        Check(Equals(desktopView.PrimaryActionButton.Content, LocalizationService.TranslateKey("SpeedTestRetryButton")),
            "Al finalizar la prueba el botón cambia a Repetir prueba en español");

        LocalizationService.SetLanguage("en-US");
        desktopView.RefreshLocalization();
        Check(Equals(desktopView.PrimaryActionButton.Content, "Test again"),
            "Al cambiar de idioma la vista actualiza sus textos correctamente");
        LocalizationService.SetLanguage("es-ES");
        desktopView.RefreshLocalization();

        await consoleView.StartTestAsync();
        Check(!consoleView.IsRunning
              && consoleView.CurrentSnapshot.Phase == SpeedTestPhase.Completed
              && consoleView.CurrentSnapshot.DownloadMbps is > 0
              && consoleView.CurrentSnapshot.UploadMbps is > 0,
            "La vista de consola ejecuta la prueba completa sin errores");
    }

    private static async Task CheckDesktopSettingsSpeedTestIntegrationAsync(string? captureDir)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");

        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -10000,
            Top = -10000,
            Width = 1280,
            Height = 860
        };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(300);

            var pages = (TabControl)window.FindName("MainPages");
            pages.SelectedItem = window.FindName("SettingsTab");
            var categories = (ListBox)window.FindName("SettingsCategoryList");
            var speedTestItem = categories.Items.OfType<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, "speedtest"));
            Check(speedTestItem is not null,
                "Ajustes de escritorio incluye la categoría Velocidad de internet");

            categories.SelectedItem = speedTestItem;
            await Task.Delay(250);
            window.UpdateLayout();

            var speedTestView = window.FindName("DesktopSpeedTestView") as InternetSpeedTestView;
            Check(speedTestView is not null && speedTestView.IsVisible && speedTestView.ActualWidth > 0 && speedTestView.ActualHeight > 0,
                "Al seleccionar Velocidad de internet en Ajustes de escritorio se muestra el velocímetro");

            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                Directory.CreateDirectory(captureDir);
                speedTestView!.ApplySnapshot(new InternetSpeedTestSnapshot(
                    SpeedTestPhase.MeasuringDownload,
                    CurrentMbps: 1359.88,
                    DownloadMbps: null,
                    UploadMbps: null,
                    IdlePingMs: 13,
                    DownloadPingMs: 13,
                    UploadPingMs: null,
                    PhaseElapsedSeconds: 7,
                    PhaseDurationSeconds: 12,
                    Ratings: SpeedTestQualityRatings.Empty));
                await Task.Delay(1200);
                window.UpdateLayout();
                SaveSpeedTestWindowPng(window, Path.Combine(captureDir, "speedtest_desktop_download.png"));
            }

            var generalItem = categories.Items.OfType<ListBoxItem>().First(item => Equals(item.Tag, "general"));
            categories.SelectedItem = generalItem;
            await Task.Delay(150);
            window.UpdateLayout();
            Check(!speedTestView!.IsVisible,
                "Al cambiar a otra categoría de Ajustes de escritorio el detector se oculta limpiamente");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckConsoleSettingsSpeedTestIntegrationAsync(string? captureDir)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");

        using var http = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var api = new SteamWebApiClient(http);
        var vm = new MainViewModel(
            library.Store,
            new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, api),
            new SteamCredentialStore(library.Store),
            library.DatabasePath)
        {
            DeferAchievementPreparation = true
        };
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -10000,
            Top = -10000,
            Width = !string.IsNullOrWhiteSpace(captureDir) ? 1600 : 1280,
            Height = !string.IsNullOrWhiteSpace(captureDir) ? 900 : 720
        };
        window.Show();
        try
        {
            await Task.Delay(350);

            typeof(ControllerWindow).GetMethod("DismissAllModals", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(window, null);
            var goMethod = typeof(ControllerWindow).GetMethod("Go", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(goMethod is not null, "ControllerWindow expone el método interno Go");
            goMethod!.Invoke(window, ["Ajustes"]);
            await Task.Delay(250);
            window.UpdateLayout();

            var categoryButton = Descendants(window).OfType<Button>().FirstOrDefault(b => Equals(b.Tag, "category-speedtest"));
            Check(categoryButton is not null,
                "Ajustes del modo consola incluye la tarjeta de categoría Velocidad de internet");

            var openMethod = typeof(ControllerWindow).GetMethod("OpenSettingsCategory", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(openMethod is not null, "ControllerWindow expone OpenSettingsCategory");
            openMethod!.Invoke(window, ["speedtest"]);
            await Task.Delay(250);
            window.UpdateLayout();

            var consoleSpeedView = Descendants(window).OfType<InternetSpeedTestView>().FirstOrDefault();
            Check(consoleSpeedView is not null && consoleSpeedView.IsVisible && consoleSpeedView.ActualWidth > 0,
                "Abrir Velocidad de internet en Ajustes del modo consola renderiza el velocímetro");
            Check(Equals(consoleSpeedView!.PrimaryActionButton.Tag, "speedtest-action") && consoleSpeedView.PrimaryActionButton.FocusVisualStyle is null,
                "El botón de acción de consola está disponible para foco sin marco punteado");

            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                Directory.CreateDirectory(captureDir);
                typeof(ControllerWindow).GetMethod("DismissAllModals", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(window, null);
                consoleSpeedView.ApplySnapshot(new InternetSpeedTestSnapshot(
                    SpeedTestPhase.MeasuringUpload,
                    CurrentMbps: 618.40,
                    DownloadMbps: 942.50,
                    UploadMbps: null,
                    IdlePingMs: 13,
                    DownloadPingMs: 15,
                    UploadPingMs: 19,
                    PhaseElapsedSeconds: 8,
                    PhaseDurationSeconds: 12,
                    Ratings: InternetSpeedTestService.EvaluateRatings(942.50, 618.40, 13, 15, 19)));
                await Task.Delay(1200);
                window.UpdateLayout();
                SaveSpeedTestWindowPng(window, Path.Combine(captureDir, "speedtest_console_upload.png"));
            }

            var buildSearchIndex = typeof(ControllerWindow).GetMethod("BuildSettingsSearchIndex", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(buildSearchIndex is not null, "ControllerWindow expone BuildSettingsSearchIndex");
            var entriesObj = buildSearchIndex!.Invoke(window, null) as System.Collections.IEnumerable;
            var hasSpeedTestCategory = false;
            var hasSpeedTestAction = false;
            if (entriesObj is not null)
            {
                foreach (var entry in entriesObj)
                {
                    var cat = entry?.GetType().GetProperty("Category")?.GetValue(entry) as string;
                    var id = entry?.GetType().GetProperty("Id")?.GetValue(entry) as string;
                    if (cat == "speedtest" && id == "category-speedtest") hasSpeedTestCategory = true;
                    if (cat == "speedtest" && id == "speedtest-action") hasSpeedTestAction = true;
                }
            }
            Check(hasSpeedTestCategory && hasSpeedTestAction,
                "La búsqueda de Ajustes en modo consola indexa la categoría y la acción de Velocidad de internet");
        }
        finally
        {
            window.Close();
        }
    }

    private static void SaveSpeedTestWindowPng(Window window, string outputPath)
    {
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class SyntheticSpeedTestHandler : HttpMessageHandler
    {
        private readonly byte[] _downloadPayload;
        private readonly int _delayMs;
        private readonly bool _failAll;
        private int _downloadRequests;
        private int _uploadRequests;

        public SyntheticSpeedTestHandler(int downloadChunkBytes = 128 * 1024, int delayMs = 8, bool failAll = false)
        {
            _downloadPayload = new byte[downloadChunkBytes];
            Random.Shared.NextBytes(_downloadPayload);
            _delayMs = delayMs;
            _failAll = failAll;
        }

        public int DownloadRequests => Volatile.Read(ref _downloadRequests);
        public int UploadRequests => Volatile.Read(ref _uploadRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_failAll)
                throw new HttpRequestException("Simulated network outage.");

            if (_delayMs > 0)
                await Task.Delay(_delayMs, cancellationToken).ConfigureAwait(false);

            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/__up", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _uploadRequests);
                if (request.Content is not null)
                {
                    using var stream = await request.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    var sink = new byte[64 * 1024];
                    while (await stream.ReadAsync(sink, cancellationToken).ConfigureAwait(false) > 0) { }
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
            }

            Interlocked.Increment(ref _downloadRequests);
            var query = request.RequestUri?.Query ?? "";
            if (query.Contains("bytes=0", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_downloadPayload) };
        }
    }
}
