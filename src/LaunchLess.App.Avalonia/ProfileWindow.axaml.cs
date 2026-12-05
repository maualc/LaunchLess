using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.App.Avalonia;

internal sealed record ProfileSelection(string? Id = null, string? NewName = null);

internal sealed partial class ProfileWindow : Window
{
    private readonly ComboBox _profiles;
    private readonly TextBox _name;

    public ProfileWindow(IReadOnlyList<LocalProfileInfo> available, string current)
    {
        AvaloniaXamlLoader.Load(this);
        _profiles = this.FindControl<ComboBox>("ProfilesBox")!;
        _name = this.FindControl<TextBox>("NameBox")!;
        _profiles.ItemsSource = available;
        _profiles.SelectedItem = available.FirstOrDefault(profile => profile.Id == current) ?? available.FirstOrDefault();
        Opened += (_, _) => _profiles.Focus();
    }

    private void OpenProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (_profiles.SelectedItem is LocalProfileInfo profile) Close(new ProfileSelection(Id: profile.Id));
    }

    private void CreateProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (_name.Text?.Trim() is { Length: > 0 } name)
        {
            Close(new ProfileSelection(NewName: name));
            return;
        }
        this.FindControl<TextBlock>("ProfileStatus")!.Text = "Enter a profile name.";
        _name.Focus();
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
