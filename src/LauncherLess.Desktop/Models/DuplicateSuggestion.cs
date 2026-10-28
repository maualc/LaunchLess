namespace LauncherLess.Desktop.Models;

public sealed record DuplicateSuggestion(Game First, Game Second, double Similarity)
{
    public string Preview => $"{First.Title} ({First.SourcesLabel})  ↔  {Second.Title} ({Second.SourcesLabel})";
    public string SimilarityLabel => $"Posible coincidencia · {Similarity:P0}";
}
