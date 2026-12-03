using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using System.IO;
using System.Windows;
using System.Windows.Media;

internal static partial class Program
{
    private static async Task RunLibraryPresentationChecksAsync()
    {
        RunOnStaThread(CheckLibraryCoverRows);
        var now = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);
        var empty = ActivityTimeline.Build([], ActivityPeriod.Year, now, TimeZoneInfo.Utc);
        Check(empty.Count == 52 && empty.All(bar => bar.DurationSeconds == 0 && bar.TopGames.Count == 0), "Actividad vacía conserva los 52 intervalos");
        var daily = ActivityTimeline.Build([
            new(1,"Alpha",new(2026,10,28,23,0,0,TimeSpan.Zero),new(2026,10,29,1,0,0,TimeSpan.Zero),7200),
            new(1,"Alpha",new(2026,10,29,2,0,0,TimeSpan.Zero),null,1800),
            new(2,"Beta",new(2026,10,29,4,0,0,TimeSpan.Zero),null,5400),
            new(3,"Gamma",new(2026,10,29,5,0,0,TimeSpan.Zero),null,900),
            new(4,"Delta",new(2026,10,29,6,0,0,TimeSpan.Zero),null,600),
            new(5,"Future",now.AddHours(1),null,100)
        ], ActivityPeriod.Week, now, TimeZoneInfo.Utc);
        Check(daily.Count == 7 && daily[^2].DurationSeconds == 3600 && daily[^1].DurationSeconds == 12300, "Sesión entre días reparte duración y respeta último tramo activo");
        Check(daily[^1].TopGames.Select(game => game.Title).SequenceEqual(new[] { "Alpha", "Beta", "Gamma" }), "Top tres agrega sesiones por juego y desempata por título");
        Check(ActivityTimeline.Build([], ActivityPeriod.Fortnight, now, TimeZoneInfo.Utc).Count == 14, "Dos semanas muestra catorce días");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time");
        var dst = ActivityTimeline.Build([new(1,"DST",new(2026,10,24,22,0,0,TimeSpan.Zero),new(2026,10,25,23,0,0,TimeSpan.Zero),90000)], ActivityPeriod.Week, now, zone);
        Check(dst.Single(bar => TimeZoneInfo.ConvertTime(bar.StartsAt,zone).Day == 25).DurationSeconds == 90000, "Cambio de hora conserva las 25 horas del día local");
        var weekly = ActivityTimeline.Build([new(1,"Boundary",new(2026,10,25,23,0,0,TimeSpan.Zero),new(2026,10,26,1,0,0,TimeSpan.Zero),7200)], ActivityPeriod.Year, now, TimeZoneInfo.Utc);
        Check(weekly[^2].DurationSeconds == 3600 && weekly[^1].DurationSeconds == 3600, "Sesión entre semanas respeta el lunes local");

        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Remote','Windows','steam://run/100','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100');
            """);
        var profileId = await library.Store.GetActiveLocalProfileIdAsync();
        await library.SqlAsync($"INSERT INTO ProfileCollections(Id,ProfileId,Name) VALUES(1,'{profileId}','A, B');");
        await library.Store.SaveGameDetailsAsync(new(1,"Edited","Windows","co-op",true,false,[1],["Another"]));
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam' AND ExternalId='100' AND LaunchTarget='steam://run/100';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1, "Editar datos remotos conserva la identidad sin crear copias locales");
        var categories = await library.Store.GetSidebarCollectionsAsync();
        Check(categories.Count == 2 && categories.Single(item => item.Name == "A, B").GameIds.Contains(1), "Categorías usan IDs y conservan comas en sus nombres");
        await library.Store.CreateCollectionAsync("  Sidebar category  ");
        var created = (await library.Store.GetSidebarCollectionsAsync()).Single(item => item.Name == "Sidebar category");
        Check(created.GameIds.Count == 0, "Crear una categoría sin juegos la conserva en la biblioteca");
        try { await library.Store.CreateCollectionAsync("sidebar CATEGORY"); throw new Exception("Se aceptó una categoría duplicada"); }
        catch (InvalidOperationException) { Check((await library.Store.GetSidebarCollectionsAsync()).Count == 3, "Duplicados sin distinguir mayúsculas no crean categorías extra"); }
        foreach (var invalid in new[] { "   ", new string('x', 81), LibraryStore.AllCollectionsId, "__hidden__" })
        {
            try { await library.Store.CreateCollectionAsync(invalid); throw new Exception("Se aceptó un nombre de categoría inválido"); }
            catch (ArgumentException) { Check(true, "Rechaza nombres vacíos, excesivos y reservados"); }
        }
        await library.Store.SaveGameDetailsAsync(new(1,"Edited","Windows","co-op",true,false,[1, created.Id],["Another"]));
        Check((await library.Store.GetSidebarCollectionsAsync()).Single(item => item.Id == created.Id).GameIds.Contains(1), "El editor puede asignar juegos a la categoría creada conservando las anteriores");
        await library.Store.SetGameCollectionMembershipAsync(1, created.Id, true);
        await library.Store.SetGameCollectionMembershipAsync(1, created.Id, false);
        var memberships = await library.Store.GetSidebarCollectionsAsync();
        Check(!memberships.Single(item => item.Id == created.Id).GameIds.Contains(1) && memberships.Single(item => item.Id == 1).GameIds.Contains(1),
            "Quitar una categoría conserva las demás membresías y añadir es idempotente");
        try { await library.Store.SetGameCollectionMembershipAsync(1, long.MaxValue, true); throw new Exception("Se aceptó una categoría eliminada"); }
        catch (InvalidOperationException) { Check(true, "Una categoría ausente no crea vínculos huérfanos"); }
        await library.Store.SetGameCollectionMembershipAsync(1, created.Id, true);
        await library.Store.RenameCollectionAsync(created.Id, "Renamed category");
        var renamed = (await library.Store.GetSidebarCollectionsAsync()).Single(item => item.Id == created.Id);
        Check(renamed.Name == "Renamed category" && renamed.GameIds.Contains(1), "Renombrar conserva el ID y los juegos de la categoría");
        try { await library.Store.RenameCollectionAsync(created.Id, "a, b"); throw new Exception("Se aceptó un nombre duplicado al renombrar"); }
        catch (InvalidOperationException) { Check((await library.Store.GetSidebarCollectionsAsync()).Single(item => item.Id == created.Id).Name == "Renamed category", "Renombrar rechaza duplicados sin alterar la categoría"); }
        await library.Store.DeleteCollectionAsync(created.Id);
        Check((await library.Store.GetSidebarCollectionsAsync()).All(item => item.Id != created.Id)
            && (await library.Store.GetSidebarCollectionsAsync()).Single(item => item.Id == 1).GameIds.Contains(1)
            && await library.ScalarAsync("SELECT COUNT(*) FROM Games WHERE Id=1;") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE GameId=1;") == 1,
            "Eliminar la categoría conserva juegos, copias y las demás categorías");
        var root = Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "Uninstall Fixture"); Directory.CreateDirectory(root);
        var executable = Path.Combine(root,"uninstall.exe"); await File.WriteAllTextAsync(executable,"fixture - never execute");
        var environment = new UninstallFixtureEnvironment(root, executable); var runner = new UninstallFixtureRunner();
        var service = new GameUninstallService(library.Store, environment, runner);
        var steam = new GameCopy(1,1,"Steam","100","steam://run/100","","",0,null);
        Check((await service.GetCapabilityAsync(steam)).Available, "Steam usa instalación por AppID y protocolo verificado");
        environment.SteamProtocol = false;
        var missingSteamUninstall = await service.GetCapabilityAsync(steam);
        Check(!missingSteamUninstall.Available && missingSteamUninstall.MissingClientStore == "Steam",
            "Desinstalar una copia Steam sin cliente expone MissingClientStore para advertir al usuario");
        environment.SteamProtocol = true;
        environment.Running = true;
        Check(!(await service.GetCapabilityAsync(steam)).Available, "Desinstalación rechaza una copia en ejecución"); environment.Running = false;
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { await service.UninstallAsync(steam,cancellation.Token); throw new Exception("Cancelación ignorada"); }
            catch (OperationCanceledException) { Check(runner.Count == 0,"Cancelar no ejecuta ningún desinstalador"); }
        }
        var requested = await service.UninstallAsync(steam);
        Check(requested.Requested && requested.ExitCode is null && runner.Count == 1, "Una solicitud Steam no se anuncia como desinstalación terminada");
        var local = steam with { Store="Equipo", LaunchTarget=executable, WorkingDirectory=root };
        var capability = await service.GetCapabilityAsync(local);
        Check(capability.Available && capability.Executable == executable && capability.Arguments!.SequenceEqual(new[] { "/uninstall", "two words" }), "Desinstalador registrado conserva argumentos sin shell");
        environment.Entries = [new(root, "msiexec.exe /I{12345678-1234-1234-1234-123456789abc}")];
        var msi = await service.GetCapabilityAsync(local);
        Check(msi.Available && msi.Arguments!.SequenceEqual(new[] { "/x", "{12345678-1234-1234-1234-123456789abc}" }), "Windows Installer identifica el producto y solicita desinstalación con interfaz nativa");
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        environment.Entries = [new(root, '\"' + shell + "\" /c echo should-never-run")];
        Check(!(await service.GetCapabilityAsync(local)).Available, "Los intérpretes registrados no se ejecutan como desinstaladores");
        environment.Entries = [];
        Check(!(await service.GetCapabilityAsync(local)).Available && !(await service.GetCapabilityAsync(local with { Store="Emulador" })).Available, "Portable y ROM sin desinstalador quedan deshabilitados");
        environment.Entries = [new(root + "-other", '"' + executable + '"')];
        Check(!(await service.GetCapabilityAsync(local)).Available, "Una ubicación parecida no identifica la misma instalación");
        environment.Entries = [new(root, '"' + executable + '"')]; runner.ExitCode = 5;
        Check((await service.UninstallAsync(local)).ExitCode == 5, "El fallo del proceso se transmite sin fingir éxito");
        try { await library.Store.SaveGameDetailsAsync(new(1,"Wrong","Windows","",false,false,[],[],[new(1,executable,"",root,"")])); throw new Exception("Se editó una copia remota como local"); }
        catch (InvalidOperationException) { Check((await library.Store.GetGamesAsync("","all","Todas las colecciones")).Single().Title == "Edited", "Validación de copia remota revierte la transacción completa"); }
        var steamRoot = Path.Combine(root,"Steam"); var apps = Path.Combine(steamRoot,"steamapps"); Directory.CreateDirectory(Path.Combine(apps,"common","Fixture"));
        await File.WriteAllTextAsync(Path.Combine(apps,"appmanifest_100.acf"),"\"AppState\" { \"StateFlags\" \"4\" \"appid\" \"100\" \"installdir\" \"Fixture\" }");
        await File.WriteAllTextAsync(Path.Combine(apps,"appmanifest_200.acf"),"\"AppState\" { \"StateFlags\" \"4\" \"appid\" \"200\" \"installdir\" \"..\" }");
        var installations = SteamInstallationScanner.Scan(steamRoot);
        Check(installations.ContainsKey("100") && !installations.ContainsKey("200"), "Escáner Steam identifica manifiestos y rechaza rutas que escapan de common");

        // User-added game deletion rules
        var romFile = Path.Combine(root, "retro.sfc");
        await File.WriteAllTextAsync(romFile, "rom-fixture");
        var manualGameId = await library.Store.SaveGameAsync(new GameDraft("Manual Windows", "Windows", executable, "", root, null, "indie", "A, B"));
        var emuGameId = await library.Store.SaveGameAsync(new GameDraft("Manual Retro", "SNES", executable, "{rom}", root, null, "retro", "", IsEmulated: true, RomPath: romFile));
        var loadedGames = await library.Store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var loadedRemote = loadedGames.Single(game => game.Id == 1);
        var loadedManual = loadedGames.Single(game => game.Id == manualGameId);
        var loadedEmu = loadedGames.Single(game => game.Id == emuGameId);
        Check(!loadedRemote.IsUserAdded && loadedManual.IsUserAdded && loadedEmu.IsUserAdded,
            "Solo los juegos con copias Equipo o Emulador se identifican como añadidos por el usuario");
        try { await library.Store.DeleteUserAddedGameAsync(loadedRemote.Id); throw new Exception("Se eliminó un juego de tienda"); }
        catch (InvalidOperationException) { Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games WHERE Id=1;") == 1, "No se puede eliminar un juego de tienda"); }

        await library.SqlAsync($"""
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,DurationSeconds,State,ProfileId)
            VALUES({manualGameId},{loadedManual.Copies.Single().Id},'2026-01-02T10:00:00Z',60,'Running','{profileId}');
            """);
        try { await library.Store.DeleteUserAddedGameAsync(manualGameId); throw new Exception("Se eliminó un juego con sesión activa"); }
        catch (InvalidOperationException) { Check(await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={manualGameId};") == 1, "No se puede eliminar un juego en ejecución"); }

        await library.SqlAsync($"UPDATE PlaySessions SET State='Finished',EndedAtUtc='2026-01-02T10:01:00Z' WHERE GameId={manualGameId};");
        var overrideKey = ControllerLibraryService.OverrideKey(loadedManual.Copies.Single());
        await library.Store.SetPreferenceAsync(overrideKey, "Full");
        await library.Store.DeleteUserAddedGameAsync(manualGameId);
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={manualGameId};") == 0
            && await library.ScalarAsync($"SELECT COUNT(*) FROM GameCopies WHERE GameId={manualGameId};") == 0
            && await library.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE GameId={manualGameId};") == 0
            && await library.Store.GetPreferenceAsync(overrideKey) is null
            && File.Exists(executable),
            "Eliminar un juego añadido por el usuario borra la ficha, sesiones y preferencias sin borrar el ejecutable");

        await library.Store.DeleteUserAddedGameAsync(emuGameId);
        Check(await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={emuGameId};") == 0
            && File.Exists(romFile) && File.Exists(executable),
            "Eliminar un juego emulado añadido por el usuario borra la ficha sin borrar el emulador ni la ROM");

        // A game combining a store copy and a local copy is not purely user-added and cannot be deleted
        await library.SqlAsync($"""
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory)
            VALUES(1,'Equipo','{executable.Replace("'", "''")}','{executable.Replace("'", "''")}','{root.Replace("'", "''")}');
            """);
        var mixedGame = (await library.Store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId)).Single(game => game.Id == 1);
        Check(!mixedGame.IsUserAdded, "Un juego que combina copia de tienda y copia local no se trata como solo añadido por el usuario");
        try { await library.Store.DeleteUserAddedGameAsync(1); throw new Exception("Se eliminó un juego combinado con tienda"); }
        catch (InvalidOperationException) { Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games WHERE Id=1;") == 1, "No se puede eliminar un juego combinado con una tienda"); }
    }
    private static void CheckLibraryCoverRows()
    {
        foreach (var (width, minimum, columns, remaining) in new[]
        {
            (1740d, 150d, 10, 9),
            (1900d, 190d, 9, 8),
            (1900d, 190d, 9, 4),
            (1500d, 230d, 6, 1)
        })
        {
            var full = LayoutRow(width, minimum, columns);
            var partial = LayoutRow(width, minimum, remaining);
            var reference = (CoverAspectBorder)full.Children[0];
            Check(partial.Children.Cast<CoverAspectBorder>().All(cover =>
                    Math.Abs(cover.ActualWidth - reference.ActualWidth) < 0.01
                    && Math.Abs(cover.ActualHeight - reference.ActualHeight) < 0.01),
                $"Una fila de {remaining} de {columns} portadas conserva el tamaño de la fila completa");

            Check(Enumerable.Range(0, remaining).All(index =>
                    Math.Abs(VisualTreeHelper.GetOffset(partial.Children[index]).X - VisualTreeHelper.GetOffset(full.Children[index]).X) < 0.01),
                $"Una fila de {remaining} de {columns} portadas se alinea a la izquierda con las columnas de la fila completa");
        }

        static JustifiedCoverPanel LayoutRow(double width, double minimum, int count)
        {
            var panel = new JustifiedCoverPanel { MinimumItemWidth = minimum };
            for (var index = 0; index < count; index++) panel.Children.Add(new CoverAspectBorder());
            panel.Measure(new Size(width, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
            return panel;
        }
    }

    private static void RunOnStaThread(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
            finally
            {
                try { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                catch { }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class UninstallFixtureEnvironment(string root, string executable) : IUninstallEnvironment
    {
        public bool Running { get; set; }
        public bool SteamProtocol { get; set; } = true;
        public IReadOnlyList<RegisteredGameUninstaller> Entries { get; set; } = [new(root, '"' + executable + "\" /uninstall \"two words\"")];
        public IReadOnlyDictionary<string,string> SteamInstallations() => new Dictionary<string,string> { ["100"] = root };
        public IReadOnlyList<RegisteredGameUninstaller> RegisteredUninstallers() => Entries;
        public bool IsRunning(string directory) => Running;
        public bool SteamProtocolAvailable() => SteamProtocol;
    }
    private sealed class UninstallFixtureRunner : IUninstallRunner
    {
        public int Count { get; private set; }
        public int? ExitCode { get; set; }
        public Task<UninstallLaunchResult> RunAsync(UninstallCapability capability, CancellationToken ct) { ct.ThrowIfCancellationRequested(); Count++; return Task.FromResult(new UninstallLaunchResult(true,ExitCode)); }
    }
}
