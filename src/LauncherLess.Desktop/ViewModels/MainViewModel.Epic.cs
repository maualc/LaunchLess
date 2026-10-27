using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly EpicApiClient EpicApi = new();
    private EpicSessionManager _epicSessions = null!;
    private EpicLibrarySyncService _epicSync = null!;
    private CancellationTokenSource? _epicCancellation;
    private bool _isEpicBusy;
    private bool _isEpicConnected;
    private bool _epicOnlyInstalled;
    private string _epicDisplayName = "Sin cuenta conectada";
    private string _epicStatus = "Conecta tu cuenta para importar también juegos no instalados.";
    private string _epicLastSync = "Biblioteca de cuenta pendiente de sincronizar";

    public bool IsEpicBusy { get => _isEpicBusy; private set { _isEpicBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEpicIdle)); } }
    public bool IsEpicIdle => !IsEpicBusy;
    public bool IsEpicConnected { get => _isEpicConnected; private set { _isEpicConnected = value; OnPropertyChanged(); } }
    public string EpicDisplayName { get => _epicDisplayName; private set { _epicDisplayName = value; OnPropertyChanged(); } }
    public string EpicStatus { get => _epicStatus; private set { _epicStatus = value; OnPropertyChanged(); } }
    public string EpicLastSyncLabel { get => _epicLastSync; private set { _epicLastSync = value; OnPropertyChanged(); } }
    public bool IsEpicInstallAction => SelectedGameCopy?.Store == "Epic" && !SelectedGameCopy.IsInstalled;
    public string SelectedLaunchLabel => IsEpicInstallAction ? "ABRIR EPIC" : "JUGAR";
    public string? SelectedHeroArtwork => SelectedGame?.CoverPath ?? (SelectedGameCopy is { } copy ? Services.GameArtworkResolver.EpicBackground(copy) : null) ?? SelectedGame?.HeroArtworkSource;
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
                var session = EpicSessionProtector.Unprotect(await File.ReadAllBytesAsync(pending, ct));
                if (session.AccountId.Length == 0 || session.RefreshToken.Length == 0) throw new System.Security.Cryptography.CryptographicException();
                await _epicSessions.SaveAsync(session, ct);
                File.Delete(pending);
            }
            var saved = await _store.GetEpicSessionAsync(ct);
            IsEpicConnected = saved is not null;
            EpicDisplayName = saved is { } state ? string.IsNullOrWhiteSpace(state.Account.DisplayName) ? "Cuenta Epic conectada" : state.Account.DisplayName : "Sin cuenta conectada";
            EpicLastSyncLabel = saved?.Account.LastSyncUtc is { } last ? $"Última sincronización: {last.ToLocalTime():g}" : "Biblioteca de cuenta pendiente de sincronizar";
            EpicStatus = IsEpicConnected ? "Sesión guardada. Sincroniza para comprobar y actualizar la biblioteca." : "Conecta tu cuenta para importar también juegos no instalados.";
            _epicOnlyInstalled = await _store.GetPreferenceAsync("epic.onlyInstalled", ct) == "true";
            OnPropertyChanged(nameof(EpicOnlyInstalled));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            IsEpicConnected = false;
            EpicStatus = "No se pudo abrir la sesión guardada de Epic. Vuelve a conectar; los juegos se conservan.";
        }
    }

    public async Task ConnectEpicAsync(EpicAuthenticationResult result)
    {
        if (IsEpicBusy) return;
        await _epicSessions.SaveAsync(result.Session);
        await LoadEpicConnectionAsync();
        await SyncEpicAsync();
    }

    public async Task SyncEpicAsync()
    {
        if (IsEpicBusy) return;
        _epicCancellation?.Dispose();
        _epicCancellation = new CancellationTokenSource();
        var ct = _epicCancellation.Token;
        IsEpicBusy = true; IsLoading = true;
        try
        {
            var progress = new Progress<string>(message => { if (!ct.IsCancellationRequested) { EpicStatus = message; StatusMessage = message; } });
            var report = await _epicSync.SyncAsync(EpicOnlyInstalled, progress, ct);
            await LoadEpicConnectionAsync(ct);
            ResetLibraryFilters();
            if (!await RefreshAsync(ct)) { EpicStatus = "Epic se guardó, pero la vista no pudo recargarse. Pulsa Actualizar para reintentar."; return; }
            SelectedPageIndex = 0; IsLibraryHome = true;
            EpicStatus = $"Epic actualizado: {report.TotalItems} elementos · {report.Added} juegos añadidos · {report.Updated} copias actualizadas · {report.Linked} vinculadas · {report.Installed} instalados · {report.Excluded} excluidos · {report.Pending} pendientes de catálogo.";
            EpicStatus += $" Horas actualizadas: {report.PlaytimeUpdated} · medios: {report.MediaUpdated} · tareas de medios/horas pendientes: {report.EnrichmentPending}.";
            if (!report.InstallationComplete) EpicStatus += " Algunas instalaciones no se pudieron verificar; se conservaron sus datos anteriores.";
            StatusMessage = EpicStatus;
        }
        catch (OperationCanceledException) { EpicStatus = StatusMessage = "Sincronización de Epic cancelada. Se conservan los datos guardados."; }
        catch (EpicApiException exception) { EpicStatus = StatusMessage = exception.Message; }
        catch (Exception) { EpicStatus = StatusMessage = "No se pudo guardar o leer la biblioteca de Epic. Vuelve a intentarlo; los datos anteriores se conservan."; }
        finally { IsEpicBusy = false; IsLoading = false; }
    }

    public void CancelEpicSync() => _epicCancellation?.Cancel();
    public async Task DisconnectEpicAsync()
    {
        if (IsEpicBusy) return;
        await _epicSessions.DisconnectAsync();
        await LoadEpicConnectionAsync();
        await RefreshAsync();
        EpicStatus = StatusMessage = "Epic desconectado. Se conservan los juegos y el historial; su cuenta se muestra sin verificar.";
    }

    private async Task SaveEpicImportOptionAsync(bool value)
    {
        try { await _store.SetPreferenceAsync("epic.onlyInstalled", value ? "true" : "false"); }
        catch { EpicStatus = "No se pudo guardar la opción de importación de Epic."; }
    }
}
