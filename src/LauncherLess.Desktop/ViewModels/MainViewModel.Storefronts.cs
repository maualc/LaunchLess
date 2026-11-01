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
}
