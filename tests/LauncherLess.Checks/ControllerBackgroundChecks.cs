using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task CheckControllerBackgroundAsync(ControllerWindow window, LibraryStore store,
        MainViewModel vm, string databasePath)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object Field(string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        void Set(string name, object value) => typeof(ControllerWindow).GetField(name, flags)!.SetValue(window, value);
        void Call(string name, params object[] args) => typeof(ControllerWindow)
            .GetMethod(name, flags, null, args.Select(argument => argument.GetType()).ToArray(), null)!.Invoke(window, args);
        var imagePath = Path.Combine(Path.GetDirectoryName(databasePath)!, "background-fixture.png");
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 60, 40, 180, 255 }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(imagePath)) encoder.Save(output);
        var game = ((IEnumerable<Game>)Field("_games")).First() with { MetadataBackgroundPath = imagePath };
        var background = (Image)Field("_background");
        var ambient = (FrameworkElement)Field("_ambientBackground");
        var scrim = (FrameworkElement)Field("_scrim");
        async Task Choose(string mode)
        {
            var save = (Task<bool>)typeof(ControllerWindow).GetMethod("SaveHomeBackgroundModeAsync", flags)!.Invoke(window, [mode])!;
            Check(await save, "Se guarda el fondo de Inicio: " + mode);
            Check(await store.GetPreferenceAsync("controller.background.homeMode") == mode, "La elección de Inicio persiste: " + mode);
            Check((string)Field("_ambientMode") == "game", "El fondo de Inicio no modifica la preferencia general");
        }

        await Choose("game");
        Call("PreviewGame", game);
        await Task.Delay(260);
        Check(background.Source is not null && background.Visibility == Visibility.Visible && background.Opacity > .9,
            "Inicio muestra la imagen real del juego seleccionado");

        // Navigate while the preview fade is running, as when using the top navigation quickly.
        Call("PreviewGame", game);
        foreach (var screen in new[] { "Ajustes", "Perfil", "Biblioteca", "Logros", "Descargas", "Ofertas", "Navegador", "Tiendas" })
        {
            Set("_screen", screen);
            Call("UpdateAmbientBackground");
            Check(background.Visibility == Visibility.Collapsed && background.Opacity == 0 && scrim.Opacity == 0,
                "No queda imagen residual del juego en " + screen);
        }
        await Task.Delay(260);
        Check(background.Visibility == Visibility.Collapsed && background.Opacity == 0,
            "La animación pendiente no vuelve a mostrar el juego");

        Set("_screen", "Inicio");
        await Choose("ambient");
        Call("PreviewGame", game);
        Check(background.Visibility == Visibility.Collapsed && ambient.Visibility == Visibility.Visible,
            "Enfocar un juego respeta el fondo ambiental elegido para Inicio");
        await Choose("solid");
        Call("PreviewGame", game);
        Check(background.Visibility == Visibility.Collapsed && ambient.Visibility == Visibility.Collapsed,
            "El color sólido oculta imagen y animación ambiental");
        await Choose("game");
        Call("PreviewGame", game);
        Check(background.Visibility == Visibility.Visible, "Se restaura la imagen al volver al modo juego");
        background.Source = null;
        Call("UpdateAmbientBackground");
        Check(background.Visibility == Visibility.Collapsed && ambient.Visibility == Visibility.Visible,
            "Un juego sin imagen usa el fondo ambiental como alternativa");

        Set("_screen", "Ajustes");
        Set("_settingsCategory", "display");
        Call("Render");
        window.UpdateLayout();
        var row = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "home-background-mode"));
        Check(row.IsVisible, "El selector de fondo de Inicio está disponible en Pantalla y apariencia");
        row.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        window.UpdateLayout();
        var option = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "selector-option-ambient"));
        option.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(async () => await store.GetPreferenceAsync("controller.background.homeMode") == "ambient", TimeSpan.FromSeconds(10));
        Check((string)Field("_homeBackgroundMode") == "ambient", "El selector aplica la elección de fondo desde la interfaz");

        var restarted = new ControllerWindow(store, vm, _ => { }, _ => { });
        try
        {
            restarted.Show();
            await WaitUntilAsync(() => Task.FromResult(((FrameworkElement)typeof(ControllerWindow).GetField("_shell", flags)!.GetValue(restarted)!).IsVisible), TimeSpan.FromSeconds(10));
            Check((string)typeof(ControllerWindow).GetField("_homeBackgroundMode", flags)!.GetValue(restarted)! == "ambient",
                "Reabrir Console conserva el fondo de Inicio elegido");
        }
        finally { restarted.Close(); }
    }
}
