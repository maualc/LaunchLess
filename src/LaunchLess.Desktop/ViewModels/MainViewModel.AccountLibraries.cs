using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private string _gogConnectionStatus = "Ninguna biblioteca de cuenta importada";
    private bool _gogLibrarySessionVerified;
    private bool _gogLibraryNeedsReconnect;
    public string GogConnectionStatus { get => LocalizationService.Translate(_gogConnectionStatus); private set { _gogConnectionStatus = value; OnPropertyChanged(); } }
    public bool GogLibraryNeedsReconnect => _gogLibraryNeedsReconnect;
    public Func<CancellationToken, Task<Services.Friends.GogWebAccess?>>? ReadGogAchievementAccessAsync { get; set; }
    public Func<CancellationToken, Task<Services.Friends.EaWebAccess?>>? ReadEaAchievementAccessAsync { get; set; }
    public Func<CancellationToken, Task<Services.AccountLibraries.UbisoftWebSession?>>? ReadUbisoftAchievementSessionAsync { get; set; }
    public Func<Services.AccountLibraries.UbisoftWebSession, CancellationToken, Task>? SaveUbisoftAchievementSessionAsync { get; set; }
    public Func<CancellationToken, Task>? InvalidateUbisoftAchievementSessionAsync { get; set; }
    public Func<CancellationToken, Task<Services.Friends.XboxSession?>>? ReadXboxAchievementSessionAsync { get; set; }
    public Func<CancellationToken, Task>? InvalidateXboxAchievementSessionAsync { get; set; }

    public bool IsGogConnected => _gogLibrarySessionVerified && !_gogLibraryNeedsReconnect;
    public bool IsEaConnected => _webLibraryVerified.GetValueOrDefault("EA") && !_webLibraryNeedsReconnect.GetValueOrDefault("EA");
    public bool IsUbisoftConnected => _webLibraryVerified.GetValueOrDefault("Ubisoft") && !_webLibraryNeedsReconnect.GetValueOrDefault("Ubisoft");
    public bool IsXboxConnected => _webLibraryVerified.GetValueOrDefault("Xbox") && !_webLibraryNeedsReconnect.GetValueOrDefault("Xbox");

    private void NotifyAccountLibraryAchievementStateChanged()
    {
        OnPropertyChanged(nameof(IsGogConnected));
        OnPropertyChanged(nameof(IsEaConnected));
        OnPropertyChanged(nameof(IsUbisoftConnected));
        OnPropertyChanged(nameof(IsXboxConnected));
        OnPropertyChanged(nameof(CanSyncAllAchievements));
        OnPropertyChanged(nameof(CanSyncSelectedCopy));
        (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
    }

    public void MarkGogReconnectRequired()
    {
        _gogLibrarySessionVerified = false;
        _gogLibraryNeedsReconnect = true;
        NotifyAccountLibraryAchievementStateChanged();
    }

    public void MarkGogDisconnected()
    {
        _gogLibrarySessionVerified = false;
        _gogLibraryNeedsReconnect = false;
        NotifyAccountLibraryAchievementStateChanged();
    }

    // The stores whose library is tracked alongside GOG (web session, OAuth, or API key).
    public static readonly string[] WebSessionLibraryProviders = ["EA", "Ubisoft", "BattleNet", "Rockstar", "Xbox", "Itch"];
    private readonly Dictionary<string, bool> _webLibraryVerified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _webLibraryNeedsReconnect = new(StringComparer.Ordinal);

    public bool AccountLibraryNeedsReconnect(string provider) => provider == "GOG" ? _gogLibraryNeedsReconnect
        : _webLibraryNeedsReconnect.GetValueOrDefault(provider);

    public async Task MarkAccountLibraryReconnectRequiredAsync(string provider, CancellationToken ct = default)
    {
        if (provider == "GOG")
        {
            MarkGogReconnectRequired();
            await _store.SetPreferenceAsync("gog.libraryAuth.needsReconnect", "true", ct);
            return;
        }
        _webLibraryVerified[provider] = false;
        _webLibraryNeedsReconnect[provider] = true;
        await _store.SetPreferenceAsync(LibraryStore.AccountLibraryReconnectKey(provider), "true", ct);
        NotifyAccountLibraryAchievementStateChanged();
    }

    public async Task DisconnectAccountLibraryAsync(string provider, CancellationToken ct = default)
    {
        await _store.DisconnectAccountLibraryAsync(provider, ct);
        _webLibraryVerified[provider] = false;
        _webLibraryNeedsReconnect[provider] = false;
        NotifyAccountLibraryAchievementStateChanged();
        await RefreshConnectionCardsAsync(ct);
    }

    private async Task LoadAccountLibrariesAsync(CancellationToken ct = default)
    {
        GogConnectionStatus = await _store.GetAccountLibraryStatusAsync("GOG", ct);
        var library = await _store.GetAccountLibrarySummaryAsync("GOG", ct);
        _gogLibraryNeedsReconnect = await _store.GetPreferenceAsync("gog.libraryAuth.needsReconnect", ct) == "true";
        _gogLibrarySessionVerified = library.IsActive && library.HasImportedLibrary && !_gogLibraryNeedsReconnect;
        foreach (var provider in WebSessionLibraryProviders)
        {
            var summary = await _store.GetAccountLibrarySummaryAsync(provider, ct);
            var reconnect = await _store.GetPreferenceAsync(LibraryStore.AccountLibraryReconnectKey(provider), ct) == "true";
            _webLibraryNeedsReconnect[provider] = reconnect;
            _webLibraryVerified[provider] = summary.IsActive && summary.HasImportedLibrary && !reconnect;
        }
        NotifyAccountLibraryAchievementStateChanged();
    }

    public async Task ImportAccountLibraryAsync(AccountLibrarySnapshot snapshot, CancellationToken ct = default, bool throwOnFailure = false,
        bool restoreRemoved = true, MediaRequestTrigger mediaTrigger = MediaRequestTrigger.Manual)
    {
        if (IsLoading || IsEpicBusy)
        {
            if (throwOnFailure) throw new InvalidOperationException("Espera a que termine la operación de biblioteca antes de activar GOG.");
            return;
        }
        try
        {
            IsLoading = true; StatusMessage = LocalizationService.Format("Importando la biblioteca de {0}…", snapshot.Provider);
            if (snapshot.Provider == "Xbox" && (await MediaPolicy.EvaluateAsync(GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.CatalogQuery, mediaTrigger, ct)).Allowed)
            {
                using var catalog = new XboxStoreMediaProvider();
                snapshot = await catalog.FillLibraryArtworkAsync(snapshot, ct);
            }
            var report = await Task.Run(() => _store.ApplyAccountLibraryAsync(snapshot, ct), ct);
            if (restoreRemoved) await _store.RestoreRemovedImportsAsync(snapshot.Provider, snapshot.AccountId, ct);
            if (snapshot.Provider == "GOG")
            {
                _gogLibrarySessionVerified = true;
                _gogLibraryNeedsReconnect = false;
                await _store.DeletePreferencesAsync(["gog.libraryAuth.needsReconnect"], ct);
            }
            else
            {
                _webLibraryVerified[snapshot.Provider] = true;
                _webLibraryNeedsReconnect[snapshot.Provider] = false;
                await _store.DeletePreferencesAsync([LibraryStore.AccountLibraryReconnectKey(snapshot.Provider)], ct);
            }
            await LoadAccountLibrariesAsync(ct);
            await RefreshAsync(ct, throwOnFailure: true);
            await RefreshConnectionCardsAsync(ct);
            StatusMessage = LocalizationService.Format("{0}: {1} juegos · {2} añadidos · {3} copias agrupadas · {4} actualizados.", snapshot.Provider, report.Total, report.Added, report.Linked, report.Updated);
        }
        catch { StatusMessage = LocalizationService.Format("No se pudo guardar la biblioteca de {0}. Los juegos guardados se conservan.", snapshot.Provider); if (throwOnFailure) throw; }
        finally { IsLoading = false; }
    }
}
