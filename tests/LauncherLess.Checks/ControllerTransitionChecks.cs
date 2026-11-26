using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LauncherLess.Desktop;

internal static partial class Program
{
    private static async Task CheckControllerTransitionsAsync(ControllerWindow window, BindingFlags flags)
    {
        object Field(string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        object? Call(string name, params object[] args) => typeof(ControllerWindow).GetMethods(flags)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(window, args);
        var host = (Grid)Field("_contentHost");
        var ghost = (Image)Field("_screenTransitionGhost");
        // Offscreen content must not rescale the visible viewport in its snapshot.
        var markers = new Canvas { IsHitTestVisible = false };
        void Marker(double x)
        {
            var marker = new Rectangle { Width = 20, Height = 20, Fill = Brushes.Red };
            Canvas.SetLeft(marker, x); Canvas.SetTop(marker, 20);
            markers.Children.Add(marker);
        }
        Marker(20); Marker(host.ActualWidth - 40); Marker(host.ActualWidth * 3);
        host.Children.Add(markers);
        window.UpdateLayout();
        var captureClock = Stopwatch.StartNew();
        Call("CaptureOutgoingScreen", true);
        Console.WriteLine($"Viewport capture: {captureClock.Elapsed.TotalMilliseconds:F1} ms ({host.ActualWidth:F0} x {host.ActualHeight:F0})");
        var bitmap = (BitmapSource)ghost.Source;
        bool RedAt(int x, int y)
        {
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return pixel[2] > 240 && pixel[1] < 10 && pixel[0] < 10;
        }
        Check(RedAt(25, 25) && RedAt((int)host.ActualWidth - 30, 25),
            "Outgoing snapshots preserve both viewport edges despite horizontal overflow");
        host.Children.Remove(markers);
        Call("CaptureOutgoingScreen", false);

        var previous = "Inicio";
        foreach (var destination in new[] { "Biblioteca", "Perfil", "Inicio", "Ajustes", "Inicio" })
        {
            var outgoing = host.Children.Cast<UIElement>().ToArray();
            var clock = Stopwatch.StartNew();
            var navigation = (Task)Call("GoCoreAsync", destination, false)!;
            if (previous == "Inicio" || destination == "Inicio")
            {
                Check(ghost.Source is null && host.Opacity == 1 && !(bool)Field("_screenTransitionPending"),
                    "Home navigation shows the destination immediately: " + destination);
            }
            else if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
            {
                Check(ghost.Source is not null && ghost.HasAnimatedProperties && host.Opacity == 0,
                    "Navigation starts its outgoing animation immediately: " + destination);
                Check(outgoing.SequenceEqual(host.Children.Cast<UIElement>()),
                    "Destination construction waits for the outgoing frame: " + destination);
                Call("Render");
                Check((bool)Field("_screenTransitionPending"), "Reloads coalesce during exit: " + destination);
            }
            await navigation;
            await WaitUntilAsync(() => Task.FromResult(!(bool)Field("_screenTransitionPending")
                && ghost.Source is null && host.Opacity == 1 && !host.HasAnimatedProperties), TimeSpan.FromSeconds(10));
            Console.WriteLine($"Navigation to {destination}: {clock.Elapsed.TotalMilliseconds:F1} ms");
            Check(host.RenderTransform is not ScaleTransform, "Page navigation does not shrink the interface");
            previous = destination;
        }
        var first = (Task)Call("GoCoreAsync", "Perfil", false)!;
        var second = (Task)Call("GoCoreAsync", "Ajustes", false)!;
        await Task.WhenAll(first, second);
        await Task.Delay(700);
        Check(Equals(Field("_screen"), "Ajustes") && ghost.Source is null && host.Opacity == 1,
            "Rapid navigation discards obsolete transitions and restores the final destination");
        typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
        await (Task)Call("GoCoreAsync", "Inicio", false)!;
        Check(ghost.Source is null && host.Opacity == 1 && !(bool)Field("_screenTransitionPending"),
            "Reduced motion changes screens immediately without a pending transition");
    }
}
