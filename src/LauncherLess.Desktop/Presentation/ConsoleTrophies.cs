using System.Globalization;
using System.Windows.Data;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Presentation;

// Presentation only: never overwrite the provider's trophy grade in storage.
public static class ConsoleTrophies
{
    public static string GradeLabel(string grade) => Services.LocalizationService.Translate(grade switch
    {
        "Gold" => "Oro", "Silver" => "Plata", "Bronze" => "Bronce", "Platinum" => "Platino", _ => ""
    });

    public static string Grade(GameAchievement achievement)
    {
        if (achievement.Provider == "Epic")
        {
            var official = achievement.Tier?.Trim().ToLowerInvariant();
            if (official is "gold" or "silver" or "bronze" or "platinum")
                return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(official);
        }
        return achievement.RarityPercent switch
        {
            >= 0 and < 5 => "Gold",
            >= 5 and < 25 => "Silver",
            >= 25 and <= 100 => "Bronze",
            _ => ""
        };
    }

    public static string GradeSummary(GameAchievement achievement)
    {
        var grade = Grade(achievement);
        var label = grade.Length > 0 ? GradeLabel(grade) : "";
        var rarity = achievement.RarityPercent is >= 0 and <= 100
            ? $"{achievement.RarityPercent.Value:0.#}%"
            : "";
        return label.Length > 0 && rarity.Length > 0 ? $"{label} · {rarity}"
            : label.Length > 0 ? label
            : rarity;
    }

    public static int PageCount(int count) => 1 + (Math.Max(0, count - 8) + 11) / 12;
    public static int PageOffset(int page) => page <= 0 ? 0 : 8 + (page - 1) * 12;
    public static int PageSize(int page) => page <= 0 ? 8 : 12;
}

public sealed class ConsoleTrophyGradeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not GameAchievement achievement) return "";
        return parameter is "label"
            ? ConsoleTrophies.GradeSummary(achievement)
            : ConsoleTrophies.Grade(achievement);
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
