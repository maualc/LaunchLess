using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Desktop.Services.Plugins.Host;

internal static partial class PluginHostEntryPoint
{
    /// <summary>
    /// Lightweight hidden top-level Win32 window so Windows Restart Manager (used by Inno Setup during
    /// in-place updates) classifies the plugin host as RmOtherWindow and cleanly delivers
    /// WM_QUERYENDSESSION / WM_ENDSESSION / WM_CLOSE without loading WPF.
    /// </summary>
    private sealed class RestartManagerShutdownWindow : IDisposable
    {
        private const uint WmDestroy = 0x0002;
        private const uint WmClose = 0x0010;
        private const uint WmQueryEndSession = 0x0011;
        private const uint WmEndSession = 0x0016;
        private const uint WsExToolWindow = 0x00000080;
        private const uint WsExNoActivate = 0x08000000;

        private readonly CancellationTokenSource _lifetime;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly ManualResetEventSlim _exiting = new(false);
        private readonly WndProcDelegate _wndProc;
        private readonly Thread _thread;
        private IntPtr _hwnd;
        private int _disposed;

        [SupportedOSPlatform("windows")]
        public RestartManagerShutdownWindow(CancellationTokenSource lifetime)
        {
            _lifetime = lifetime;
            _wndProc = WndProc;
            _thread = new Thread(RunMessageLoop)
            {
                Name = "LaunchLess.PluginHost.RestartManager",
                IsBackground = true
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(2));
        }

        private void RunMessageLoop()
        {
            var className = $"LaunchLessPluginHostShutdown_{Environment.ProcessId}_{Guid.NewGuid():N}";
            var hInstance = GetModuleHandleW(null);
            ushort classAtom = 0;
            try
            {
                var wndClass = new WndClassExW
                {
                    cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                    lpfnWndProc = _wndProc,
                    hInstance = hInstance,
                    lpszClassName = className
                };
                classAtom = RegisterClassExW(ref wndClass);
                if (classAtom == 0)
                {
                    Trace.WriteLine($"PluginHost RegisterClassExW failed: {Marshal.GetLastWin32Error()}");
                    _ready.Set();
                    return;
                }

                // ParentWindow = IntPtr.Zero (top-level, NOT HWND_MESSAGE) so Restart Manager discovers it.
                _hwnd = CreateWindowExW(
                    WsExToolWindow | WsExNoActivate,
                    className,
                    "LaunchLess Plugin Host",
                    0,
                    -32000,
                    -32000,
                    0,
                    0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);
                _ready.Set();

                if (_hwnd == IntPtr.Zero)
                {
                    Trace.WriteLine($"PluginHost CreateWindowExW failed: {Marshal.GetLastWin32Error()}");
                    return;
                }

                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch (Exception error)
            {
                Trace.WriteLine($"PluginHost RestartManager window failed: {error.GetType().Name}");
                _ready.Set();
            }
            finally
            {
                var hwnd = Interlocked.Exchange(ref _hwnd, IntPtr.Zero);
                if (hwnd != IntPtr.Zero)
                {
                    try { DestroyWindow(hwnd); }
                    catch (Exception error) { Trace.WriteLine($"PluginHost DestroyWindow: {error.GetType().Name}"); }
                }
                if (classAtom != 0)
                    UnregisterClassW(className, hInstance);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WmQueryEndSession:
                    return new IntPtr(1);
                case WmEndSession:
                    if (wParam != IntPtr.Zero)
                    {
                        RequestShutdown();
                        try { _exiting.Wait(TimeSpan.FromSeconds(2)); }
                        catch (ObjectDisposedException) { }
                        PostQuitMessage(0);
                    }
                    return IntPtr.Zero;
                case WmClose:
                    RequestShutdown();
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                case WmDestroy:
                    PostQuitMessage(0);
                    return IntPtr.Zero;
                default:
                    return DefWindowProcW(hwnd, msg, wParam, lParam);
            }
        }

        private void RequestShutdown()
        {
            try { _lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void NotifyExiting()
        {
            try { _exiting.Set(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            NotifyExiting();
            var hwnd = Volatile.Read(ref _hwnd);
            if (hwnd != IntPtr.Zero)
                PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            if (_thread.IsAlive && _thread != Thread.CurrentThread)
                _thread.Join(500);
            if (!_thread.IsAlive)
            {
                _ready.Dispose();
                _exiting.Dispose();
            }
        }

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassExW
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMsg
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
            public uint lPrivate;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref NativeMsg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref NativeMsg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);
    }
}
