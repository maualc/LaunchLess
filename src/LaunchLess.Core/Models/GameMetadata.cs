using LaunchLess.Desktop.Services;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Models;

public enum GameMetadataField
{
    Description,
    ReleaseDate,
    Genres,
    Developers,
    Publishers,
    UserRating,
    ProviderRating
}

public enum MetadataImageRole
{
    Cover,
    Background,
    Icon,
    Logo
}

public enum MetadataChangeAction
{
    Keep,
    Set,
    Clear
}

public enum MetadataFieldSource
{
    Manual,
    Igdb,
    Steam,
    Epic,
    Xbox,
    Itch,
    Plugin,
    ScreenScraper,
    TheGamesDb
}

public sealed record MetadataAssociation(string Provider, string ExternalId, DateTimeOffset ApprovedAtUtc, long? GameCopyId);

public sealed record GameMetadataFieldValue(
    string? Value,
    MetadataFieldSource Source,
    string? ProviderId,
    DateTimeOffset? ObservedAtUtc,
    bool IsManualOverride)
{
    public string? ProviderKey { get; init; }
    public string? PinnedProvider { get; init; }
    public string SourceLabel => ProviderKey ?? Source.ToString();
}

public sealed record GameMetadataMedia(
    MetadataImageRole Role,
    string LocalPath,
    MetadataFieldSource Source,
    string? ProviderUrl,
    bool IsManual,
    DateTimeOffset UpdatedAtUtc,
    MetadataImagePresentation Presentation)
{
    public string? ProviderKey { get; init; }
    public string? ProviderId { get; init; }
    public string? PinnedProvider { get; init; }
    public string SourceLabel => ProviderKey ?? Source.ToString();
}

public readonly record struct MetadataImagePresentation(double FocusX, double FocusY, double Zoom, double Scrim)
{
    public static MetadataImagePresentation Standard { get; } = new(0.5, 0.5, 1.0, 0.35);

    public MetadataImagePresentation Validate()
    {
        if (!double.IsFinite(FocusX) || FocusX is < 0 or > 1
            || !double.IsFinite(FocusY) || FocusY is < 0 or > 1
            || !double.IsFinite(Zoom) || Zoom is < 1 or > 3
            || !double.IsFinite(Scrim) || Scrim is < 0 or > 0.8)
            throw new ArgumentOutOfRangeException(nameof(MetadataImagePresentation), "El encuadre o sombreado del fondo está fuera de los límites permitidos.");
        return this;
    }
}

public sealed record GameMetadataSnapshot(
    long GameId,
    long Revision,
    IReadOnlyDictionary<GameMetadataField, GameMetadataFieldValue> Fields,
    IReadOnlyDictionary<MetadataImageRole, GameMetadataMedia> Images,
    string? AssociatedProvider,
    string? AssociatedExternalId,
    DateTimeOffset? AssociationApprovedAtUtc)
{
    public IReadOnlyDictionary<string, MetadataAssociation> Associations { get; init; } =
        new Dictionary<string, MetadataAssociation>(StringComparer.OrdinalIgnoreCase);

    public static GameMetadataSnapshot Empty(long gameId) => new(
        gameId, 0,
        new Dictionary<GameMetadataField, GameMetadataFieldValue>(),
        new Dictionary<MetadataImageRole, GameMetadataMedia>(),
        null, null, null);

    public string? GetValue(GameMetadataField field) => Fields.TryGetValue(field, out var value) ? value.Value : null;

    public string GetDisplayValue(GameMetadataField field) => MetadataValueCodec.ToDisplay(field, GetValue(field));
}

public sealed record MetadataSearchQuery(string Title, string? Platform = null, int? Year = null);

public sealed record SteamStoreMetadata(uint AppId, IReadOnlyDictionary<GameMetadataField, string?> Fields, Services.ControllerSupport ControllerSupport = Services.ControllerSupport.Unknown, string Locale = "", string? DescriptionHtml = null);

public sealed record StoreMetadataImportTarget(long GameId, string ExternalId);

public sealed record NonSteamMetadataImportTarget(long GameId, string Title, string? SourceTitle, string? ResolvedSteamAppId);

public sealed record IgdbMetadataImportTarget(
    long GameId,
    string Title,
    string Platform,
    string? SourceTitle,
    string? AssociatedIgdbId,
    bool NeedsCover,
    bool NeedsBackground,
    bool NeedsIcon,
    bool NeedsFields);

public sealed record MetadataCandidate(
    string Provider,
    string ExternalId,
    string Title,
    IReadOnlyList<string> Platforms,
    DateTimeOffset? ReleaseDate,
    IReadOnlyDictionary<GameMetadataField, string?> Fields,
    IReadOnlyDictionary<MetadataImageRole, string?> Images,
    string? Edition = null)
{
    public IReadOnlyList<string> BackgroundImageCandidates { get; init; } = [];
    public string? VideoSnapUrl { get; init; }
    public IReadOnlyList<string> AlternativeNames { get; init; } = [];
    public IReadOnlyList<string> PlatformAliases { get; init; } = [];
    public int? GameType { get; init; }
    public bool HasVersionParent { get; init; }

    public string PlatformsLabel => Platforms.Count == 0 ? LocalizationService.Translate("Plataforma sin indicar") : string.Join(" · ", Platforms);
    public string ReleaseLabel => ReleaseDate?.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) ?? LocalizationService.Translate("Fecha sin indicar");
    public string RatingLabel => Fields.TryGetValue(GameMetadataField.ProviderRating, out var value) && !string.IsNullOrWhiteSpace(value)
        ? $"{Provider} {value} / 100" : LocalizationService.Translate("Sin valoración");
}

public sealed record MetadataFieldEdit(
    MetadataChangeAction Action,
    string? Value = null,
    MetadataFieldSource Source = MetadataFieldSource.Manual,
    string? ProviderId = null,
    bool ResetManualOverride = false)
{
    public string? ProviderKey { get; init; }
    public bool PinProvider { get; init; }
    public bool UseAutomaticSource { get; init; }
}

public sealed record MetadataImageEdit(
    MetadataChangeAction Action,
    string? LocalPath = null,
    string? ProviderUrl = null,
    MetadataFieldSource Source = MetadataFieldSource.Manual,
    string? ProviderId = null,
    MetadataImagePresentation? Presentation = null)
{
    public string? ProviderKey { get; init; }
    public bool ReplaceProtectedImage { get; init; }
    public bool PinProvider { get; init; }
    public bool UseAutomaticSource { get; init; }
}

public sealed record GameMetadataEdit(
    long GameId,
    IReadOnlyDictionary<GameMetadataField, MetadataFieldEdit> Fields,
    IReadOnlyDictionary<MetadataImageRole, MetadataImageEdit> Images,
    bool ApproveAssociation = false,
    string? AssociatedProvider = null,
    string? AssociatedExternalId = null)
{
    public long? AssociatedGameCopyId { get; init; }
    public long? ExpectedRevision { get; init; }
}

public sealed record MetadataPreviewField(GameMetadataField Field, string? CurrentValue, string? ProposedValue, MetadataChangeAction Action)
{
    public string? CurrentSource { get; init; }
    public string? ProposedSource { get; init; }
    public string FieldLabel => LocalizationService.Translate(Field switch
    {
        GameMetadataField.Description => "Descripción",
        GameMetadataField.ReleaseDate => "Fecha de lanzamiento",
        GameMetadataField.Genres => "Géneros",
        GameMetadataField.Developers => "Desarrolladoras",
        GameMetadataField.Publishers => "Editoras",
        GameMetadataField.UserRating => "Valoración personal",
        GameMetadataField.ProviderRating => "Valoración externa",
        _ => Field.ToString()
    });
    public string SummaryText =>
        $"{FieldLabel} · {FormatSide(CurrentSource, CurrentValue)} → {FormatSide(ProposedSource, ProposedValue)}";

    private static string FormatSide(string? source, string? value)
    {
        var hasSource = !string.IsNullOrWhiteSpace(source);
        var hasValue = !string.IsNullOrWhiteSpace(value);
        return (hasSource, hasValue) switch
        {
            (true, true) => $"{LocalizationService.Translate(source!)} ({value})",
            (true, false) => LocalizationService.Translate(source!),
            (false, true) => value!,
            _ => LocalizationService.Translate("Sin valor")
        };
    }
}
public sealed record MetadataPreviewImage(MetadataImageRole Role, string? CurrentSource, string? ProposedSource, MetadataChangeAction Action)
{
    public string RoleLabel => LocalizationService.Translate(Role switch
    {
        MetadataImageRole.Cover => "Portada",
        MetadataImageRole.Background => "Fondo",
        MetadataImageRole.Icon => "Icono",
        MetadataImageRole.Logo => "Logo",
        _ => Role.ToString()
    });
    public string SummaryText =>
        $"{RoleLabel} · {FormatSource(CurrentSource)} → {FormatSource(ProposedSource)}";

    private static string FormatSource(string? source) =>
        string.IsNullOrWhiteSpace(source) ? LocalizationService.Translate("Sin imagen") : LocalizationService.Translate(source);
}

public sealed record MetadataPreviewItem(
    long GameId,
    string GameTitle,
    long ExpectedRevision,
    GameMetadataEdit Edit,
    IReadOnlyList<MetadataPreviewField> Fields,
    int ImageChanges,
    string? ExpectedLegacyCoverPath = null)
{
    public string? ReviewNote { get; init; }
    public IReadOnlyList<MetadataPreviewImage> Images { get; init; } = [];
    public MetadataSourcePolicyStamp? SourcePolicy { get; init; }
    public string? UndoBatchId { get; init; }
}

public sealed record MetadataSourcePolicyStamp(string ProfileId, string? Rules);

public sealed record MetadataBatchPreview(string LibraryIdentity, DateTimeOffset CreatedAtUtc, IReadOnlyList<MetadataPreviewItem> Items)
{
    public int TargetCount => Items.Count;
    public int ChangedGameCount => Items.Count(item => item.Edit.Fields.Values.Any(edit => edit.Action != MetadataChangeAction.Keep || edit.UseAutomaticSource)
        || item.ImageChanges > 0 || item.Edit.ApproveAssociation);
}

public enum MetadataApplyState
{
    Applied,
    Unchanged,
    Conflict,
    Missing,
    Failed,
    Cancelled
}

public sealed record MetadataApplyItemResult(long GameId, string GameTitle, MetadataApplyState State, string? Message = null);

public sealed record MetadataApplyReport(IReadOnlyList<MetadataApplyItemResult> Items)
{
    public int Applied => Items.Count(item => item.State == MetadataApplyState.Applied);
    public int Conflicts => Items.Count(item => item.State == MetadataApplyState.Conflict);
    public int Failed => Items.Count(item => item.State == MetadataApplyState.Failed);
    public int Pending => Items.Count(item => item.State == MetadataApplyState.Cancelled);
}

public static class MetadataValueCodec
{
    private const int MaxDescriptionLength = 20_000;
    private const int MaxListItems = 50;
    private const int MaxListItemLength = 120;

    internal static string HtmlToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, "<(script|style)\\b[^>]*>.*?</\\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, "</?(p|div|br|li|h[1-6]|tr)\\b[^>]*>", Environment.NewLine, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ').Replace("\r", string.Empty);
        text = Regex.Replace(text, "[ \\t]+", " ");
        text = Regex.Replace(text, " *\\n *", "\n");
        text = Regex.Replace(text, "\\n{3,}", "\n\n");
        return text.Replace("\n", Environment.NewLine, StringComparison.Ordinal).Trim();
    }

    public static string? Normalize(GameMetadataField field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return field switch
        {
            GameMetadataField.Description => value.Length <= MaxDescriptionLength ? value : throw new ArgumentException("La descripción supera el límite de 20 000 caracteres."),
            GameMetadataField.ReleaseDate => NormalizeDate(value),
            GameMetadataField.Genres or GameMetadataField.Developers or GameMetadataField.Publishers => NormalizeList(value),
            GameMetadataField.UserRating => NormalizeRating(value, 10),
            GameMetadataField.ProviderRating => NormalizeRating(value, 100),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
    }

    public static string ToDisplay(GameMetadataField field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (field is GameMetadataField.Genres or GameMetadataField.Developers or GameMetadataField.Publishers)
        {
            try
            {
                var items = JsonSerializer.Deserialize<string[]>(value);
                if (items is not null) return string.Join("; ", items);
            }
            catch (JsonException) { }
        }
        return value;
    }

    public static string? NormalizeDate(string value)
    {
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var date))
            throw new ArgumentException("La fecha de lanzamiento no es válida.");
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string NormalizeList(string value)
    {
        var items = value.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Take(MaxListItems + 1)
            .ToArray();
        if (items.Length > MaxListItems) throw new ArgumentException("Una lista de metadatos no puede superar los 50 elementos.");
        items = items
            .Select(item => item.Length <= MaxListItemLength ? item : throw new ArgumentException("Un elemento de la lista supera los 120 caracteres."))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return JsonSerializer.Serialize(items);
    }

    private static string NormalizeRating(string value, decimal maximum)
    {
        if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var rating)
            && !decimal.TryParse(value, NumberStyles.Number, CultureInfo.CurrentCulture, out rating))
            throw new ArgumentException("La valoración debe ser un número.");
        if (rating < 0 || rating > maximum) throw new ArgumentException(LocalizationService.Format("La valoración debe estar entre 0 y {0}.", maximum));
        return rating.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
