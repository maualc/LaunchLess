using LauncherLess.Desktop.Services;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LauncherLess.Desktop.Models;

public sealed class DownloadJob : INotifyPropertyChanged
{
    private string _state;
    private double _progressPercent;
    private long _bytesDownloaded;
    private long _totalBytes;
    private long _speedBytesPerSecond;
    private string? _errorMessage;

    public DownloadJob(string id, long gameId, long gameCopyId, string store, string externalId, string title,
        string installRoot, string installPath, string language, string operation = "Install", string state = "Queued",
        double progressPercent = 0, long bytesDownloaded = 0, long totalBytes = 0,
        long speedBytesPerSecond = 0, string? errorMessage = null,
        DateTimeOffset? createdAtUtc = null, DateTimeOffset? updatedAtUtc = null)
    {
        Id = id; GameId = gameId; GameCopyId = gameCopyId; Store = store; ExternalId = externalId; Title = title;
        InstallRoot = installRoot; InstallPath = installPath; Language = language; Operation = operation; _state = state;
        _progressPercent = progressPercent; _bytesDownloaded = bytesDownloaded; _totalBytes = totalBytes;
        _speedBytesPerSecond = speedBytesPerSecond; _errorMessage = errorMessage;
        CreatedAtUtc = createdAtUtc ?? DateTimeOffset.UtcNow; UpdatedAtUtc = updatedAtUtc ?? CreatedAtUtc;
    }

    public string Id { get; }
    public long GameId { get; }
    public long GameCopyId { get; }
    public string Store { get; }
    public string ExternalId { get; }
    public string Title { get; }
    public string InstallRoot { get; }
    public string InstallPath { get; }
    public string Language { get; }
    public string Operation { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset UpdatedAtUtc { get; internal set; }
    public string State { get => _state; internal set { if (Set(ref _state, value)) { OnPropertyChanged(nameof(StateLabel)); OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(CanResume)); OnPropertyChanged(nameof(CanRetry)); OnPropertyChanged(nameof(CanDeletePartial)); OnPropertyChanged(nameof(CanRemoveHistory)); } } }
    public double ProgressPercent { get => _progressPercent; internal set { if (Set(ref _progressPercent, Math.Clamp(value, 0, 100))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public long BytesDownloaded { get => _bytesDownloaded; internal set { if (Set(ref _bytesDownloaded, Math.Max(0, value))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public long TotalBytes { get => _totalBytes; internal set { if (Set(ref _totalBytes, Math.Max(0, value))) { OnPropertyChanged(nameof(ProgressLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public long SpeedBytesPerSecond { get => _speedBytesPerSecond; internal set { if (Set(ref _speedBytesPerSecond, Math.Max(0, value))) { OnPropertyChanged(nameof(SpeedLabel)); OnPropertyChanged(nameof(EtaLabel)); } } }
    public string? ErrorMessage { get => _errorMessage; internal set { if (Set(ref _errorMessage, value)) OnPropertyChanged(nameof(LocalizedErrorMessage)); } }
    public string LocalizedErrorMessage => string.IsNullOrWhiteSpace(ErrorMessage) ? "" : LocalizationService.Translate(ErrorMessage);
    public string StateLabel => LocalizationService.Translate(State switch
    {
        "Queued" => "En cola", "Downloading" => "Descargando", "Paused" => "En pausa",
        "SetupPending" => "Preparación pendiente", "Completed" => "Completado", "Failed" => "Error", "Canceled" => "Cancelado", _ => State
    });
    public string ProgressLabel => TotalBytes > 0
        ? $"{ProgressPercent:0.#}% · {FormatBytes(BytesDownloaded)} / {FormatBytes(TotalBytes)}"
        : BytesDownloaded > 0 ? $"{ProgressPercent:0.#}% · {FormatBytes(BytesDownloaded)}" : $"{ProgressPercent:0.#}%";
    public string SpeedLabel => SpeedBytesPerSecond > 0 ? $"{FormatBytes(SpeedBytesPerSecond)}/s" : "";
    public string EtaLabel => TotalBytes > BytesDownloaded && SpeedBytesPerSecond > 0
        ? LocalizationService.Translate("Quedan") + " " + FormatDuration((TotalBytes - BytesDownloaded) / SpeedBytesPerSecond)
        : "";
    public string OperationLabel => LocalizationService.Translate(Operation switch { "Install" => "Instalar", "Update" => "Actualizar", "Repair" => "Reparar", _ => Operation });
    public bool CanPause => State == "Downloading";
    public bool CanResume => State is "Paused" or "Queued";
    public bool CanRetry => State is "Failed" or "Canceled" or "SetupPending";
    public bool CanDeletePartial => Operation == "Install" && State is ("Paused" or "Failed" or "Canceled");
    public bool CanRemoveHistory => State is not ("Queued" or "Downloading" or "SetupPending");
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
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes); var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
    private static string FormatDuration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : duration.TotalMinutes >= 1 ? $"{duration.Minutes} min {duration.Seconds} s" : $"{duration.Seconds} s";
    }
}
