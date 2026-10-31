namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public async Task ReloadStorefrontConnectionAsync(string provider)
    {
        if (provider == "Steam") await LoadSteamConnectionStateAsync(default);
        else if (provider == "Epic") { await _epicSessions.InvalidateAsync(); await LoadEpicConnectionAsync(); }
        else await LoadAccountLibrariesAsync();
        await RefreshAsync();
    }
    public string SteamStorefrontStatus => StorefrontStatus("Steam");
    public string EpicStorefrontStatus => StorefrontStatus("Epic");
    public string GogStorefrontStatus => StorefrontStatus("GOG");
    private string StorefrontStatus(string provider) => LocalizationService.Translate(ProviderSessionCanSynchronize(provider)
        ? "Tiendas comparte el acceso web con esta conexión."
        : "La sesión web requiere validación en Tiendas. La sincronización está suspendida.");

    public void NotifyStorefrontSessionChanged(string provider)
    {
        if (!ProviderSessionCanSynchronize(provider))
        {
            if (provider == "Epic") _epicCancellation?.Cancel();
            if (SelectedGameCopy?.Store == provider) _achievementSyncCancellation?.Cancel();
            _achievementQueueCancellation?.Cancel();
        }
        OnPropertyChanged(nameof(SteamStorefrontStatus)); OnPropertyChanged(nameof(EpicStorefrontStatus)); OnPropertyChanged(nameof(GogStorefrontStatus));
        OnPropertyChanged(nameof(CanSyncSelectedCopy)); OnPropertyChanged(nameof(CanSyncAllAchievements));
        SyncAchievementsCommand.NotifyCanExecuteChanged(); SyncAllAchievementsCommand.NotifyCanExecuteChanged();
    }
}
