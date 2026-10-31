using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private string _gogConnectionStatus = "Ninguna biblioteca de cuenta importada";
    public string GogConnectionStatus { get => _gogConnectionStatus; private set { _gogConnectionStatus = LocalizationService.Translate(value); OnPropertyChanged(); } }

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
            IsLoading = true; StatusMessage = $"Importando la biblioteca de {snapshot.Provider}…";
            var report = await Task.Run(() => _store.ApplyAccountLibraryAsync(snapshot, ct), ct);
            await LoadAccountLibrariesAsync(ct);
            await RefreshAsync(ct);
            StatusMessage = $"{snapshot.Provider}: {report.Total} juegos · {report.Added} añadidos · {report.Linked} copias agrupadas · {report.Updated} actualizados.";
        }
        catch { StatusMessage = $"No se pudo guardar la biblioteca de {snapshot.Provider}. Los juegos guardados se conservan."; if (throwOnFailure) throw; }
        finally { IsLoading = false; }
    }
}
