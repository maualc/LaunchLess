using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunAchievementLanguageUiChecksAsync()
    {
        var bronze = new GameAchievement("grade", "Grade", "", null, false, null, false, Provider: "Epic", Tier: "bronze", RarityPercent: 1);
        Check(LauncherLess.Desktop.Presentation.ConsoleTrophies.Grade(bronze) == "Bronze", "Epic official bronze takes precedence over ultra-rare percentage");
        Check(LauncherLess.Desktop.Presentation.ConsoleTrophies.Grade(bronze with { Tier = "silver", RarityPercent = 80 }) == "Silver", "Epic official silver takes precedence over common percentage");
        Check(LauncherLess.Desktop.Presentation.ConsoleTrophies.Grade(bronze with { Provider = "Steam" }) == "Gold", "Steam retains rarity-based categories");
        var previous = LocalizationService.CurrentCode;
        var previousRegion = LocalizationService.ProviderCulture;
        var template = (DataTemplate)typeof(ControllerWindow).GetMethod("AchievementRowTemplate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
        var achievement = new GameAchievement("fixture", "Welcome to MotorNation", "Complete the first episode.", null, true,
            new DateTimeOffset(2024, 10, 14, 12, 0, 0, TimeSpan.Zero), false);
        var list = new ListBox { ItemTemplate = template, ItemsSource = new[] { achievement } };
        var window = new Window { Width = 1280, Height = 260, Content = list };
        try
        {
            window.Show();
            foreach (var locale in new[] { "es-ES", "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(locale, System.Globalization.CultureInfo.GetCultureInfo("es-ES"));
                list.Items.Refresh();
                await Task.Delay(100);
                window.UpdateLayout();
                var text = ControllerDescendants(window).OfType<TextBlock>().Select(block => block.Text).ToArray();
                var state = locale == "en-US" ? "Unlocked" : "Desbloqueado";
                Check(text.Contains(state), "Console row renders its state in " + locale);
                Check(!text.Contains(locale == "en-US" ? "Desbloqueado" : "Unlocked"), "Console row removes the previous state language");
                Check(text.Contains("Welcome to MotorNation") && text.Contains("Complete the first episode."),
                    "Console row displays provider text without translating achievement content as interface text");
                if (locale == "en-US") Check(text.Contains("Unlocked 14 Oct 2024"), "Console row renders English month names with a Spanish region");
            }
        }
        finally { window.Close(); LocalizationService.SetLanguage(previous, previousRegion); }
    }
}
