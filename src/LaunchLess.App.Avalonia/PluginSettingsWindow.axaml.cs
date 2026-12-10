using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record PluginSettingsResult(IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string?> Secrets);

internal sealed partial class PluginSettingsWindow : Window
{
    private sealed record SettingInput(PluginSettingField Field, Control Control, Func<string> Read, CheckBox? Clear = null);

    private readonly List<SettingInput> _inputs = [];
    private readonly List<Control> _stops = [];
    private readonly IReadOnlyDictionary<string, string> _current;
    private readonly IReadOnlySet<string> _storedSecrets;
    private readonly ConsoleSearchPanel _keyboard;
    private TextBox? _keyboardTarget;

    public PluginSettingsWindow(InstalledPluginRecord plugin, IReadOnlyDictionary<string, string> current,
        IReadOnlySet<string> storedSecrets)
    {
        _current = current;
        _storedSecrets = storedSecrets;
        AvaloniaXamlLoader.Load(this);
        Find<TextBlock>("Header").Text = plugin.Manifest.Name;
        _keyboard = Find<ConsoleSearchPanel>("InputKeyboard");
        _keyboard.Closed += CloseKeyboard;
        foreach (var field in plugin.Manifest.EffectiveContributions.SettingsSchema ?? [])
        {
            if (field.Type == "secret" && !plugin.Manifest.EffectivePermissions.Secrets) continue;
            AddField(field);
        }
        _stops.AddRange([Find<Button>("SaveButton"), Find<Button>("CancelButton")]);
        Opened += (_, _) => _stops[0].Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_keyboard.IsVisible) { _keyboard.HandleGamepad(action); return; }
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var index = _stops.FindIndex(control => control.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            _stops[Math.Clamp(index + step, 0, _stops.Count - 1)].Focus();
            return;
        }
        switch (_stops[index])
        {
            case ComboBox { ItemCount: > 0 } options when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                options.SelectedIndex = Math.Clamp(options.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1),
                    0, options.ItemCount - 1);
                break;
            case CheckBox toggle when action == GamepadNavigationAction.Play:
                toggle.IsChecked = toggle.IsChecked != true;
                break;
            case TextBox input when action == GamepadNavigationAction.Play:
                _keyboardTarget = input;
                _keyboard.Open(input.PasswordChar == '\0' ? input.Text ?? "" : "", AutomationProperties.GetName(input) ?? "Setting",
                    1024, password: input.PasswordChar != '\0', extended: true);
                break;
            case Button button when action == GamepadNavigationAction.Play:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private void AddField(PluginSettingField field)
    {
        var value = field.Type == "secret" ? "" : _current.GetValueOrDefault(field.Key) ?? field.DefaultValue ?? "";
        var panel = new StackPanel { Spacing = 5, Children = { new TextBlock { Text = field.Label, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap } } };
        if (!string.IsNullOrWhiteSpace(field.Description))
            panel.Children.Add(new TextBlock { Text = field.Description, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap });
        SettingInput input;
        switch (field.Type)
        {
            case "bool":
                var toggle = new CheckBox { Content = field.Label, IsChecked = bool.TryParse(value, out var enabled) && enabled };
                input = new(field, toggle, () => toggle.IsChecked == true ? "true" : "false");
                break;
            case "select":
                var options = field.Options ?? [];
                var dropdown = new ComboBox
                {
                    ItemsSource = options.Select(option => option.Label).ToArray(),
                    SelectedIndex = options.ToList().FindIndex(option => option.Value == value)
                };
                input = new(field, dropdown, () => dropdown.SelectedIndex < 0 ? "" : options[dropdown.SelectedIndex].Value);
                break;
            default:
                var secret = field.Type == "secret";
                var text = new TextBox { Text = value, PasswordChar = secret ? '●' : '\0', MaxLength = 1024 };
                var clear = secret && !field.Required ? new CheckBox { Content = "Remove saved value" } : null;
                if (secret) text.PlaceholderText = _storedSecrets.Contains(field.Key) ? "Saved value. Enter a replacement" : "Enter a value";
                input = new(field, text, () => text.Text ?? "", clear);
                break;
        }
        AutomationProperties.SetName(input.Control, field.Label);
        _inputs.Add(input);
        panel.Children.Add(input.Control);
        _stops.Add(input.Control);
        if (input.Clear is { } remove)
        {
            panel.Children.Add(remove);
            _stops.Add(remove);
        }
        Find<StackPanel>("Fields").Children.Add(panel);
    }

    private void CloseKeyboard(string? value)
    {
        _keyboard.IsVisible = false;
        if (_keyboardTarget is not { } target) return;
        if (value is not null) target.Text = value;
        _keyboardTarget = null;
        target.Focus();
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var values = new Dictionary<string, string>(_current, StringComparer.OrdinalIgnoreCase);
        var secrets = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in _inputs)
        {
            var field = input.Field;
            var value = input.Read();
            if (field.Type == "secret")
            {
                if (field.Required && value.Length == 0 && !_storedSecrets.Contains(field.Key))
                {
                    Find<TextBlock>("StatusText").Text = $"Enter a value for {field.Label}.";
                    input.Control.Focus();
                    return;
                }
                if (input.Clear?.IsChecked == true) secrets[field.Key] = null;
                else if (value.Length > 0) secrets[field.Key] = value;
                continue;
            }
            if ((field.Required && string.IsNullOrWhiteSpace(value)) || (field.Type == "number" && value.Length > 0
                && !(double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))))
            {
                Find<TextBlock>("StatusText").Text = $"Enter a valid value for {field.Label}.";
                input.Control.Focus();
                return;
            }
            values[field.Key] = value;
        }
        Close(new PluginSettingsResult(values, secrets));
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
