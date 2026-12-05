using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LaunchLess.Desktop.Models;

public enum DownloadDlcSelectionMode
{
    SkipAll = 0,
    AllOwned = 1,
    SelectedOnly = 2
}

public sealed record DownloadableContentItem(
    string Id,
    string Title,
    long? DownloadBytes = null,
    long? InstalledBytes = null,
    bool IsInstalled = false);

public sealed record DownloadContentInspection(
    DownloadSizeEstimate BaseEstimate,
    IReadOnlyList<DownloadableContentItem> Dlcs,
    bool SupportsSelectiveDlc,
    string? Note = null)
{
    public static DownloadContentInspection FromBaseOnly(DownloadSizeEstimate baseEstimate, string? note = null) =>
        new(baseEstimate, Array.Empty<DownloadableContentItem>(), false, note ?? baseEstimate.Note);

    public DownloadSizeEstimate ComputeEffectiveEstimate(
        DownloadDlcSelectionMode mode,
        IReadOnlyCollection<string>? selectedDlcIds = null)
    {
        if (Dlcs.Count == 0 || mode == DownloadDlcSelectionMode.SkipAll)
            return BaseEstimate;

        IEnumerable<DownloadableContentItem> activeDlcs = mode switch
        {
            DownloadDlcSelectionMode.AllOwned => Dlcs,
            DownloadDlcSelectionMode.SelectedOnly when selectedDlcIds is { Count: > 0 } =>
                Dlcs.Where(dlc => selectedDlcIds.Contains(dlc.Id, StringComparer.OrdinalIgnoreCase)),
            _ => Array.Empty<DownloadableContentItem>()
        };

        var selectedList = activeDlcs.ToArray();
        if (selectedList.Length == 0)
            return BaseEstimate;

        long? downloadBytes = BaseEstimate.DownloadBytes;
        long? installedBytes = BaseEstimate.InstalledBytes;
        long? requiredBytes = BaseEstimate.RequiredFreeBytes;
        var allDlcsHaveDownload = true;
        var allDlcsHaveInstalled = true;

        foreach (var dlc in selectedList)
        {
            if (dlc.DownloadBytes is >= 0)
            {
                if (downloadBytes is >= 0)
                    downloadBytes = checked(downloadBytes.Value + dlc.DownloadBytes.Value);
            }
            else
                allDlcsHaveDownload = false;

            if (dlc.InstalledBytes is >= 0)
            {
                if (installedBytes is >= 0)
                    installedBytes = checked(installedBytes.Value + dlc.InstalledBytes.Value);
                if (requiredBytes is >= 0)
                    requiredBytes = checked(requiredBytes.Value + dlc.InstalledBytes.Value);
            }
            else
            {
                allDlcsHaveInstalled = false;
            }
        }

        var isExact = BaseEstimate.IsExact && allDlcsHaveDownload && allDlcsHaveInstalled;
        return BaseEstimate with
        {
            DownloadBytes = downloadBytes,
            InstalledBytes = installedBytes,
            RequiredFreeBytes = requiredBytes,
            IsExact = isExact
        };
    }
}

public sealed class SelectableDownloadDlcItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public SelectableDownloadDlcItem(DownloadableContentItem item, bool isSelected, string sizeLabel, string statusLabel)
    {
        Item = item;
        _isSelected = isSelected;
        SizeLabel = sizeLabel;
        StatusLabel = statusLabel;
    }

    public DownloadableContentItem Item { get; }
    public string Id => Item.Id;
    public string Title => Item.Title;
    public string SizeLabel { get; }
    public string StatusLabel { get; }
    public bool HasStatusLabel => !string.IsNullOrWhiteSpace(StatusLabel);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
