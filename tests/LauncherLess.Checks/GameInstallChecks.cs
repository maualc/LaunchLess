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
