using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private string _gogConnectionStatus = "Ninguna biblioteca de cuenta importada";
    private bool _gogLibrarySessionVerified;
    private bool _gogLibraryNeedsReconnect;
    public string GogConnectionStatus { get => LocalizationService.Translate(_gogConnectionStatus); private set { _gogConnectionStatus = value; OnPropertyChanged(); } }
    public bool GogLibraryNeedsReconnect => _gogLibraryNeedsReconnect;

    public void MarkGogReconnectRequired()
    {
        _gogLibrarySessionVerified = false;
        _gogLibraryNeedsReconnect = true;
    }

    public void MarkGogDisconnected()
    {
        _gogLibrarySessionVerified = false;
        _gogLibraryNeedsReconnect = false;
    }

    private async Task LoadAccountLibrariesAsync(CancellationToken ct = default)
    {
        GogConnectionStatus = await _store.GetAccountLibraryStatusAsync("GOG", ct);
    }

    public async Task ImportAccountLibraryAsync(AccountLibrarySnapshot snapshot, CancellationToken ct = default, bool throwOnFailure = false)
    {
        if (IsLoading || IsEpicBusy)
        {
            if (throwOnFailure) throw new InvalidOperationException("Espera a que termine la operación de biblioteca antes de activar GOG.");
            return;
        }
        try
        {
            IsLoading = true; StatusMessage = LocalizationService.Format("Importando la biblioteca de {0}…", snapshot.Provider);
            var report = await Task.Run(() => _store.ApplyAccountLibraryAsync(snapshot, ct), ct);
            await _store.RestoreRemovedImportsAsync(snapshot.Provider, snapshot.AccountId, ct);
            _gogLibrarySessionVerified = true;
            _gogLibraryNeedsReconnect = false;
            await LoadAccountLibrariesAsync(ct);
            await RefreshAsync(ct);
            await RefreshConnectionCardsAsync(ct);
            StatusMessage = LocalizationService.Format("{0}: {1} juegos · {2} añadidos · {3} copias agrupadas · {4} actualizados.", snapshot.Provider, report.Total, report.Added, report.Linked, report.Updated);
        }
        catch { StatusMessage = LocalizationService.Format("No se pudo guardar la biblioteca de {0}. Los juegos guardados se conservan.", snapshot.Provider); if (throwOnFailure) throw; }
        finally { IsLoading = false; }
    }
}
