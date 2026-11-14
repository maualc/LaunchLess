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

    public static int PageCount(int count) => 1 + (Math.Max(0, count - 8) + 11) / 12;
    public static int PageOffset(int page) => page <= 0 ? 0 : 8 + (page - 1) * 12;
    public static int PageSize(int page) => page <= 0 ? 8 : 12;
}

public sealed class ConsoleTrophyGradeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not GameAchievement achievement) return "";
        var grade = ConsoleTrophies.Grade(achievement);
        return parameter is "label" && grade.Length > 0
            ? ConsoleTrophies.GradeLabel(grade) + $" · {achievement.RarityPercent:0.#}%"
            : grade;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
