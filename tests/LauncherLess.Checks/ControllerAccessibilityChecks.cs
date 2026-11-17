using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task CheckControllerAccessibilityAsync(ControllerWindow window, BindingFlags flags)
    {
        object Field(string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        void Set(string name, object value) => typeof(ControllerWindow).GetField(name, flags)!.SetValue(window, value);
        void Invoke(string name, params object[] arguments) => typeof(ControllerWindow).GetMethod(name, flags | BindingFlags.DeclaredOnly)!.Invoke(window, arguments);
        var settings = (ConsoleAccessibilitySettings)Field("_accessibilitySettings");
        var home = (StackPanel)Field("_homeInfo");
        Check(settings.TextScale == 150 && window.FontSize == 36,
            "El primer Inicio utiliza la escala guardada al arrancar");
        var games = (List<Game>)Field("_games");
        var fixture = games[0];
        Set("_games", Enumerable.Range(1, 30).Select(index => fixture with
        { Id = index, Title = $"Accessibility game {index}" }).ToList());
        Set("_reducedMotion", true);
        var output = System.IO.Path.GetFullPath("work/controller-accessibility");
        System.IO.Directory.CreateDirectory(output);
        // 75% exercises the rendering path for future smaller text without adding a setting.
        foreach (var scale in new[] { 100, 125, 150, 75, 100 })
        {
            Set("_accessibilitySettings", settings with { TextScale = scale, BoldText = scale == 150 });
            foreach (var size in new[] { new Size(1280, 720), new Size(1920, 1080) })
            {
                window.Width = size.Width; window.Height = size.Height;
                Set("_screen", "Inicio");
                Invoke("Render");
                await Task.Delay(100);
                Check(Math.Abs(window.FontSize - 24 * scale / 100d) < .001,
                    "Cambiar de escala conserva la base original de la ventana");
                var covers = (List<Button>)Field("_covers");
                foreach (var cover in covers.Take(2))
                {
                    cover.Focus();
                    var title = ControllerDescendants(home).OfType<TextBlock>().First();
                    var play = ControllerDescendants(home).OfType<Button>().Single(button => Equals(button.Tag, "console-play"));
                    Check(Math.Abs(title.FontSize - 42 * scale / 100d) < .001
                        && Math.Abs(play.FontSize - 22 * scale / 100d) < .001,
                        $"Inicio crea texto y acciones a {scale}% antes del siguiente fotograma");
                    window.UpdateLayout();
                    var actions = ControllerDescendants(home).OfType<Button>().Where(button =>
                        Equals(button.Tag, "console-play") || Equals(button.Tag, "console-game-actions")).ToArray();
                    var before = actions.Select(button => button.RenderSize).ToArray();
                    foreach (var button in actions)
                    {
                        button.Focus();
                        await Task.Delay(60);
                        window.UpdateLayout();
                    }
                    Check(actions.Select(button => button.RenderSize).SequenceEqual(before),
                        $"Jugar y más acciones mantienen su tamaño al enfocarse a {scale}%");
                    Check(ControllerDescendants(play).OfType<TextBlock>().All(text => Math.Abs(text.FontSize - play.FontSize) < .001),
                        "El texto generado por la plantilla hereda la escala una sola vez");
                    Invoke("ApplyAccessibilityAppearance");
                    Invoke("ApplyAccessibilityAppearance");
                    window.UpdateLayout();
                    Check(actions.Select(button => button.RenderSize).SequenceEqual(before),
                        "Reaplicar accesibilidad no acumula escala ni cambia los botones");
                }
                if (scale == 150 && size.Width == 1280) Capture("home-150-720.png");
                Set("_screen", "Biblioteca");
                Invoke("Render");
                await Task.Delay(120);
                window.UpdateLayout();
                var scroll = (ScrollViewer)Field("_bodyScroll");
                var viewport = ControllerDescendants(scroll).OfType<ScrollContentPresenter>().First();
                covers = (List<Button>)Field("_covers");
                Check(scroll.ComputedVerticalScrollBarVisibility != Visibility.Visible && scroll.ScrollableHeight < .01,
                    $"Biblioteca sin barra ni desbordamiento a {scale}% en {size}");
                foreach (var card in covers)
                {
                    var bounds = card.TransformToAncestor(viewport).TransformBounds(new Rect(card.RenderSize));
                    Check(bounds.Top >= 3 && bounds.Bottom + 3 <= viewport.ActualHeight + .1,
                        "La tarjeta y su marco caben completos en la altura disponible");
                    var cardTexts = ControllerDescendants(card).OfType<TextBlock>().Select(text => text.Text).ToArray();
                    var title = ControllerDescendants(card).OfType<TextBlock>()
                        .SingleOrDefault(text => text.Text.StartsWith("Accessibility game", StringComparison.Ordinal));
                    if (title is null)
                        throw new InvalidOperationException($"No aparece el título de la tarjeta de accesibilidad {card.Tag} a {scale}% y {size}: {string.Join(" | ", cardTexts)}");
                    Check(Math.Abs(title.FontSize - 21 * scale / 100d) < .001,
                        "Los títulos de Biblioteca utilizan la escala seleccionada una sola vez");
                    var art = ControllerDescendants(card).OfType<Image>().First();
                    Check(((FrameworkElement)VisualTreeHelper.GetParent(art)).ActualHeight > 0,
                        $"La carátula conserva espacio a {scale}% en {size}: tarjeta {card.RenderSize}, imagen {art.RenderSize}");
                }
                if (scale == 150) Capture($"library-150-{size.Height}.png");
                Invoke("ChangeLibraryPage", 1);
                await Task.Delay(80);
                Check((int)Field("_page") == 1, "La paginación mantiene accesibles los demás juegos");
            }
        }
        Console.WriteLine("PASS: accesibilidad 75/100/125/150%, Inicio y Biblioteca a 720p y 1080p.");

        void Capture(string name)
        {
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(System.IO.Path.Combine(output, name)); encoder.Save(stream);
        }
    }
}
