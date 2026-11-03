using Microsoft.Web.WebView2.Wpf;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LauncherLess.Desktop.Services;

/// <summary>Suspends a hidden WebView2 after WPF has updated its native visibility.</summary>
internal static class WebViewPerformance
{
    public static async Task<bool> TrySuspendWhenHiddenAsync(WebView2CompositionControl view)
    {
        try
        {
            if (view.Dispatcher.HasShutdownStarted || view.Dispatcher.HasShutdownFinished) return false;

            // Collapsing a WPF parent updates the native WebView controller on a later layout pass.
            await view.Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle).Task;
            if (view.Dispatcher.HasShutdownStarted || view.Dispatcher.HasShutdownFinished || view.IsVisible)
                return false;

            var core = view.CoreWebView2;
            return core is not null && !core.IsSuspended && await core.TrySuspendAsync();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or OperationCanceledException)
        {
            // Suspension is best effort. The WebView resumes automatically when shown.
            return false;
        }
    }
}
