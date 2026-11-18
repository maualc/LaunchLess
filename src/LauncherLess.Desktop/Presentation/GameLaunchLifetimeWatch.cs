using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

// UI recovery is independent of a store client or helper process that can stay alive.
internal sealed class GameLaunchLifetimeWatch : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Action _returnHome;
    private GameProcessEvidence? _evidence;
    private TimeSpan? _goneSince, _accountSince;
    private TimeSpan _accountWait;
    private bool _ready;

    public GameLaunchLifetimeWatch(Action returnHome)
    {
        _returnHome = returnHome;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Check(), Dispatcher.CurrentDispatcher);
        _timer.Start();
    }

    public void Observe(GameLaunchSnapshot snapshot)
    {
        var ready = snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running
            && snapshot.Process is { WindowHandle: not 0 };
        if (snapshot.Process is { WindowHandle: not 0 } evidence && ready) _evidence = evidence;
        else if (_ready && snapshot.Process is { WindowHandle: not 0 } replacement
            && GameWindowReadiness.IsMainGameWindow(replacement.WindowHandle)) _evidence = replacement;
        if (ready) _ready = true;
        // Choosing an account is up to the person; the start timeout only counts the time the client is actually working.
        if (snapshot.State == GameLaunchState.WaitingForAccount) _accountSince ??= _clock.Elapsed;
        else if (_accountSince is { } since) { _accountWait += _clock.Elapsed - since; _accountSince = null; }
    }

    private void Check()
    {
        if (_accountSince is not null) return;
        if (!_ready && _clock.Elapsed - _accountWait >= TimeSpan.FromMinutes(2)) { ReturnHome(); return; }
        if (_evidence is { } evidence)
        {
            _ = GetWindowThreadProcessId(evidence.WindowHandle, out var owner);
            if (IsWindow(evidence.WindowHandle) && owner == evidence.ProcessId) { _goneSince = null; return; }
            _goneSince ??= _clock.Elapsed;
            var alive = false;
            try
            {
                using var process = Process.GetProcessById(evidence.ProcessId);
                alive = !process.HasExited && process.StartTime.ToUniversalTime().Ticks == evidence.CreationTimeUtcTicks;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            if (_clock.Elapsed - _goneSince >= TimeSpan.FromSeconds(alive ? 8 : 1)) ReturnHome();
        }
    }

    private void ReturnHome() { Dispose(); _returnHome(); }
    public void Dispose() => _timer.Stop();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
}
