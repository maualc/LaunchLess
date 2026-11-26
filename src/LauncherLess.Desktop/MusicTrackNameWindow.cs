using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop;

internal sealed class MusicTrackNameWindow : Window
{
    private readonly LocalMusicTrack _track;
    private readonly RadioButton _cleanOption;
    private readonly RadioButton _fileNameOption;
    private readonly RadioButton _customOption;
    private readonly TextBox _customInput;
    private readonly TextBlock _previewText;
    private readonly TextBlock _errorText;

    public MusicTrackDisplayNameMode SelectedMode { get; private set; }
    public string? CustomTitle { get; private set; }

    public MusicTrackNameWindow(Window owner, LocalMusicTrack track)
    {
        _track = track;
        SelectedMode = track.DisplayNameMode;
        CustomTitle = track.CustomTitle;

        Title = LocalizationService.TranslateKey("AudioEditTrackName");
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        Width = Math.Min(560, SystemParameters.WorkArea.Width);
        SizeToContent = SizeToContent.Height;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new StackPanel { Margin = new Thickness(24) };

        var description = new TextBlock
        {
            Text = LocalizationService.TranslateKey("AudioEditTrackNameDescription"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(description);

        var optionsCard = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 12)
        };
        optionsCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        optionsCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var optionsPanel = new StackPanel();
        const string groupName = "MusicTrackDisplayNameModeGroup";

        _cleanOption = CreateModeOption(groupName, "AudioTrackNameModeClean", track.ResolvedCleanTitle,
            track.DisplayNameMode == MusicTrackDisplayNameMode.Clean);
        optionsPanel.Children.Add(_cleanOption);
        optionsPanel.Children.Add(CreateSubLabel(track.ResolvedCleanTitle));

        _fileNameOption = CreateModeOption(groupName, "AudioTrackNameModeFileName", track.ResolvedFileNameTitle,
            track.DisplayNameMode == MusicTrackDisplayNameMode.FileName);
        _fileNameOption.Margin = new Thickness(0, 10, 0, 0);
        optionsPanel.Children.Add(_fileNameOption);
        optionsPanel.Children.Add(CreateSubLabel(track.ResolvedFileNameTitle));

        _customOption = CreateModeOption(groupName, "AudioTrackNameModeCustom",
            LocalizationService.TranslateKey("AudioTrackNameCustomLabel"),
            track.DisplayNameMode == MusicTrackDisplayNameMode.Custom);
        _customOption.Margin = new Thickness(0, 10, 0, 6);
        optionsPanel.Children.Add(_customOption);

        _customInput = new TextBox
        {
            Text = track.CustomTitle ?? track.ResolvedCleanTitle,
            MaxLength = MusicTrackTitleCleaner.MaximumTitleLength,
            MinHeight = 40,
            Padding = new Thickness(10, 7, 10, 7),
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(22, 0, 0, 2)
        };
        AutomationProperties.SetName(_customInput, LocalizationService.TranslateKey("AudioTrackNameCustomLabel"));
        optionsPanel.Children.Add(_customInput);

        optionsCard.Child = optionsPanel;
        root.Children.Add(optionsCard);

        var previewCard = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };
        previewCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        previewCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var previewPanel = new StackPanel();
        var previewLabel = new TextBlock
        {
            Text = LocalizationService.TranslateKey("AudioTrackNamePreviewLabel"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 4)
        };
        previewLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        previewPanel.Children.Add(previewLabel);

        _previewText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(_previewText, LocalizationService.TranslateKey("AudioTrackNamePreviewLabel"));
        AutomationProperties.SetLiveSetting(_previewText, AutomationLiveSetting.Polite);
        previewPanel.Children.Add(_previewText);

        previewCard.Child = previewPanel;
        root.Children.Add(previewCard);

        var footer = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        _errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _errorText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(_errorText, AutomationLiveSetting.Assertive);
        DockPanel.SetDock(_errorText, Dock.Left);
        footer.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = CreateButton("CommonCancel", "SecondaryButton", Close);
        cancel.IsCancel = true;
        var save = CreateButton("CommonSave", "PrimaryButton", Save);
        save.IsDefault = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        root.Children.Add(footer);

        _cleanOption.Checked += (_, _) => OnModeChanged(focusInput: false);
        _fileNameOption.Checked += (_, _) => OnModeChanged(focusInput: false);
        _customOption.Checked += (_, _) => OnModeChanged(focusInput: true);
        _customInput.TextChanged += (_, _) => UpdatePreview();
        _customInput.GotKeyboardFocus += (_, _) =>
        {
            if (_customOption.IsChecked != true) _customOption.IsChecked = true;
        };

        UpdatePreview();

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += (_, _) =>
        {
            if (_customOption.IsChecked == true)
            {
                _customInput.Focus();
                _customInput.SelectAll();
            }
            else if (_fileNameOption.IsChecked == true)
            {
                _fileNameOption.Focus();
            }
            else
            {
                _cleanOption.Focus();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Key.Enter && Keyboard.FocusedElement is not Button) { e.Handled = true; Save(); }
        };
    }

    private RadioButton CreateModeOption(string groupName, string labelKey, string helpText, bool isChecked)
    {
        var label = LocalizationService.TranslateKey(labelKey);
        var option = new RadioButton
        {
            GroupName = groupName,
            Content = label,
            IsChecked = isChecked,
            FontWeight = FontWeights.SemiBold
        };
        AutomationProperties.SetName(option, label);
        AutomationProperties.SetHelpText(option, helpText);
        return option;
    }

    private static TextBlock CreateSubLabel(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(22, 2, 0, 0)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return block;
    }

    private Button CreateButton(string labelKey, string styleKey, Action action)
    {
        var button = new Button
        {
            Content = LocalizationService.TranslateKey(labelKey),
            MinWidth = 98,
            MinHeight = 38,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 0, 0)
        };
        button.SetResourceReference(StyleProperty, styleKey);
        button.Click += (_, _) => action();
        return button;
    }

    private MusicTrackDisplayNameMode CurrentMode =>
        _fileNameOption.IsChecked == true ? MusicTrackDisplayNameMode.FileName
        : _customOption.IsChecked == true ? MusicTrackDisplayNameMode.Custom
        : MusicTrackDisplayNameMode.Clean;

    private void OnModeChanged(bool focusInput)
    {
        _errorText.Text = string.Empty;
        UpdatePreview();
        if (focusInput && IsLoaded)
        {
            _customInput.Focus();
            _customInput.SelectAll();
        }
    }

    private void UpdatePreview()
    {
        var mode = CurrentMode;
        _customInput.IsEnabled = mode == MusicTrackDisplayNameMode.Custom;
        var previewTitle = mode switch
        {
            MusicTrackDisplayNameMode.FileName => _track.ResolvedFileNameTitle,
            MusicTrackDisplayNameMode.Custom => MusicTrackTitleCleaner.NormalizeCustomTitle(_customInput.Text)
                ?? _track.ResolvedCleanTitle,
            _ => _track.ResolvedCleanTitle
        };
        _previewText.Text = _track.IsAvailable
            ? previewTitle
            : previewTitle + " · " + LocalizationService.TranslateKey("AudioMissingFile");
        if (mode != MusicTrackDisplayNameMode.Custom || MusicTrackTitleCleaner.NormalizeCustomTitle(_customInput.Text) is not null)
            _errorText.Text = string.Empty;
    }

    private void Save()
    {
        var mode = CurrentMode;
        string? customTitle = null;
        if (mode == MusicTrackDisplayNameMode.Custom)
        {
            customTitle = MusicTrackTitleCleaner.NormalizeCustomTitle(_customInput.Text);
            if (customTitle is null)
            {
                _errorText.Text = LocalizationService.TranslateKey("AudioTrackNameCustomRequired");
                _customInput.Focus();
                _customInput.SelectAll();
                return;
            }
        }
        SelectedMode = mode;
        CustomTitle = customTitle;
        DialogResult = true;
    }
}
