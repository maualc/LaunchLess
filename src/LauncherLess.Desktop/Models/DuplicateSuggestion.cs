using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Models;

public sealed record DuplicateSuggestion(Game First, Game Second, double Similarity)
{
    public string Preview => $"{First.Title} ({First.SourcesLabel})  ↔  {Second.Title} ({Second.SourcesLabel})";
    public string SimilarityLabel => LocalizationService.Translate("Posible coincidencia")
        + " · " + Similarity.ToString("P0", System.Globalization.CultureInfo.CurrentCulture);
}
