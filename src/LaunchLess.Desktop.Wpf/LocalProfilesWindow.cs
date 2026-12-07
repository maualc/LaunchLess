using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed class LocalProfilesWindow : Window
{
    private readonly LibraryStore _store;
    private readonly ListBox _profiles;
    private readonly TextBox _newName;
    private readonly CheckBox _startupPicker;
    private readonly TextBlock _status;
    private string _activeProfileId = string.Empty;
    private bool _loading;

    public bool ProfileChanged { get; private set; }

    public LocalProfilesWindow(Window owner, LibraryStore store)
    {
        _store = store;
        Owner = owner;
        Title = LocalizationService.Translate("Perfiles locales");
        Width = 620;
        Height = 590;
        MinWidth = 440;
        MinHeight = 470;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStyle = WindowStyle.None;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });


        var description = new TextBlock
        {
            Text = LocalizationService.Translate("Cada perfil mantiene sus favoritos, colecciones, filtros, apariencia y sesiones locales. La biblioteca, las instalaciones y las cuentas de tiendas se comparten."),
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("MutedBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(description, 0);
        root.Children.Add(description);

        _profiles = new ListBox
        {
            MinHeight = 150,
            FontSize = 16,
            Padding = new Thickness(5)
        };
        AutomationProperties.SetName(_profiles, LocalizationService.Translate("Perfiles locales"));
        _profiles.SelectionChanged += (_, _) => UpdateActions();
        SetControlResource(_profiles, "RaisedBrush", Control.BackgroundProperty);
        SetControlResource(_profiles, "LineBrush", Control.BorderBrushProperty);
        Grid.SetRow(_profiles, 1);
        root.Children.Add(_profiles);

        var profileActions = new WrapPanel { Margin = new Thickness(0, 12, 0, 8) };
        var switchProfile = CreateButton("Cambiar al seleccionado", "PrimaryButton");
        switchProfile.Name = "SwitchProfileButton";
        switchProfile.Click += async (_, _) => await SwitchSelectedAsync();
        profileActions.Children.Add(switchProfile);
        var editProfile = CreateButton(LocalizationService.TranslateKey("ConsoleEditProfile"), "SecondaryButton");
        editProfile.Name = "EditProfileButton";
        editProfile.Click += async (_, _) => await EditSelectedAsync();
        profileActions.Children.Add(editProfile);
        var deleteProfile = CreateButton("Eliminar perfil", "SecondaryButton");
        deleteProfile.Name = "DeleteProfileButton";
        deleteProfile.Click += async (_, _) => await DeleteSelectedAsync();
        profileActions.Children.Add(deleteProfile);
        Grid.SetRow(profileActions, 2);
        root.Children.Add(profileActions);

        var createPanel = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        createPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        createPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _newName = new TextBox
        {
            MinHeight = 38,
            FontSize = 15,
            Padding = new Thickness(9, 6, 9, 6),
            MaxLength = 32,
            ToolTip = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.")
        };
        _newName.TextChanged += (_, _) => UpdateActions();
        SetControlResource(_newName, "SurfaceBrush", Control.BackgroundProperty);
        SetControlResource(_newName, "LineBrush", Control.BorderBrushProperty);
        createPanel.Children.Add(_newName);
        var createProfile = CreateButton("Crear perfil", "SecondaryButton");
        createProfile.Margin = new Thickness(8, 0, 0, 0);
        createProfile.Click += async (_, _) => await CreateProfileAsync();
        Grid.SetColumn(createProfile, 1);
        createPanel.Children.Add(createProfile);
        Grid.SetRow(createPanel, 3);
        root.Children.Add(createPanel);

        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _startupPicker = new CheckBox
        {
            Content = LocalizationService.Translate("Elegir perfil al iniciar LaunchLess"),
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _startupPicker.Checked += StartupPicker_Changed;
        _startupPicker.Unchecked += StartupPicker_Changed;
        footer.Children.Add(_startupPicker);
        _status = new TextBlock
        {
            Foreground = GetBrush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 20
        };
        footer.Children.Add(_status);
        Grid.SetRow(footer, 4);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(footer);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += async (_, _) =>
        {
            await ReloadAsync();
            _newName.Focus();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); }
            if (e.Key == System.Windows.Input.Key.Enter && _newName.IsKeyboardFocusWithin) { e.Handled = true; _ = CreateProfileAsync(); }
        };
    }

    private async Task ReloadAsync(string? selectProfileId = null)
    {
        _loading = true;
        try
        {
            _activeProfileId = await _store.GetActiveLocalProfileIdAsync();
            var profiles = await _store.GetLocalProfilesAsync();
            _profiles.ItemsSource = profiles.Select(profile => new ProfileItem(profile,
                string.Equals(profile.Id, _activeProfileId, StringComparison.Ordinal))).ToArray();
            _profiles.SelectedItem = _profiles.Items.Cast<ProfileItem>()
                .FirstOrDefault(item => item.Profile.Id == (selectProfileId ?? _activeProfileId));
            _startupPicker.IsChecked = string.Equals(await _store.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference), "true", StringComparison.OrdinalIgnoreCase);
            _status.Text = string.Empty;
        }
        finally
        {
            _loading = false;
            UpdateActions();
        }
    }

    private async Task SwitchSelectedAsync()
    {
        if (_profiles.SelectedItem is not ProfileItem item) return;
        if (string.Equals(item.Profile.Id, _activeProfileId, StringComparison.Ordinal))
        {
            _status.Text = LocalizationService.Translate("Este perfil ya está activo.");
            return;
        }
        try
        {
            await _store.SwitchLocalProfileAsync(item.Profile.Id);
            ProfileChanged = true;
            DialogResult = true;
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task CreateProfileAsync()
    {
        try
        {
            var profile = await _store.CreateLocalProfileAsync(_newName.Text);
            await _store.SwitchLocalProfileAsync(profile.Id);
            ProfileChanged = true;
            DialogResult = true;
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task EditSelectedAsync()
    {
        if (_profiles.SelectedItem is not ProfileItem item) return;
        try
        {
            var editor = new StartupProfileWindow(_store, this, editTargetProfile: item.Profile);
            editor.ShowDialog();
            if (editor.OpenProfileEdited) ProfileChanged = true;
            await ReloadAsync(item.Profile.Id);
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task DeleteSelectedAsync()
    {
        if (_profiles.SelectedItem is not ProfileItem item) return;
        var message = LocalizationService.Format("¿Eliminar el perfil “{0}”? Se eliminarán su biblioteca, sus conexiones de tiendas, sus suscripciones y todos sus ajustes. Los juegos instalados seguirán en el PC.", item.Profile.Name);
        if (DialogService.Show(this, message, LocalizationService.Translate("Eliminar perfil"), AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes)
            return;
        try
        {
            var deleted = await _store.DeleteLocalProfileAsync(item.Profile.Id);
            ProfileChanged |= string.Equals(item.Profile.Id, _activeProfileId, StringComparison.Ordinal);
            try
            {
                if (LocalProfileAvatarStorage.ResolveRelativePath(deleted) is not null)
                {
                    var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, deleted);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await ReloadAsync();
            _status.Text = LocalizationService.Translate("El perfil se ha eliminado.");
        }
        catch (Exception error) { ShowError(error); }
    }

    private async void StartupPicker_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            await _store.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference,
                _startupPicker.IsChecked == true ? "true" : "false");
        }
        catch (Exception error) { ShowError(error); }
    }

    private void UpdateActions()
    {
        if (Content is not Grid root || root.Children.OfType<WrapPanel>().FirstOrDefault() is not { } actions) return;
        var selected = _profiles.SelectedItem as ProfileItem;
        if (actions.Children.OfType<Button>().FirstOrDefault(button => button.Name == "SwitchProfileButton") is { } switchButton)
            switchButton.IsEnabled = selected is not null && !string.Equals(selected.Profile.Id, _activeProfileId, StringComparison.Ordinal);
        if (actions.Children.OfType<Button>().FirstOrDefault(button => button.Name == "EditProfileButton") is { } editButton)
            editButton.IsEnabled = selected is not null;
        if (actions.Children.OfType<Button>().FirstOrDefault(button => button.Name == "DeleteProfileButton") is { } deleteButton)
            deleteButton.IsEnabled = selected is not null && _profiles.Items.Count > 1;
    }

    private Button CreateButton(string label, string style)
    {
        var button = new Button
        {
            Content = LocalizationService.Translate(label),
            MinHeight = 40,
            MinWidth = 110,
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        button.SetResourceReference(StyleProperty, style);
        AutomationProperties.SetName(button, LocalizationService.Translate(label));
        return button;
    }

    private Brush GetBrush(string key)
    {
        var brush = TryFindResource(key) as Brush;
        return brush ?? Brushes.Gray;
    }

    private void SetControlResource(Control control, string key, DependencyProperty property) =>
        control.SetResourceReference(property, key);

    private void ShowError(Exception error) => DialogService.Show(this,
        LocalizationService.Translate(error.Message), LocalizationService.Translate("Perfiles locales"),
        AppDialogButtons.OK, AppDialogKind.Error);

    private sealed record ProfileItem(LocalProfileInfo Profile, bool IsActive)
    {
        public string DisplayName => IsActive
            ? LocalizationService.Format("{0} · activo", Profile.Name)
            : Profile.Name;
        public override string ToString() => DisplayName;
    }
}
