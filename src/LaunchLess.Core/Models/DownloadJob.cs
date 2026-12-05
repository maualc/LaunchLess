using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace LaunchLess.Desktop.Models;

public enum DownloadTargetPlatform { Windows, LinuxProton, LinuxNative }

public sealed class DownloadJob : INotifyPropertyChanged
{
    private string _state;
    private double _progressPercent;
    private long _bytesDownloaded;
    private long _totalBytes;
    private long _speedBytesPerSecond;
    private string? _errorMessage;
    private int _priority;
    private string _progressPhase;
    private double _phaseProgressPercent;
    private DateTimeOffset? _scheduledForUtc;

    public DownloadJob(string id, long gameId, long gameCopyId, string store, string externalId, string title,
        string installRoot, string installPath, string language, string operation = "Install", string state = "Queued",
        double progressPercent = 0, long bytesDownloaded = 0, long totalBytes = 0,
        long speedBytesPerSecond = 0, string? errorMessage = null,
        DateTimeOffset? createdAtUtc = null, DateTimeOffset? updatedAtUtc = null,
        string? accountExternalId = null, string? copyStableId = null, string? libraryIdentity = null,
        string? providerNamespace = null, string? catalogItemId = null, string? artifactId = null,
        int priority = (int)DownloadPriority.Normal, long queueOrder = 0, string? failureCode = null,
        string? failureDiagnostic = null, string? pauseReason = null,
        long? estimatedDownloadBytes = null, long? estimatedInstalledBytes = null, long? requiredFreeBytes = null,
        string? estimateSource = null, DateTimeOffset? estimateUpdatedAtUtc = null,
        string progressPhase = "Preparing", double phaseProgressPercent = 0, DateTimeOffset? scheduledForUtc = null,
        DownloadDlcSelectionMode dlcSelectionMode = DownloadDlcSelectionMode.SkipAll, IReadOnlyList<string>? selectedDlcIds = null)
    {
        Id = id; GameId = gameId; GameCopyId = gameCopyId; Store = store; ExternalId = externalId; Title = title;
        InstallRoot = installRoot; InstallPath = installPath; Language = language; Operation = operation; _state = DownloadJobStateCodec.Normalize(state);
        _progressPercent = progressPercent; _bytesDownloaded = bytesDownloaded; _totalBytes = totalBytes;
        _speedBytesPerSecond = speedBytesPerSecond; _errorMessage = errorMessage;
        AccountExternalId = accountExternalId; CopyStableId = copyStableId; LibraryIdentity = libraryIdentity;
        ProviderNamespace = providerNamespace; CatalogItemId = catalogItemId; ArtifactId = artifactId;
        _priority = Math.Clamp(priority, (int)DownloadPriority.Low, (int)DownloadPriority.High);
        QueueOrder = Math.Max(0, queueOrder); FailureCode = failureCode; FailureDiagnostic = failureDiagnostic;
        PauseReason = pauseReason; EstimatedDownloadBytes = estimatedDownloadBytes; EstimatedInstalledBytes = estimatedInstalledBytes;
        RequiredFreeBytes = requiredFreeBytes; EstimateSource = estimateSource; EstimateUpdatedAtUtc = estimateUpdatedAtUtc;
        _progressPhase = NormalizeProgressPhase(progressPhase); _phaseProgressPercent = Math.Clamp(phaseProgressPercent, 0, 100);
        _scheduledForUtc = scheduledForUtc?.ToUniversalTime();
        DlcSelectionMode = dlcSelectionMode;
        SelectedDlcIds = selectedDlcIds is { Count: > 0 }
            ? selectedDlcIds.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : Array.Empty<string>();
        CreatedAtUtc = createdAtUtc ?? DateTimeOffset.UtcNow; UpdatedAtUtc = updatedAtUtc ?? CreatedAtUtc;
    }

    public string Id { get; }
    public long GameId { get; }
    public long GameCopyId { get; }
    public string Store { get; }
    public string ExternalId { get; }
    public string Title { get; }
    private string? _artworkSource;
    public string? ArtworkSource { get => _artworkSource; internal set => Set(ref _artworkSource, value); }
    public string InstallRoot { get; }
    public string InstallPath { get; }
    public string Language { get; }
    public string Operation { get; }
    public DownloadTargetPlatform TargetPlatform { get; init; }
    public DownloadDlcSelectionMode DlcSelectionMode { get; }
    public IReadOnlyList<string> SelectedDlcIds { get; }
    public string DlcSummaryLabel => DlcSelectionMode switch
    {
        DownloadDlcSelectionMode.AllOwned => LocalizationService.TranslateKey("DownloadDlcAllOwned"),
        DownloadDlcSelectionMode.SelectedOnly when SelectedDlcIds.Count > 0 =>
            LocalizationService.FormatKey("DownloadDlcSelectedCount", SelectedDlcIds.Count),
        _ => ""
    };
    public string? AccountExternalId { get; internal set; }
    public string? CopyStableId { get; internal set; }
    public string? LibraryIdentity { get; internal set; }
    public string? ProviderNamespace { get; internal set; }
    public string? CatalogItemId { get; internal set; }
    public string? ArtifactId { get; internal set; }
    public DownloadPriority Priority
    {
        get => (DownloadPriority)_priority;
        internal set { var next = Math.Clamp((int)value, 0, 2); if (_priority != next) { _priority = next; OnPropertyChanged(); OnPropertyChanged(nameof(PriorityLabel)); } }
    }
    public string PriorityLabel => LocalizationService.Translate(Priority switch
    {
        DownloadPriority.High => "High priority", DownloadPriority.Low => "Low priority", _ => "Normal priority"
    });
    public long QueueOrder { get; internal set; }
    public string? FailureCode { get; internal set; }
    public string? FailureDiagnostic { get; internal set; }
    public string? PauseReason { get; internal set; }
    public long? EstimatedDownloadBytes { get; internal set; }
    public long? EstimatedInstalledBytes { get; internal set; }
    public long? RequiredFreeBytes { get; internal set; }
    public string? EstimateSource { get; internal set; }
    public DateTimeOffset? EstimateUpdatedAtUtc { get; internal set; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset UpdatedAtUtc { get; internal set; }
    public DateTimeOffset? ScheduledForUtc
    {
        get => _scheduledForUtc;
        internal set
        {
            var next = value?.ToUniversalTime();
            if (Set(ref _scheduledForUtc, next))
            {
                OnPropertyChanged(nameof(IsScheduled));
                OnPropertyChanged(nameof(ScheduledForLocalLabel));
            }
        }
    }
    public bool IsScheduled => (StateKind is DownloadJobState.Queued or DownloadJobState.Paused)
        && ScheduledForUtc is DateTimeOffset when && when > DateTimeOffset.UtcNow;
    public string ScheduledForLocalLabel => ScheduledForUtc is DateTimeOffset scheduled
        ? LocalizationService.Format("Scheduled for {0}", scheduled.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)) : "";
    public string State
    {
        get => _state;
        internal set
        {
            var next = DownloadJobStateCodec.Normalize(value);
            if (!DownloadJobStateCodec.IsTransitionAllowed(_state, next)) next = "NeedsReview";
            if (Set(ref _state, next))
            {
                OnPropertyChanged(nameof(StateKind)); OnPropertyChanged(nameof(StateLabel));
                OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(CanChangePriority)); OnPropertyChanged(nameof(CanReorder));
                OnPropertyChanged(nameof(CanResume)); OnPropertyChanged(nameof(CanRetry));
                OnPropertyChanged(nameof(CanDeletePartial)); OnPropertyChanged(nameof(CanRemoveHistory));
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(QueueSectionLabel)); OnPropertyChanged(nameof(LocalizedErrorMessage));
                OnPropertyChanged(nameof(IsProgressIndeterminate)); OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(IsScheduled));
            }
        }
    }
    public DownloadJobState StateKind => DownloadJobStateCodec.Parse(State);
    public double ProgressPercent { get => _progressPercent; internal set { if (Set(ref _progressPercent, Math.Clamp(value, 0, 100))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); OnPropertyChanged(nameof(IsProgressIndeterminate)); OnPropertyChanged(nameof(DisplayProgressPercent)); } } }
    public string ProgressPhase
    {
        get => _progressPhase;
        internal set
        {
            var normalized = NormalizeProgressPhase(value);
            if (Set(ref _progressPhase, normalized)) { OnPropertyChanged(nameof(ProgressPhaseLabel)); OnPropertyChanged(nameof(IsProgressIndeterminate)); OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(DisplayProgressPercent)); }
        }
    }
    public double PhaseProgressPercent
    {
        get => _phaseProgressPercent;
        internal set { if (Set(ref _phaseProgressPercent, Math.Clamp(value, 0, 100))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(IsProgressIndeterminate)); OnPropertyChanged(nameof(DisplayProgressPercent)); } }
    }
    public long BytesDownloaded { get => _bytesDownloaded; internal set { if (Set(ref _bytesDownloaded, Math.Max(0, value))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); OnPropertyChanged(nameof(IsProgressIndeterminate)); } } }
    public long TotalBytes { get => _totalBytes; internal set { if (Set(ref _totalBytes, Math.Max(0, value))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public long SpeedBytesPerSecond { get => _speedBytesPerSecond; internal set { if (Set(ref _speedBytesPerSecond, Math.Max(0, value))) { OnPropertyChanged(nameof(SpeedLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public string? ErrorMessage
    {
        get => _errorMessage;
        internal set
        {
            if (!Set(ref _errorMessage, value)) return;
            OnPropertyChanged(nameof(LocalizedErrorMessage)); OnPropertyChanged(nameof(SafeFailureDiagnostic)); OnPropertyChanged(nameof(HasFailureDetails));
        }
    }
    public string LocalizedErrorMessage => string.IsNullOrWhiteSpace(ErrorMessage) ? ""
        : LocalizationService.Translate(DownloadFailureClassifier.UserMessage(
            FailureCode ?? DownloadFailureClassifier.ClassifyCode(ErrorMessage, state: State)));
    public string SafeFailureDiagnostic => string.IsNullOrWhiteSpace(ErrorMessage) ? ""
        : DownloadFailureClassifier.SanitizeDiagnostic(string.IsNullOrWhiteSpace(FailureDiagnostic) ? ErrorMessage : FailureDiagnostic);
    public bool HasFailureDetails => !string.IsNullOrWhiteSpace(ErrorMessage) && !string.IsNullOrWhiteSpace(SafeFailureDiagnostic);
    public string QueueSectionLabel => StateKind switch
    {
        DownloadJobState.Downloading => LocalizationService.Translate("In progress"),
        DownloadJobState.Queued or DownloadJobState.Paused => LocalizationService.Translate("In queue"),
        DownloadJobState.Failed or DownloadJobState.NeedsAccount or DownloadJobState.NeedsReview or DownloadJobState.SetupPending
            => LocalizationService.Translate("Needs attention"),
        _ => LocalizationService.Translate("History")
    };
    public string StateLabel => LocalizationService.Translate(StateKind switch
    {
        DownloadJobState.Queued => "En cola", DownloadJobState.Downloading => "Descargando", DownloadJobState.Paused => "En pausa",
        DownloadJobState.SetupPending => "Preparación pendiente", DownloadJobState.Completed => "Completado", DownloadJobState.Failed => "Error", DownloadJobState.Canceled => "Cancelado",
        DownloadJobState.NeedsAccount => "Needs original account",
        _ => "Review required"
    });
    public string ProgressPhaseLabel => LocalizationService.Translate(ProgressPhase switch
    {
        "Downloading" => "Downloading",
        "Verifying" => "Verifying files",
        "Dependencies" => "Preparing dependencies",
        "Finalizing" => "Finishing installation",
        "Installing" => "Installing files",
        _ => "Preparing download…"
    });
    public bool IsProgressIndeterminate
    {
        get
        {
            if (StateKind != DownloadJobState.Downloading) return false;
            if (ProgressPhase == "Downloading") return ProgressPercent <= 0 && BytesDownloaded <= 0;
            return (ProgressPhase is "Preparing" or "Verifying" or "Dependencies" or "Installing" or "Finalizing")
                && PhaseProgressPercent <= 0;
        }
    }
    public double DisplayProgressPercent => (ProgressPhase is "Verifying" or "Dependencies" or "Installing" or "Finalizing")
        && PhaseProgressPercent > 0 ? PhaseProgressPercent : ProgressPercent;
    public string EstimatedTransferLabel => EstimatedDownloadBytes is long estimated
        ? LocalizationService.Format("Estimated transfer: {0}", FormatBytes(estimated)) : "";
    public string QueueSizeLabel => EstimatedTransferLabel.Length > 0 ? EstimatedTransferLabel
        : LocalizationService.Translate("Download size unknown; the engine will check before starting.");
    public string ProgressLabel => ProgressPhase is "Preparing" or "Verifying" or "Dependencies" or "Installing" or "Finalizing"
        ? PhaseProgressPercent > 0 ? LocalizationService.Format("{0} · {1}%", ProgressPhaseLabel, PhaseProgressPercent)
            : ProgressPhaseLabel
        : BytesDownloaded > 0
            ? TransferTotalBytes > 0 ? $"{ProgressPhaseLabel} · {FormatBytes(BytesDownloaded)} / ≈ {FormatBytes(TransferTotalBytes)}"
                : $"{ProgressPhaseLabel} · {ProgressPercent:0.#}% · {FormatBytes(BytesDownloaded)}"
            : ProgressPercent > 0 ? $"{ProgressPhaseLabel} · {ProgressPercent:0.#}%"
            : EstimatedDownloadBytes is long ? EstimatedTransferLabel
            : TotalBytes > 0 ? LocalizationService.Format("Estimated transfer: {0}", FormatBytes(TotalBytes))
            : StateKind == DownloadJobState.Downloading ? ProgressPhaseLabel : StateLabel;
    public string SpeedLabel => SpeedBytesPerSecond > 0 ? $"{FormatBytes(SpeedBytesPerSecond)}/s" : "";
    private long TransferTotalBytes => TotalBytes > 0 ? TotalBytes : EstimatedDownloadBytes ?? 0;
    public string EtaLabel => BytesDownloaded > 0 && TransferTotalBytes > BytesDownloaded && SpeedBytesPerSecond > 0
        ? LocalizationService.Translate("Quedan") + " " + FormatDuration((TransferTotalBytes - BytesDownloaded) / SpeedBytesPerSecond)
        : "";
    public string OperationLabel => LocalizationService.Translate(Operation switch { "Install" => "Instalar", "Update" => "Actualizar", "Repair" => "Reparar", _ => Operation });
    public bool CanPause => StateKind is DownloadJobState.Downloading or DownloadJobState.Queued;
    public bool CanCancel => StateKind is DownloadJobState.Downloading or DownloadJobState.Queued or DownloadJobState.Paused;
    public bool CanChangePriority => StateKind is DownloadJobState.Queued or DownloadJobState.Paused;
    public bool CanReorder => CanChangePriority;
    public bool CanResume => StateKind is DownloadJobState.Paused or DownloadJobState.NeedsAccount;
    public bool CanRetry => StateKind is DownloadJobState.Failed or DownloadJobState.Canceled or DownloadJobState.SetupPending;
    public bool CanDeletePartial => Operation == "Install" && StateKind is (DownloadJobState.Paused or DownloadJobState.Failed or DownloadJobState.Canceled);
    public bool CanRemoveHistory => StateKind is not (DownloadJobState.Queued or DownloadJobState.Downloading or DownloadJobState.SetupPending);
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void NotifyAll() { OnPropertyChanged(string.Empty); }
    public void RefreshLocalization() => OnPropertyChanged(string.Empty);
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; OnPropertyChanged(property); return true;
    }
    private void OnPropertyChanged([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)Math.Max(0, bytes); var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
    private static string NormalizeProgressPhase(string? phase) => phase is "Downloading" or "Verifying" or "Dependencies" or "Installing" or "Finalizing" ? phase : "Preparing";
    private static string FormatDuration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : duration.TotalMinutes >= 1 ? $"{duration.Minutes} min {duration.Seconds} s" : $"{duration.Seconds} s";
    }
}
