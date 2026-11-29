using System;
using System.Linq;
using System.Windows;

namespace LaunchLess.Desktop.Resources;

public static class SharedMainWindowStyles
{
    private static readonly Uri StylesUri = new(
        $"pack://application:,,,/{typeof(SharedMainWindowStyles).Assembly.GetName().Name};component/Resources/MainWindowStyles.xaml",
        UriKind.Absolute);

    public static void EnsureRegistered()
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        var merged = resources.MergedDictionaries;
        if (!merged.Any(dict => dict.Source == StylesUri))
            merged.Add(new ResourceDictionary { Source = StylesUri });

        if (!merged.OfType<MainWindowTemplates>().Any())
            merged.Add(new MainWindowTemplates());
    }
}
