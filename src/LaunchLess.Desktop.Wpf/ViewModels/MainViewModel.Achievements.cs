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
    public async Task<int> SyncAchievementsInBackgroundAsync(string provider, bool full, CancellationToken ct = default)
    {
        if (!_achievementSync.Registry.IsAvailable(provider))
            throw new InvalidOperationException(LocalizationService.Format("{0} aún no tiene un conector de logros habilitado.", provider));
        if (provider == "RetroAchievements")
        {
            if (!IsRetroAchievementsConnected)
                throw new InvalidOperationException($"Conecta {provider} para sincronizar su historial.");
            var titleSummary = await _achievementSync.SyncAllTitlesAsync(provider, RetroAchievementsMode,
                ct: ct, forceRefresh: full);
            await RefreshAchievementTitleHistoryAsync(ct);
            await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
            if (titleSummary.Failed > 0)
                throw new AchievementProviderException(titleSummary.FailureKind ?? AchievementSyncFailureKind.Unknown,
                    LocalizationService.Format("No se pudieron actualizar los logros de {0} juegos. Los datos guardados se conservan.", titleSummary.Failed));
            return titleSummary.Updated;
        }
        var candidates = await _store.GetAchievementSyncCandidatesAsync(ct);
        if (!full)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            candidates = candidates.Where(copy => copy.GameAddedAtUtc >= cutoff || copy.LastPlayedAtUtc >= cutoff).ToArray();
        }
        var matching = candidates.Where(copy => copy.Store == provider).ToArray();
        var summary = await _achievementSync.SyncAllAsync(matching, ct: ct, forceRefresh: full);
        await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
        if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        if (summary.Failed > 0)
            throw new AchievementProviderException(summary.FailureKind ?? AchievementSyncFailureKind.Unknown,
                LocalizationService.Format("No se pudieron actualizar los logros de {0} juegos. Los datos guardados se conservan.", summary.Failed));
        return summary.Updated;
    }

    public async Task<bool> ConnectRetroAchievementsAsync(string userName, string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            RetroAchievementsStatus = "RetroAchievementsEnterUserName";
            return false;
        }
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            RetroAchievementsStatus = "RetroAchievementsEnterApiKey";
            return false;
        }

        RetroAchievementsStatus = "RetroAchievementsValidating";
        try
        {
            var account = await _retroAchievements.ConnectAsync(userName, apiKey, ct);
            IsRetroAchievementsConnected = true;
            RetroAchievementsUserName = account.DisplayName;
            RetroAchievementsStatus = LocalizationService.FormatKey("RetroAchievementsConnectedAs", account.DisplayName);
            await RefreshAchievementTitleHistoryAsync(ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            RetroAchievementsStatus = exception.Message;
            return false;
        }
    }

    private async Task DisconnectRetroAchievementsAsync()
    {
        await _retroAchievements.DisconnectAsync(CancellationToken.None);
        IsRetroAchievementsConnected = false;
        RetroAchievementsUserName = "";
        RetroAchievementsStatus = "RetroAchievementsDisconnected";
        await RefreshAchievementTitleHistoryAsync();
    }

    private async Task LoadRetroAchievementsConnectionStateAsync(CancellationToken ct, bool refreshHistory = true)
    {
        try
        {
            var account = await _retroAchievements.GetSavedAccountAsync(ct);
            IsRetroAchievementsConnected = account is not null;
            RetroAchievementsUserName = account?.DisplayName ?? "";
            RetroAchievementsStatus = account is null ? "RetroAchievementsNotConnected" : LocalizationService.FormatKey("RetroAchievementsConnectedAs", account.DisplayName);
            if (refreshHistory) await RefreshAchievementTitleHistoryAsync(ct);
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        {
            IsRetroAchievementsConnected = false;
            RetroAchievementsStatus = "RetroAchievementsKeyUnreadable";
        }
    }

    private async Task RefreshAchievementTitleHistoryAsync(CancellationToken ct = default)
    {
        var previous = SelectedAchievementTitleHistoryItem;
        var retroTitles = await _achievementRead.GetTitleHistoryAsync("RetroAchievements", RetroAchievementsMode, ct);
        var titles = retroTitles.OrderByDescending(item => item.LastObservedAtUtc).ToArray();
        Replace(AchievementTitleHistory, titles);
        SelectedAchievementTitleHistoryItem = previous is null ? titles.FirstOrDefault()
            : titles.FirstOrDefault(item => item.Provider == previous.Provider && item.ExternalTitleId == previous.ExternalTitleId
                && item.PlatformVariant == previous.PlatformVariant && item.AccountId == previous.AccountId) ?? titles.FirstOrDefault();
    }

    private async Task BindAchievementTitleToSelectedGameAsync()
    {
        if (SelectedGame is not { } game || SelectedAchievementTitleHistoryItem is not { } title) return;
        try
        {
            await _store.BindAchievementTitleAsync(title.Provider, title.ExternalTitleId, title.PlatformVariant,
                game.Id, null, "UserConfirmed");
            StatusMessage = $"{title.Title} vinculado a {game.Title}.";
            await RefreshAchievementTitleHistoryAsync();
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudo vincular el título de logros: {0}", exception.Message);
        }
    }

    private async Task LoadSelectedAchievementTitleAsync(AchievementTitleHistoryItem? item)
    {
        var generation = Interlocked.Increment(ref _achievementTitleViewGeneration);
        if (item is null)
        {
            Replace(SelectedAchievementTitleAchievements, Array.Empty<GameAchievement>());
            SelectedAchievementTitleStatus = "RetroAchievementsSelectTitleHint";
            return;
        }
        try
        {
            var mode = item.Provider == "RetroAchievements" ? RetroAchievementsMode : AchievementMode.Default;
            var view = await _achievementRead.GetTitleViewAsync(item.Provider, item.ExternalTitleId, item.PlatformVariant, mode);
            if (generation != Volatile.Read(ref _achievementTitleViewGeneration)) return;
            Replace(SelectedAchievementTitleAchievements, view.Achievements);
            SelectedAchievementTitleStatus = view.Status;
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _achievementTitleViewGeneration)) return;
            Replace(SelectedAchievementTitleAchievements, Array.Empty<GameAchievement>());
            SelectedAchievementTitleStatus = exception.Message;
        }
    }

    private async Task SyncSelectedAchievementsAsync()
    {
        var copy = SelectedGameCopy;
        if (SelectedGame is null || copy is null || !CanSyncSelectedCopy)
        {
            StatusMessage = "Conecta la tienda de la copia seleccionada para sincronizar sus logros.";
            return;
        }

        _achievementSyncCancellation?.Cancel();
        _achievementSyncCancellation?.Dispose();
        var syncCancellation = new CancellationTokenSource();
        _achievementSyncCancellation = syncCancellation;
        try
        {
            StatusMessage = LocalizationService.Translate("Sincronizando bibliotecas y logros…") + " (0%)";
            var summary = copy.Store == "Emulador"
                ? await _achievementSync.SyncBoundEmulatorCopyAsync(copy, RetroAchievementsMode, syncCancellation.Token)
                : await _achievementSync.SyncAsync(copy, syncCancellation.Token);
            if (SelectedGameCopy?.Id == copy.Id)
            {
                await LoadSelectedAchievementsAsync();
            }
            Profile = await Task.Run(() => _store.GetProfileAsync());
            var providerLabel = copy.Store == "Emulador" ? $"RetroAchievements ({RetroAchievementsMode})" : copy.Store;
            StatusMessage = summary.Status switch
            {
                "Unsupported" => LocalizationService.Format("{0} no publica logros para este juego.", providerLabel),
                "NotExposed" or "PrivateOrUnavailable" => LocalizationService.Format("{0} no expone el progreso de esta cuenta para este juego.", providerLabel),
                "Private" => "Steam mantiene privados los detalles de juegos de esta cuenta. Revisa su configuración de privacidad antes de sincronizar los logros.",
                "AuthenticationRequired" => LocalizationService.Format("Vuelve a conectar {0} para consultar el progreso.", providerLabel),
                _ when summary.ProgressComplete => LocalizationService.Format("Logros de {0} actualizados: {1} desbloqueados de {2}.", providerLabel, summary.Unlocked, summary.Definitions),
                _ => LocalizationService.Format("{0} devolvió datos parciales. Se conservó el progreso completo anterior.", providerLabel)
            };
        }
        catch (OperationCanceledException) when (syncCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudieron sincronizar los logros: {0}", LocalizationService.Translate(exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_achievementSyncCancellation, syncCancellation)) _achievementSyncCancellation = null;
            syncCancellation.Dispose();
        }
    }

    private async Task SyncAllAchievementsAsync()
    {
        _achievementQueueCancellation?.Cancel();
        _achievementQueueCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _achievementQueueCancellation = cancellation;
        IsAchievementQueueBusy = true;
        AchievementQueueStatus = "Preparando logros…";
        try
        {
            var candidates = (await _store.GetAchievementSyncCandidatesAsync(cancellation.Token)).ToArray();
            candidates = candidates.Where(copy => _achievementSync.Registry.IsAvailable(copy.Store)).ToArray();
            var includeRetroAchievements = IsRetroAchievementsConnected
                && _achievementSync.Registry.IsAvailable("RetroAchievements");
            if (candidates.Length == 0 && !includeRetroAchievements)
            {
                AchievementQueueStatus = "Conecta una fuente de logros o sincroniza una biblioteca compatible antes de importar logros.";
                return;
            }
            var progress = new Progress<AchievementSyncQueueProgress>(update =>
                AchievementQueueStatus = LocalizationService.Format("{0}/{1} · {2} · {3}", update.Finished, update.Total, update.Item, LocalizationService.Translate(update.Outcome)) + $" ({(update.Total == 0 ? 100 : update.Finished * 100 / update.Total)}%)");
            var result = candidates.Length == 0
                ? new AchievementBatchSummary(0, 0, 0, 0, 0, 0)
                : await _achievementSync.SyncAllAsync(candidates, progress, cancellation.Token, forceRefresh: true);
            if (includeRetroAchievements)
            {
                var retro = await _achievementSync.SyncAllTitlesAsync("RetroAchievements", RetroAchievementsMode,
                    progress, cancellation.Token, forceRefresh: true);
                result = new(result.Total + retro.Total, result.Updated + retro.Updated, result.Cached + retro.Cached,
                    result.Unsupported + retro.Unsupported, result.NotExposed + retro.NotExposed, result.Failed + retro.Failed);
                await RefreshAchievementTitleHistoryAsync(cancellation.Token);
            }
            Profile = await Task.Run(() => _store.GetProfileAsync(cancellation.Token), cancellation.Token);
            AchievementQueueStatus = LocalizationService.Format("Terminada · {0} actualizados · {1} en caché · {2} sin logros · {3} progreso privado/no expuesto · {4} errores.", result.Updated, result.Cached, result.Unsupported, result.NotExposed, result.Failed);
            StatusMessage = AchievementQueueStatus;
            if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            AchievementQueueStatus = "Sincronización cancelada. Se conservan los juegos ya actualizados.";
        }
        catch (Exception exception)
        {
            AchievementQueueStatus = LocalizationService.Format("No se pudo completar la sincronización: {0}", LocalizationService.Translate(exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_achievementQueueCancellation, cancellation)) _achievementQueueCancellation = null;
            cancellation.Dispose();
            IsAchievementQueueBusy = false;
        }
    }

    public void CancelAchievementQueue() => _achievementQueueCancellation?.Cancel();

    public Task ReloadSelectedAchievementCacheAsync() => LoadSelectedAchievementsAsync();

    private async Task LoadSelectedAchievementsAsync()
    {
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementCancellation.Token;
        var gameCopy = SelectedGameCopy;
        var locale = LocalizationService.CurrentCode;
        AchievementCopyView? preparedView = null;
        if (gameCopy is not null) TryGetPreparedAchievementView(gameCopy, locale, out preparedView);
        if (preparedView is not null)
        {
            ApplySelectedAchievementView(gameCopy!, locale, preparedView);
            NotifyAchievementSummary();
            ApplyAchievementFilters();
        }
        else if (_displayedAchievementCopyId != gameCopy?.Id || _displayedAchievementLocale != locale)
        {
            Replace(SelectedAchievements, []);
            Replace(VisibleAchievements, []);
            OnPropertyChanged(nameof(DesktopAchievementPreview));
            _selectedAchievementCatalogComplete = false;
            _selectedAchievementProgressComplete = false;
            _selectedAchievementAwards = [];
            _selectedAchievementAccountLabel = "";
            OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
            NotifyAchievementSummary();
            if (gameCopy is not null) SelectedAchievementStatus = LocalizationService.Format("Cargando logros de {0}…", gameCopy.DisplayLabel);
        }
        try
        {
            if (gameCopy is null)
            {
                Replace(SelectedAchievements, []);
                _selectedAchievementAccountLabel = "";
                OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
                SelectedAchievementStatus = "Selecciona una copia para ver sus logros.";
            }
            else if (gameCopy.Store == "Amazon")
            {
                SelectedAchievementStatus = "Los logros de Amazon Games no están disponibles.";
            }
            else
            {
                var readMode = gameCopy.Store == "Emulador" ? RetroAchievementsMode : AchievementMode.Default;
                var view = await Task.Run(() => _achievementRead.GetCopyViewAsync(gameCopy.Id, readMode, cancellationToken), cancellationToken);
                if (cancellationToken.IsCancellationRequested || SelectedGameCopy?.Id != gameCopy.Id || locale != LocalizationService.CurrentCode) return;
                RememberAchievementView(gameCopy, locale, view);
                ApplySelectedAchievementView(gameCopy, locale, view);
                if (!DeferAchievementPreparation) _ = PrepareSelectedAchievementsAfterIdleAsync(gameCopy, cancellationToken);
            }
            NotifyAchievementSummary();
            ApplyAchievementFilters();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _selectedAchievementCatalogComplete = false;
            _selectedAchievementProgressComplete = false;
            _selectedAchievementAwards = [];
            NotifyAchievementSummary();
            SelectedAchievementStatus = "No se pudieron cargar los logros guardados.";
            StatusMessage = LocalizationService.Format("No se pudieron cargar los logros: {0}", LocalizationService.Translate(exception.Message));
        }
    }

    private void NotifyAchievementSummary()
    {
        OnPropertyChanged(nameof(SelectedAchievementsUnlocked));
        OnPropertyChanged(nameof(SelectedAchievementCountLabel));
        OnPropertyChanged(nameof(SelectedAchievementProgress));
        OnPropertyChanged(nameof(SelectedAchievementCatalogComplete));
        OnPropertyChanged(nameof(HasVerifiedAchievementProgress));
        OnPropertyChanged(nameof(SelectedAchievementProgressLabel));
        OnPropertyChanged(nameof(SelectedPlatinumLabel));
        OnPropertyChanged(nameof(SelectedAchievementAwards));
        OnPropertyChanged(nameof(SelectedOfficialAwardLabel));
        OnPropertyChanged(nameof(DesktopAchievementPreview));
        OnPropertyChanged(nameof(HasSelectedAchievements));
        OnPropertyChanged(nameof(DesktopAchievementSeeAllLabel));
    }

    private void ApplyAchievementFilters()
    {
        IEnumerable<GameAchievement> filtered = SelectedAchievements;
        filtered = SelectedAchievementFilter switch
        {
            "unlocked" => filtered.Where(item => item.IsUnlocked),
            "pending" => filtered.Where(item => item.IsVerified && item.State == AchievementState.Locked),
            "secret" => filtered.Where(item => item.IsSecret),
            _ => filtered
        };
        var query = SelectedAchievementSearchText.Trim();
        if (query.Length > 0)
            filtered = filtered.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        filtered = SelectedAchievementSort switch
        {
            "recent" => filtered.OrderByDescending(item => item.UnlockedAtUtc).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "name" => filtered.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(item => item.IsUnlocked).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        Replace(VisibleAchievements, filtered);
        OnPropertyChanged(nameof(DesktopAchievementPreview));
    }
}
