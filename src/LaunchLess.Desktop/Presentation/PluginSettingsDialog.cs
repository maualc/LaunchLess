using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop.Presentation;

internal sealed class PluginSettingsDialog : Window
{
    private readonly Dictionary<string, Func<string>> _plainReaders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (PasswordBox Box, CheckBox ClearToggle)> _secretControls = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> SavedPlainSettings { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string?> SecretUpdates { get; private set; } = new Dictionary<string, string?>();

    public PluginSettingsDialog(
        Window? owner,
        PluginManifest manifest,
        IReadOnlyDictionary<string, string> currentSettings,
        IReadOnlySet<string> configuredSecretKeys)
    {
        Title = LocalizationService.FormatKey("PluginsSettingsDialogTitle", manifest.Name);
        if (owner is { IsVisible: true }) Owner = owner;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStyle = WindowStyle.None;

        var area = SystemParameters.WorkArea;
        Width = Math.Min(560, area.Width);
        Height = Math.Min(560, area.Height);
        MinWidth = Math.Min(420, Width);
        MinHeight = Math.Min(320, Height);
        MaxWidth = area.Width;
        MaxHeight = area.Height;

        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = manifest.Name,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var schema = manifest.EffectiveContributions.SettingsSchema ?? [];
        foreach (var field in schema)
        {
            var fieldCard = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            if (field.Type != "bool")
            {
                fieldCard.Children.Add(new TextBlock
                {
                    Text = field.Required ? $"{field.Label} *" : field.Label,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 5)
                });
            }

            currentSettings.TryGetValue(field.Key, out var current);
            var initial = current ?? field.DefaultValue ?? "";

            switch (field.Type)
            {
                case "bool":
                {
                    var check = new CheckBox
                    {
                        Content = field.Label,
                        IsChecked = string.Equals(initial, "true", StringComparison.OrdinalIgnoreCase)
                    };
                    AutomationProperties.SetName(check, field.Label);
                    fieldCard.Children.Add(check);
                    _plainReaders[field.Key] = () => check.IsChecked == true ? "true" : "false";
                    break;
                }
                case "select":
                {
                    var combo = new ComboBox { MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetName(combo, field.Label);
                    foreach (var opt in field.Options ?? [])
                        combo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Value });
                    var match = combo.Items.OfType<ComboBoxItem>()
                        .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), initial, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) combo.SelectedItem = match;
                    else if (combo.Items.Count > 0) combo.SelectedIndex = 0;
                    fieldCard.Children.Add(combo);
                    _plainReaders[field.Key] = () => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
                    break;
                }
                case "secret":
                {
                    var hasSaved = configuredSecretKeys.Contains(field.Key);
                    var pwd = new PasswordBox { MinHeight = 36, Padding = new Thickness(10, 6, 10, 6) };
                    AutomationProperties.SetName(pwd, field.Label);
                    fieldCard.Children.Add(pwd);
                    var clearToggle = new CheckBox
                    {
                        Content = LocalizationService.TranslateKey("PluginsSettingsRemoveSecret"),
                        Margin = new Thickness(0, 6, 0, 0),
                        Visibility = hasSaved ? Visibility.Visible : Visibility.Collapsed
                    };
                    if (hasSaved)
                    {
                        var savedHint = new TextBlock
                        {
                            Text = LocalizationService.TranslateKey("PluginsSettingsSavedSecretHint"),
                            FontSize = 11,
                            Margin = new Thickness(0, 4, 0, 0),
                            TextWrapping = TextWrapping.Wrap
                        };
                        savedHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                        fieldCard.Children.Add(savedHint);
                    }
                    fieldCard.Children.Add(clearToggle);
                    _secretControls[field.Key] = (pwd, clearToggle);
                    break;
                }
                case "path":
                case "folder":
                {
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var box = new TextBox { Text = initial, MinHeight = 36, Padding = new Thickness(10, 6, 10, 6), VerticalContentAlignment = VerticalAlignment.Center };
                    AutomationProperties.SetName(box, field.Label);
                    var browse = new Button { Content = LocalizationService.TranslateKey("PluginsSettingsBrowse"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
                    browse.SetResourceReference(StyleProperty, "SecondaryButton");
                    browse.Click += (_, _) =>
                    {
                        if (field.Type == "folder")
                        {
                            var picker = new OpenFolderDialog { Title = field.Label };
                            if (picker.ShowDialog(this) == true) box.Text = picker.FolderName;
                        }
                        else
                        {
                            var picker = new OpenFileDialog { Title = field.Label };
                            if (picker.ShowDialog(this) == true) box.Text = picker.FileName;
                        }
                    };
                    Grid.SetColumn(box, 0);
                    Grid.SetColumn(browse, 1);
                    row.Children.Add(box);
                    row.Children.Add(browse);
                    fieldCard.Children.Add(row);
                    _plainReaders[field.Key] = () => box.Text.Trim();
                    break;
                }
                default:
                {
                    var box = new TextBox { Text = initial, MinHeight = 36, Padding = new Thickness(10, 6, 10, 6), VerticalContentAlignment = VerticalAlignment.Center };
                    AutomationProperties.SetName(box, field.Label);
                    fieldCard.Children.Add(box);
                    _plainReaders[field.Key] = () => box.Text.Trim();
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(field.Description))
            {
                var desc = new TextBlock
                {
                    Text = field.Description,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                desc.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                fieldCard.Children.Add(desc);
            }

            body.Children.Add(fieldCard);
        }

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 0);
        root.Children.Add(scroll);

        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        var cancel = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            MinHeight = 36,
            MinWidth = 96,
            Padding = new Thickness(14, 6, 14, 6),
            IsCancel = true
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => DialogResult = false;

        var save = new Button
        {
            Content = LocalizationService.Translate("Guardar"),
            MinHeight = 36,
            MinWidth = 110,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = true
        };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) =>
        {
            var plain = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, reader) in _plainReaders) plain[k] = reader();
            var secrets = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (k, (box, clear)) in _secretControls)
            {
                if (clear.IsChecked == true) secrets[k] = null;
                else if (!string.IsNullOrEmpty(box.Password)) secrets[k] = box.Password;
            }
            SavedPlainSettings = plain;
            SecretUpdates = secrets;
            DialogResult = true;
        };

        footer.Children.Add(cancel);
        footer.Children.Add(save);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += (_, _) => save.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }
}
