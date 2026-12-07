using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static int RunLaunchReturnChecks()
    {
        Application? app = null;
        try
        {
            RunLaunchReturnCoreChecksAsync().GetAwaiter().GetResult();
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var repoRoot = FindRepoRoot() ?? Directory.GetCurrentDirectory();
            var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LaunchLess.Desktop.Wpf", "App.xaml"));
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var task = RunControllerLaunchReturnUiChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background, new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS [launch return]: {_checks} comprobaciones");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine($"FAIL [launch return]: {error}"); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task RunLaunchReturnCoreChecksAsync()
    {
        // 1. ForegroundWindowRestorer: iconic restore + immediate success on attempt 1.
        var immediatePlatform = new FakeForegroundPlatform
        {
            Iconic = true,
            SucceedThreadAttachOnAttempt = 1,
            MonitorBounds = new Rectangle(0, 0, 1920, 1080)
        };
        var immediateResult = await ForegroundWindowRestorer.RestoreAsync(
            new nint(100),
            expectedMonitorBounds: new Rectangle(0, 0, 1920, 1080),
            platform: immediatePlatform,
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)]);
        Check(immediateResult.Succeeded && immediateResult.Attempts == 1 && immediatePlatform.RestoreCalls == 1
            && immediatePlatform.SyntheticAltCalls == 0 && !immediateResult.DisplayChanged,
            "ForegroundWindowRestorer restaura ventana minimizada y logra foco en el primer intento sin Alt sintético");

        // 2. Staged retry: fails attempt 1, succeeds attempt 2 via transient Topmost + synthetic Alt + display change detection.
        var retryPlatform = new FakeForegroundPlatform
        {
            SucceedSyntheticAltOnAttempt = 2,
            MonitorBounds = new Rectangle(0, 0, 1280, 720)
        };
        Rectangle? observedBounds = null;
        var retryResult = await ForegroundWindowRestorer.RestoreAsync(
            new nint(100),
            expectedMonitorBounds: new Rectangle(0, 0, 1920, 1080),
            onDisplayChanged: bounds => observedBounds = bounds,
            platform: retryPlatform,
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)]);
        Check(retryResult.Succeeded && retryResult.Attempts == 2 && retryResult.DisplayChanged
            && observedBounds == new Rectangle(0, 0, 1280, 720)
            && retryPlatform.TopmostPulseCalls == 1 && retryPlatform.SyntheticAltCalls == 1,
            "ForegroundWindowRestorer reintenta de forma escalonada, detecta cambio de resolución y usa Alt+Topmost en intento 2");

        // 3. Elevated UAC foreground skips synthetic Alt and flashes taskbar with executable-only blocker.
        var elevatedPlatform = new FakeForegroundPlatform
        {
            ElevatedForeground = true,
            ForegroundProcessName = @"C:\Users\alice\AppData\Local\Steam\steamwebhelper.exe"
        };
        var elevatedResult = await ForegroundWindowRestorer.RestoreAsync(
            new nint(100),
            platform: elevatedPlatform,
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)]);
        Check(!elevatedResult.Succeeded && elevatedResult.Attempts == 4 && elevatedPlatform.SyntheticAltCalls == 0
            && elevatedPlatform.TopmostPulseCalls == 0 && elevatedPlatform.FlashCalls == 1
            && elevatedResult.BlockingProcessName == "steamwebhelper.exe" && elevatedResult.ClientDialogDetected,
            "ForegroundWindowRestorer respeta ventanas elevadas UAC, clasifica cliente bloqueante y avisa sin rutas privadas");

        // 4. Cancellation aborts staged retries cleanly.
        var cancelPlatform = new FakeForegroundPlatform();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledResult = await ForegroundWindowRestorer.RestoreAsync(
            new nint(100),
            platform: cancelPlatform,
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(50)],
            cancellationToken: cts.Token);
        Check(!cancelledResult.Succeeded && cancelledResult.Attempts == 0,
            "ForegroundWindowRestorer detiene inmediatamente los reintentos al cancelar");

        // 5. Diagnostics classification, privacy redaction, ring buffer bound, and AppDiagnosticsLog integration.
        GameLaunchReturnDiagnostics.Clear();
        Check(GameLaunchReturnDiagnostics.ClassifyLaunchMethod(new GameCopy(1, 1, "Equipo", "a", "game.exe", "", "", 0, null)) == LaunchReturnMethod.Direct
            && GameLaunchReturnDiagnostics.ClassifyLaunchMethod(new GameCopy(2, 1, "Emulador", "b", "rom.gba", "", "", 0, null)) == LaunchReturnMethod.Emulator
            && GameLaunchReturnDiagnostics.ClassifyLaunchMethod(new GameCopy(3, 1, "Steam", "620", "steam://rungameid/620", "", "", 0, null)) == LaunchReturnMethod.ClientProtocol
            && GameLaunchReturnDiagnostics.ClassifyLaunchMethod(new GameCopy(4, 1, "Epic", "e", "app", "", "", 0, null, InstallBackend: "Legendary")) == LaunchReturnMethod.ManagedEngine,
            "GameLaunchReturnDiagnostics clasifica los cuatro métodos de lanzamiento");

        Check(GameLaunchReturnDiagnostics.ClassifyExitReason(GameLaunchState.Ended, false) == LaunchReturnExitReason.NormalExit
            && GameLaunchReturnDiagnostics.ClassifyExitReason(GameLaunchState.TimedOut, false) == LaunchReturnExitReason.Timeout
            && GameLaunchReturnDiagnostics.ClassifyExitReason(GameLaunchState.Interrupted, false) == LaunchReturnExitReason.Interrupted
            && GameLaunchReturnDiagnostics.ClassifyExitReason(GameLaunchState.Failed, false) == LaunchReturnExitReason.ProcessLost
            && GameLaunchReturnDiagnostics.ClassifyExitReason(GameLaunchState.Ended, clientDialogDetected: true) == LaunchReturnExitReason.ClientDialogDetected,
            "GameLaunchReturnDiagnostics clasifica todas las razones de salida");

        for (var i = 0; i < GameLaunchReturnDiagnostics.MaxEntries + 10; i++)
        {
            GameLaunchReturnDiagnostics.Record(new LaunchReturnOutcome(
                $"l-{i}", i + 1, LaunchReturnMethod.ClientProtocol, LaunchReturnExitReason.ClientDialogDetected,
                DisplayChanged: true, ForegroundAttempts: 4, RestoreLatencyMs: 250,
                BlockingProcessName: @"C:\Users\secretuser\AppData\Local\Steam\steamwebhelper.exe",
                GamepadReacquired: true, FocusRestored: false, DateTimeOffset.UtcNow));
        }
        var recorded = GameLaunchReturnDiagnostics.Snapshot();
        var report = AppDiagnosticsLog.ExportReport("0.16.0");
        Check(recorded.Count == GameLaunchReturnDiagnostics.MaxEntries
            && recorded.All(o => o.BlockingProcessName == "steamwebhelper.exe")
            && report.Contains("LaunchReturn (", StringComparison.Ordinal)
            && report.Contains("blocker=steamwebhelper.exe", StringComparison.Ordinal)
            && !report.Contains("secretuser", StringComparison.OrdinalIgnoreCase),
            "El diagnóstico de retorno limita el buffer, exporta resumen y nunca incluye rutas privadas");

        // 6. Source check: ControllerWindow.Launch.cs and ControllerWindow.YouTube.cs do not call DialogService.
        var repoRoot = FindRepoRoot() ?? Directory.GetCurrentDirectory();
        var launchSource = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "LaunchLess.Desktop.Wpf", "ControllerWindow.Launch.cs"));
        var youtubeSource = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "LaunchLess.Desktop.Wpf", "ControllerWindow.YouTube.cs"));
        Check(!launchSource.Contains("DialogService.", StringComparison.Ordinal)
            && !youtubeSource.Contains("DialogService.", StringComparison.Ordinal),
            "Los flujos de lanzamiento y YouTube de Console no abren ventanas DialogService que desconecten el mando");
    }

    private static async Task RunControllerLaunchReturnUiChecksAsync()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var fixtureExecutable = Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe");
        for (var i = 1; i <= 15; i++)
        {
            await library.Store.SaveGameAsync(new(
                $"Return Game {i:D2}", "Windows", fixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        }
        using var steamApi = new SteamWebApiClient();
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steamApi), new SteamCredentialStore(library.Store), library.DatabasePath);
        await vm.RefreshAsync();

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        var fakePlatform = new FakeForegroundPlatform { SucceedThreadAttachOnAttempt = 1 };
        window.ForegroundRestorePlatformForTesting = fakePlatform;
        window.ForegroundRestoreRetryDelaysForTesting = [TimeSpan.Zero, TimeSpan.FromMilliseconds(1)];
        window.Show();
        try
        {
            await Task.Delay(600);
            var goMethod = typeof(ControllerWindow).GetMethod("Go", flags)!;
            var captureMethod = typeof(ControllerWindow).GetMethod("CaptureLaunchReturnContext", flags)!;
            var changedMethod = typeof(ControllerWindow).GetMethod("LauncherLaunchChanged", flags)!;
            var screenField = typeof(ControllerWindow).GetField("_screen", flags)!;
            var detailField = typeof(ControllerWindow).GetField("_detail", flags)!;
            var focusedField = typeof(ControllerWindow).GetField("_focusedGame", flags)!;
            var pageField = typeof(ControllerWindow).GetField("_page", flags)!;
            var suppressMethod = typeof(ControllerWindow).GetMethod("ShouldSuppressActivatedReload", flags)!;

            // Case A: Launch from Biblioteca (page 1, game 12) -> returns to Biblioteca, NOT Inicio, and suppresses Activated reload.
            var targetGame = vm.AllLibraryGames[11];
            var targetCopy = targetGame.Copies.First();
            goMethod.Invoke(window, ["Biblioteca"]);
            pageField.SetValue(window, 1);
            focusedField.SetValue(window, targetGame.Id);
            captureMethod.Invoke(window, [targetGame, targetCopy]);

            var snap = new GameLaunchSnapshot("launch-ret-bib", targetGame.Id, targetCopy.Id, "p1", targetGame.Title,
                GameLaunchState.Requested, DateTimeOffset.UtcNow);
            changedMethod.Invoke(window, [snap]);
            changedMethod.Invoke(window, [snap with { State = GameLaunchState.Ended }]);

            Check((bool)suppressMethod.Invoke(window, null)!,
                "Al volver de un juego se activa la guarda temporal que suprime la doble recarga en Activated");
            await Task.Delay(150);
            Check(Equals(screenField.GetValue(window), "Biblioteca")
                && detailField.GetValue(window) is null
                && Equals(focusedField.GetValue(window), targetGame.Id)
                && window.ActivatedReloadCountForTesting == 0
                && window.LastLaunchReturnOutcomeForTesting is { FocusRestored: true, ExitReason: LaunchReturnExitReason.NormalExit },
                "Volver de un juego lanzado desde Biblioteca restaura pantalla, foco y evita doble recarga");

            // Case B: Launch from Game Detail -> returns to exact Game Detail.
            var openDetailsMethod = typeof(ControllerWindow).GetMethod("OpenGameDetails", flags)!;
            openDetailsMethod.Invoke(window, [targetGame]);
            captureMethod.Invoke(window, [targetGame, targetCopy]);
            var detailSnap = new GameLaunchSnapshot("launch-ret-detail", targetGame.Id, targetCopy.Id, "p1", targetGame.Title,
                GameLaunchState.Requested, DateTimeOffset.UtcNow);
            changedMethod.Invoke(window, [detailSnap]);
            changedMethod.Invoke(window, [detailSnap with { State = GameLaunchState.TimedOut, Detail = "Timeout" }]);
            await Task.Delay(150);
            Check(detailField.GetValue(window) is Game restoredDetail && restoredDetail.Id == targetGame.Id
                && window.LastLaunchReturnOutcomeForTesting is { ExitReason: LaunchReturnExitReason.Timeout },
                "Volver de un juego lanzado desde la ficha restaura la ficha exacta y registra Timeout");

            // Case C: Native Console confirmation modal (replaces DialogService.Confirm) works without losing Console shell modal state.
            var confirmMethod = typeof(ControllerWindow).GetMethod("ShowConsoleConfirmModalAsync", flags)!;
            var modalField = typeof(ControllerWindow).GetField("_modal", flags)!;
            var dismissMethod = typeof(ControllerWindow).GetMethod("Dismiss", flags)!;
            var confirmTask = (Task<bool>)confirmMethod.Invoke(window, ["GameLaunchCloseConfirm", "GameLaunchCloseGame", "GameLaunchCloseGame"])!;
            Check(modalField.GetValue(window) is Border && !confirmTask.IsCompleted,
                "La confirmación de cierre de juego en Console usa el modal nativo de Console");
            dismissMethod.Invoke(window, null);
            var dismissedResult = await confirmTask.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!dismissedResult && modalField.GetValue(window) is null,
                "Descartar el modal nativo cancela el cierre sin bloquear Console");
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    private static Task RunOnStaThreadAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = RunAsyncCore();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            dispatcher.InvokeShutdown();

            async Task RunAsyncCore()
            {
                try
                {
                    await action();
                    tcs.TrySetResult();
                }
                catch (Exception error)
                {
                    tcs.TrySetException(error);
                }
                finally
                {
                    frame.Continue = false;
                }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private sealed class FakeForegroundPlatform : IForegroundRestorePlatform
    {
        private int _attachAttempt;
        private int _altAttempt;
        private nint _foreground = new(999);

        public bool Iconic { get; set; }
        public int SucceedThreadAttachOnAttempt { get; set; } = -1;
        public int SucceedSyntheticAltOnAttempt { get; set; } = -1;
        public bool ElevatedForeground { get; set; }
        public string? ForegroundProcessName { get; set; }
        public Rectangle MonitorBounds { get; set; } = new(0, 0, 1920, 1080);

        public int RestoreCalls { get; private set; }
        public int TopmostPulseCalls { get; private set; }
        public int SyntheticAltCalls { get; private set; }
        public int FlashCalls { get; private set; }

        public bool IsIconic(nint hwnd) => Iconic;
        public void RestoreWindow(nint hwnd) { RestoreCalls++; Iconic = false; }
        public nint GetForegroundWindow() => _foreground;
        public Rectangle GetMonitorBounds(nint hwnd) => MonitorBounds;

        public bool TryFocusWithThreadAttach(nint targetWindow, nint fallbackForeground, bool makeTopmost)
        {
            _attachAttempt++;
            if (_attachAttempt == SucceedThreadAttachOnAttempt)
            {
                _foreground = targetWindow;
                return true;
            }
            return false;
        }

        public bool IsForegroundWindowElevated(nint foregroundWindow) => ElevatedForeground;

        public bool TryForceForegroundWithSyntheticAlt(nint targetWindow, nint fallbackForeground, bool makeTopmost)
        {
            SyntheticAltCalls++;
            _altAttempt++;
            if (_attachAttempt == SucceedSyntheticAltOnAttempt || _altAttempt == SucceedSyntheticAltOnAttempt)
            {
                _foreground = targetWindow;
                return true;
            }
            return false;
        }

        public void PulseTransientTopmost(nint targetWindow) => TopmostPulseCalls++;
        public string? GetProcessExecutableName(nint hwnd) => ForegroundProcessName;
        public void FlashTaskbar(nint hwnd) => FlashCalls++;
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
