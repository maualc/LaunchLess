using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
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
        var bitmap = BitmapSource.Create(1920, 620, 96, 96, PixelFormats.Bgra32, null, new byte[1920 * 620 * 4], 1920 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(imagePath)) encoder.Save(output);
        var game = ((IEnumerable<Game>)Field("_games")).First() with { MetadataBackgroundPath = imagePath };
        var background = (Image)Field("_background");
        var ambient = (FrameworkElement)Field("_ambientBackground");
        var scrim = (FrameworkElement)Field("_scrim");
        async Task Choose(string mode)
        {
            await store.SetPreferenceAsync("controller.background.homeMode", mode);
            Set("_homeBackgroundMode", mode);
            Call("UpdateAmbientBackground");
            Check(await store.GetPreferenceAsync("controller.background.homeMode") == mode, "La elección de Inicio persiste: " + mode);
            Check((string)Field("_ambientMode") == "game", "El fondo de Inicio no modifica la preferencia general");
        }

        await Choose("game");
        Call("PreviewGame", game);
        await Task.Delay(260);
        window.UpdateLayout();
        var origin = background.TranslatePoint(new Point(0, 0), window);
        Check(background.ActualWidth > window.ActualWidth
            && Math.Abs(origin.X + background.ActualWidth / 2 - window.ActualWidth / 2) < 1,
            "Un fondo panorámico de Steam se recorta centrado en lugar de quedar alineado a la izquierda");
        Check(background.Source is not null && background.Visibility == Visibility.Visible && background.Opacity > .9,
            "Inicio muestra la imagen real del juego seleccionado");
        Set("_backgroundShading", "strong");
        Call("UpdateAmbientBackground");
        Check(scrim.Opacity is >= 0 and <= 1, "El sombreado intenso mantiene la opacidad del velo dentro de su intervalo válido");
        Set("_backgroundShading", "normal");
        Call("UpdateAmbientBackground");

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
        Set("_settingsCategory", "personalization");
        Call("Render");
        window.UpdateLayout();
        var row = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "home-background-mode"));
        Check(row.IsVisible, "El selector de fondo de Inicio está disponible en Personalización de Console");
        row.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        window.UpdateLayout();
        var option = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "selector-option-ambient"));
        option.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(() => Task.FromResult((string)Field("_homeBackgroundMode") == "ambient"), TimeSpan.FromSeconds(10));
        Check(await store.GetPreferenceAsync("controller.background.homeMode") == "game",
            "La vista previa del fondo no persiste antes de Guardar");
        var save = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "personalization-save"));
        save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(async () => await store.GetPreferenceAsync("controller.background.homeMode") == "ambient", TimeSpan.FromSeconds(10));
        Check((string)Field("_homeBackgroundMode") == "ambient", "Guardar persiste la elección de fondo desde la interfaz");

        var surface = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "console-surface"));
        surface.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        window.UpdateLayout();
        ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "selector-option-oled"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(() => Task.FromResult((string)Field("_consoleSurfacePalette") == "oled"), TimeSpan.FromSeconds(10));
        var shading = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "background-shading"));
        shading.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        window.UpdateLayout();
        ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "selector-option-strong"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(() => Task.FromResult((string)Field("_backgroundShading") == "strong"), TimeSpan.FromSeconds(10));
        Check((string)Field("_consoleSurfacePalette") == "oled" && (bool)Field("_consolePaletteLinked") == false,
            "La vista previa aplica al instante la paleta y el sombreado elegidos");
        var cancel = ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "personalization-cancel"));
        cancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await WaitUntilAsync(() => Task.FromResult((string)Field("_consoleSurfacePalette") == "charcoal"), TimeSpan.FromSeconds(10));
        Check((string)Field("_backgroundShading") == "normal" && (bool)Field("_consolePaletteLinked")
            && await store.GetPreferenceAsync("controller.background.shading") == "normal",
            "Cancelar restaura la paleta, el vínculo y el sombreado originales sin persistir la vista previa");

        ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "navigation-order"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        window.UpdateLayout();
        ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "navigation-up:Biblioteca"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(((IReadOnlyList<string>)Field("_navigationOrder")).Take(2).SequenceEqual(["Biblioteca", "Inicio"]),
            "El editor de orden aplica la vista previa de navegación");
        Call("Dismiss");
        ControllerDescendants(window).OfType<Button>().Single(button => Equals(button.Tag, "personalization-cancel"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(((IReadOnlyList<string>)Field("_navigationOrder")).Take(2).SequenceEqual(["Inicio", "Biblioteca"]),
            "Cancelar también restaura el orden de navegación original");

        var pinGames = ((IEnumerable<Game>)Field("_games")).Take(2).ToArray();
        Check(pinGames.All(game => game.StableId is { Length: 32 }),
            "Los juegos de Console tienen identidad estable para la lista fijada");
        Call("Go", "Inicio");
        await WaitUntilAsync(() => Task.FromResult((string)Field("_screen") == "Inicio"
            && ((System.Collections.ICollection)Field("_covers")).Count > 0 && !(bool)Field("_refreshing")), TimeSpan.FromSeconds(10));
        async Task PinActionAsync(Game game, string action, IReadOnlyList<string> expected)
        {
            typeof(ControllerWindow).GetMethod("Context", flags)!.Invoke(window, [game, null, false]);
            var buttons = ControllerDescendants(window).OfType<Button>().ToArray();
            var expectedName = LocalizationService.Translate(action);
            var button = buttons.SingleOrDefault(candidate => AutomationProperties.GetName(candidate) == expectedName)
                ?? throw new InvalidOperationException($"No se encontró la acción '{expectedName}'. Acciones visibles: {string.Join(" | ", buttons.Select(AutomationProperties.GetName))}");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(async () => ControllerHomeLayoutService.ReadPinnedGameIds(
                await store.GetPreferenceAsync(ControllerHomeLayoutService.PinnedGamesPreference)).SequenceEqual(expected), TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => Task.FromResult(Field("_modal") is null && !(bool)Field("_refreshing")), TimeSpan.FromSeconds(10));
        }
        var emptyPins = Array.Empty<string>();
        var firstPin = new[] { pinGames[0].StableId! };
        var bothPins = new[] { pinGames[0].StableId!, pinGames[1].StableId! };
        var movedPins = new[] { pinGames[1].StableId!, pinGames[0].StableId! };
        await PinActionAsync(pinGames[0], "Fijar en Inicio", firstPin);
        await PinActionAsync(pinGames[1], "Fijar en Inicio", bothPins);
        await PinActionAsync(pinGames[1], "Mover hacia arriba en Inicio", movedPins);
        await PinActionAsync(pinGames[0], "Quitar de Inicio", [pinGames[1].StableId!]);
        await PinActionAsync(pinGames[1], "Quitar de Inicio", emptyPins);
        Check(((IReadOnlyList<string>)Field("_pinnedHomeGameIds")).Count == 0,
            "Console permite fijar, reordenar y retirar juegos desde el menú del mando");

        var localFixturePath = Path.Combine(Path.GetDirectoryName(databasePath)!, "local-background-fixture.png");
        var movedFixturePath = localFixturePath + ".moved";
        File.Copy(imagePath, localFixturePath, overwrite: true);
        var loadImage = typeof(ControllerWindow).GetMethod("LoadConsoleBackgroundImageAsync", flags | BindingFlags.Static)!;
        var decoded = (Task<ImageSource?>)loadImage.Invoke(null, [localFixturePath])!;
        var localImage = await decoded;
        Check(localImage is BitmapSource { IsFrozen: true }, "La imagen local se decodifica en segundo plano y queda libre del archivo de origen");
        File.Move(localFixturePath, movedFixturePath);
        File.Move(movedFixturePath, localFixturePath);
        Check(File.Exists(localFixturePath), "La imagen decodificada no mantiene bloqueado su archivo original");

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
