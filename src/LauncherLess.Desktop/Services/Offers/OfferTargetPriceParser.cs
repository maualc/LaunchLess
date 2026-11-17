using LauncherLess.Desktop.Models.Offers;
using System.Globalization;

namespace LauncherLess.Desktop.Services.Offers;

internal static class OfferTargetPriceParser
{
    private const NumberStyles AllowedPriceStyles =
        NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public static bool TryParse(string text, OfferMoney currencyReference, CultureInfo culture,
        out OfferMoney? target, out string errorMessage)
    {
        target = null;
        errorMessage = "";
        if (!decimal.TryParse(text.Trim(), AllowedPriceStyles, culture, out var amount)
            && !decimal.TryParse(text.Trim(), AllowedPriceStyles, CultureInfo.InvariantCulture, out amount))
        {
            errorMessage = "Escribe un precio válido con los decimales de esta moneda.";
            return false;
        }
        if (amount < 0)
        {
            errorMessage = "El precio objetivo no puede ser negativo.";
            return false;
        }

        var scale = currencyReference.FractionDigits switch
        {
            0 => 1m,
            1 => 10m,
            2 => 100m,
            3 => 1000m,
            _ => 0m
        };
        if (scale == 0)
        {
            errorMessage = "La moneda no tiene una precisión compatible.";
            return false;
        }
        if (amount > long.MaxValue / scale)
        {
            errorMessage = "Ese precio supera el importe máximo admitido para esta moneda.";
            return false;
        }

        var minorUnits = amount * scale;
        if (minorUnits != decimal.Truncate(minorUnits))
        {
            errorMessage = "Ese precio tiene más decimales de los permitidos para esta moneda.";
            return false;
        }
        target = new OfferMoney(decimal.ToInt64(minorUnits), currencyReference.Currency, currencyReference.FractionDigits);
        return true;
    }
}
