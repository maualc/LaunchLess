using System.Threading;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using Application = System.Windows.Application;

namespace LaunchLess.Desktop;

public partial class App : Application
{
    private const string InstanceName = "Local\\LaunchLess.MainInstance.v1";
    private const string ActivateName = "Local\\LaunchLess.ActivateWindow.v1";
    private static string TaskbarCommandPipeName =>
        $"LaunchLess.MainInstance.TaskbarCommands.{Process.GetCurrentProcess().SessionId}.v1{AppDataPaths.InstanceSuffix}";
    private Mutex? _instanceMutex;
    private FileStream? _portableWriter;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;
    private bool _ownsMutex;
    private readonly CancellationTokenSource _taskbarCommandCancellation = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _pendingTaskbarCommands = new();
    private static ProfileDirectory? _profiles;
    private static System.Globalization.CultureInfo _providerCulture = System.Globalization.CultureInfo.CurrentCulture;

    static App()
    {
        // ToolTipOpening is a direct event. Register on its sources, including controls hosted in popups.
        ToolTipEventHandler suppressDesktopToolTip = (sender, e) =>
        {
            if (sender is DependencyObject element && Window.GetWindow(element) is not ControllerWindow)
                e.Handled = true;
        };
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent, suppressDesktopToolTip);
        EventManager.RegisterClassHandler(typeof(FrameworkContentElement), ToolTipService.ToolTipOpeningEvent, suppressDesktopToolTip);
        Presentation.SearchBoxFocus.EnsureRegistered();
    }

    /// <summary>The local profiles. Each one has its own library, store connections, subscriptions and settings.</summary>
    internal static ProfileDirectory Profiles => _profiles ?? throw new InvalidOperationException("Los perfiles locales aún no están disponibles.");

    protected override async void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
            AppDiagnosticsLog.Error("UnhandledUI", "Unhandled dispatcher exception", args.Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            AppDiagnosticsLog.Warning("UnobservedTask", "Unobserved background task exception", args.Exception);
        try { await StartAsync(e); }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("Startup", "Fatal startup failure", error);
            StartupDiagnostics.ReportFailure(error);
            Shutdown(1);
        }
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        AppDataPaths.SelectStartupRoot();
        var instanceName = InstanceName + AppDataPaths.InstanceSuffix;
        var activateName = ActivateName + AppDataPaths.InstanceSuffix;
        var startupTaskbarCommand = TaskbarJumpListService.FindCommandArgument(e.Args);
        _instanceMutex = new Mutex(true, instanceName, out _ownsMutex);
        if (!_ownsMutex)
        {
            if (startupTaskbarCommand is not null && await ForwardTaskbarCommandAsync(startupTaskbarCommand))
            {
                Shutdown();
                return;
            }
            using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, activateName)) activate.Set();
            Shutdown();
            return;
        }

        if (AppDataPaths.IsPortable) _portableWriter = AppDataPaths.LockPortableRoot();
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activateName);
        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(_activateEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(ActivateMainWindow)), null, Timeout.Infinite, false);
        base.OnStartup(e);
        _ = Task.Run(() => RunTaskbarCommandPipeAsync(_taskbarCommandCancellation.Token));
        _providerCulture = System.Globalization.CultureInfo.CurrentCulture;
        if (!AppDataPaths.IsPortable)
        {
            AppDataPaths.MigrateLegacyDataIfNeeded();
            StartupRegistryService.MigrateLegacyEntryIfNeeded();
        }
        var profiles = _profiles = new ProfileDirectory(AppDataPaths.ApplicationRoot);
        var activeProfileId = await Task.Run(async () =>
        {
            await profiles.InitializeAsync();
            return await profiles.GetActiveProfileIdAsync();
        });
        _ = Task.Run(async () =>
        {
            try { await profiles.PurgeRemovedProfilesAsync(activeProfileId); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("App", "App suppressed exception", diagnosticError); }
        });
        var store = await OpenProfileStoreAsync(activeProfileId, CancellationToken.None);
        var launchToTray = e.Args.Any(argument => string.Equals(argument, "--tray", StringComparison.OrdinalIgnoreCase));
        var startConsole = !launchToTray && await store.GetPreferenceAsync("controller.startup") == "true";
        var localProfiles = await store.GetLocalProfilesAsync();
        var chooseProfilePreference = string.Equals(await store.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference), "true", StringComparison.OrdinalIgnoreCase);
        var chooseProfileAtStartup = ShouldShowProfilePicker(chooseProfilePreference, localProfiles.Count);
        var directProfile = chooseProfileAtStartup
            ? null
            : localProfiles.FirstOrDefault(profile => profile.Id == activeProfileId) ?? localProfiles.FirstOrDefault();
        MainWindow? preparedWindow = null;
        if (ShouldShowStartupLoadingWindow(chooseProfilePreference, localProfiles.Count, launchToTray, startConsole)
            && (chooseProfileAtStartup || directProfile is not null))
        {
            var reducedMotion = directProfile is not null
                && string.Equals(await store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
            var picker = new StartupProfileWindow(store, directProfile: directProfile, reducedMotion: directProfile is not null ? reducedMotion : null);
            picker.PrepareDestinationAsync = async (profileId, cancellationToken) =>
            {
                var destinationStore = profileId == activeProfileId ? store : await OpenProfileStoreAsync(profileId, cancellationToken);
                var destination = new MainWindow(destinationStore.DatabasePath, destinationStore) { DeferStartupPresentation = true, Opacity = 0, IsEnabled = false, ShowActivated = false };
                preparedWindow = destination;
                try
                {
                    await PrepareStartupDestinationAsync(destination, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    destination.AbortStartup();
                    preparedWindow = null;
                    throw;
                }
            };
            MainWindow = picker;
            var accepted = picker.ShowDialog();
            picker.StartupFailure?.Throw();
            if (accepted != true)
            {
                Shutdown();
                return;
            }
        }
        var window = preparedWindow ?? new MainWindow(store.DatabasePath, store) { DeferStartupPresentation = startConsole, Opacity = startConsole ? 0 : 1, ShowActivated = !startConsole };
        MainWindow = window;
        while (_pendingTaskbarCommands.TryDequeue(out var pendingCommand))
        {
            var command = pendingCommand;
            _ = Dispatcher.BeginInvoke(new Action(() => _ = window.HandleTaskbarCommandAsync(command)));
        }
        if (startupTaskbarCommand is not null)
        {
            if (window.IsLoaded) _ = window.HandleTaskbarCommandAsync(startupTaskbarCommand);
            else window.Loaded += (_, _) => _ = window.HandleTaskbarCommandAsync(startupTaskbarCommand);
        }
        if (preparedWindow is not null) window.ActivatePresentation();
        if (preparedWindow is null)
        {
            window.Show();
            if (launchToTray) window.Hide();
            else if (startConsole) await window.RevealStartupPresentationAsync(_taskbarCommandCancellation.Token);
        }
    }

    internal static bool ShouldShowProfilePicker(bool chooseProfileAtStartupPreference, int profileCount) =>
        chooseProfileAtStartupPreference && profileCount > 1;

    internal static bool ShouldShowStartupLoadingWindow(bool chooseProfileAtStartupPreference, int profileCount, bool launchToTray, bool startConsole) =>
        ShouldShowProfilePicker(chooseProfileAtStartupPreference, profileCount) || (!launchToTray && !startConsole);

    internal static async Task PrepareStartupDestinationAsync(MainWindow destination, CancellationToken cancellationToken)
    {
        // The picker is already modal. Changing its Owner here throws, and making
        // the destination its child would close the app when the picker closes.
        destination.BeginStartupCloak();
        destination.Show();
        await destination.RevealStartupPresentationAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Opens the library of a profile and makes its data folder and language the ones in use.</summary>
    internal static async Task<LibraryStore> OpenProfileStoreAsync(string profileId, CancellationToken cancellationToken)
    {
        var store = await Task.Run(() => Profiles.OpenStoreAsync(profileId, cancellationToken), cancellationToken);
        AppDataPaths.ProfileDataRoot = Profiles.DataRootFor(profileId);
        LocalizationService.SetLanguage(await store.GetPreferenceAsync(LocalizationService.PreferenceKey, cancellationToken), _providerCulture);
        return store;
    }

    /// <summary>
    /// Opens the session of another profile behind the current one (its own library, connections and settings), ready to be shown.
    /// Downloads of the current profile wait and a game in progress prevents the change. Nothing changes if the preparation fails.
    /// </summary>
    internal static async Task<MainWindow> PrepareProfileSessionAsync(MainWindow current, string profileId, bool console, CancellationToken cancellationToken)
    {
        if (await current.HasRunningGameAsync())
            throw new InvalidOperationException(LocalizationService.Translate("Cierra el juego en curso antes de cambiar de perfil."));
        var previousProfileId = await current.Store.GetActiveLocalProfileIdAsync(cancellationToken);
        var resumeDownloads = await current.PauseDownloadsForProfileSwitchAsync();
        MainWindow? next = null;
        try
        {
            await Profiles.SetActiveProfileAsync(profileId, cancellationToken);
            var store = await OpenProfileStoreAsync(profileId, cancellationToken);
            next = new MainWindow(store.DatabasePath, store)
            {
                DeferStartupPresentation = true, OpenInConsole = console, SkipConsoleProfileSelector = console,
                Opacity = 0, IsEnabled = false, ShowActivated = false
            };
            await PrepareStartupDestinationAsync(next, cancellationToken);
            // (a Console that could not finish loading shows its own recovery screen instead: it is not waited for indefinitely)
            if (console) await Task.WhenAny(next.ConsolePresented, Task.Delay(TimeSpan.FromSeconds(20), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            return next;
        }
        catch
        {
            next?.AbortStartup();
            try
            {
                if (await Profiles.GetProfileAsync(previousProfileId, CancellationToken.None) is not null)
                    await Profiles.SetActiveProfileAsync(previousProfileId, CancellationToken.None);
                AppDataPaths.ProfileDataRoot = Profiles.DataRootFor(previousProfileId);
                LocalizationService.SetLanguage(await current.Store.GetPreferenceAsync(LocalizationService.PreferenceKey), _providerCulture);
                await AppearancePaletteService.LoadAsync(current.Store);
                if (resumeDownloads) await current.ResumeDownloadsAfterProfileSwitchAsync();
            }
            catch (Exception error) { Trace.WriteLine($"Profile switch rollback: {error.GetType().Name}"); }
            throw;
        }
    }

    /// <summary>Shows the prepared session and closes the previous one, which stops its work as when LaunchLess exits.</summary>
    internal static async Task CompleteProfileSwitchAsync(MainWindow previous, MainWindow next)
    {
        Current.MainWindow = next;
        // closing starts by removing the previous windows, so the next session is the one in front when it is activated
        var closing = previous.CloseForProfileSwitchAsync();
        next.ActivatePresentation();
        await closing;
        try { await Profiles.PurgeRemovedProfilesAsync(await next.Store.GetActiveLocalProfileIdAsync()); }
        catch (Exception error) { Trace.WriteLine($"Removed profile data: {error.GetType().Name}"); }
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window) return;
        if (window is MainWindow launcher) { launcher.ActivatePresentation(); return; }
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private async Task RunTaskbarCommandPipeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(TaskbarCommandPipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024, leaveOpen: true);
                var command = await reader.ReadLineAsync(cancellationToken);
                if (command is not null && TaskbarJumpListService.TryParseCommandArgument(command, out _, out _))
                    DispatchTaskbarCommand(command);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (IOException)
            {
                if (cancellationToken.IsCancellationRequested) return;
                await Task.Delay(100);
            }
        }
    }

    private void DispatchTaskbarCommand(string command)
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (MainWindow is MainWindow window)
                _ = window.HandleTaskbarCommandAsync(command);
            else
                _pendingTaskbarCommands.Enqueue(command);
        }));
    }

    private static async Task<bool> ForwardTaskbarCommandAsync(string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", TaskbarCommandPipeName, PipeDirection.Out,
                PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);
            await writer.WriteLineAsync(command);
            await writer.FlushAsync();
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _taskbarCommandCancellation.Cancel();
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        _portableWriter?.Dispose();
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        _taskbarCommandCancellation.Dispose();
        base.OnExit(e);
    }
}
