using System.ComponentModel;
using System.Runtime.CompilerServices;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.ViewModels;

public sealed class ConnectionCardViewModel : INotifyPropertyChanged
{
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
    private bool _lastConnected;
    private bool _lastNeedsReconnect;

    public ConnectionCardViewModel(string provider, string name, string logoAsset, bool isAvailable)
    {
        Provider = provider;
        Name = name;
        LogoAsset = logoAsset;
        IsAvailable = isAvailable;
        _summary = LocalizationService.Translate(isAvailable ? "Connect your account to import games." : "Coming soon");
        _actionLabel = isAvailable ? LocalizationService.Translate("Connect") : "";
    }

    public bool ConfirmRemoval { get => _confirmRemoval; set => Set(ref _confirmRemoval, value); }
    public string RemovalPrompt => LocalizationService.Format("Remove imported {0} games from the library? Installed files will be kept. Copies from other platforms will remain.", Name);
    public string Provider { get; }
    public string Name { get; }
    public string LogoAsset { get; }
    public string BrandInitials => Provider switch { "Steam" => "S", "Epic" => "EPIC", "GOG" => "GOG", "EA" => "EA", "Ubisoft" => "U", "Rockstar" => "R*", _ => "AM" };
    public bool IsAvailable { get; }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Account { get => _account; private set => Set(ref _account, value); }
    public string LastSync { get => _lastSync; private set => Set(ref _lastSync, value); }
    public string OperationStatus { get => _operationStatus; set => Set(ref _operationStatus, value); }
    public bool HasOperationError { get => _hasOperationError; set => Set(ref _hasOperationError, value); }
    public string ActionLabel { get => _actionLabel; private set => Set(ref _actionLabel, value); }
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }
    public bool NeedsReconnect { get => _needsReconnect; private set => Set(ref _needsReconnect, value); }
    public bool CanDisconnect { get => _canDisconnect; private set => Set(ref _canDisconnect, value); }
    public bool CanChangeAccount { get => _canChangeAccount; private set => Set(ref _canChangeAccount, value); }
    public bool IsBusy { get => _isBusy; set { if (Set(ref _isBusy, value)) OnPropertyChanged(nameof(CanRunAction)); } }
    public bool IsOperationBlocked { get => _isOperationBlocked; set { if (Set(ref _isOperationBlocked, value)) OnPropertyChanged(nameof(CanRunAction)); } }
    public bool CanRunAction => IsAvailable && !IsBusy && !IsOperationBlocked;
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public bool HasImportedLibrary { get => _hasImportedLibrary; private set => Set(ref _hasImportedLibrary, value); }

    public void Update(bool connected, bool needsReconnect, AccountLibrarySummary library)
    {
        _lastConnected = connected;
        _lastNeedsReconnect = needsReconnect;
        _library = library;
        IsConnected = connected;
        NeedsReconnect = needsReconnect;
        HasImportedLibrary = library.HasImportedLibrary;
        CanDisconnect = library.IsActive || connected || needsReconnect;
        CanChangeAccount = CanDisconnect;
        Account = connected || needsReconnect ? library.DisplayName ?? "" : "";
        Summary = connected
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
        ActionLabel = LocalizationService.Translate(needsReconnect ? "Reconnect" : connected ? "Sync" : "Connect");
    }

    public void RefreshLocalization()
    {
        if (_library is { } library)
            Update(_lastConnected, _lastNeedsReconnect, library);
        else
        {
            Summary = LocalizationService.Translate(IsAvailable ? "Connect your account to import games." : "Coming soon");
            ActionLabel = IsAvailable ? LocalizationService.Translate("Connect") : "";
        }
        OnPropertyChanged(nameof(OperationStatus));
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
