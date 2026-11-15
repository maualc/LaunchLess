using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

internal static partial class Program
{
    private const BindingFlags HomeRailFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T HomeRailField<T>(ControllerWindow window, string name) =>
        (T)typeof(ControllerWindow).GetField(name, HomeRailFlags)!.GetValue(window)!;

    // The Console Home rail: Down from any cover reaches the primary action, and the rail's tiles keep their sizes.
    private static async Task CheckConsoleHomeRailAsync(TemporaryLibrary library, MainViewModel vm)
    {
        var launcher = Path.Combine(library.Root, "rail-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (3,'Rail Three','Windows','','2026-01-01'),(4,'Rail Four','Windows','','2026-01-01'),(5,'Rail Five','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (3,3,'Equipo','rail-three','{launcherSql}'),(4,4,'Equipo','rail-four','{launcherSql}'),(5,5,'Equipo','rail-five','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.rail-three','Full'),('controller.override.Equipo.rail-four','Full'),('controller.override.Equipo.rail-five','Full');
            """);
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            // Console asks for the profile before showing Home
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..]])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 5), TimeSpan.FromSeconds(30));
            await Task.Delay(1200);
            // the tiles are sized from the window width, which settles after the first frame
            typeof(ControllerWindow).GetMethod("Render", HomeRailFlags, null, Type.EmptyTypes, null)!.Invoke(window, null);
            await Task.Delay(150);
            window.UpdateLayout();
            var covers = HomeRailField<List<Button>>(window, "_covers").ToArray();
            var input = typeof(ControllerWindow).GetMethod("Input", HomeRailFlags)!;

            // base 1920 wide: the tile edge is 10% larger than the previous 1.1 * clamp(width * .066)
            var expectedEdge = Math.Clamp(window.Width * .066, 84, 130) * 1.1 * 1.1;
            Check(Math.Abs(covers[0].Width - expectedEdge) < .01,
                $"Las baldosas de la barra de juegos son un 10% más grandes: {covers[0].Width} frente a {expectedEdge} con la ventana a {window.Width}");

            for (var index = 0; index < covers.Length; index++)
            {
                var gameId = (long)covers[index].Tag;
                covers[index].Focus();
                // before the short pause the previewed game is still the previous one
                await Task.Delay(30);
                input.Invoke(window, [ControllerAction.Down]);
                await Task.Delay(30);
                var primary = HomeRailField<Button?>(window, "_homePrimaryActionButton");
                var more = HomeRailField<Button?>(window, "_homeMoreButton");
                var favorite = HomeRailField<Button?>(window, "_homeFavoriteButton");
                var expected = new[] { primary, more, favorite }.FirstOrDefault(button => button is { IsEnabled: true, IsVisible: true });
                Check(expected is not null, $"Las acciones de Inicio existen tras bajar desde la portada {index + 1}");
                Check(HomeRailField<Game>(window, "_previewGame").Id == gameId,
                    $"Bajar desde la portada {index + 1} muestra las acciones del juego enfocado");
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, expected),
                    $"Bajar desde la portada {index + 1} enfoca la primera acción disponible");
                if (gameId >= 3)
                    Check(expected is { Tag: "console-play" },
                        $"Bajar desde la portada {index + 1} enfoca Jugar, no el corazón ni los tres puntos");
                if (index == 2)
                {
                    input.Invoke(window, [ControllerAction.Right]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-game-actions" },
                        "Desde Jugar, la derecha alcanza los tres puntos");
                    input.Invoke(window, [ControllerAction.Right]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-home-favorite" },
                        "Después de los tres puntos, la derecha alcanza el corazón");
                    input.Invoke(window, [ControllerAction.Left]);
                    input.Invoke(window, [ControllerAction.Left]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-play" },
                        "La izquierda vuelve a Jugar");
                    input.Invoke(window, [ControllerAction.Up]);
                    Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[index]),
                        "Subir desde Jugar vuelve a la portada del juego");
                }
            }
        }
        finally { window.Close(); }
    }
}
