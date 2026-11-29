using System;
using System.Windows;

namespace LaunchLess.Desktop.Resources;

public sealed class SharedMainWindowStyles : ResourceDictionary
{
    private static readonly Uri StylesUri = new(
        $"pack://application:,,,/{typeof(SharedMainWindowStyles).Assembly.GetName().Name};component/Resources/MainWindowStyles.xaml",
        UriKind.Absolute);

    private static ResourceDictionary? _shared;

    public SharedMainWindowStyles()
    {
        _shared ??= new ResourceDictionary { Source = StylesUri };
        MergedDictionaries.Add(_shared);
    }
}
