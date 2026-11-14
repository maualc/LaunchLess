using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static void CheckConsoleBackgroundChanges()
    {
        var type = typeof(ControllerWindow).Assembly.GetType("LauncherLess.Desktop.Presentation.ConsoleAmbientBackground", true)!;
        var normalize = type.GetMethod("NormalizeStyle")!;
        var style = type.GetProperty("StyleId")!;
        var visual = (FrameworkElement)Activator.CreateInstance(type)!;
        try
        {
            Check(Equals(normalize.Invoke(null, [null]), "black-stars")
                && Equals(normalize.Invoke(null, ["unknown"]), "black-stars"),
                "Los fondos sin configurar o desconocidos usan Negro estelar");
            visual.Measure(new Size(320, 180));
            visual.Arrange(new Rect(0, 0, 320, 180));
            byte[] Capture(string id)
            {
                style.SetValue(visual, id);
                visual.UpdateLayout();
                var bitmap = new RenderTargetBitmap(320, 180, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var pixels = new byte[320 * 180 * 4];
                bitmap.CopyPixels(pixels, 320 * 4, 0);
                return pixels;
            }

            var stars = Capture("black-stars");
            byte[] previous = stars;
            foreach (var id in new[] { "black-waves", "blue-waves", "pink-waves", "red-waves", "black-stars" })
            {
                Check(Equals(normalize.Invoke(null, [id]), id), "Se conserva el fondo seleccionado: " + id);
                var current = Capture(id);
                Check(!current.SequenceEqual(previous), "El fondo cambia visualmente sin animación: " + id);
                previous = current;
            }
            Check(previous.SequenceEqual(stars), "Volver a Negro estelar restaura su imagen sin animación");
        }
        finally { ((IDisposable)visual).Dispose(); }
    }

    private static async Task CheckControllerEntryAnimationAsync(LibraryStore store, MainViewModel vm)
    {
        CheckConsoleBackgroundChanges();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Field(ControllerWindow window, string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window);
        Task Wait(Func<bool> predicate) => WaitUntilAsync(() => Task.FromResult(predicate()), TimeSpan.FromSeconds(15));
        Check((await ConsoleAccessibilitySettings.LoadAsync(store)).EntryAnimation,
            "La animación de entrada está activada en una instalación nueva");

        async Task Run(string? style, bool enabled = true, bool reduced = false, bool closeEarly = false, bool requested = true)
        {
            await store.SetPreferenceAsync(ConsoleAccessibilitySettings.EntryAnimationKey, enabled ? "true" : "false");
            await store.SetPreferenceAsync("controller.reducedMotion", reduced ? "true" : "false");
            if (style is not null) await store.SetPreferenceAsync("controller.background", style);
            var window = new ControllerWindow(store, vm, _ => { }, _ => { }, playEntryAnimation: requested);
            window.Show();
            try
            {
                var shouldAnimate = requested && enabled && !reduced && SystemParameters.ClientAreaAnimation;
                await Wait(() => Field(window, "_loadingScreen") is null && (Field(window, "_entryOverlay") is not null || ((FrameworkElement)Field(window, "_shell")!).IsVisible));
                Check((Field(window, "_entryOverlay") is not null) == shouldAnimate,
                    "La transición respeta el interruptor, el origen y la reducción de movimiento");
                if (!shouldAnimate)
                {
                    if (!enabled)
                    {
                        Check(!(await ConsoleAccessibilitySettings.LoadAsync(store)).EntryAnimation,
                            "Desactivar la animación persiste en las preferencias");
                        typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(window, "Ajustes");
                        typeof(ControllerWindow).GetField("_settingsCategory", flags)!.SetValue(window, "personalization");
                        typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);
                        window.UpdateLayout();
                        var toggle = ControllerDescendants(window).OfType<CheckBox>().Single(item => Equals(item.Tag, "entry-animation"));
                        Check(toggle.IsChecked == false, "El ajuste refleja la preferencia guardada");
                        toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        await Wait(() => ((ConsoleAccessibilitySettings)Field(window, "_accessibilitySettings")!).EntryAnimation);
                        Check(!(await ConsoleAccessibilitySettings.LoadAsync(store)).EntryAnimation,
                            "La vista previa de la animación espera a que se guarde");
                        var save = ControllerDescendants(window).OfType<Button>().Single(item => Equals(item.Tag, "personalization-save"));
                        save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        await WaitUntilAsync(async () => await store.GetPreferenceAsync(ConsoleAccessibilitySettings.EntryAnimationKey) == "true", TimeSpan.FromSeconds(15));
                        Check((await ConsoleAccessibilitySettings.LoadAsync(store)).EntryAnimation,
                            "Guardar la personalización actualiza la animación de entrada persistente");
                    }
                    return;
                }
                var monitor = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(window).Handle);
                var transform = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var fullSize = transform.Transform(new Vector(monitor.Bounds.Width, monitor.Bounds.Height));
                Check(Math.Abs(window.Width - fullSize.X) < 1 && Math.Abs(window.Height - fullSize.Y) < 1,
                    "La animación del mando ocupa toda la pantalla tras la carga compacta");
                var clock = Stopwatch.StartNew();
                var background = Field(window, "_entryBackground")!;
                Check((string)background.GetType().GetProperty("StyleId")!.GetValue(background)! == (style ?? "black-stars"),
                    "La entrada utiliza el fondo guardado o Starry black por defecto");
                Check(!((FrameworkElement)Field(window, "_shell")!).IsVisible,
                    "La biblioteca permanece oculta durante la animación");
                var screen = Field(window, "_screen");
                typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
                Check(Equals(screen, Field(window, "_screen")), "El mando no navega detrás de la transición");
                if (closeEarly)
                {
                    window.Close();
                    await Task.Delay(100);
                    Check(Field(window, "_entryOverlay") is null && Field(window, "_entryBackground") is null,
                        "Cerrar durante la animación libera las superficies");
                    return;
                }
                await Task.Delay(2400);
                var overlay = (Grid)Field(window, "_entryOverlay")!;
                var bitmap = new RenderTargetBitmap((int)overlay.ActualWidth, (int)overlay.ActualHeight, 96,96,PixelFormats.Pbgra32);
                bitmap.Render(overlay);
                Directory.CreateDirectory("work/console-entry-integration");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create($"work/console-entry-integration/{style ?? "black-stars"}.png")) encoder.Save(output);
                await Wait(() => Field(window, "_entryOverlay") is null);
                Check(clock.Elapsed.TotalSeconds >= 4.8 && clock.Elapsed.TotalSeconds < 9,
                    "La entrada dura aproximadamente cinco segundos");
                Check(((FrameworkElement)Field(window, "_shell")!).IsVisible,
                    "La biblioteca aparece al terminar y se retira la transición");
            }
            finally { window.Close(); }
        }

        await Run(null);
        await Run("black-waves");
        await Run("blue-waves");
        await Run("pink-waves", closeEarly: true);
        await Run("red-waves", enabled: false);
        await Run("red-waves", reduced: true);
        await Run("red-waves", requested: false);
    }
}
