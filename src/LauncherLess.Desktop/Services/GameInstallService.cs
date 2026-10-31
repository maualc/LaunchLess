using LauncherLess.Desktop.Models;
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using LauncherLess.Desktop.Services.Downloads;

namespace LauncherLess.Desktop.Services;

public sealed record GameInstallCapability(bool Available, string Label, string Reason, Uri? Target, bool IsInstallRequest, bool OpensStorePage = false);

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

    public Task<GameInstallCapability> GetCapabilityAsync(GameCopy copy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (copy.IsInstalled) return Task.FromResult(new GameInstallCapability(true, "Jugar", "", null, false));

        if (copy.Store == "Steam")
        {
            if (!uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
                return Task.FromResult(new GameInstallCapability(false, "Abrir Steam", "El identificador de Steam no es válido. Actualiza la biblioteca.", null, true));
            if (OwnershipCannotBeInstalled(copy.OwnershipStatus))
                return Task.FromResult(new GameInstallCapability(true, "Abrir tienda", "No se ha confirmado que esta copia pertenezca a la cuenta conectada. Consulta la página del juego en Steam.", new Uri($"https://store.steampowered.com/app/{appId}/"), false, true));
            if (!_environment.IsProtocolAvailable("steam"))
                return Task.FromResult(new GameInstallCapability(false, "Abrir Steam", "Instala o abre el cliente oficial de Steam para instalar este juego.", null, true));
            return Task.FromResult(new GameInstallCapability(true, "Instalar en Steam", "", new Uri($"steam://install/{appId}"), true));
        }

        if (copy.Store == "Epic")
        {
            if (downloads is not null && copy.OwnershipStatus == "CurrentAccount" && string.IsNullOrWhiteSpace(copy.ManagedBy)
                && !string.IsNullOrWhiteSpace(copy.ProviderNamespace) && !string.IsNullOrWhiteSpace(copy.CatalogItemId))
                return Task.FromResult(new GameInstallCapability(true, "Descargar con LauncherLess", "", null, true));
            if (copy.OwnershipStatus != "CurrentAccount")
                return Task.FromResult(new GameInstallCapability(true, "Abrir tienda", "No se ha confirmado que esta copia pertenezca a la cuenta conectada. Abre la tienda de Epic para revisar el juego.", new Uri("https://store.epicgames.com/"), false, true));
            if (!_environment.IsProtocolAvailable("com.epicgames.launcher"))
                return Task.FromResult(new GameInstallCapability(false, "Abrir Epic", "Instala o abre Epic Games Launcher para instalar este juego.", null, true));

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
            return Task.FromResult(new GameInstallCapability(true, "Descargar con LauncherLess", "", null, true));

        return Task.FromResult(new GameInstallCapability(false, "Abrir tienda", "Este origen instala el juego desde su cliente.", null, false));
    }

    public async Task RequestInstallAsync(GameCopy copy, CancellationToken cancellationToken = default)
    {
        var capability = await GetCapabilityAsync(copy, cancellationToken);
        if (!capability.Available) throw new InvalidOperationException(capability.Reason);
        if (capability.IsInstallRequest && capability.Target is null && downloads is not null && (copy.Store is "Epic" or "GOG"))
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
        var capability = await GetCapabilityAsync(copy, cancellationToken);
        if (!capability.Available || !capability.OpensStorePage || capability.Target is null)
            throw new InvalidOperationException(capability.Reason.Length > 0 ? capability.Reason : "Esta copia no tiene una página de tienda disponible.");
        await _runner.OpenAsync(capability.Target, cancellationToken);
    }

    private static bool OwnershipCannotBeInstalled(string status) => status is "Missing" or "OtherAccount" or "Disconnected";
}

internal sealed class WindowsGameInstallEnvironment : IGameInstallEnvironment
{
    public bool IsProtocolAvailable(string scheme)
    {
        try { using var key = Registry.ClassesRoot.OpenSubKey(scheme); return key is not null; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }
}

internal sealed class WindowsGameInstallRunner : IGameInstallRunner
{
    public Task OpenAsync(Uri target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }
}
