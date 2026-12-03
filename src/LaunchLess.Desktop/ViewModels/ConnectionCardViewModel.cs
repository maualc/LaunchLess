using System.ComponentModel;
using System.Runtime.CompilerServices;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Storefronts;

namespace LaunchLess.Desktop.ViewModels;

public sealed class ConnectionCardViewModel : INotifyPropertyChanged
{
    public static readonly TimeSpan DefaultOperationStatusAutoClearDelay = TimeSpan.FromSeconds(10);
    internal static TimeSpan OperationStatusAutoClearDelay { get; set; } = DefaultOperationStatusAutoClearDelay;

    private readonly object _autoClearGate = new();
    private CancellationTokenSource? _operationStatusClearCts;
    private bool _confirmRemoval;
    private string _summary;
    private string _account = "";
    private string _lastSync = "";
    private string _operationStatus = "";
    private bool _hasOperationError;
    private string _actionLabel;
    private bool _isConnected;
    private bool _needsReconnect;
    private bool _canDisconnect;
    private bool _canChangeAccount;
    private bool _isBusy;
    private bool _isOperationBlocked;
    private bool _isExpanded;
    private bool _hasImportedLibrary;
    private AccountLibrarySummary? _library;
    private ConnectionHealthSnapshot? _health;
    private int? _importedFriendsCount;
    private bool _lastConnected;
    private bool _lastNeedsReconnect;
    private string _healthBadgeText = "";
    private string _healthStateKey = nameof(ConnectionHealthState.NotConfigured);
    private string _inventoryBreakdownText = "";
    private string _freshnessText = "";
    private readonly bool _accountLibraryAvailable;
    private readonly bool _canOpenClient;

    public ConnectionCardViewModel(string provider, string name, string logoAsset, StorefrontCapability capabilities)
    {
        Provider = provider;
        Name = name;
        LogoAsset = logoAsset;
        Capabilities = capabilities;
        _accountLibraryAvailable = capabilities.Has(StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary);
        _canOpenClient = capabilities.Has(StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate);
        IsAvailable = _accountLibraryAvailable || _canOpenClient;
        _summary = LocalizationService.Translate(_accountLibraryAvailable
            ? "Connect your account to import games."
            : _canOpenClient ? "Account library access is pending verification. Detect installed games from Library." : "Coming soon");
        _actionLabel = LocalizationService.Translate(_accountLibraryAvailable ? "Connect" : _canOpenClient ? "Open client" : "");
    }

    public bool ConfirmRemoval { get => _confirmRemoval; set => Set(ref _confirmRemoval, value); }
    public string RemovalPrompt => LocalizationService.Format("Remove imported {0} games from the library? Installed files will be kept. Copies from other platforms will remain.", Name);
    public string Provider { get; }
    public string Name { get; }
    public string LogoAsset { get; }
    public StorefrontCapability Capabilities { get; }
    public string BrandInitials => Provider switch { "Steam" => "S", "Epic" => "EPIC", "GOG" => "GOG", "EA" => "EA", "Ubisoft" => "U", "Rockstar" => "R*", "BattleNet" => "B", "Xbox" => "XB", "Itch" => "IT", _ => "AM" };
    public bool IsAvailable { get; }
    public bool HasAccountLibraryCapability => _accountLibraryAvailable;
    public bool CanOpenClient => _canOpenClient;
    public string Summary
    {
        get => _importedFriendsCount is { } count
            ? LocalizationService.FormatKey(count == 1 ? "ConnectionOneFriendImported" : "ConnectionFriendsImported", count) + " · " + _summary
            : _summary;
        private set => Set(ref _summary, value);
    }
    public string Account { get => _account; private set => Set(ref _account, value); }
    public string LastSync { get => _lastSync; private set => Set(ref _lastSync, value); }
    public string OperationStatus
    {
        get => _operationStatus;
        set
        {
            var normalized = value ?? "";
            Set(ref _operationStatus, normalized);
            if (string.IsNullOrEmpty(normalized))
                CancelOperationStatusAutoClear();
            else if (!_isBusy)
                ScheduleOperationStatusAutoClear();
        }
    }
    public bool HasOperationError { get => _hasOperationError; set => Set(ref _hasOperationError, value); }
    public string ActionLabel { get => _actionLabel; private set => Set(ref _actionLabel, value); }
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }
    public bool NeedsReconnect { get => _needsReconnect; private set => Set(ref _needsReconnect, value); }
    public bool CanDisconnect { get => _canDisconnect; private set => Set(ref _canDisconnect, value); }
    public bool CanChangeAccount { get => _canChangeAccount; private set => Set(ref _canChangeAccount, value); }
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanRunAction));
            if (value) CancelOperationStatusAutoClear();
            else ScheduleOperationStatusAutoClear();
        }
    }
    public bool IsOperationBlocked { get => _isOperationBlocked; set { if (Set(ref _isOperationBlocked, value)) OnPropertyChanged(nameof(CanRunAction)); } }
    public bool CanRunAction => IsAvailable && !IsBusy && !IsOperationBlocked;
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public bool HasImportedLibrary { get => _hasImportedLibrary; private set => Set(ref _hasImportedLibrary, value); }
    public ConnectionHealthSnapshot? Health => _health;
    public string HealthBadgeText { get => _healthBadgeText; private set => Set(ref _healthBadgeText, value); }
    public string HealthStateKey { get => _healthStateKey; private set => Set(ref _healthStateKey, value); }
    public string InventoryBreakdownText { get => _inventoryBreakdownText; private set => Set(ref _inventoryBreakdownText, value); }
    public string FreshnessText { get => _freshnessText; private set => Set(ref _freshnessText, value); }

    internal string? ActiveAccountId => _library is { IsActive: true } ? _library.ExternalAccountId : null;
    internal bool CanSyncLibrary => (IsConnected && !NeedsReconnect) || (Provider == "BattleNet" && ActiveAccountId is not null);

    internal void SetImportedFriendsCount(int? count) => Set(ref _importedFriendsCount, count, nameof(Summary));

    public void Update(bool connected, bool needsReconnect, AccountLibrarySummary library, ConnectionHealthSnapshot? health = null)
    {
        _lastConnected = connected;
        _lastNeedsReconnect = needsReconnect;
        var previousAccount = ActiveAccountId;
        _library = library;
        if (previousAccount != ActiveAccountId) SetImportedFriendsCount(null);
        IsConnected = connected;
        NeedsReconnect = needsReconnect;
        HasImportedLibrary = library.HasImportedLibrary;
        CanDisconnect = library.IsActive || connected || needsReconnect;
        CanChangeAccount = CanDisconnect;
        Account = connected || needsReconnect ? library.DisplayName ?? "" : "";
        Summary = !_accountLibraryAvailable
            ? LocalizationService.Translate(_canOpenClient ? "Account library access is pending verification. Detect installed games from Library." : "Coming soon")
            : connected
            ? library.HasImportedLibrary
                ? LocalizationService.Format("{0} games imported", library.ImportedGameCount)
                : LocalizationService.Translate("Library pending import")
            : needsReconnect && library.HasImportedLibrary
                ? LocalizationService.Translate("Reconnect to update your library")
                : library.HasImportedLibrary
                    ? LocalizationService.Format("{0} games saved · connect to update", library.ImportedGameCount)
                    : LocalizationService.Translate("Connect your account to import games.");
        LastSync = library.LastSuccessfulSyncUtc is { } last
            ? LocalizationService.Format("Last synced: {0}", last.ToLocalTime().ToString("g", LocalizationService.ProviderCulture))
            : library.IsActive ? LocalizationService.Translate("Not yet synchronized") : "";
        ActionLabel = LocalizationService.Translate(needsReconnect ? "Reconnect" : connected ? "Sync" : _canOpenClient && !_accountLibraryAvailable ? "Open client" : "Connect");

        var effectiveHealth = health ?? ConnectionHealthSnapshotBuilder.Build(
            Provider,
            _accountLibraryAvailable,
            connected,
            needsReconnect,
            _isBusy,
            library,
            new ProviderCopyCounts(0, library.ImportedGameCount, 0));
        ApplyHealthSnapshot(effectiveHealth);
    }

    public void ApplyHealthSnapshot(ConnectionHealthSnapshot snapshot)
    {
        _health = snapshot;
        OnPropertyChanged(nameof(Health));
        HealthStateKey = snapshot.HealthState.ToString();
        HealthBadgeText = snapshot.HealthState switch
        {
            ConnectionHealthState.Connected => LocalizationService.TranslateKey("ConnectionHealthConnected"),
            ConnectionHealthState.LocalOnly => LocalizationService.TranslateKey("ConnectionHealthLocalOnly"),
            ConnectionHealthState.Syncing => LocalizationService.TranslateKey("ConnectionHealthSyncing"),
            ConnectionHealthState.ReconnectRequired => LocalizationService.TranslateKey("ConnectionHealthReconnectRequired"),
            ConnectionHealthState.Offline => LocalizationService.TranslateKey("ConnectionHealthOffline"),
            ConnectionHealthState.Partial => LocalizationService.TranslateKey("ConnectionHealthPartial"),
            ConnectionHealthState.RecoverableError => LocalizationService.TranslateKey("ConnectionHealthRecoverableError"),
            _ => LocalizationService.TranslateKey("ConnectionHealthNotConfigured")
        };

        var parts = new List<string>(3);
        if (snapshot.InstalledCount > 0)
            parts.Add(LocalizationService.FormatKey("ConnectionInventoryInstalledCount", snapshot.InstalledCount));
        var showZeroAccountCount = _accountLibraryAvailable
            && (IsConnected || NeedsReconnect || HasImportedLibrary
                || snapshot.HealthState is ConnectionHealthState.Connected
                    or ConnectionHealthState.ReconnectRequired
                    or ConnectionHealthState.Offline
                    or ConnectionHealthState.Partial
                    or ConnectionHealthState.RecoverableError);
        if (snapshot.AccountLibraryCount > 0 || showZeroAccountCount)
            parts.Add(LocalizationService.FormatKey("ConnectionInventoryAccountCount", snapshot.AccountLibraryCount));
        if (snapshot.RetiredCount > 0)
            parts.Add(LocalizationService.FormatKey("ConnectionInventoryRetiredCount", snapshot.RetiredCount));
        InventoryBreakdownText = string.Join(" · ", parts);

        if (snapshot.PreservedStaleInventory)
        {
            var preservedNote = snapshot.HealthState == ConnectionHealthState.ReconnectRequired
                ? LocalizationService.FormatKey("ConnectionHealthExpiredPreserved", snapshot.AccountLibraryCount)
                : LocalizationService.FormatKey("ConnectionHealthOfflinePreserved", snapshot.AccountLibraryCount);
            FreshnessText = snapshot.LastValidSyncAtUtc is { } validSync
                ? LocalizationService.FormatKey("ConnectionLastValidSyncWithNote",
                    validSync.ToLocalTime().ToString("g", LocalizationService.ProviderCulture),
                    preservedNote)
                : preservedNote;
        }
        else if (snapshot.LastValidSyncAtUtc is { } valid)
        {
            FreshnessText = LocalizationService.FormatKey("ConnectionLastValidSync",
                valid.ToLocalTime().ToString("g", LocalizationService.ProviderCulture));
        }
        else
        {
            FreshnessText = "";
        }
    }

    public void RefreshLocalization()
    {
        if (_library is { } library)
            Update(_lastConnected, _lastNeedsReconnect, library, _health);
        else
        {
            Summary = LocalizationService.Translate(_accountLibraryAvailable
                ? "Connect your account to import games."
                : _canOpenClient ? "Account library access is pending verification. Detect installed games from Library." : "Coming soon");
            ActionLabel = LocalizationService.Translate(_accountLibraryAvailable ? "Connect" : _canOpenClient ? "Open client" : "");
            if (_health is { } health) ApplyHealthSnapshot(health);
        }
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(OperationStatus));
    }

    internal void CancelOperationStatusAutoClear()
    {
        CancellationTokenSource? previous;
        lock (_autoClearGate)
        {
            previous = _operationStatusClearCts;
            _operationStatusClearCts = null;
        }
        DisposeTokenSource(previous);
    }

    private void ScheduleOperationStatusAutoClear()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? next = null;
        var delay = OperationStatusAutoClearDelay;
        lock (_autoClearGate)
        {
            previous = _operationStatusClearCts;
            _operationStatusClearCts = null;
            if (!_isBusy && !string.IsNullOrEmpty(_operationStatus) && delay > TimeSpan.Zero)
            {
                next = new CancellationTokenSource();
                _operationStatusClearCts = next;
            }
        }
        DisposeTokenSource(previous);
        if (next is not null) _ = AutoClearOperationStatusAsync(next, delay);
    }

    private async Task AutoClearOperationStatusAsync(CancellationTokenSource cts, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, cts.Token);
            lock (_autoClearGate)
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_operationStatusClearCts, cts) || _isBusy)
                    return;
                _operationStatusClearCts = null;
            }
            cts.Dispose();
            HasOperationError = false;
            OperationStatus = "";
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static void DisposeTokenSource(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(property);
        return true;
    }
    private void OnPropertyChanged([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
