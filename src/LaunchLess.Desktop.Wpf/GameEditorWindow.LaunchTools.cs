using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Win32;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public sealed partial class GameEditorWindow
{
    private TextBox? _extraArgumentsBox;
    private TextBox? _environmentBox;
    private StackPanel? _toolsListHost;
    private StackPanel? _toolLogHost;
    private bool _launchOverridesLoaded;

    private async Task LoadLaunchToolsAsync()
    {
        var ct = _windowCancellation.Token;
        var overrides = await _store.GetGameLaunchOverridesAsync(_game.Id, ct);
        var tools = await _store.GetGameLaunchToolsAsync(_game.Id, ct);

        _launchToolsPanel.Children.Clear();
        _launchToolsPanel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("LaunchToolsOverridesHeading"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        _launchToolsPanel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("LaunchToolsProtocolNotice"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        _extraArgumentsBox = Input(overrides?.ExtraArguments ?? "");
        Field(_launchToolsPanel, LocalizationService.TranslateKey("LaunchToolsExtraArgsLabel"), _extraArgumentsBox);

        _environmentBox = new TextBox
        {
            Text = overrides is null ? "" : GameLaunchToolRunner.FormatEnvironmentLines(overrides.EnvironmentVariables),
            AcceptsReturn = true,
            Height = 90,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 3, 0, 12)
        };
        Field(_launchToolsPanel, LocalizationService.TranslateKey("LaunchToolsEnvVarsLabel"), _environmentBox);
        _launchOverridesLoaded = true;

        var toolsHeader = new DockPanel { Margin = new Thickness(0, 6, 0, 8) };
        var addButton = ActionButton(LocalizationService.TranslateKey("LaunchToolsAddButton"), async () =>
        {
            var edited = ShowLaunchToolDialog(null);
            if (edited is null) return;
            await _store.SaveGameLaunchToolAsync(edited, _windowCancellation.Token);
            await RefreshLaunchToolsListAsync();
            _status.Text = LocalizationService.TranslateKey("LaunchToolsSavedStatus");
        });
        addButton.Margin = new Thickness(0);
        DockPanel.SetDock(addButton, Dock.Right);
        toolsHeader.Children.Add(addButton);
        toolsHeader.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("LaunchToolsListHeading"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        _launchToolsPanel.Children.Add(toolsHeader);

        _toolsListHost = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        _launchToolsPanel.Children.Add(_toolsListHost);
        RenderLaunchToolsList(tools);

        _launchToolsPanel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("LaunchToolsLogHeading"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 6)
        });
        _toolLogHost = new StackPanel();
        _launchToolsPanel.Children.Add(_toolLogHost);
        RenderLatestLaunchToolLog();
    }

    private async Task RefreshLaunchToolsListAsync()
    {
        var tools = await _store.GetGameLaunchToolsAsync(_game.Id, _windowCancellation.Token);
        RenderLaunchToolsList(tools);
        RenderLatestLaunchToolLog();
    }

    private void RenderLaunchToolsList(IReadOnlyList<GameLaunchTool> tools)
    {
        if (_toolsListHost is null) return;
        _toolsListHost.Children.Clear();
        if (tools.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = LocalizationService.TranslateKey("LaunchToolsEmptyList"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 6)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _toolsListHost.Children.Add(empty);
            return;
        }

        foreach (var tool in tools)
        {
            var captured = tool;
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toggle = new CheckBox { IsChecked = captured.IsEnabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var updatingToggle = false;
            async Task HandleToggleAsync(bool enabled)
            {
                if (updatingToggle) return;
                toggle.IsEnabled = false;
                try
                {
                    var ct = _windowCancellation.Token;
                    await _store.SetGameLaunchToolEnabledAsync(captured.Id, enabled, ct);
                    captured = captured with { IsEnabled = enabled };
                }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
                catch (Exception error)
                {
                    updatingToggle = true;
                    try { toggle.IsChecked = !enabled; }
                    finally { updatingToggle = false; }
                    _status.Text = LocalizationService.Translate(error.Message);
                }
                finally { toggle.IsEnabled = true; }
            }
            toggle.Checked += (_, _) => _ = HandleToggleAsync(true);
            toggle.Unchecked += (_, _) => _ = HandleToggleAsync(false);
            grid.Children.Add(toggle);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            info.Children.Add(new TextBlock
            {
                Text = $"{captured.Name} · {FormatPhaseLabel(captured.Phase)}",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            var pathLine = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(captured.Arguments)
                    ? captured.ExecutablePath
                    : $"{captured.ExecutablePath} {captured.Arguments}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            pathLine.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            info.Children.Add(pathLine);
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var testBtn = ActionButton(LocalizationService.TranslateKey("LaunchToolsTestButton"), async () =>
            {
                var runner = new GameLaunchToolRunner(_store);
                var testCopy = (captured.GameCopyId is { } copyId ? _game.Copies.FirstOrDefault(c => c.Id == copyId) : null)
                    ?? _game.Copies.FirstOrDefault(c => c.IsInstalled)
                    ?? _game.Copies.FirstOrDefault();
                var evt = await runner.TestToolAsync(captured, _game, testCopy, _windowCancellation.Token);
                RenderLatestLaunchToolLog();
                _status.Text = $"{captured.Name}: {evt.Message}";
            });
            testBtn.Margin = new Thickness(0, 0, 6, 0);
            var editBtn = ActionButton(LocalizationService.Translate("Editar"), async () =>
            {
                var updated = ShowLaunchToolDialog(captured);
                if (updated is null) return;
                await _store.SaveGameLaunchToolAsync(updated, _windowCancellation.Token);
                await RefreshLaunchToolsListAsync();
                _status.Text = LocalizationService.TranslateKey("LaunchToolsSavedStatus");
            });
            editBtn.Margin = new Thickness(0, 0, 6, 0);
            var removeBtn = ActionButton(LocalizationService.Translate("Eliminar"), async () =>
            {
                await _store.DeleteGameLaunchToolAsync(captured.Id, _windowCancellation.Token);
                await RefreshLaunchToolsListAsync();
                _status.Text = LocalizationService.TranslateKey("LaunchToolsRemovedStatus");
            });
            removeBtn.Margin = new Thickness(0);
            buttons.Children.Add(testBtn);
            buttons.Children.Add(editBtn);
            buttons.Children.Add(removeBtn);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);

            card.Child = grid;
            _toolsListHost.Children.Add(card);
        }
    }

    private void RenderLatestLaunchToolLog()
    {
        if (_toolLogHost is null) return;
        _toolLogHost.Children.Clear();
        var latest = GameLaunchSessionLogStore.Shared.GetLatestLogForGame(_game.Id);
        if (latest is null || latest.Events.Count == 0)
        {
            var none = new TextBlock { Text = LocalizationService.TranslateKey("LaunchToolsLogEmpty"), TextWrapping = TextWrapping.Wrap };
            none.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _toolLogHost.Children.Add(none);
            return;
        }
        var box = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8)
        };
        box.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var stack = new StackPanel();
        foreach (var evt in latest.Events)
        {
            var line = new TextBlock
            {
                Text = $"[{evt.TimestampUtc.ToLocalTime():HH:mm:ss}] {FormatPhaseLabel(evt.Phase)} · {evt.ToolName}: {evt.Message}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 1)
            };
            line.SetResourceReference(TextBlock.ForegroundProperty, evt.Succeeded ? "TextBrush" : "ErrorBrush");
            stack.Children.Add(line);
        }
        box.Child = stack;
        _toolLogHost.Children.Add(box);
    }

    private GameLaunchOverrides? ValidateAndBuildLaunchOverrides()
    {
        if (!_launchOverridesLoaded || _extraArgumentsBox is null || _environmentBox is null) return null;
        var envEntries = GameLaunchToolRunner.ParseEnvironmentLines(_environmentBox.Text, out var envError);
        if (!string.IsNullOrWhiteSpace(envError))
            throw new InvalidOperationException(envError);
        return new GameLaunchOverrides(_game.Id, _extraArgumentsBox.Text.Trim(), envEntries, DateTimeOffset.UtcNow);
    }

    private GameLaunchTool? ShowLaunchToolDialog(GameLaunchTool? existing)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = LocalizationService.TranslateKey(existing is null ? "LaunchToolsDialogAddTitle" : "LaunchToolsDialogEditTitle"),
            Width = 560,
            Height = 560,
            MinWidth = 480,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize
        };
        dialog.SetResourceReference(BackgroundProperty, "CanvasBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(dialog);

        var nameBox = Input(existing?.Name ?? "");
        var exeBox = Input(existing?.ExecutablePath ?? "");
        var argsBox = Input(existing?.Arguments ?? "");
        var workDirBox = Input(existing?.WorkingDirectory ?? "");
        var timeoutBox = Input((existing?.TimeoutSeconds ?? 30).ToString(CultureInfo.InvariantCulture));
        var phaseBox = new ComboBox { Margin = new Thickness(0, 3, 0, 10), DisplayMemberPath = "Label", SelectedValuePath = "Value" };
        phaseBox.ItemsSource = new[]
        {
            new { Value = GameLaunchToolPhase.PreLaunch, Label = FormatPhaseLabel(GameLaunchToolPhase.PreLaunch) },
            new { Value = GameLaunchToolPhase.Companion, Label = FormatPhaseLabel(GameLaunchToolPhase.Companion) },
            new { Value = GameLaunchToolPhase.PostExit, Label = FormatPhaseLabel(GameLaunchToolPhase.PostExit) }
        };
        phaseBox.SelectedValue = existing?.Phase ?? GameLaunchToolPhase.Companion;

        var policyBox = new ComboBox { Margin = new Thickness(0, 3, 0, 10), DisplayMemberPath = "Label", SelectedValuePath = "Value" };
        policyBox.ItemsSource = new[]
        {
            new { Value = GameLaunchToolFailurePolicy.WarnAndContinue, Label = LocalizationService.TranslateKey("LaunchToolsPolicyWarn") },
            new { Value = GameLaunchToolFailurePolicy.AbortLaunch, Label = LocalizationService.TranslateKey("LaunchToolsPolicyAbort") }
        };
        policyBox.SelectedValue = existing?.FailurePolicy ?? GameLaunchToolFailurePolicy.WarnAndContinue;

        var waitCheck = new CheckBox { Content = LocalizationService.TranslateKey("LaunchToolsWaitForExit"), IsChecked = existing?.WaitForExit ?? true, Margin = new Thickness(0, 4, 0, 4) };
        var autoCloseCheck = new CheckBox { Content = LocalizationService.TranslateKey("LaunchToolsAutoClose"), IsChecked = existing?.AutoCloseOnGameExit ?? true, Margin = new Thickness(0, 4, 0, 8) };
        var errorText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");

        var form = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        Field(form, LocalizationService.TranslateKey("LaunchToolsNameLabel"), nameBox);

        form.Children.Add(Label(LocalizationService.TranslateKey("LaunchToolsExeLabel")));
        var exeRow = new Grid { Margin = new Thickness(0, 3, 0, 10) };
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        exeBox.Margin = new Thickness(0, 0, 8, 0);
        var browseBtn = new Button { Content = LocalizationService.Translate("Examinar…"), Padding = new Thickness(12, 6, 12, 6) };
        browseBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        browseBtn.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Filter = "Executables|*.exe;*.bat;*.cmd|All files|*.*", CheckFileExists = true };
            if (picker.ShowDialog(dialog) == true)
            {
                exeBox.Text = picker.FileName;
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                    nameBox.Text = Path.GetFileNameWithoutExtension(picker.FileName);
            }
        };
        exeRow.Children.Add(exeBox);
        Grid.SetColumn(browseBtn, 1);
        exeRow.Children.Add(browseBtn);
        form.Children.Add(exeRow);

        Field(form, LocalizationService.TranslateKey("LaunchToolsArgsLabel"), argsBox);
        Field(form, LocalizationService.TranslateKey("LaunchToolsWorkDirLabel"), workDirBox);
        Field(form, LocalizationService.TranslateKey("LaunchToolsPhaseLabel"), phaseBox);
        Field(form, LocalizationService.TranslateKey("LaunchToolsFailurePolicyLabel"), policyBox);
        Field(form, LocalizationService.TranslateKey("LaunchToolsTimeoutLabel"), timeoutBox);
        form.Children.Add(waitCheck);
        form.Children.Add(autoCloseCheck);
        form.Children.Add(errorText);

        GameLaunchTool? result = null;
        var root = new DockPanel { Margin = new Thickness(20) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancelBtn = new Button { Content = LocalizationService.Translate("Cancelar"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 7, 14, 7) };
        cancelBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        var okBtn = new Button { Content = LocalizationService.Translate("Guardar"), IsDefault = true, Padding = new Thickness(16, 7, 16, 7) };
        okBtn.SetResourceReference(StyleProperty, "PrimaryButton");
        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text)) { errorText.Text = LocalizationService.TranslateKey("LaunchToolsValidationName"); return; }
            if (string.IsNullOrWhiteSpace(exeBox.Text) || !Path.IsPathFullyQualified(exeBox.Text.Trim()))
            { errorText.Text = LocalizationService.TranslateKey("LaunchToolsValidationExe"); return; }
            if (!int.TryParse(timeoutBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeoutSec) || timeoutSec is < 1 or > 120)
            { errorText.Text = LocalizationService.TranslateKey("LaunchToolsValidationTimeout"); return; }
            result = new GameLaunchTool(
                existing?.Id ?? Guid.NewGuid().ToString("N"),
                _game.Id,
                existing?.GameCopyId,
                nameBox.Text.Trim(),
                exeBox.Text.Trim(),
                argsBox.Text.Trim(),
                workDirBox.Text.Trim(),
                phaseBox.SelectedValue is GameLaunchToolPhase p ? p : GameLaunchToolPhase.Companion,
                waitCheck.IsChecked == true,
                timeoutSec,
                policyBox.SelectedValue is GameLaunchToolFailurePolicy fp ? fp : GameLaunchToolFailurePolicy.WarnAndContinue,
                autoCloseCheck.IsChecked == true,
                existing?.IsEnabled ?? true,
                existing?.SortOrder ?? 0);
            dialog.DialogResult = true;
        };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(okBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = root;
        return dialog.ShowDialog() == true ? result : null;
    }

    private static string FormatPhaseLabel(GameLaunchToolPhase phase) => phase switch
    {
        GameLaunchToolPhase.PreLaunch => LocalizationService.TranslateKey("LaunchToolsPhasePreLaunch"),
        GameLaunchToolPhase.PostExit => LocalizationService.TranslateKey("LaunchToolsPhasePostExit"),
        _ => LocalizationService.TranslateKey("LaunchToolsPhaseCompanion")
    };
}
