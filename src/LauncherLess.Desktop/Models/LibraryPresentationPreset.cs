namespace LauncherLess.Desktop.Models;

internal sealed record LibraryPresentationPreset(
    string Id,
    string Name,
    string CoverSize,
    string Density,
    string ImageFit,
    bool ShowTitles,
    bool ShowStores,
    bool ShowPlaytime,
    bool ShowInstalled,
    bool ShowFavorite);
