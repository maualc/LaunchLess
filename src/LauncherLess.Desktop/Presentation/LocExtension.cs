using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Windows.Data;
using System.Windows.Markup;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]") { Source = LocalizedStrings.Instance, Mode = BindingMode.OneWay }
            .ProvideValue(serviceProvider);

    private sealed class LocalizedStrings : INotifyPropertyChanged
    {
        private static readonly ResourceManager ResourceManager =
            new("LauncherLess.Desktop.Resources.Strings", typeof(LocExtension).Assembly);

        public static LocalizedStrings Instance { get; } = new();
        public event PropertyChangedEventHandler? PropertyChanged;

        private LocalizedStrings() => LocalizationService.LanguageChanged += (_, _) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        public string this[string key] => ResourceManager.GetString(key, CultureInfo.GetCultureInfo(LocalizationService.CurrentCode)) ?? key;
    }
}
