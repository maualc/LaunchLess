using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop.Presentation;

// An opaque, non-activating monitor cover. The game keeps receiving input underneath it.
// Full-monitor bounds and TOPMOST are intentional: maximizing uses the taskbar work area.
internal sealed class GameLaunchCoverWindow : Window
{
    private readonly DispatcherTimer _raiseTimer;
    private readonly WinEventCallback _windowEvent;
    private readonly Action _dismiss;
    private nint _foregroundHook, _showHook;
    private HwndSource? _source;
    private bool _released, _closed, _closingByOwner, _accountPrompt;

    public GameLaunchScene Scene { get; }

    public GameLaunchCoverWindow(Window owner, GameLaunchScene scene, Action dismiss)
    {
        Owner = owner;
        Scene = scene;
        _dismiss = dismiss;
        Content = scene;
        Title = "LauncherLess · " + Services.LocalizationService.TranslateKey("GameLaunchScreenTitle");
        Background = Brushes.Black;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        _raiseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Send,
            (_, _) => RaiseCover(), Dispatcher);
        _raiseTimer.Stop();
        _windowEvent = (_, _, window, objectId, childId, _, _) =>
        {
            if (window == 0 || objectId != 0 || childId != 0 || _released || _closed) return;
            RaiseCover();
        };
        SourceInitialized += (_, _) =>
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(WindowHook);
            FitMonitor();
        };
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed) return;
            FitMonitor();
            _foregroundHook = SetWinEventHook(3, 3, 0, _windowEvent, 0, 0, 0); // FOREGROUND
            _showHook = SetWinEventHook(0x8002, 0x8002, 0, _windowEvent, 0, 0, 0); // OBJECT_SHOW
            _raiseTimer.Start();
            RaiseCover();
        }));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            _dismiss();
        };
        Closing += (_, e) =>
        {
            if (_closingByOwner || _closed) return;
            e.Cancel = true;
            Dispatcher.BeginInvoke(new Action(_dismiss));
        };
        Closed += (_, _) =>
        {
            _closed = true;
            ReleaseForGame();
            _source?.RemoveHook(WindowHook);
            Scene.Dispose();
        };
    }

    private void FitMonitor()
    {
        var bounds = Forms.Screen.FromHandle(new WindowInteropHelper(Owner).Handle).Bounds;
        MaxWidth = MaxHeight = double.PositiveInfinity;
        _ = SetWindowPos(new WindowInteropHelper(this).Handle, new nint(-1),
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0010); // NOACTIVATE
    }

    private nint WindowHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x02E0) Dispatcher.BeginInvoke(new Action(FitMonitor)); // DPI changed
        return 0;
    }

    public new void Close()
    {
        _closingByOwner = true;
        base.Close();
    }

    private void RaiseCover()
    {
        if (_released || _closed) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0) _ = SetWindowPos(handle, new nint(-1), 0, 0, 0, 0, 0x0013); // NOSIZE|NOMOVE|NOACTIVATE
    }

    public void ReleaseForGame()
    {
        _released = true;
        _raiseTimer.Stop();
        if (_foregroundHook != 0) { UnhookWinEvent(_foregroundHook); _foregroundHook = 0; }
        if (_showHook != 0) { UnhookWinEvent(_showHook); _showHook = 0; }
        Topmost = false;
    }

    // While a store client waits for the person to choose an account its window has to be reachable, so the cover steps down from
    // topmost; it goes back up once the client moves on.
    public void SetAccountPrompt(bool prompting)
    {
        if (_closed || prompting == _accountPrompt) return;
        _accountPrompt = prompting;
        if (prompting) ReleaseForGame();
        else KeepCover();
    }

    public void KeepCover()
    {
        if (_closed) return;
        _released = false;
        Topmost = true;
        if (_foregroundHook == 0) _foregroundHook = SetWinEventHook(3, 3, 0, _windowEvent, 0, 0, 0);
        if (_showHook == 0) _showHook = SetWinEventHook(0x8002, 0x8002, 0, _windowEvent, 0, 0, 0);
        _raiseTimer.Start();
        RaiseCover();
    }

    private delegate void WinEventCallback(nint hook, uint evt, nint window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
