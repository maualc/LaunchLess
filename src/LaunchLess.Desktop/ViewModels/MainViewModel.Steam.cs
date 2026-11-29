using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.SaveGames;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows;
using System.Windows.Threading;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private IProgress<int> SteamSyncProgress(Action<string>? reportToCard = null) => new Progress<int>(percent =>
    {
        var message = LocalizationService.Format("Syncing the Steam library: {0}%", Math.Clamp(percent, 0, 100));
        StatusMessage = message;
        reportToCard?.Invoke(message);
    });

    public async Task<int> SyncSteamLibraryAsync(string apiKey, string steamId, CancellationToken cancellationToken = default, Action<string>? reportToCard = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(apiKey)) apiKey = await _steamCredentials.GetApiKeyAsync(cancellationToken) ?? "";
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            IsLoading = true;
            StatusMessage = LocalizationService.Translate("Syncing the Steam library.");
            SteamWebSessionCandidate? matchingWebSession = null;
            try { matchingWebSession = await _steamWebSessions.GetAsync(cancellationToken); }
            catch (System.Security.Cryptography.CryptographicException) { }
            SteamSyncReport report;
            if (matchingWebSession?.AccountId == steamId)
            {
                // Validate the replacement key before saving it; keep the family-capable session.
                await _steam.ReadApiLibraryAsync(apiKey, steamId, cancellationToken);
                report = await SyncSteamWebLibraryAsync(matchingWebSession, cancellationToken, SteamSyncProgress(reportToCard));
            }
            else report = await _steam.SyncLibraryAsync(apiKey, steamId, cancellationToken, SteamSyncProgress(reportToCard));
            await _store.RestoreRemovedImportsAsync("Steam", steamId, cancellationToken);
            await _steamCredentials.SaveAsync(apiKey, steamId, cancellationToken);
            await SetSteamReconnectRequiredAsync(false, cancellationToken);
            await LoadSteamConnectionStateAsync(cancellationToken);
            if (report.TotalGames > 0)
            {
                ResetLibraryFilters();
            }

            if (!await RefreshAsync(cancellationToken, throwOnFailure: true))
            {
                return report.TotalGames;
            }

            if (report.TotalGames > 0)
            {
                SelectedPageIndex = 0;
                StatusMessage = LocalizationService.Format("Steam sincronizado: {0} juegos · {1} añadidos · {2} copias agrupadas · {3} actualizados · {4} fichas completadas.", report.TotalGames, report.AddedGames, report.LinkedCopies, report.UpdatedGames, report.MetadataGamesUpdated);
                if (report.HasPendingMetadata) StatusMessage += " " + LocalizationService.Translate("Quedan fichas por completar en próximas sincronizaciones.");
            }
            else
            {
                StatusMessage = "Steam se conectó, pero no devolvió juegos. Comprueba que el perfil tenga los detalles del juego visibles.";
            }
            return report.TotalGames;
        }
        catch (ProviderConnectionRequiredException exception)
        {
            // A rejected replacement key must not invalidate the previously saved connection.
            StatusMessage = LocalizationService.Format("No se pudo sincronizar Steam: {0}", LocalizationService.Translate(exception.Message));
            throw;
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudo sincronizar Steam: {0}", LocalizationService.Translate(exception.Message));
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<SteamSyncReport> ActivateSteamWebSessionAsync(SteamWebSessionValidation validation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(validation);
        SteamIntegrationService.ValidateSteamId(validation.Candidate.AccountId);
        await _steamWebSessions.SaveAsync(validation, ct);
        await SetSteamReconnectRequiredAsync(false, ct);
        await LoadSteamConnectionStateAsync(ct);
        StatusMessage = LocalizationService.Format("Sesión web de Steam verificada. Conectado como {0}. Guardando biblioteca…", DisplaySteamAccount(validation.Candidate.DisplayName, validation.Candidate.AccountId));
        var report = await _steam.SaveLibrarySnapshotAsync(validation.Games, validation.Candidate.AccountId, ct);
        await _store.RestoreRemovedImportsAsync("Steam", validation.Candidate.AccountId, ct);
        return report;
    }

    public async Task<int> CompleteSteamWebImportAsync(SteamSyncReport report, CancellationToken ct = default, Action<string>? reportToCard = null)
    {
        var enriched = await _steam.EnrichLibraryMetadataAsync(report, ct, SteamSyncProgress(reportToCard));
        ResetLibraryFilters();
        await RefreshAsync(ct);
        if (enriched.TotalGames > 0) SelectedPageIndex = 0;
        SteamConnectionStatus = IsSteamLibraryConnected
            ? LocalizationService.Format("{0} · biblioteca actualizada: {1} juegos", SteamConnectionStatus, enriched.TotalGames)
            : SteamConnectionStatus;
        var webSession = await _steamWebSessions.GetAsync(ct);
        var achievementAccess = webSession?.AchievementsAvailable == true
            ? "Los logros se pueden sincronizar con la sesión de Steam Community."
            : "Para sincronizar logros, conecta Steam Community o configura una clave API.";
        StatusMessage = LocalizationService.Format("Steam sincronizado: {0} juegos · {1} añadidos · {2} copias agrupadas · {3} actualizados · {4} fichas completadas. {5}", enriched.TotalGames, enriched.AddedGames, enriched.LinkedCopies, enriched.UpdatedGames, enriched.MetadataGamesUpdated, LocalizationService.Translate(achievementAccess));
        if (enriched.HasPendingMetadata) StatusMessage += " " + LocalizationService.Translate("Quedan fichas por completar en próximas sincronizaciones.");
        return enriched.TotalGames;
    }

    public async Task<int> SyncSteamInBackgroundAsync(CancellationToken ct = default, Action<string>? reportToCard = null, bool restoreRemoved = false)
    {
        try
        {
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(ct);
            LaunchLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession = null;
            if (string.IsNullOrWhiteSpace(activeMethod))
            {
                webSession = await _steamWebSessions.GetAsync(ct);
                if (webSession is not null) activeMethod = "web";
            }
            if (activeMethod == "web")
            {
                webSession ??= await _steamWebSessions.GetAsync(ct);
                if (webSession is null)
                    throw new ProviderConnectionRequiredException("La sesión web de Steam necesita reconexión. Vuelve a conectar Steam.");
                var webReport = await SyncSteamWebLibraryAsync(webSession, ct, SteamSyncProgress(reportToCard));
                await SetSteamReconnectRequiredAsync(false, ct);
                if (restoreRemoved) await _store.RestoreRemovedImportsAsync("Steam", webSession.AccountId, ct);
                await RefreshAsync(ct, throwOnFailure: true);
                return webReport.TotalGames;
            }

            var apiKey = await _steamCredentials.GetApiKeyAsync(ct);
            var steamId = await _steamCredentials.GetSteamIdAsync(ct);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(steamId))
                throw new ProviderConnectionRequiredException("Vuelve a conectar Steam para actualizar la biblioteca.");
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            var report = await _steam.SyncLibraryAsync(apiKey, steamId, ct, SteamSyncProgress(reportToCard));
            await SetSteamReconnectRequiredAsync(false, ct);
            if (restoreRemoved) await _store.RestoreRemovedImportsAsync("Steam", steamId, ct);
            await RefreshAsync(ct, throwOnFailure: true);
            return report.TotalGames;
        }
        catch (ProviderConnectionRequiredException)
        {
            IsSteamLibraryConnected = false;
            IsSteamConnected = false;
            await SetSteamReconnectRequiredAsync(true, ct);
            SteamConnectionStatus = "La sesión de Steam necesita reconexión. La biblioteca guardada se conserva.";
            throw;
        }
    }

    public async Task<int> SyncSteamMetadataAsync(CancellationToken ct = default)
    {
        var report = await _steam.EnrichLibraryMetadataAsync(new SteamSyncReport(0, 0, 0, 0), ct, batchSize: 30);
        if (report.MetadataGamesUpdated > 0) await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
        return report.MetadataGamesUpdated;
    }

    public async Task ScanInstalledStoreGamesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsInstalledScanBusy = true;
            IsLoading = true;
            StatusMessage = LocalizationService.Translate("Searching for installed games from Epic, GOG, Battle.net, EA, Ubisoft Connect, and Rockstar…");
            InstalledScanStatus = StatusMessage;
            var epicScan=await Task.Run(()=>new Services.Epic.EpicInstalledGameScanner().Scan(),cancellationToken);
            var steamInstallations = await Task.Run(() => Services.SteamInstallationScanner.Scan().Values.ToArray(), cancellationToken);
            var gogGames = await Task.Run(InstalledStoreScanner.ScanGogGames, cancellationToken);
            var otherStoreInstallations = epicScan.Games.Select(game => game.WorkingDirectory)
                .Concat(gogGames.Select(game => game.WorkingDirectory)).Concat(steamInstallations).ToArray();
            var importedGames=epicScan.Games.Concat(gogGames)
                .Concat(await Task.Run(() => new Services.AccountLibraries.EaInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.UbisoftInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.BattleNetInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.InstalledLauncherScanner().Scan(otherStoreInstallations), cancellationToken))
                .GroupBy(g=>$"{g.Store}:{g.ExternalId}",StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToArray();
            await _store.ReconcileEpicInstallationsAsync(epicScan,cancellationToken);
            if (importedGames.Length == 0)
            {
                await RefreshAsync(cancellationToken);
                StatusMessage = LocalizationService.Translate("No Epic, GOG, Battle.net, EA, Ubisoft Connect, or Rockstar installations were found on this computer.");
                InstalledScanStatus = StatusMessage;
                return;
            }

            var report = await _store.UpsertInstalledGamesAsync(importedGames, cancellationToken);
            await RefreshAsync(cancellationToken);
            StatusMessage = LocalizationService.Format("Tiendas: {0} instalaciones · {1} juegos añadidos · {2} copias agrupadas · {3} actualizadas.", report.TotalGames, report.AddedGames, report.LinkedCopies, report.UpdatedCopies);
            InstalledScanStatus = StatusMessage;
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudieron importar las instalaciones: {0}", LocalizationService.Translate(exception.Message));
            InstalledScanStatus = StatusMessage;
        }
        finally
        {
            IsInstalledScanBusy = false;
            IsLoading = false;
        }
    }

    public async Task DisconnectSteamAsync(CancellationToken cancellationToken = default)
    {
        await _store.DisconnectAchievementProviderAsync("Steam", cancellationToken);
        await _steamWebSessions.RemoveAllAsync(cancellationToken);
        await LoadSteamConnectionStateAsync(cancellationToken);
        await LoadSelectedAchievementsAsync();
        StatusMessage = "Steam desconectado. Los juegos, horas y logros importados siguen en la biblioteca local.";
    }

    private async Task LoadSteamConnectionStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            SteamNeedsReconnect = await _store.GetPreferenceAsync("steam.libraryAuth.needsReconnect", cancellationToken) == "true";
            SteamProfileId = await _steamCredentials.GetSteamIdAsync(cancellationToken) ?? string.Empty;
            var apiKeyUnavailable = false;
            string? apiKey;
            try { apiKey = await _steamCredentials.GetApiKeyAsync(cancellationToken); }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
            { apiKey = null; apiKeyUnavailable = true; }
            var hasApiCredentials = !string.IsNullOrWhiteSpace(SteamProfileId) && !string.IsNullOrWhiteSpace(apiKey);
            SteamApiKeyConfigured = hasApiCredentials;
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(cancellationToken);
            var webSessionUnavailable = false;
            LaunchLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession;
            try { webSession = await _steamWebSessions.GetAsync(cancellationToken); }
            catch (System.Security.Cryptography.CryptographicException) { webSession = null; webSessionUnavailable = true; }
            if (activeMethod == "api" && webSession?.AccountId == SteamProfileId)
            {
                // Older builds switched away from the family-capable session when saving a key.
                activeMethod = "web";
                await _store.SetPreferenceAsync("steam.libraryAuth.method", activeMethod, cancellationToken);
            }
            if (string.IsNullOrWhiteSpace(activeMethod))
            {
                activeMethod = webSession is not null ? "web" : hasApiCredentials ? "api" : null;
                if (activeMethod is not null) await _store.SetPreferenceAsync("steam.libraryAuth.method", activeMethod, cancellationToken);
            }
            IsSteamLibraryConnected = activeMethod switch
            {
                "web" => webSession is not null,
                "api" => hasApiCredentials,
                _ => false
            } && !SteamNeedsReconnect;
            if (string.IsNullOrWhiteSpace(SteamProfileId) && webSession is not null) SteamProfileId = webSession.AccountId;
            var matchingApiCredentials = hasApiCredentials && webSession is not null
                && string.Equals(SteamProfileId, webSession.AccountId, StringComparison.Ordinal);
            IsSteamConnected = activeMethod switch
            {
                "web" => webSession?.AchievementsAvailable == true || matchingApiCredentials,
                "api" => hasApiCredentials,
                _ => hasApiCredentials || webSession?.AchievementsAvailable == true
            } && !SteamNeedsReconnect;
            SteamConnectionStatus = activeMethod == "web" && webSession is not null
                ? LocalizationService.Format("Biblioteca conectada como {0} · {1}", DisplaySteamAccount(webSession.DisplayName, webSession.AccountId),
                    LocalizationService.Translate(webSession.AchievementsAvailable || matchingApiCredentials ? "logros disponibles" : "logros requieren clave API o reconexión"))
                : IsSteamConnected ? LocalizationService.Format("Clave API conectada · SteamID {0}", SteamProfileId)
                : activeMethod == "web" || webSessionUnavailable ? "La sesión web de Steam necesita reconexión. Los datos guardados se conservan."
                : apiKeyUnavailable ? "La clave API de Steam no se pudo descifrar. Vuelve a conectarla desde las opciones avanzadas."
                : "Sin conexión";
        }
        catch (Exception)
        {
            IsSteamConnected = false;
            IsSteamLibraryConnected = false;
            SteamApiKeyConfigured = false;
            SteamNeedsReconnect = true;
            SteamConnectionStatus = "La conexión de Steam necesita reconexión. Los juegos guardados se conservan.";
            StatusMessage = "No se pudo leer la conexión guardada de Steam. Vuelve a conectar la cuenta; los juegos locales se conservan.";
        }
    }

    private async Task SetSteamReconnectRequiredAsync(bool required, CancellationToken ct = default)
    {
        SteamNeedsReconnect = required;
        if (required) await _store.SetPreferenceAsync("steam.libraryAuth.needsReconnect", "true", ct);
        else await _store.DeletePreferencesAsync(["steam.libraryAuth.needsReconnect"], ct);
    }

    private static string DisplaySteamAccount(string displayName, string accountId) =>
        string.IsNullOrWhiteSpace(displayName) ? $"SteamID {accountId}" : displayName;

}
