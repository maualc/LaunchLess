using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly EpicApiClient EpicApi = new();
    private EpicSessionManager _epicSessions = null!;
    private EpicLibrarySyncService _epicSync = null!;
    private readonly SemaphoreSlim _epicRecentImport = new(1, 1);
    private int _selectedHeroArtworkCandidateIndex;
    private string? _selectedGameResolvedLogoPath;
    private bool _selectedGameLogoFailed;
    private CancellationTokenSource? _epicCancellation;
    private bool _isEpicBusy;
    private bool _isEpicConnected;
    private bool _epicNeedsReconnect;
    private bool _epicOnlyInstalled;
    private bool _epicLastOperationFailed;
    private string _epicDisplayName = "Sin cuenta conectada";
    private string _epicStatus = "Conecta tu cuenta para importar también juegos no instalados.";
    private string _epicLastSync = "Biblioteca de cuenta pendiente de sincronizar";
    private string _epicState = "Sin conexión";
    public string EpicStateLabel { get=>LocalizationService.Translate(_epicState); private set{_epicState=value;OnPropertyChanged();} }

    public bool IsEpicBusy { get => _isEpicBusy; private set { _isEpicBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEpicIdle)); OnPropertyChanged(nameof(CanScanInstalledGames)); RefreshConnectionActionLocks(); } }
    public bool IsEpicIdle => !IsEpicBusy;
    public bool IsEpicConnected { get => _isEpicConnected; private set { _isEpicConnected = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSyncAllAchievements)); OnPropertyChanged(nameof(CanSyncSelectedCopy)); (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged(); (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged(); } }
    public bool EpicNeedsReconnect { get => _epicNeedsReconnect; private set { if (_epicNeedsReconnect == value) return; _epicNeedsReconnect = value; OnPropertyChanged(); } }
    public bool EpicLastOperationFailed { get => _epicLastOperationFailed; private set { if (_epicLastOperationFailed == value) return; _epicLastOperationFailed = value; OnPropertyChanged(); } }
    public string EpicDisplayName { get => _epicDisplayName; private set { _epicDisplayName = value; OnPropertyChanged(); } }
    public string EpicStatus { get => LocalizationService.Translate(_epicStatus); private set { _epicStatus = value; OnPropertyChanged(); } }
    public string EpicLastSyncLabel { get => LocalizationService.Translate(_epicLastSync); private set { _epicLastSync = value; OnPropertyChanged(); } }
    public bool IsEpicInstallAction => SelectedGameCopy is { Store: "Epic" } epic
        && GetCopyActionCapability(epic).ActionId is "install.managed" or "install.client";
    public bool IsSteamInstallAction => SelectedGameCopy is { Store: "Steam" } steam
        && GetCopyActionCapability(steam).ActionId == "install.client";
    public bool IsLauncherOpenAction => SelectedGameCopy is { } copy
        && GetCopyActionCapability(copy) is { } capability
        && (capability.ActionId is "install.managed" or "install.client" or "open.client" or "open.store"
            || (!copy.IsInstalled && capability.MissingClientStore is not null));
    public string SelectedLaunchLabel => SelectedGameCopy is { } copy
        ? LocalizationService.Translate(GetCopyActionCapability(copy).Label)
        : LocalizationService.Translate("No available copy");
    public string? SelectedLaunchToolTip => SelectedGameCopy is { } copy
        && GetCopyActionCapability(copy) is { Available: false } capability
        && !string.IsNullOrWhiteSpace(capability.Reason)
        ? LocalizationService.Translate(capability.Reason)
        : null;
    public string? SelectedHeroArtwork => SelectedGame?.HeroArtworkCandidates.ElementAtOrDefault(_selectedHeroArtworkCandidateIndex);
    public Point SelectedHeroImageRenderOrigin => new(SelectedHeroPresentation.FocusX, SelectedHeroPresentation.FocusY);
    public ScaleTransform SelectedHeroImageScale => new(SelectedHeroPresentation.Zoom, SelectedHeroPresentation.Zoom);
    public double SelectedHeroScrimOpacity => SelectedGame?.MetadataBackgroundPath is not null
        && string.Equals(SelectedHeroArtwork, SelectedGame.MetadataBackgroundPath, StringComparison.OrdinalIgnoreCase)
            ? SelectedHeroPresentation.Scrim
            : 0;
    public string? SelectedGameLogoSource => _selectedGameLogoFailed
        ? null
        : SelectedGame?.LogoSource ?? _selectedGameResolvedLogoPath;
    public bool HasSelectedGameLogo => !string.IsNullOrWhiteSpace(SelectedGameLogoSource);

    public void SetSelectedGameResolvedLogo(long gameId, string? logoPath)
    {
        if (SelectedGame?.Id != gameId || string.IsNullOrWhiteSpace(logoPath)) return;
        if (!string.IsNullOrWhiteSpace(SelectedGame.LogoSource)) return;
        if (string.Equals(_selectedGameResolvedLogoPath, logoPath, StringComparison.Ordinal) && !_selectedGameLogoFailed) return;
        _selectedGameResolvedLogoPath = logoPath;
        _selectedGameLogoFailed = false;
        NotifySelectedGameLogoChanged();
    }

    public void MarkSelectedGameLogoFailed()
    {
        if (_selectedGameLogoFailed) return;
        _selectedGameLogoFailed = true;
        NotifySelectedGameLogoChanged();
    }

    public void AdvanceSelectedHeroArtwork()
    {
        if (SelectedGame is null) return;
        var candidates = SelectedGame.HeroArtworkCandidates.ToArray();
        if (_selectedHeroArtworkCandidateIndex >= candidates.Length) return;
        _selectedHeroArtworkCandidateIndex++;
        NotifySelectedHeroArtworkChanged();
    }

    private void NotifySelectedGameLogoChanged()
    {
        OnPropertyChanged(nameof(SelectedGameLogoSource));
        OnPropertyChanged(nameof(HasSelectedGameLogo));
    }

    private void NotifySelectedHeroArtworkChanged()
    {
        OnPropertyChanged(nameof(SelectedHeroArtwork));
        OnPropertyChanged(nameof(SelectedHeroImageRenderOrigin));
        OnPropertyChanged(nameof(SelectedHeroImageScale));
        OnPropertyChanged(nameof(SelectedHeroScrimOpacity));
        NotifySelectedGameLogoChanged();
    }

    private MetadataImagePresentation SelectedHeroPresentation
    {
        get
        {
            var game = SelectedGame;
            if (game?.MetadataBackgroundPath is null || !string.Equals(SelectedHeroArtwork, game.MetadataBackgroundPath, StringComparison.OrdinalIgnoreCase))
                return MetadataImagePresentation.Standard;
            try { return game.MetadataBackgroundPresentation.Validate(); }
            catch (ArgumentOutOfRangeException) { return MetadataImagePresentation.Standard; }
        }
    }
    public string SelectedCopyPlaytimeStatus => SelectedGameCopy?.PlaytimeStatusLabel ?? "";
    public bool EpicOnlyInstalled
    {
        get => _epicOnlyInstalled;
        set { if (_epicOnlyInstalled == value) return; _epicOnlyInstalled = value; OnPropertyChanged(); _ = SaveEpicImportOptionAsync(value); }
    }

    private void InitializeEpic()
    {
        _epicSessions = new EpicSessionManager(EpicApi, new EpicSessionStore(_store));
        _epicSync = new EpicLibrarySyncService(EpicApi, _epicSessions, _store);
    }

    private async Task LoadEpicConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var pending = Path.Combine(Path.GetDirectoryName(DatabaseLocation)!, "Epic", "pending-session.bin");
            if (File.Exists(pending))
            {
                var bytes=await File.ReadAllBytesAsync(pending, ct);
                var fingerprint=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                if(await _store.GetPreferenceAsync("epic.bootstrap.imported",ct)!=fingerprint)
                {
                    var session = EpicSessionProtector.Unprotect(bytes);
                    if (session.AccountId.Length == 0 || session.RefreshToken.Length == 0) throw new System.Security.Cryptography.CryptographicException();
                    await _epicSessions.SaveAsync(session, ct);
                    await _store.SetPreferenceAsync("epic.bootstrap.imported",fingerprint,ct);
                }
                try{File.Delete(pending);}catch(Exception exception)when(exception is IOException or UnauthorizedAccessException){}
            }
            var saved = await _store.GetEpicSessionAsync(ct);
            IsEpicConnected = saved is not null;
            EpicNeedsReconnect = saved is not null && await _store.GetPreferenceAsync("epic.session.needsReconnect", ct) == "true";
            EpicStateLabel=IsEpicConnected?"Sesión guardada":"Sin conexión";
            EpicDisplayName = saved is { } state ? string.IsNullOrWhiteSpace(state.Account.DisplayName) ? "Cuenta Epic conectada" : state.Account.DisplayName : "Sin cuenta conectada";
            EpicLastSyncLabel = saved?.Account.LastSyncUtc is { } last
                ? LocalizationService.Format("Última sincronización: {0}", last.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                : "Biblioteca de cuenta pendiente de sincronizar";
            EpicStatus = IsEpicConnected ? "Sesión guardada. Sincroniza para comprobar y actualizar la biblioteca." : "Conecta tu cuenta para importar también juegos no instalados.";
            _epicOnlyInstalled = await _store.GetPreferenceAsync("epic.onlyInstalled", ct) == "true";
            OnPropertyChanged(nameof(EpicOnlyInstalled));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            IsEpicConnected = false;
            EpicNeedsReconnect = true;
            EpicStateLabel="Reconexión necesaria";
            EpicStatus = "No se pudo abrir la sesión guardada de Epic. Vuelve a conectar; los juegos se conservan.";
        }
    }

    public async Task ActivateEpicSessionAsync(EpicAuthenticationResult result, CancellationToken cancellationToken = default)
    {
        if (IsEpicBusy) throw new InvalidOperationException("Epic está sincronizando. Espera a que termine antes de cambiar de cuenta.");
        await _epicSessions.SaveAsync(result.Session, cancellationToken);
        await SetEpicReconnectRequiredAsync(false, cancellationToken);
        await LoadEpicConnectionAsync(cancellationToken);
    }

    private async Task SetEpicReconnectRequiredAsync(bool required, CancellationToken ct = default)
    {
        EpicNeedsReconnect = required;
        if (required) await _store.SetPreferenceAsync("epic.session.needsReconnect", "true", ct);
        else await _store.DeletePreferencesAsync(["epic.session.needsReconnect"], ct);
    }

    public async Task<int> ImportEpicRecentGamesAsync(CancellationToken cancellationToken = default)
    {
        if (!await _epicRecentImport.WaitAsync(0, cancellationToken)) return 0;
        try
        {
            var saved = await _store.GetEpicSessionAsync(cancellationToken);
            if (saved is null) return 0;
            return await Task.Run(() =>
            {
                var games = EpicRecentGamesReader.Read(saved.Value.Account.ExternalId);
                return _store.ApplyEpicRecentGamesAsync(saved.Value.Account.ExternalId, games, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { return 0; }
        finally { _epicRecentImport.Release(); }
    }

    public async Task<int?> ConnectEpicAsync(EpicAuthenticationResult result, CancellationToken cancellationToken = default)
    {
        await ActivateEpicSessionAsync(result, cancellationToken);
        return await SyncEpicAsync(cancellationToken, result.Items);
    }

    public async Task<int?> SyncEpicAsync(CancellationToken cancellationToken = default, IReadOnlyList<EpicLibraryItem>? validatedLibrarySnapshot = null, Action<string>? connectionProgress = null, bool restoreRemoved = false)
    {
        if (IsEpicBusy) return null;
        _epicCancellation?.Dispose();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _epicCancellation = cancellation;
        var ct = cancellation.Token;
        IsEpicBusy = true; IsLoading = true;
        EpicLastOperationFailed = false;
        EpicStateLabel="Sincronizando";
        var acceptingProgress=true;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!acceptingProgress || !IsEpicBusy || ct.IsCancellationRequested) return;
                EpicStatus = message;
                StatusMessage = message;
                connectionProgress?.Invoke(LocalizationService.Translate(message));
            });
            var report = await _epicSync.SyncAsync(EpicOnlyInstalled, progress, ct, validatedLibrarySnapshot);
            acceptingProgress=false;
            await SetEpicReconnectRequiredAsync(false, ct);
            if (restoreRemoved || validatedLibrarySnapshot is not null)
            {
                var account = await _store.GetEpicSessionAsync(ct);
                if (account is not null) await _store.RestoreRemovedImportsAsync("Epic", account.Value.Account.ExternalId, ct);
            }
            await ImportEpicRecentGamesAsync(ct);
            await LoadEpicConnectionAsync(ct);
            ResetLibraryFilters();
            if (!await RefreshAsync(ct)) { EpicStateLabel="Error al recargar";EpicStatus = "Epic se guardó, pero la vista no pudo recargarse. Pulsa Actualizar para reintentar."; return report.TotalItems; }
            SelectedPageIndex = 0; IsLibraryHome = true;
            EpicStatus = LocalizationService.Format("Epic actualizado: {0} elementos · {1} juegos añadidos · {2} copias actualizadas · {3} vinculadas · {4} instalados · {5} excluidos · {6} pendientes de catálogo.", report.TotalItems, report.Added, report.Updated, report.Linked, report.Installed, report.Excluded, report.Pending);
            EpicStatus += " " + LocalizationService.Format("Fichas con metadatos de Epic: {0} · horas actualizadas: {1} · sin datos de horas: {2} · medios: {3} · tareas de medios/horas pendientes: {4}.", report.MetadataUpdated, report.PlaytimeUpdated, report.PlaytimeUnavailable, report.MediaUpdated, report.EnrichmentPending);
            EpicStateLabel=report.Pending>0 || report.EnrichmentPending>0 ? "Actualizado con datos pendientes":"Conectado · biblioteca actualizada";
            if (!report.InstallationComplete) EpicStatus += " Algunas instalaciones no se pudieron verificar; se conservaron sus datos anteriores.";
            StatusMessage = EpicStatus;
            return report.TotalItems;
        }
        catch (OperationCanceledException) { EpicStateLabel="Cancelado";EpicStatus = StatusMessage = _epicSync.LastInventoryCommitted ? "Epic cancelado. El inventario ya estaba guardado; pueden quedar imágenes y horas por actualizar." : "Sincronización de Epic cancelada. Se conserva la biblioteca guardada."; return null; }
        catch (EpicApiException exception)
        {
            EpicLastOperationFailed = true;
            if (exception.Failure == EpicFailure.Authentication) await SetEpicReconnectRequiredAsync(true, ct);
            EpicStateLabel=exception.Failure switch {EpicFailure.Authentication=>"Reconexión necesaria",EpicFailure.Permission=>"Acceso no permitido",EpicFailure.RateLimited=>"Límite temporal de peticiones",EpicFailure.Storage=>"Error de datos",_=>"No se pudo actualizar"};
            EpicStatus = StatusMessage = exception.Message+(exception.OperationId is {Length:>=8} id?$" Referencia: {id[..8]}.":"");
            return null;
        }
        catch (Exception) { EpicLastOperationFailed = true; EpicStateLabel="Error de datos";EpicStatus = StatusMessage = "No se pudo guardar o leer la biblioteca de Epic. Vuelve a intentarlo; los datos anteriores se conservan."; return null; }
        finally
        {
            acceptingProgress = false;
            IsEpicBusy = false;
            IsLoading = false;
            if (ReferenceEquals(_epicCancellation, cancellation)) _epicCancellation = null;
            cancellation.Dispose();
        }
    }

    public async Task<int> SyncEpicInBackgroundAsync(CancellationToken ct = default)
    {
        if (!IsEpicConnected) throw new InvalidOperationException("Vuelve a conectar Epic para actualizar la biblioteca.");
        if (IsEpicBusy) throw new InvalidOperationException("Espera a que termine la sincronización de Epic.");
        IsEpicBusy = true; IsLoading = true; EpicStateLabel = "Sincronizando en segundo plano";
        try
        {
            var report = await _epicSync.SyncAsync(EpicOnlyInstalled, null, ct);
            await SetEpicReconnectRequiredAsync(false, ct);
            await ImportEpicRecentGamesAsync(ct);
            await LoadEpicConnectionAsync(ct);
            ResetLibraryFilters();
            await RefreshAsync(ct, throwOnFailure: true);
            EpicStateLabel = "Sesión guardada";
            return report.TotalItems;
        }
        catch (EpicApiException exception)
        {
            if (exception.Failure == EpicFailure.Authentication) await SetEpicReconnectRequiredAsync(true, ct);
            throw;
        }
        finally { IsEpicBusy = false; IsLoading = false; }
    }

    public void CancelEpicSync() => _epicCancellation?.Cancel();
    public async Task DisconnectEpicAsync()
    {
        if (IsEpicBusy) return;
        await _downloads.DisconnectEpicAsync();
        await _epicSessions.DisconnectAsync();
        await SetEpicReconnectRequiredAsync(false);
        await _store.DisconnectAchievementProviderAsync("Epic");
        await LoadEpicConnectionAsync();
        await RefreshAsync();
        EpicStatus = StatusMessage = "Epic desconectado. Se conservan los juegos y el historial; su cuenta se muestra sin verificar.";
    }

    private async Task SaveEpicImportOptionAsync(bool value)
    {
        if (_suppressPreferenceWrites) return;
        try { await _store.SetPreferenceAsync("epic.onlyInstalled", value ? "true" : "false"); }
        catch { EpicStatus = "No se pudo guardar la opción de importación de Epic."; }
    }
}
