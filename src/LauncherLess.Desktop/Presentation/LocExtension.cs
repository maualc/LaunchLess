using System.Windows.Markup;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        LocalizationResources.Get(Key);

    private static class LocalizationResources
    {
        private static readonly System.Resources.ResourceManager ResourceManager =
            new("LauncherLess.Desktop.Resources.Strings", typeof(LocExtension).Assembly);

        internal static string Get(string key) =>
            ResourceManager.GetString(key, System.Globalization.CultureInfo.CurrentUICulture) ?? key;
    }
}
