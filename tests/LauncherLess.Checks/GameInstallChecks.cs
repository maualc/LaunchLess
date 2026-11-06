using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunGameInstallChecksAsync()
    {
        var environment = new FixtureInstallEnvironment(true);
        var runner = new FixtureInstallRunner();
        var service = new GameInstallService(environment, runner);
        var steam = new GameCopy(1, 1, "Steam", "480", "steam://run/480", "", "", 0, null);
        var steamCapability = await service.GetCapabilityAsync(steam);
        Check(steamCapability.Available && steamCapability.IsInstallRequest && steamCapability.Label == "Instalar en Steam"
            && steamCapability.Target?.AbsoluteUri == "steam://install/480",
            "Steam ofrece su acción de instalación protocolaria para un AppID válido");
        await service.RequestInstallAsync(steam);
        Check(runner.Opened?.AbsoluteUri == "steam://install/480", "La solicitud de instalación llega al cliente mediante el ejecutor");

        var unownedSteam = steam with { OwnershipStatus = "Missing" };
        var steamStore = await service.GetCapabilityAsync(unownedSteam);
        Check(steamStore.Available && steamStore.OpensStorePage && !steamStore.IsInstallRequest
            && steamStore.Label == "Abrir tienda" && steamStore.Target?.AbsoluteUri == "https://store.steampowered.com/app/480/",
            "Una copia Steam sin propiedad confirmada conserva la acción de tienda y no ofrece instalar");
        await service.OpenStorePageAsync(unownedSteam);
        Check(runner.Opened?.AbsoluteUri == steamStore.Target?.AbsoluteUri, "La acción de tienda abre su página sin solicitar instalación");

        var epic = new GameCopy(2, 2, "Epic", "artifact", "com.epicgames.launcher://apps/artifact?action=launch", "", "", 0, null,
            ProviderNamespace: "sandbox", CatalogItemId: "catalog", ArtifactId: "artifact", OwnershipStatus: "CurrentAccount");
        var epicCapability = await service.GetCapabilityAsync(epic);
        Check(epicCapability.Available && epicCapability.IsInstallRequest && epicCapability.Label == "Instalar en Epic"
            && epicCapability.Target?.AbsoluteUri == "com.epicgames.launcher://apps/sandbox%3Acatalog%3Aartifact?action=installer",
            "Epic recibe la identidad codificada de la copia y solicita el instalador del juego concreto");
        await service.RequestInstallAsync(epic);
        Check(runner.Opened?.AbsoluteUri == epicCapability.Target?.AbsoluteUri, "El enlace de instalación de Epic llega al cliente registrado");

        var unownedEpic = epic with { OwnershipStatus = "OtherAccount" };
        var epicStore = await service.GetCapabilityAsync(unownedEpic);
        Check(epicStore.Available && epicStore.OpensStorePage && !epicStore.IsInstallRequest
            && epicStore.Label == "Abrir tienda" && epicStore.Target?.AbsoluteUri == "https://store.epicgames.com/",
            "Una copia Epic de otra cuenta abre la tienda y no construye un enlace instalable");

        var incompleteEpic = epic with { ArtifactId = "", ManagedBy = null };
        var fallback = await service.GetCapabilityAsync(incompleteEpic);
        Check(fallback.Available && !fallback.IsInstallRequest && fallback.Label == "Abrir Epic" && fallback.Target is null,
            "Epic conserva la apertura general cuando faltan identificadores de instalación");
        var managedEpic = epic with { ManagedBy = "Ubisoft Connect" };
        Check(!(await service.GetCapabilityAsync(managedEpic)).IsInstallRequest, "Una copia de Epic gestionada por otro cliente evita un enlace de instalación incompatible");

        var noClient = new GameInstallService(new FixtureInstallEnvironment(false), runner);
        Check(!(await noClient.GetCapabilityAsync(steam)).Available, "Steam ausente se detecta antes de intentar abrir la instalación");
        try { await noClient.RequestInstallAsync(steam); throw new Exception("Instalación sin cliente aceptada"); }
        catch (InvalidOperationException) { Check(true, "La falta del cliente devuelve una instrucción recuperable"); }
        var invalidSteam = steam with { ExternalId = "not-an-app-id" };
        Check(!(await service.GetCapabilityAsync(invalidSteam)).Available, "Un AppID inválido no produce una URI instalable");

        var coverSteam = service.GetLibraryCoverAction(steam, "Portal 2");
        Check(coverSteam.Kind == "external" && coverSteam.Target?.AbsoluteUri == "steam://install/480", "La carátula dirige una copia Steam al instalador concreto");
        await service.OpenLibraryCoverTargetAsync(coverSteam);
        Check(runner.Opened?.AbsoluteUri == "steam://install/480", "La acción de carátula abre el destino resuelto");
        var coverSteamWithoutClient = noClient.GetLibraryCoverAction(steam, "Portal 2");
        Check(coverSteamWithoutClient.Target?.AbsoluteUri == "https://store.steampowered.com/app/480/", "Sin cliente Steam se abre la página del juego concreto");
        var disconnectedEpic = epic with { OwnershipStatus = "Disconnected" };
        Check(service.GetLibraryCoverAction(disconnectedEpic, "112 Operator").Kind == "reconnect", "Epic desconectado solicita reconectar sin encolar una descarga");
        Check(service.GetLibraryCoverAction(epic with { OwnershipStatus = "Local" }, "112 Operator").Kind == "reconnect", "Una copia Epic local solicita verificar la cuenta antes de descargar");
        var otherAccountEpic = service.GetLibraryCoverAction(unownedEpic, "112 Operator");
        Check(otherAccountEpic.Kind == "external" && otherAccountEpic.Target?.Host == "store.epicgames.com" && otherAccountEpic.Target.Query.Contains("112%20Operator"), "Una cuenta Epic distinta busca el título sin asumir propiedad");
        var local = steam with { Store = "Equipo" };
        Check(service.GetLibraryCoverAction(local, "Local").Kind == "edit", "Una copia local permite editar su origen");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var api = new LauncherLess.Desktop.Services.Epic.EpicApiClient();
        var sessions = new LauncherLess.Desktop.Services.Epic.EpicSessionManager(api, new LauncherLess.Desktop.Services.Epic.EpicSessionStore(library.Store));
        await using var downloads = new LauncherLess.Desktop.Services.Downloads.DownloadQueueManager(library.Store, sessions);
        var managedService = new GameInstallService(environment, runner, downloads);
        Check(managedService.GetLibraryCoverAction(epic, "112 Operator").Kind == "managed", "Epic con propiedad e identidad verificadas descarga en LauncherLess");
        var gog = epic with { Store = "GOG", ExternalId = "123" };
        Check(managedService.GetLibraryCoverAction(gog, "GOG game").Kind == "managed", "GOG con propiedad confirmada descarga en LauncherLess");
        var amazon = epic with { Store = "Amazon", ExternalId = "123" };
        Check(managedService.GetLibraryCoverAction(amazon, "Amazon game").Kind == "managed", "Amazon con propiedad confirmada descarga en LauncherLess");
        Check(managedService.GetLibraryCoverAction(incompleteEpic with { ProviderNamespace = "" }, "112 Operator").Kind == "external", "Epic sin identidad completa ofrece búsqueda en vez de encolar");
        var gogClient = gog with { OwnershipStatus = "OtherAccount", LaunchTarget = "goggalaxy://openGameView/123" };
        Check(service.GetLibraryCoverAction(gogClient, "GOG game").Target?.Scheme == "goggalaxy", "GOG abre la ficha que coincide con el identificador de la copia");
        var wrongGog = gogClient with { LaunchTarget = "goggalaxy://openGameView/999" };
        Check(service.GetLibraryCoverAction(wrongGog, "GOG game").Target?.Host == "www.gog.com", "Una ficha GOG que no coincide con la copia se sustituye por búsqueda");
        Check(service.GetLibraryCoverAction(steam with { Store = "EA" }, "A & B").Kind == "client", "EA abre el cliente si no hay búsqueda de juego verificada");
        Check(service.GetLibraryCoverAction(steam with { Store = "Ubisoft" }, "A & B").Target?.Host == "store.ubisoft.com", "Ubisoft ofrece búsqueda en su tienda oficial");
        Check(service.GetLibraryCoverAction(steam with { Store = "Rockstar" }, "Game").Kind == "client", "Rockstar ofrece abrir el cliente cuando no hay ficha verificada");
    }

    private sealed class FixtureInstallEnvironment(bool available) : IGameInstallEnvironment
    {
        public bool IsProtocolAvailable(string scheme) => available;
    }

    private sealed class FixtureInstallRunner : IGameInstallRunner
    {
        public Uri? Opened { get; private set; }
        public Task OpenAsync(Uri target, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Opened = target;
            return Task.CompletedTask;
        }
    }
}
