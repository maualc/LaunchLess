using LauncherLess.Desktop.Models.Offers;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>Filters out discount listings whose regular price is artificially inflated to create fake steep sales.</summary>
public static class OfferDiscountPolicy
{
    public static bool IsArtificiallyInflatedDiscount(GameOffer offer)
    {
        if (offer.Kind != GameOfferKind.Discount || offer.IsComingSoon) return false;
        if (offer.DiscountPercent is not { } discount || discount <= 0) return false;
        if (offer.OriginalPrice is not { Amount: > 0 } original) return false;

        var originalUsd = ToApproximateUsd(original);
        if (originalUsd is null) return false;

        if (offer.ProductKind == OfferProductKind.Game)
        {
            if (discount >= 85 && originalUsd >= 145m) return true;
            if (discount >= 98 && originalUsd >= 90m) return true;
            if (discount >= 50 && originalUsd >= 250m) return true;
            return false;
        }

        if (offer.ProductKind == OfferProductKind.Bundle)
        {
            if (discount >= 95 && originalUsd >= 150m) return true;
            if (discount >= 90 && originalUsd >= 300m) return true;
        }

        return false;
    }

    private static decimal? ToApproximateUsd(OfferMoney money)
    {
        var rate = money.Currency.ToUpperInvariant() switch
        {
            "USD" => 1.00m,
            "EUR" => 1.08m,
            "GBP" => 1.27m,
            "CHF" => 1.12m,
            "CAD" => 0.72m,
            "AUD" => 0.65m,
            "NZD" => 0.60m,
            "SGD" => 0.74m,
            "PLN" => 0.25m,
            "BRL" => 0.18m,
            "DKK" => 0.145m,
            "CNY" => 0.14m,
            "HKD" => 0.13m,
            "SEK" => 0.095m,
            "NOK" => 0.092m,
            "MXN" => 0.055m,
            "ZAR" => 0.055m,
            "TWD" => 0.031m,
            "TRY" => 0.029m,
            "UAH" => 0.025m,
            "PEN" => 0.27m,
            "INR" => 0.012m,
            "RUB" => 0.011m,
            "JPY" => 0.0067m,
            "CLP" => 0.00105m,
            "ARS" => 0.001m,
            "KRW" => 0.00073m,
            "COP" => 0.00024m,
            _ => (decimal?)null
        };
        return rate is { } factor ? money.Amount * factor : null;
    }
}
