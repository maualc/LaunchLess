using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Models.Offers;

public enum GameOfferKind
{
    Giveaway,
    Discount
}

public enum OfferProductKind
{
    Game,
    InGameContent,
    Bundle,
    Dlc,
    Beta,
    Unknown
}

public enum OfferAccessType
{
    Unknown,
    StoreClaim,
    Key,
    DirectDownload
}

public enum OfferPromotionMode
{
    Discount,
    TemporaryGiveaway,
    PermanentFree,
    TemporaryAccess,
    /// <summary>A game that has not been released yet: it has no price, only (maybe) a release date.</summary>
    ComingSoon
}

public enum OfferPromotionState
{
    Upcoming,
    Active,
    Ended,
    Unknown
}

public enum OfferProviderState
{
    Ready,
    Empty,
    RequiresConfiguration,
    Failed
}

public sealed record OfferMoney(long MinorUnits, string Currency, byte FractionDigits)
{
    public decimal Amount => MinorUnits / DecimalScale(FractionDigits);

    public static bool TryFromMinorUnits(long minorUnits, string? currency, int fractionDigits, out OfferMoney? money)
    {
        money = null;
        if (minorUnits < 0 || currency is null || currency.Length != 3
            || currency.Any(ch => !char.IsAsciiLetter(ch)) || fractionDigits is < 0 or > 3) return false;
        money = new OfferMoney(minorUnits, currency.ToUpperInvariant(), (byte)fractionDigits);
        return true;
    }

    public string ToDisplayString(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        return $"{Amount.ToString($"N{FractionDigits}", culture)} {Currency}";
    }

    public static OfferMoney? FromApi(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var currency = ReadString(value, "currency");
        if (currency is null || currency.Length != 3 || currency.Any(ch => !char.IsAsciiLetter(ch))) return null;
        currency = currency.ToUpperInvariant();
        var fractionDigits = CurrencyFractionDigits(currency);
        if (TryReadInt64(value, "amountInt", out var minor))
            return minor < 0 ? null : new OfferMoney(minor, currency, fractionDigits);
        if (!TryReadDecimal(value, "amount", out var amount)) return null;
        if (amount < 0) return null;

        var scale = DecimalScale(fractionDigits);
        if (amount > long.MaxValue / scale) return null;
        var scaled = amount * scale;
        if (scaled != decimal.Truncate(scaled) || scaled > long.MaxValue || scaled < long.MinValue) return null;
        return new OfferMoney(decimal.ToInt64(scaled), currency, fractionDigits);
    }

    private static byte CurrencyFractionDigits(string currency) => currency switch
    {
        "BIF" or "CLP" or "DJF" or "GNF" or "ISK" or "JPY" or "KMF" or "KRW" or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" => 0,
        "BHD" or "IQD" or "JOD" or "KWD" or "LYD" or "OMR" or "TND" => 3,
        _ => 2
    };

    public static byte GetFractionDigitsForCurrency(string currency) => CurrencyFractionDigits(currency.ToUpperInvariant());

    private static decimal DecimalScale(byte fractionDigits) => fractionDigits switch
    {
        0 => 1m,
        1 => 10m,
        2 => 100m,
        3 => 1000m,
        _ => throw new ArgumentOutOfRangeException(nameof(fractionDigits))
    };

    internal static string? ReadString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    internal static bool TryReadInt64(JsonElement parent, string property, out long result)
    {
        result = 0;
        if (!parent.TryGetProperty(property, out var value)) return false;
        return value.ValueKind == JsonValueKind.Number ? value.TryGetInt64(out result)
            : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    internal static bool TryReadDecimal(JsonElement parent, string property, out decimal result)
    {
        result = 0;
        if (!parent.TryGetProperty(property, out var value)) return false;
        return value.ValueKind == JsonValueKind.Number ? value.TryGetDecimal(out result)
            : value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
    }
}

public sealed record OfferHistoricalLow(
    OfferMoney Price,
    int? DiscountPercent,
    string StoreName,
    string CountryCode,
    DateTimeOffset? ObservedAtUtc,
    bool IsStoreSpecific)
{
    public bool IsCurrentAtOrBelowLow(OfferMoney? current) =>
        current is not null
        && string.Equals(current.Currency, Price.Currency, StringComparison.Ordinal)
        && current.FractionDigits == Price.FractionDigits
        && current.MinorUnits <= Price.MinorUnits;

    public string FormatContextLabel(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var priceText = Price.ToDisplayString(culture);
        var parts = new List<string>(3)
        {
            LocalizationService.FormatKey("OfferHistoricalLowPrice", priceText)
        };
        var store = StoreName?.Trim();
        var country = CountryCode?.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(store) && !string.IsNullOrWhiteSpace(country))
            parts.Add($"{store} ({country})");
        else if (!string.IsNullOrWhiteSpace(store))
            parts.Add(store);
        else if (!string.IsNullOrWhiteSpace(country))
            parts.Add(country);

        if (ObservedAtUtc is { } observed)
            parts.Add(observed.ToLocalTime().ToString("MMM yyyy", culture));

        return string.Join(" · ", parts);
    }
}

public sealed record GameOffer(
    string Provider,
    string OfferId,
    string Title,
    GameOfferKind Kind,
    OfferProductKind ProductKind,
    string Store,
    string CountryCode,
    OfferMoney? CurrentPrice,
    OfferMoney? OriginalPrice,
    int? DiscountPercent,
    string? Url,
    string? ImageUrl,
    DateTimeOffset? StartsAtUtc,
    DateTimeOffset? EndsAtUtc,
    string? Conditions,
    string? CanonicalGameId,
    string SourceName,
    string? SourceUrl,
    DateTimeOffset ObservedAtUtc,
    OfferAccessType AccessType = OfferAccessType.Unknown,
    string? ActivationPlatform = null,
    string? ReferenceWorth = null,
    DateTimeOffset? ReleaseDate = null,
    string? StoreProductType = null,
    string? StoreProductId = null,
    OfferPromotionMode? PromotionMode = null,
    string? HeroImageUrl = null,
    string? Description = null,
    string? CoverImageUrl = null,
    int? ListRank = null,
    OfferHistoricalLow? HistoricalLow = null)
{
    internal const string GamePassStoreSection = "Game Pass";

    public string StableKey => $"{Provider}:{OfferId}";
    public bool IsAtOrBelowHistoricalLow => HistoricalLow is { } low && low.IsCurrentAtOrBelowLow(CurrentPrice);
    public string? HistoricalLowContextLabel => HistoricalLow?.FormatContextLabel();
    public string HistoricalLowBadgeLabel => IsAtOrBelowHistoricalLow
        ? LocalizationService.TranslateKey("OfferHistoricalLowBadge")
        : string.Empty;
    internal string StoreSection => Provider.Equals("XboxGamePass", StringComparison.OrdinalIgnoreCase) ? GamePassStoreSection : Store.Trim();
    internal bool IsTemporaryAccess => EffectivePromotionMode == OfferPromotionMode.TemporaryAccess;
    // The Steam app the offer is the page of (a sale or an unreleased game), when the store says so.
    public string? SteamAppId => Provider is "SteamStore" or "SteamComingSoon"
        && string.Equals(StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
        && uint.TryParse(StoreProductId, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? StoreProductId : null;
    public bool IsDiscount => Kind == GameOfferKind.Discount && DiscountPercent is > 0;
    public OfferPromotionMode EffectivePromotionMode => PromotionMode ?? (Kind == GameOfferKind.Giveaway
        ? OfferPromotionMode.TemporaryGiveaway
        : OfferPromotionMode.Discount);
    public OfferPromotionState GetPromotionState(DateTimeOffset nowUtc)
    {
        // an unreleased game is upcoming until its release date (when it has none, it stays so until the store stops listing it)
        if (EffectivePromotionMode == OfferPromotionMode.ComingSoon)
            return ReleaseDate is { } release && release <= nowUtc ? OfferPromotionState.Ended : OfferPromotionState.Upcoming;
        if (EndsAtUtc is { } end && end <= nowUtc) return OfferPromotionState.Ended;
        if (StartsAtUtc is { } start && start > nowUtc) return OfferPromotionState.Upcoming;
        if (StartsAtUtc is not null || EndsAtUtc is not null) return OfferPromotionState.Active;
        return OfferPromotionState.Unknown;
    }
    public bool IsUpcoming => GetPromotionState(DateTimeOffset.UtcNow) == OfferPromotionState.Upcoming;
    public string CurrentPriceLabel => CurrentPrice?.ToDisplayString() ?? LocalizationService.Translate("Precio no disponible");
    public bool IsComingSoon => EffectivePromotionMode == OfferPromotionMode.ComingSoon;
    // The release date of an unreleased game, as far as the store says it ("27 Nov 2026"), else the store's own words ("Q4 2026").
    public string ReleaseLabel => ReleaseDate is { } release
        ? release.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)
        : !string.IsNullOrWhiteSpace(Conditions) ? Conditions.Trim() : LocalizationService.Translate("Próximamente");
    public string CardPriceLabel => IsComingSoon ? ReleaseLabel : Kind == GameOfferKind.Giveaway
        ? EffectivePromotionMode == OfferPromotionMode.TemporaryAccess
            ? LocalizationService.Translate("Acceso temporal")
            : IsUpcoming && StartsAtUtc is { } start ? LocalizationService.Translate("Disponible") + " " + start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : LocalizationService.Translate("Gratis")
        : CurrentPriceLabel;
    public string OriginalPriceLabel => OriginalPrice?.ToDisplayString() ?? string.Empty;
    public string StoreBadgeLabel => Store switch
    {
        "Epic Games Store" => "EPIC",
        "GOG.com" => "GOG",
        _ => Store.ToUpperInvariant()
    };
    public string? ProductKindLabel => LocalizationService.Translate(ProductKind switch
    {
        OfferProductKind.Bundle => "Lote",
        OfferProductKind.Dlc => "DLC",
        OfferProductKind.InGameContent => "Contenido adicional",
        OfferProductKind.Beta => "Beta",
        _ => null
    } ?? "");
    public string ShortKindLabel => LocalizationService.Translate(IsComingSoon || IsUpcoming && EffectivePromotionMode == OfferPromotionMode.TemporaryGiveaway
        ? "PRÓXIMAMENTE"
        : Kind switch
    {
        GameOfferKind.Giveaway when EffectivePromotionMode == OfferPromotionMode.TemporaryAccess => "ACCESO TEMPORAL",
        GameOfferKind.Giveaway => "GRATIS",
        GameOfferKind.Discount when DiscountPercent is > 0 => $"-{DiscountPercent}%",
        _ => "OFERTA"
    });
    public string KindLabel => LocalizationService.Translate(IsComingSoon ? "Próximamente" : IsUpcoming && EffectivePromotionMode == OfferPromotionMode.TemporaryGiveaway
        ? "Gratis próximamente"
        : Kind switch
    {
        GameOfferKind.Giveaway when EffectivePromotionMode == OfferPromotionMode.TemporaryAccess => "Acceso temporal",
        GameOfferKind.Giveaway => "Oferta gratuita",
        GameOfferKind.Discount => $"-{DiscountPercent ?? 0}%",
        _ => "Oferta"
    });
    public string StoreAndPlatformLabel => string.IsNullOrWhiteSpace(ActivationPlatform)
        ? LocalizationService.Format("{0} · activación no indicada", Store)
        : LocalizationService.Format("{0} · activa en {1}", Store, ActivationPlatform);
}

public sealed record OfferProviderBatch(
    string Provider,
    OfferProviderState State,
    bool IsComplete,
    IReadOnlyList<GameOffer> Offers,
    DateTimeOffset ObservedAtUtc,
    string Message,
    string? ErrorCategory = null,
    string? NextCursor = null);

public sealed record GameOffersRequest(
    string CountryCode,
    IReadOnlySet<string> StoreIds,
    string? ApiKey,
    int PageLimit = 30,
    string? ResumeCursor = null,
    IReadOnlyList<GameOffer>? PreviousOffers = null);
