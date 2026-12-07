using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record ProfileSelection(
    string? Id = null,
    string? NewName = null,
    string? EditProfileId = null,
    bool CustomizeNew = false);

internal sealed partial class ProfileWindow : Window
{
    private readonly ComboBox _profiles;
    private readonly TextBox _name;
    private readonly ConsoleSearchPanel _keyboard;
    private readonly ContentControl _avatarHost;
    private readonly string? _appDataRoot;
    private readonly IReadOnlyDictionary<string, string?> _framePaths;
    private readonly Control[] _gamepadStops;

    public ProfileWindow(
        IReadOnlyList<LocalProfileInfo> available,
        string current,
        string? appDataRoot = null,
        IReadOnlyDictionary<string, string?>? framePaths = null)
    {
        _appDataRoot = appDataRoot;
        _framePaths = framePaths ?? new Dictionary<string, string?>();
        AvaloniaXamlLoader.Load(this);
        AvaloniaAppearanceService.ApplyToWindow(this);
        _profiles = this.FindControl<ComboBox>("ProfilesBox")!;
        _name = this.FindControl<TextBox>("NameBox")!;
        _keyboard = this.FindControl<ConsoleSearchPanel>("ProfileKeyboard")!;
        _avatarHost = this.FindControl<ContentControl>("SelectedAvatarHost")!;

        var editBtn = this.FindControl<Button>("EditProfileButton")!;
        editBtn.Content = LocalizationService.TranslateKey("LocalProfilesEditButton");
        var customizeNewBtn = this.FindControl<Button>("CustomizeNewButton")!;
        customizeNewBtn.Content = LocalizationService.TranslateKey("ConsoleWizardLookStep");

        _gamepadStops =
        [
            _profiles,
            this.FindControl<Button>("OpenButton")!,
            _name,
            this.FindControl<Button>("CreateButton")!,
            editBtn,
            customizeNewBtn,
            this.FindControl<Button>("CloseButton")!
        ];

        _profiles.ItemsSource = available;
        _profiles.SelectedItem = available.FirstOrDefault(profile => profile.Id == current) ?? available.FirstOrDefault();
        RefreshSelectedAvatar();
        _keyboard.Closed += text =>
        {
            _keyboard.IsVisible = false;
            this.FindControl<StackPanel>("ProfileForm")!.IsEnabled = true;
            if (text is not null) _name.Text = text;
            _name.Focus();
        };
        Opened += (_, _) => _profiles.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_keyboard.IsVisible && e.Key == Key.Escape)
        {
            _keyboard.HandleGamepad(GamepadNavigationAction.Back);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_keyboard.IsVisible)
        {
            _keyboard.HandleGamepad(action);
            return;
        }
        var index = Array.FindIndex(_gamepadStops, stop => stop.IsKeyboardFocusWithin);
        switch (action)
        {
            case GamepadNavigationAction.Back:
                Close();
                break;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down:
                var change = action == GamepadNavigationAction.Up ? -1 : 1;
                _gamepadStops[Math.Clamp(index + change, 0, _gamepadStops.Length - 1)].Focus();
                break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when index == 0 && _profiles.ItemCount > 0:
                var direction = action == GamepadNavigationAction.Left ? -1 : 1;
                _profiles.SelectedIndex = Math.Clamp(_profiles.SelectedIndex + direction, 0, _profiles.ItemCount - 1);
                break;
            case GamepadNavigationAction.Search:
            case GamepadNavigationAction.Play when index >= 0 && ReferenceEquals(_gamepadStops[index], _name):
                this.FindControl<StackPanel>("ProfileForm")!.IsEnabled = false;
                _keyboard.Open(_name.Text ?? "", "New profile name", _name.MaxLength);
                break;
            case GamepadNavigationAction.Play when index == 0:
                OpenProfileClicked(null, new RoutedEventArgs());
                break;
            case GamepadNavigationAction.Play when index >= 0 && _gamepadStops[index] is Button button:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private void ProfileSelectionChanged(object? sender, SelectionChangedEventArgs e) => RefreshSelectedAvatar();

    private void RefreshSelectedAvatar()
    {
        if (_profiles.SelectedItem is not LocalProfileInfo profile)
        {
            _avatarHost.Content = null;
            return;
        }
        _framePaths.TryGetValue(profile.Id, out var framePath);
        _avatarHost.Content = AvaloniaAvatarHelper.BuildAvatarControl(
            _appDataRoot, profile, framePath, 52, AvaloniaAppearanceService.Current);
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

    private void EditProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (_profiles.SelectedItem is LocalProfileInfo profile)
            Close(new ProfileSelection(EditProfileId: profile.Id));
    }

    private void CustomizeNewClicked(object? sender, RoutedEventArgs e) =>
        Close(new ProfileSelection(CustomizeNew: true));

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
