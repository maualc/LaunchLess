using System.Threading;
using System.Windows;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using Application = System.Windows.Application;

namespace LauncherLess.Desktop;

public partial class App : Application
{
    private const string InstanceName = "Local\\LauncherLess.MainInstance.v1";
    private const string ActivateName = "Local\\LauncherLess.ActivateWindow.v1";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;
    private bool _ownsMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        try { await StartAsync(e); }
        catch (Exception error)
        {
            StartupDiagnostics.ReportFailure(error);
            Shutdown(1);
        }
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, InstanceName, out _ownsMutex);
        if (!_ownsMutex)
        {
            using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName)) activate.Set();
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(_activateEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(ActivateMainWindow)), null, Timeout.Infinite, false);
        base.OnStartup(e);
        var providerCulture = System.Globalization.CultureInfo.CurrentUICulture;
        var databasePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db");
        var store = new LibraryStore(databasePath);
        var language = await Task.Run(async () =>
        {
            await store.InitializeAsync();
            return await store.GetPreferenceAsync(LocalizationService.PreferenceKey);
        });
        LocalizationService.SetLanguage(language, providerCulture);
        var window = new MainWindow(databasePath, store);
        MainWindow = window;
        window.Show();
        if (e.Args.Any(argument => string.Equals(argument, "--tray", StringComparison.OrdinalIgnoreCase))) window.Hide();
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window) return;
        if (window is MainWindow launcher) { launcher.ActivatePresentation(); return; }
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
