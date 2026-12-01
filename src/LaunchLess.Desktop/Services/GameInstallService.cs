using LaunchLess.Desktop.Models;
using System.Diagnostics;
using System.Globalization;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.Desktop.Services;

public sealed record GameInstallCapability(bool Available, string Label, string Reason, Uri? Target, bool IsInstallRequest,
    bool OpensStorePage = false, string ActionId = "unavailable", string Destination = "none", string? RequiredFile = null,
    string? MissingClientStore = null);

public sealed record LibraryCoverAction(string Kind, string Label, Uri? Target = null, string? Provider = null,
    string? MissingClientStore = null);

public interface IGameInstallEnvironment
{
    bool IsProtocolAvailable(string scheme);
}

public interface IGameInstallRunner
{
    Task OpenAsync(Uri target, CancellationToken cancellationToken = default);
}

public sealed class GameInstallService(IGameInstallEnvironment? environment = null, IGameInstallRunner? runner = null, DownloadQueueManager? downloads = null)
{
    private readonly IGameInstallEnvironment _environment = environment ?? new WindowsGameInstallEnvironment();
    private readonly IGameInstallRunner _runner = runner ?? new WindowsGameInstallRunner();

    public LibraryCoverAction GetLibraryCoverAction(GameCopy copy, string title)
    {
        if (copy.Store is "Equipo" or "Emulador") return new("edit", "Edit game source");
        if (Game.IsPluginStore(copy.Store))
        {
            if (Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var pluginUri) && pluginUri.Scheme == Uri.UriSchemeHttps)
                return new("external", "Open game page", pluginUri, Provider: copy.Store);
            return new("edit", "Edit game source", Provider: copy.Store);
        }
        var managedStore = copy.Store is "Epic" or "GOG" or "Amazon";
        var managedIdentity = !string.IsNullOrWhiteSpace(copy.ExternalId) && (copy.Store != "Epic"
            || (string.IsNullOrWhiteSpace(copy.ManagedBy) && !string.IsNullOrWhiteSpace(copy.ProviderNamespace) && !string.IsNullOrWhiteSpace(copy.CatalogItemId)));
        if (managedStore && managedIdentity && copy.OwnershipStatus == "CurrentAccount" && downloads is not null)
            return new("managed", "Download with LaunchLess");
        if (managedStore && managedIdentity && copy.OwnershipStatus is "Disconnected" or "Local")
            return new("reconnect", "Reconnect account");

        if (copy.Store == "Steam" && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
        {
            if (!OwnershipCannotBeInstalled(copy.OwnershipStatus))
            {
                if (_environment.IsProtocolAvailable("steam"))
                    return new("external", "Install in Steam", new Uri($"steam://install/{appId}"), Provider: "Steam");
                return new("external", "Open game in Steam", new Uri($"https://store.steampowered.com/app/{appId}/"), Provider: "Steam", MissingClientStore: "Steam");
            }
            return new("external", "Open game in Steam", new Uri($"https://store.steampowered.com/app/{appId}/"), Provider: "Steam");
        }

        if (copy.Store == "GOG" && !string.IsNullOrWhiteSpace(copy.ExternalId) && Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var gog)
            && gog.Scheme == "goggalaxy" && gog.Host == "opengameview" && string.IsNullOrEmpty(gog.Query) && string.IsNullOrEmpty(gog.Fragment)
            && string.Equals(Uri.UnescapeDataString(gog.AbsolutePath.Trim('/')), copy.ExternalId, StringComparison.Ordinal)
            && _environment.IsProtocolAvailable("goggalaxy"))
            return new("external", "Open game in GOG Galaxy", gog);

        var provider = copy.Store == "Epic" && !string.IsNullOrWhiteSpace(copy.ManagedBy) ? copy.ManagedBy : copy.Store;
        if (provider == "Amazon") return new("client", "Open platform library", new Uri("https://gaming.amazon.com/"), provider);
        if (provider == "Rockstar")
            return new("client", "Open platform library", Provider: "Rockstar",
                MissingClientStore: AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher() is null ? "Rockstar" : null);

        if (ClientInstallTarget(copy) is { } client)
        {
            if (!OwnershipCannotBeInstalled(copy.OwnershipStatus) && _environment.IsProtocolAvailable(client.Target.Scheme))
                return new("external", client.Label, client.Target, Provider: provider);
            var missing = !OwnershipCannotBeInstalled(copy.OwnershipStatus) && !_environment.IsProtocolAvailable(client.Target.Scheme)
                ? copy.Store : null;
            return new("client", "Open platform library", Provider: provider, MissingClientStore: missing);
        }
        var epicClientMissing = copy.Store == "Epic" && copy.OwnershipStatus == "CurrentAccount"
            && !_environment.IsProtocolAvailable("com.epicgames.launcher");
        var query = Uri.EscapeDataString(title);
        var search = provider switch
        {
            "Steam" => $"https://store.steampowered.com/search/?term={query}",
            "Epic" => $"https://store.epicgames.com/en-US/browse?q={query}",
            "GOG" => $"https://www.gog.com/en/games?query={query}",
            "Ubisoft" or "Ubisoft Connect" => $"https://store.ubisoft.com/us/search?q={query}",
            "Xbox" => $"https://www.xbox.com/games/browse?q={query}",
            "Itch" or "itch.io" => $"https://itch.io/search?q={query}",
            _ => null
        };
        return search is not null
            ? new("external", "Search for game", new Uri(search), Provider: provider, MissingClientStore: epicClientMissing ? "Epic" : null)
            : new("client", "Open platform library", Provider: provider, MissingClientStore: epicClientMissing ? "Epic" : null);
    }

    public Task OpenLibraryCoverTargetAsync(LibraryCoverAction action, CancellationToken cancellationToken = default)
    {
        if (action.Target is null) throw new InvalidOperationException("The game does not have an available destination.");
        return _runner.OpenAsync(action.Target, cancellationToken);
    }

    public GameInstallCapability GetActionCapability(GameCopy copy)
    {
        if (copy.IsRetired) return Unavailable("Copia retirada", "Restaura esta copia desde Organizar juegos para volver a usarla.");
        if (copy.IsInstalled)
        {
            if (copy.IsManagedInstallation)
                return new(true, "Jugar", "", null, false, ActionId: "launch.managed", Destination: "LaunchLess");
            if (copy.Store == "Steam")
            {
                if (!uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
                    return Unavailable("Jugar", "El identificador de Steam no es válido. Actualiza la biblioteca.");
                return _environment.IsProtocolAvailable("steam")
                    ? new(true, "Jugar", "", new Uri($"steam://rungameid/{appId}"), false, ActionId: "launch.client", Destination: "Steam")
                    : Unavailable("Jugar", "Instala o abre el cliente oficial de Steam para iniciar este juego.", missingClientStore: "Steam");
            }
            if (copy.Store == "Epic")
            {
                if (!Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var epicUri) || epicUri.Scheme != "com.epicgames.launcher")
                    return Unavailable("Jugar", "La dirección de inicio de Epic no es válida. Actualiza la biblioteca.");
                return _environment.IsProtocolAvailable("com.epicgames.launcher")
                    ? new(true, "Jugar", "", epicUri, false, ActionId: "launch.client", Destination: "Epic Games")
                    : Unavailable("Jugar", "Instala o abre el cliente oficial de Epic Games para iniciar este juego.", missingClientStore: "Epic");
            }
            if (copy.Store == "GOG" && File.Exists(copy.LaunchTarget))
                return new(true, "Jugar", "", null, false, ActionId: "launch.local", Destination: "GOG", RequiredFile: copy.LaunchTarget);
            if (copy.Store == "GOG" && Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var gogUri)
                && gogUri.Scheme == "goggalaxy")
            {
                return _environment.IsProtocolAvailable("goggalaxy")
                    ? new(true, "Abrir GOG", "", gogUri, false, ActionId: "open.client", Destination: "GOG Galaxy")
                    : Unavailable("Abrir GOG", "Instala o abre el cliente oficial de GOG Galaxy para iniciar este juego.", missingClientStore: "GOG");
            }
            if (copy.Store == "Xbox" && AccountLibraries.XboxInstalledGameScanner.TryExtractAumid(copy.LaunchTarget, out _))
                return new(true, "Jugar", "", null, false, ActionId: "launch.client", Destination: "Xbox");
            if (copy.Store == "Emulador")
            {
                if (!File.Exists(copy.ExternalId)) return Unavailable("Jugar", "No encuentro la ROM. Edita el juego para seleccionar su ubicación actual.", copy.ExternalId);
                if (!File.Exists(copy.LaunchTarget)) return Unavailable("Jugar", "No encuentro el emulador. Edita el juego para actualizar su ruta.", copy.LaunchTarget);
            }
            else if (!File.Exists(copy.LaunchTarget))
                return Unavailable("Jugar", "No encuentro el ejecutable. Edita el juego para actualizar su ruta.", copy.LaunchTarget);
            return new(true, "Jugar", "", null, false, ActionId: "launch.local", Destination: "Windows", RequiredFile: copy.LaunchTarget);
        }

        if (copy.Store == "GOG" && (downloads is null || copy.OwnershipStatus != "CurrentAccount"))
            return new(true, "Abrir tienda", "", new Uri("https://www.gog.com/"), false, true, "open.store", "Web");

        var install = GetCapabilityAsync(copy).GetAwaiter().GetResult();
        if (!install.Available)
            return install with { ActionId = "unavailable", Destination = "none" };
        if (install.OpensStorePage)
            return install with { ActionId = "open.store", Destination = "Web" };
        if (install.IsInstallRequest)
        {
            var managedInstall = install.Target is null && copy.Store is ("Epic" or "GOG" or "Amazon");
            return install with
            {
                ActionId = managedInstall ? "install.managed" : "install.client",
                Destination = managedInstall ? "LaunchLess" : copy.Store
            };
        }
        return install with { ActionId = "open.client", Destination = copy.Store };
    }

    public Task<GameInstallCapability> GetCapabilityAsync(GameCopy copy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (copy.IsRetired) return Task.FromResult(Unavailable("Instalar", "Restaura esta copia desde Organizar juegos para volver a usarla."));
        if (copy.IsInstalled) return Task.FromResult(new GameInstallCapability(true, "Jugar", "", null, false));

        if (copy.Store == "Steam")
        {
            if (!uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
                return Task.FromResult(new GameInstallCapability(false, "Abrir Steam", "El identificador de Steam no es válido. Actualiza la biblioteca.", null, true));
            if (OwnershipCannotBeInstalled(copy.OwnershipStatus))
                return Task.FromResult(new GameInstallCapability(true, "Abrir tienda", "No se ha confirmado que esta copia pertenezca a la cuenta conectada. Consulta la página del juego en Steam.", new Uri($"https://store.steampowered.com/app/{appId}/"), false, true));
            if (!_environment.IsProtocolAvailable("steam"))
                return Task.FromResult(new GameInstallCapability(false, "Abrir Steam", "Instala o abre el cliente oficial de Steam para instalar este juego.", null, true, MissingClientStore: "Steam"));
            return Task.FromResult(new GameInstallCapability(true, "Instalar en Steam", "", new Uri($"steam://install/{appId}"), true));
        }

        if (copy.Store == "Epic")
        {
            if (downloads is not null && copy.OwnershipStatus == "CurrentAccount" && string.IsNullOrWhiteSpace(copy.ManagedBy)
                && !string.IsNullOrWhiteSpace(copy.ProviderNamespace) && !string.IsNullOrWhiteSpace(copy.CatalogItemId))
                return Task.FromResult(new GameInstallCapability(true, "Descargar con LaunchLess", "", null, true));
            if (copy.OwnershipStatus != "CurrentAccount")
                return Task.FromResult(new GameInstallCapability(true, "Abrir tienda", "No se ha confirmado que esta copia pertenezca a la cuenta conectada. Abre la tienda de Epic para revisar el juego.", new Uri("https://store.epicgames.com/"), false, true));
            if (!_environment.IsProtocolAvailable("com.epicgames.launcher"))
                return Task.FromResult(new GameInstallCapability(false, "Abrir Epic", "Instala o abre Epic Games Launcher para instalar este juego.", null, true, MissingClientStore: "Epic"));

            if (!string.IsNullOrWhiteSpace(copy.ManagedBy))
                return Task.FromResult(new GameInstallCapability(true, "Abrir Epic", "Esta copia se gestiona mediante " + copy.ManagedBy + ".", null, false));

            if (string.IsNullOrWhiteSpace(copy.ProviderNamespace) || string.IsNullOrWhiteSpace(copy.CatalogItemId)
                || string.IsNullOrWhiteSpace(copy.ArtifactId))
                return Task.FromResult(new GameInstallCapability(true, "Abrir Epic", "No hay identificadores suficientes para abrir directamente la instalación del juego.", null, false));

            var identity = Uri.EscapeDataString($"{copy.ProviderNamespace}:{copy.CatalogItemId}:{copy.ArtifactId}");
            var uri = new Uri($"com.epicgames.launcher://apps/{identity}?action=installer");
            return Task.FromResult(new GameInstallCapability(true, "Instalar en Epic", "", uri, true));
        }

        if (copy.Store == "GOG" && downloads is not null && copy.OwnershipStatus == "CurrentAccount")
            return Task.FromResult(new GameInstallCapability(true, "Descargar con LaunchLess", "", null, true));

        if (copy.Store == "Amazon" && downloads is not null && copy.OwnershipStatus == "CurrentAccount")
            return Task.FromResult(new GameInstallCapability(true, "Descargar con LaunchLess", "", null, true));

        if (copy.Store == "Xbox")
        {
            var storeId = !string.IsNullOrWhiteSpace(copy.CatalogItemId)
                && copy.CatalogItemId.Length is >= 10 and <= 16
                && copy.CatalogItemId.All(char.IsAsciiLetterOrDigit)
                ? copy.CatalogItemId : null;
            if (storeId is not null)
            {
                var uri = AccountLibraries.XboxInstalledGameScanner.IsXboxAppInstalled()
                    ? new Uri($"ms-xbox-store://pdp/?productId={storeId}")
                    : new Uri($"ms-windows-store://pdp/?productId={storeId}");
                return Task.FromResult(new GameInstallCapability(true, "Instalar en Xbox", "", uri, true));
            }
            if (AccountLibraries.XboxInstalledGameScanner.IsXboxAppInstalled() || _environment.IsProtocolAvailable("xbox"))
                return Task.FromResult(new GameInstallCapability(true, "Abrir Xbox", "", new Uri("xbox://"), true));
            return Task.FromResult(new GameInstallCapability(false, "Abrir Xbox",
                "Instala o abre la aplicación oficial de Xbox para iniciar o instalar el juego.", null, true, MissingClientStore: "Xbox"));
        }

        if (copy.Store == "Itch")
        {
            var gameId = !string.IsNullOrWhiteSpace(copy.ProviderNamespace) && copy.ProviderNamespace.All(char.IsAsciiDigit)
                ? copy.ProviderNamespace
                : copy.ExternalId.StartsWith("itch:", StringComparison.OrdinalIgnoreCase) ? copy.ExternalId["itch:".Length..] : "";
            var clientAvailable = _environment.IsProtocolAvailable("itch") || _environment.IsProtocolAvailable("itchio")
                || AccountLibraries.ItchInstalledGameScanner.FindClient() is not null;
            if (clientAvailable)
            {
                var target = gameId.Length > 0 && gameId.All(char.IsAsciiDigit)
                    ? new Uri($"itch://install?game_id={gameId}")
                    : new Uri("itch://library");
                return Task.FromResult(new GameInstallCapability(true, "Instalar en itch.io", "", target, true));
            }
            return Task.FromResult(new GameInstallCapability(true, "Abrir itch.io",
                "Abre tus compras en itch.io o instala la aplicación oficial de itch.io para instalar el juego.",
                new Uri("https://itch.io/my-purchases"), false, OpensStorePage: true, MissingClientStore: "Itch"));
        }

        if (copy.Store == "Rockstar")
        {
            if (AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher() is not null)
                return Task.FromResult(new GameInstallCapability(true, "Abrir Rockstar Games", "", null, false));
            return Task.FromResult(new GameInstallCapability(false, "Abrir Rockstar Games",
                "Instala o abre Rockstar Games Launcher para iniciar o instalar el juego.", null, true, MissingClientStore: "Rockstar"));
        }

        if (ClientInstallTarget(copy) is { } client)
        {
            if (_environment.IsProtocolAvailable(client.Target.Scheme))
                return Task.FromResult(new GameInstallCapability(true, client.Label, "", client.Target, true));
            var displayName = ExternalClientAvailability.TryGetClientInfo(copy.Store)?.DisplayName ?? copy.DisplayLabel;
            return Task.FromResult(new GameInstallCapability(false, client.Label,
                $"Instala o abre el cliente oficial de {displayName} para iniciar o instalar el juego.", null, true, MissingClientStore: copy.Store));
        }

        return Task.FromResult(new GameInstallCapability(false, "Abrir tienda", "Este origen instala el juego desde su cliente.", null, false));
    }

    // The page of the official client that installs an EA, Ubisoft or Battle.net game, or the client itself when the
    // game has no identity it understands.
    internal static (Uri Target, string Label)? ClientInstallTarget(GameCopy copy)
    {
        switch (copy.Store)
        {
            case "EA" when Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var ea) && ea.Scheme == "origin2":
                return (ea, "Instalar en EA app");
            case "Ubisoft":
                var product = copy.ExternalId.StartsWith("uplay:", StringComparison.Ordinal) ? copy.ExternalId["uplay:".Length..] : "";
                if (product.Length > 0 && product.All(char.IsAsciiDigit))
                    return (new Uri("uplay://install/" + product), "Instalar en Ubisoft Connect");
                return Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uplay) && uplay.Scheme == "uplay"
                    ? (new Uri("uplay://"), "Abrir Ubisoft Connect") : null;
            case "BattleNet":
                var code = copy.ExternalId.StartsWith("bnet:", StringComparison.Ordinal) ? copy.ExternalId["bnet:".Length..] : "";
                if (AccountLibraries.BattleNetCatalog.FindByCode(code) is { IsClassic: false } known)
                    return (new Uri("battlenet://" + known.Code), "Instalar en Battle.net");
                return (new Uri("battlenet://"), "Abrir Battle.net");
            case "Xbox":
                var xboxStoreId = !string.IsNullOrWhiteSpace(copy.CatalogItemId)
                    && copy.CatalogItemId.Length is >= 10 and <= 16
                    && copy.CatalogItemId.All(char.IsAsciiLetterOrDigit)
                    ? copy.CatalogItemId : null;
                return xboxStoreId is not null
                    ? (new Uri($"ms-xbox-store://pdp/?productId={xboxStoreId}"), "Instalar en Xbox")
                    : (new Uri("xbox://"), "Abrir Xbox");
            case "Itch":
                var itchId = !string.IsNullOrWhiteSpace(copy.ProviderNamespace) && copy.ProviderNamespace.All(char.IsAsciiDigit)
                    ? copy.ProviderNamespace
                    : copy.ExternalId.StartsWith("itch:", StringComparison.OrdinalIgnoreCase) ? copy.ExternalId["itch:".Length..] : "";
                return itchId.Length > 0 && itchId.All(char.IsAsciiDigit)
                    ? (new Uri($"itch://install?game_id={itchId}"), "Instalar en itch.io")
                    : (new Uri("itch://library"), "Abrir itch.io");
            default:
                return null;
        }
    }

    public async Task RequestInstallAsync(GameCopy copy, CancellationToken cancellationToken = default)
    {
        var capability = await GetCapabilityAsync(copy, cancellationToken);
        if (!capability.Available) throw new InvalidOperationException(capability.Reason);
        if (capability.IsInstallRequest && capability.Target is null && downloads is not null && (copy.Store is "Epic" or "GOG" or "Amazon"))
        {
            var title = string.IsNullOrWhiteSpace(copy.SourceTitle) ? copy.ExternalId : copy.SourceTitle;
            await downloads.EnqueueAsync(copy, title, DownloadQueueManager.DefaultInstallRoot, LocalizationService.CurrentCode,
                copy.IsInstalled ? "Update" : "Install", ct: cancellationToken);
            return;
        }
        if (!capability.IsInstallRequest || capability.Target is null)
            throw new InvalidOperationException("Esta copia requiere abrir su cliente de tienda.");
        await _runner.OpenAsync(capability.Target, cancellationToken);
    }

    public async Task OpenStorePageAsync(GameCopy copy, CancellationToken cancellationToken = default)
    {
        var capability = GetActionCapability(copy);
        if (!capability.Available || capability.ActionId != "open.store" || capability.Target is null)
            throw new InvalidOperationException(capability.Reason.Length > 0 ? capability.Reason : "Esta copia no tiene una página de tienda disponible.");
        await _runner.OpenAsync(capability.Target, cancellationToken);
    }

    private static GameInstallCapability Unavailable(string label, string reason, string? requiredFile = null, string? missingClientStore = null) =>
        new(false, label, reason, null, false, ActionId: "unavailable", Destination: "none", RequiredFile: requiredFile, MissingClientStore: missingClientStore);

    private static bool OwnershipCannotBeInstalled(string status) => status is "Missing" or "OtherAccount" or "Disconnected";
}

internal sealed class WindowsGameInstallEnvironment : IGameInstallEnvironment
{
    public bool IsProtocolAvailable(string scheme) => ExternalClientAvailability.IsProtocolClientInstalled(scheme);
}

internal sealed class WindowsGameInstallRunner : IGameInstallRunner
{
    public Task OpenAsync(Uri target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Battle.net reads its product codes as written (WoW, Pro); the normalized form lowercases them.
        var address = target.Scheme == "battlenet" ? target.OriginalString : target.AbsoluteUri;
        Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }
}
