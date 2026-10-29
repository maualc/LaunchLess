using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.IO;

internal static partial class Program
{
    private static async Task RunLibraryPresentationChecksAsync()
    {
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
            INSERT INTO Collections(Id,Name) VALUES(1,'A, B');
            """);
        await library.Store.SaveGameDetailsAsync(new(1,"Edited","Windows","co-op",true,false,[1],["Another"]));
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam' AND ExternalId='100' AND LaunchTarget='steam://run/100';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1, "Editar datos remotos conserva la identidad sin crear copias locales");
        var categories = await library.Store.GetSidebarCollectionsAsync();
        Check(categories.Count == 2 && categories.Single(item => item.Name == "A, B").GameIds.Contains(1), "Categorías usan IDs y conservan comas en sus nombres");
        var root = Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "Uninstall Fixture"); Directory.CreateDirectory(root);
        var executable = Path.Combine(root,"uninstall.exe"); await File.WriteAllTextAsync(executable,"fixture - never execute");
        var environment = new UninstallFixtureEnvironment(root, executable); var runner = new UninstallFixtureRunner();
        var service = new GameUninstallService(library.Store, environment, runner);
        var steam = new GameCopy(1,1,"Steam","100","steam://run/100","","",0,null);
        Check((await service.GetCapabilityAsync(steam)).Available, "Steam usa instalación por AppID y protocolo verificado");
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
    }
    private sealed class UninstallFixtureEnvironment(string root, string executable) : IUninstallEnvironment
    {
        public bool Running { get; set; }
        public IReadOnlyList<RegisteredGameUninstaller> Entries { get; set; } = [new(root, '"' + executable + "\" /uninstall \"two words\"")];
        public IReadOnlyDictionary<string,string> SteamInstallations() => new Dictionary<string,string> { ["100"] = root };
        public IReadOnlyList<RegisteredGameUninstaller> RegisteredUninstallers() => Entries;
        public bool IsRunning(string directory) => Running;
        public bool SteamProtocolAvailable() => true;
    }
    private sealed class UninstallFixtureRunner : IUninstallRunner
    {
        public int Count { get; private set; }
        public int? ExitCode { get; set; }
        public Task<UninstallLaunchResult> RunAsync(UninstallCapability capability, CancellationToken ct) { ct.ThrowIfCancellationRequested(); Count++; return Task.FromResult(new UninstallLaunchResult(true,ExitCode)); }
    }
}
