using LauncherLess.Desktop.Services;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

internal static partial class Program
{
    private static int RunMessageBoxChecks()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var owner = new Window { Width = 240, Height = 120, ShowInTaskbar = false };
        owner.Show();
        var threadId = GetCurrentThreadId();
        try
        {
            foreach (var language in new[] { "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(language);
                var message = "Remove imported games";
                VerifyDialog(() => LocalizationMessageBox.Show(owner, message), MessageBoxResult.OK);
                VerifyDialog(() => LocalizationMessageBox.Show(owner, message, message), MessageBoxResult.OK);
                VerifyDialog(() => LocalizationMessageBox.Show(owner, message, message, MessageBoxButton.YesNo), MessageBoxResult.No);
                // Exercise both responses of the overload used by Remove imports.
                foreach (var response in new[] { MessageBoxResult.No, MessageBoxResult.Yes })
                    VerifyDialog(() => LocalizationMessageBox.Show(owner,
                        LocalizationService.Format("Remove imported {0} games from the library? Installed files will be kept. Copies from other platforms will remain.", "Steam"),
                        message, MessageBoxButton.YesNo, MessageBoxImage.Question), response);
                VerifyDialog(() => LocalizationMessageBox.Show(message, message, MessageBoxButton.OK, MessageBoxImage.Information), MessageBoxResult.OK);
            }
            Console.WriteLine($"PASS: {_checks} message box checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { owner.Close(); app.Shutdown(); }

        void VerifyDialog(Func<MessageBoxResult> show, MessageBoxResult response)
        {
            var found = false;
            Console.WriteLine($"Checking {response} dialog in {LocalizationService.CurrentCode}...");
            // Native message boxes pump messages while Show blocks the UI thread.
            // Restrict automation to dialogs on this test's thread.
            using var timer = new System.Threading.Timer(_ => EnumThreadWindows(threadId, (window, _) =>
            {
                var className = new StringBuilder(64);
                GetClassName(window, className, className.Capacity);
                if (className.ToString() == "#32770")
                {
                    found = true;
                    PostMessage(GetDlgItem(window, (int)response), 0x00F5, IntPtr.Zero, IntPtr.Zero); // BM_CLICK
                }
                return true;
            }, IntPtr.Zero), null, 100, 100);
            var result = show();
            Check(found && result == response, $"Native dialog returns {response} in {LocalizationService.CurrentCode}");
        }
    }

    private delegate bool DialogWindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint threadId, DialogWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
}
