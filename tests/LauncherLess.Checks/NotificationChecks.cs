using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static readonly DateTimeOffset NoticeClock = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    // "--notifications": the queue, the preference rules, the migration of the shared choices and the session card's profile rule
    private static async Task RunNotificationChecksAsync()
    {
        CheckNotificationPreferenceValues();
        CheckNotificationCenterOrder();
        CheckNotificationCenterWaitsWhenHidden();
        CheckNotificationCenterExpiresAndTakesBalloons();
        CheckSessionCardRules();
        await CheckNotificationChoicesArePerProfileAsync();
        await CheckMigrationMovesSharedNotificationChoicesAsync();
        await CheckSessionCardFollowsLaunchingProfileAsync();
    }

    private static InAppNotification NoticeFor(string key, string title) => new(key, InAppNotificationKind.Notice, title, title + " message");

    private static GameSessionSummary SummaryFor(string launchId, long seconds, long? total = null, string profile = "profile-a") =>
        new(launchId, 7, profile, "Synthetic game", seconds, total, Persisted: true);

    private static void CheckNotificationPreferenceValues()
    {
        Check(NotificationPreferences.IsOn(null), "Un aviso sin valor guardado está activado");
        Check(NotificationPreferences.IsOn("true") && !NotificationPreferences.IsOn("false") && !NotificationPreferences.IsOn("FALSE"),
            "El valor false apaga un aviso sin distinguir mayúsculas");
    }

    private static void CheckNotificationCenterOrder()
    {
        var center = new InAppNotificationCenter();
        var first = NoticeFor("first", "First");
        var second = NoticeFor("second", "Second");
        center.Enqueue(first, NoticeClock);
        center.Enqueue(second, NoticeClock);
        Check(ReferenceEquals(center.Pump(NoticeClock, true), first), "El primer aviso encolado se muestra primero");
        Check(ReferenceEquals(center.Pump(NoticeClock + TimeSpan.FromSeconds(5), true), first), "Un aviso se mantiene hasta cumplirse su tiempo");
        Check(center.Pump(NoticeClock + first.Hold, true) is null, "Al cumplirse su tiempo el aviso se retira");
        Check(center.Pump(NoticeClock + first.Hold + TimeSpan.FromMilliseconds(100), true) is null, "Entre dos avisos queda una pausa breve");
        Check(ReferenceEquals(center.Pump(NoticeClock + first.Hold + InAppNotificationCenter.Gap + TimeSpan.FromMilliseconds(10), true), second),
            "El aviso siguiente sale después de la pausa");

        // a waiting notice with the same key is replaced, not stacked
        var later = NoticeClock + TimeSpan.FromSeconds(30);
        center.Enqueue(NoticeFor("repeat", "Old text"), later);
        center.Enqueue(NoticeFor("repeat", "New text"), later);
        Check(center.Pending == 1, "Un aviso con la misma clave sustituye al que espera");
        center.Pump(later, true);   // the card on screen expires here; the next one waits its pause
        var repeated = center.Pump(later + InAppNotificationCenter.Gap + TimeSpan.FromMilliseconds(10), true);
        Check(repeated is not null && repeated.Title == "New text", "Se muestra el texto más reciente de una clave repetida");
    }

    private static void CheckNotificationCenterWaitsWhenHidden()
    {
        var center = new InAppNotificationCenter();
        var card = NoticeFor("card", "Card");
        var later = NoticeFor("later", "Later");
        center.Enqueue(card, NoticeClock);
        center.Enqueue(later, NoticeClock);
        Check(ReferenceEquals(center.Pump(NoticeClock, true), card), "El aviso en pantalla es el primero de la cola");
        Check(center.Pump(NoticeClock + TimeSpan.FromSeconds(1), false) is null && center.Pending == 2,
            "Un menú o una pantalla encima retiran el aviso y lo dejan esperando");
        Check(ReferenceEquals(center.Pump(NoticeClock + TimeSpan.FromSeconds(2), true), card),
            "Cuando la ventana vuelve a poder mostrarlo, el aviso retenido sale primero");
    }

    private static void CheckNotificationCenterExpiresAndTakesBalloons()
    {
        var center = new InAppNotificationCenter();
        center.Enqueue(NoticeFor("old", "Old"), NoticeClock);
        Check(center.Pump(NoticeClock + InAppNotificationCenter.QueueLifetime + TimeSpan.FromMinutes(1), true) is null && center.Pending == 0,
            "Un aviso que nadie vio caduca y no aparece tiempo después");

        var card = new InAppNotification("session:1", InAppNotificationKind.Session, "Synthetic game", null, 7, 5040, 162000);
        var line = NoticeFor("line", "Line");
        center.Enqueue(card, NoticeClock);
        center.Enqueue(line, NoticeClock);
        var taken = center.TakeQueued(item => item.Kind == InAppNotificationKind.Session, NoticeClock);
        Check(taken.Count == 1 && ReferenceEquals(taken[0], card) && center.Pending == 1,
            "Sin ventana visible, solo las tarjetas de sesión pasan a globo y los demás avisos se conservan");
    }

    private static void CheckSessionCardRules()
    {
        Check(!GameSessionNotifications.ShouldConsider(SummaryFor("short", 9)) && GameSessionNotifications.ShouldConsider(SummaryFor("ten", 10)),
            "Solo tiene tarjeta una sesión de al menos 10 s");
        var card = GameSessionNotifications.BuildCard(SummaryFor("launch-42", 5040, 162000));
        Check(card.Kind == InAppNotificationKind.Session && card.Key == "session:launch-42" && card.DurationSeconds == 5040
            && card.TotalSeconds == 162000 && card.GameId == 7 && card.Hold == TimeSpan.FromSeconds(8),
            "La tarjeta conserva la duración, el total, el juego y su tiempo en pantalla");
        var withoutTotal = GameSessionNotifications.BuildCard(UnpersistedSummary());
        Check(withoutTotal.TotalSeconds is null, "Una sesión que la tienda ya cuenta no muestra total");
    }

    private static GameSessionSummary UnpersistedSummary() =>
        new("launch-steam", 9, "profile-a", "Provider game", 1200, null, Persisted: false);

    private static async Task CheckNotificationChoicesArePerProfileAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var first = await library.Store.GetActiveLocalProfileIdAsync();
        var second = (await library.Store.CreateLocalProfileAsync("Second profile")).Id;
        Check(await library.ScalarAsync("PRAGMA user_version") >= 30, "Una base nueva llega a la versión 30 del esquema");

        await library.Store.SetPreferenceAsync(NotificationPreferences.Sound, "false");
        Check(await library.Store.GetPreferenceAsync(NotificationPreferences.Sound) == "false", "El perfil activo guarda su propio aviso");
        Check(await library.Store.GetLocalProfilePreferenceAsync(second, NotificationPreferences.Sound) is null,
            "Un perfil nuevo no hereda el cambio de otro perfil");
        await library.Store.SwitchLocalProfileAsync(second);
        Check(await library.Store.GetPreferenceAsync(NotificationPreferences.Sound) is null,
            "Al cambiar de perfil se lee la elección del nuevo perfil (sin valor: activado)");
        Check(await library.Store.GetLocalProfilePreferenceAsync(first, NotificationPreferences.Sound) == "false",
            "La elección del perfil original se conserva al cambiar");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM Preferences WHERE Key LIKE 'notifications.%'") == 0,
            "Las elecciones de avisos no se guardan como preferencias compartidas");
    }

    private static async Task CheckMigrationMovesSharedNotificationChoicesAsync()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE LocalProfiles (Id TEXT PRIMARY KEY, Name TEXT NOT NULL);
                CREATE TABLE ProfilePreferences (ProfileId TEXT NOT NULL, Key TEXT NOT NULL, Value TEXT NOT NULL, PRIMARY KEY(ProfileId,Key));
                CREATE TABLE Preferences (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                INSERT INTO LocalProfiles VALUES ('ana','Ana'), ('bea','Bea');
                INSERT INTO ProfilePreferences VALUES ('ana','notifications.sound','true');
                INSERT INTO Preferences VALUES ('notifications.reconnect','false'), ('notifications.sound','false'), ('profile.displayName','Ana');
                """;
            await create.ExecuteNonQueryAsync();
        }
        using (var transaction = connection.BeginTransaction())
        {
            await DatabaseMigrations.MoveNotificationPreferencesToProfilesAsync(connection, transaction, CancellationToken.None);
            transaction.Commit();
        }
        Check(ReadText(connection, "SELECT Value FROM ProfilePreferences WHERE ProfileId='ana' AND Key='notifications.sound'") == "true",
            "La migración respeta la elección que un perfil ya tenía");
        Check(ReadText(connection, "SELECT Value FROM ProfilePreferences WHERE ProfileId='ana' AND Key='notifications.reconnect'") == "false",
            "La migración copia el valor compartido a cada perfil existente");
        Check(ReadText(connection, "SELECT Value FROM ProfilePreferences WHERE ProfileId='bea' AND Key='notifications.sound'") == "false",
            "El segundo perfil recibe el valor compartido");
        Check(ReadText(connection, "SELECT COUNT(*) FROM Preferences WHERE Key LIKE 'notifications.%'") == "0",
            "La migración quita las filas compartidas de avisos");
        Check(ReadText(connection, "SELECT Value FROM Preferences WHERE Key='profile.displayName'") == "Ana",
            "La migración no toca otras preferencias compartidas");
    }

    private static string ReadText(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    // The card follows the choice of the profile that started the game, not of the profile active when it ends
    private static async Task CheckSessionCardFollowsLaunchingProfileAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var launcher = new GameLaunchService(library.Store);
        var center = new InAppNotificationCenter();
        var notifications = new GameSessionNotifications(library.Store, launcher, center);
        notifications.Attach();
        try
        {
            var first = await library.Store.GetActiveLocalProfileIdAsync();
            var second = (await library.Store.CreateLocalProfileAsync("Launching profile")).Id;
            await library.Store.SetProfilePreferenceAsync(first, NotificationPreferences.SessionSummary, "false");
            var game = await AddSessionFixtureAsync(library, "--session-fixture 11000", "Summary fixture");

            await launcher.LaunchAsync(game, game.Copies.Single(), profileId: first);
            await launcher.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(40));
            await Task.Delay(1200);
            Check(center.Pending == 0 && center.Current is null, "Un perfil con el resumen apagado no recibe tarjeta, aunque sea el activo");

            await launcher.LaunchAsync(game, game.Copies.Single(), profileId: second);
            await launcher.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(40));
            await WaitUntilAsync(() => Task.FromResult(center.Pending == 1), TimeSpan.FromSeconds(5));
            var shown = center.Pump(DateTimeOffset.UtcNow, true);
            Check(shown is { Kind: InAppNotificationKind.Session, GameId: { } } && shown.DurationSeconds >= GameSessionNotifications.MinimumSeconds,
                "El perfil que jugó con el resumen encendido recibe la tarjeta de su sesión");
            var total = await library.Store.GetGamePlaytimeForProfileAsync(game.Id, second);
            Check(shown is not null && shown.TotalSeconds == total && total == shown.DurationSeconds,
                "El total de la tarjeta coincide con el tiempo que el perfil ve en la ficha del juego");
        }
        finally { notifications.Detach(); }
    }

    private static void PumpDispatcherFor(TimeSpan duration)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
    }

    // "--notifications-ui <png>": a session card and a notice drawn with LauncherLess's theme, saved as a picture for review
    private static int RunNotificationUiChecks(string outputPath)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            LocalizationService.SetLanguage("es-ES");
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

            var sessionCenter = new InAppNotificationCenter();
            var noticeCenter = new InAppNotificationCenter();
            // tall on purpose: a card that let its picture decide its size would grow to fill all of this height
            var canvas = new Grid { Width = 900, Height = 1100 };
            canvas.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
            var sessionHost = new InAppNotificationHost(sessionCenter, 24, () => true, _ => null, () => false, () => false, () => { });
            var noticeHost = new InAppNotificationHost(noticeCenter, 190, () => true, _ => null, () => false, () => false, () => { });
            canvas.Children.Add(sessionHost);
            canvas.Children.Add(noticeHost);

            // a game whose only artwork is a portrait cover (600 x 900), as Steam's library_600x900: the card must stay a card
            var coverPath = Path.Combine(Path.GetTempPath(), "launcherless-check-cover-" + Guid.NewGuid().ToString("N") + ".png");
            var coverVisual = new DrawingVisual();
            using (var context = coverVisual.RenderOpen()) context.DrawRectangle(Brushes.SteelBlue, null, new Rect(0, 0, 600, 900));
            var coverBitmap = new RenderTargetBitmap(600, 900, 96, 96, PixelFormats.Pbgra32);
            coverBitmap.Render(coverVisual);
            var coverEncoder = new PngBitmapEncoder();
            coverEncoder.Frames.Add(BitmapFrame.Create(coverBitmap));
            using (var coverStream = File.Create(coverPath)) coverEncoder.Save(coverStream);
            var portraitGame = new Game(1, "Portrait cover game", "Windows", "", "", "", coverPath, "", false, false, 0, null, "");
            var artCenter = new InAppNotificationCenter();
            var artHost = new InAppNotificationHost(artCenter, 290, () => true, id => id == 1 ? portraitGame : null, () => false, () => false, () => { });
            canvas.Children.Add(artHost);
            artCenter.Enqueue(new InAppNotification("ui-art", InAppNotificationKind.Session, portraitGame.Title, null, 1, 2700, 162000) { Hold = TimeSpan.FromMinutes(5) }, DateTimeOffset.UtcNow);
            artCenter.Pump(DateTimeOffset.UtcNow, true);
            sessionCenter.Enqueue(new InAppNotification("ui-session", InAppNotificationKind.Session, "Synthetic game", null, null, 5040, 162000) { Hold = TimeSpan.FromMinutes(5) }, DateTimeOffset.UtcNow);
            noticeCenter.Enqueue(new InAppNotification("ui-warning", InAppNotificationKind.Notice, "Jugando ahora", "Synthetic game. Abre el menú rápido para volver al juego o cerrarlo.") { Hold = TimeSpan.FromMinutes(5) }, DateTimeOffset.UtcNow);
            // in the app the window's timer moves the queue on; here the check does it once, and each host draws what it holds
            sessionCenter.Pump(DateTimeOffset.UtcNow, true);
            noticeCenter.Pump(DateTimeOffset.UtcNow, true);

            var window = new Window { Content = canvas, SizeToContent = SizeToContent.WidthAndHeight, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Left = -20000, Top = -20000 };
            window.Show();
            PumpDispatcherFor(TimeSpan.FromMilliseconds(1200));
            window.UpdateLayout();
            Check(artHost.ActualHeight is > 60 and < 220 && sessionHost.ActualHeight is > 60 and < 220,
                $"Una portada vertical no estira la tarjeta de sesión (alto con arte {artHost.ActualHeight:0}, sin arte {sessionHost.ActualHeight:0})");
            try { File.Delete(coverPath); } catch (IOException) { }
            var bitmap = new RenderTargetBitmap((int)canvas.ActualWidth, (int)canvas.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(outputPath)) encoder.Save(stream);
            window.Close();
            Console.WriteLine($"PASS: notification cards drawn to {outputPath}");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app.Shutdown(); }
    }
}
