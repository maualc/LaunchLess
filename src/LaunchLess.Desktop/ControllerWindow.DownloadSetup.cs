using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.Desktop;

// Installing, updating or repairing a game from Console: the same choices as the window of the desktop (the game and its sizes,
// the drive, the folder, the advanced options, and adding it now or at a set time), laid out for the pad. The folder is typed with
// the keyboard of Console; the date and time of a scheduled download are chosen from lists.
public sealed partial class ControllerWindow
{
    private const string DownloadSetupTag = "console-download-setup";

    private sealed record ConsoleDrive(string Name, string Root, string RootLabel, string FreeSummary);

    // Opens the setup of one copy and completes when it is closed: true once the download was added to the queue.
    private async Task<bool> OpenConsoleDownloadSetupAsync(Game game, GameCopy copy, string operation = "Install")
    {
        if (copy.Store == "GOG" && !_vm.IsGogDownloadConnected)
        {
            _notice.Text = LocalizationService.Translate("Conecta el acceso de descargas de GOG desde el escritorio antes de continuar.");
            return false;
        }
        var defaultRoot = await _store.GetPreferenceAsync("downloads.installRoot") ?? DownloadQueueManager.DefaultInstallRoot;
        var savedLanguage = await _store.GetPreferenceAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode;
        if (_closed) return false;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var installed = copy.IsInstalled;
        var location = installed ? copy.WorkingDirectory ?? defaultRoot : defaultRoot;
        var languages = DownloadSetupWindow.DownloadLanguages;
        var language = languages.FirstOrDefault(option => string.Equals(option.Code, savedLanguage, StringComparison.OrdinalIgnoreCase))?.Code
            ?? DownloadContentLanguage.DefaultCode;
        var operations = installed ? new[] { "Update", "Repair" } : new[] { "Install" };
        var selectedOperation = operations.Contains(operation) ? operation : operations[0];
        var priority = DownloadPriority.Normal;
        DownloadSizeEstimate? estimate = null;
        DownloadContentInspection? inspection = null;
        var selectedDlcIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dlcSelectionMode = DownloadDlcSelectionMode.SkipAll;
        DownloadStorageAssessment? storage = null;
        var locationsByDrive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var busy = false;
        string SelectedLanguage() => copy.Store == "GOG" ? language : "engine-default";
        // (the controls built first reach the functions below through these, assigned once everything exists)
        Action<bool> renderDrives = _ => { };
        Action changeFolder = () => { }, updateOperation = () => { };
        Func<Task> refreshEstimate = () => Task.CompletedTask;
        Func<DateTimeOffset?, Task> addDownload = _ => Task.CompletedTask;

        var panel = new StackPanel { Tag = DownloadSetupTag };
        var heading = Text("Install game", 32);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 0, 0, 16);
        panel.Children.Add(heading);

        // the game, where it comes from, and its sizes
        var summary = new Border { Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 20), BorderThickness = new Thickness(1) };
        summary.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        summary.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var summaryGrid = new Grid();
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition());
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cover = new Border { Width = 72, Height = 96, ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
        cover.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var coverImage = new Image { Stretch = Stretch.UniformToFill };
        coverImage.SetBinding(Image.SourceProperty, new Binding(nameof(Game.ArtworkSource)) { Source = game, Converter = _images, ConverterParameter = 144 });
        cover.Child = coverImage;
        summaryGrid.Children.Add(cover);
        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 18, 0) };
        identity.Children.Add(new TextBlock { Text = game.Title, FontSize = 26, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var storeText = new TextBlock { Text = copy.DisplayLabel + " · " + LocalizationService.Translate("Integrated download"), FontSize = 18, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        storeText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        identity.Children.Add(storeText);
        Grid.SetColumn(identity, 1);
        summaryGrid.Children.Add(identity);
        var sizes = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 220 };
        TextBlock SizeLabel(string text)
        {
            var label = new TextBlock { Text = LocalizationService.Translate(text), FontSize = 15, TextAlignment = TextAlignment.Right };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return label;
        }
        var transferText = new TextBlock { Text = LocalizationService.Translate("Calculating…"), FontSize = 20, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 2, 0, 10) };
        var requiredText = new TextBlock { Text = LocalizationService.Translate("Calculating…"), FontSize = 20, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 2, 0, 0) };
        sizes.Children.Add(SizeLabel("Download size"));
        sizes.Children.Add(transferText);
        sizes.Children.Add(SizeLabel("Required space"));
        sizes.Children.Add(requiredText);
        Grid.SetColumn(sizes, 2);
        summaryGrid.Children.Add(sizes);
        summary.Child = summaryGrid;
        panel.Children.Add(summary);

        // the drives
        var drivesHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        drivesHeader.ColumnDefinitions.Add(new ColumnDefinition());
        drivesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        drivesHeader.Children.Add(new TextBlock { Text = LocalizationService.Translate("Choose a destination"), FontSize = 24, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var drives = new StackPanel();
        Button refresh = null!;
        refresh = Button("Refresh drives", () => renderDrives(true));
        refresh.Tag = "download-setup:refresh";
        refresh.FontSize = 19;
        refresh.Margin = new Thickness(0);
        Grid.SetColumn(refresh, 1);
        drivesHeader.Children.Add(refresh);
        panel.Children.Add(drivesHeader);
        panel.Children.Add(drives);

        // the folder
        var folderHeading = new TextBlock { Text = LocalizationService.Translate("Installation folder"), FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 8) };
        panel.Children.Add(folderHeading);
        var folderValue = new TextBlock { FontSize = 21, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var folder = Button("Installation folder", () => Keyboard("Installation folder", location, value =>
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            location = value.Trim();
            changeFolder();
        },"\\:/._- ()", pushCurrentModal: true));
        folder.Tag = "download-setup:folder";
        folder.MinHeight = 58;
        folder.Margin = new Thickness(0);
        folder.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        folder.Padding = new Thickness(16, 8, 16, 8);
        folder.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        folder.Content = folderValue;
        folder.IsEnabled = !installed;
        panel.Children.Add(folder);
        var pathRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition());
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var finalText = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap };
        finalText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var freeText = new TextBlock { FontSize = 17, TextAlignment = TextAlignment.Right, Margin = new Thickness(16, 0, 0, 0) };
        freeText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetColumn(freeText, 1);
        pathRow.Children.Add(finalText);
        pathRow.Children.Add(freeText);
        panel.Children.Add(pathRow);
        var reservedText = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        reservedText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(reservedText);
        var missingText = new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        missingText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(missingText, AutomationLiveSetting.Assertive);
        panel.Children.Add(missingText);

        var dlcValueText = new TextBlock { FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        dlcValueText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var dlcRowButton = Button(LocalizationService.TranslateKey("DownloadDlcSectionTitle"), () => { });
        dlcRowButton.Tag = "download-setup:dlcs";
        dlcRowButton.MinHeight = 58;
        dlcRowButton.Margin = new Thickness(0, 14, 0, 0);
        dlcRowButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        dlcRowButton.Padding = new Thickness(16, 8, 16, 8);
        dlcRowButton.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var dlcRowGrid = new Grid();
        dlcRowGrid.ColumnDefinitions.Add(new ColumnDefinition());
        dlcRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dlcRowGrid.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("DownloadDlcSectionTitle"), FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(dlcValueText, 1);
        dlcRowGrid.Children.Add(dlcValueText);
        dlcRowButton.Content = dlcRowGrid;
        dlcRowButton.Visibility = Visibility.Collapsed;
        panel.Children.Add(dlcRowButton);

        // the advanced options, folded away as on the desktop
        var advanced = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var advancedArrow = new TextBlock { Text = "›", FontSize = 26, Width = 22, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
            RenderTransformOrigin = new Point(.5, .55), RenderTransform = new RotateTransform(0) };
        var advancedLabel = new StackPanel { Orientation = Orientation.Horizontal };
        advancedLabel.Children.Add(advancedArrow);
        advancedLabel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Advanced options"), FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
        var advancedToggle = Button("Advanced options", () =>
        {
            var open = advanced.Visibility != Visibility.Visible;
            advanced.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            ((RotateTransform)advancedArrow.RenderTransform).Angle = open ? 90 : 0;
        });
        advancedToggle.Tag = "download-setup:advanced";
        advancedToggle.Content = advancedLabel;
        advancedToggle.HorizontalAlignment = HorizontalAlignment.Left;
        advancedToggle.Background = Brushes.Transparent;
        advancedToggle.Margin = new Thickness(0, 16, 0, 0);
        panel.Children.Add(advancedToggle);
        if (operations.Length > 1)
        {
            var operationSelector = CreateConsoleValueSelector("download-setup:operation", "Operation", "", "Descargas", selectedOperation,
                operations.Select(id => (id, id)).ToArray(), value => { selectedOperation = value; updateOperation(); });
            operationSelector.Row.Margin = new Thickness(0, 0, 0, 8);
            advanced.Children.Add(operationSelector.Row);
        }
        var languageSelector = CreateConsoleValueSelector("download-setup:language", "Game language", copy.Store switch
        {
            "GOG" => "Content language is independent of interface language. The estimate updates when you change it.",
            "Amazon" => "Nile does not expose verified language or component selection; the game's default settings will be used.",
            _ => "Legendary does not expose verified language or component selection; the game's default settings will be used."
        }, "Biblioteca", language, languages.Select(option => (option.Code, option.NativeName)).ToArray(), value =>
        {
            language = value;
            _ = Safe(refreshEstimate);
        });
        languageSelector.Row.IsEnabled = copy.Store == "GOG";
        languageSelector.Row.Margin = new Thickness(0, 0, 0, 8);
        advanced.Children.Add(languageSelector.Row);
        var prioritySelector = CreateConsoleValueSelector("download-setup:priority", "Priority", "", "Descargas", nameof(DownloadPriority.Normal),
            [(nameof(DownloadPriority.High), "High priority"), (nameof(DownloadPriority.Normal), "Normal priority"), (nameof(DownloadPriority.Low), "Low priority")],
            value => priority = Enum.Parse<DownloadPriority>(value));
        prioritySelector.Row.Margin = new Thickness(0, 0, 0, 8);
        advanced.Children.Add(prioritySelector.Row);
        var installedRow = new Grid { Margin = new Thickness(4, 6, 4, 0) };
        installedRow.ColumnDefinitions.Add(new ColumnDefinition());
        installedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var installedLabel = new TextBlock { Text = LocalizationService.Translate("Estimated installed size"), FontSize = 18 };
        installedLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var installedText = new TextBlock { Text = "—", FontSize = 18 };
        Grid.SetColumn(installedText, 1);
        installedRow.Children.Add(installedLabel);
        installedRow.Children.Add(installedText);
        advanced.Children.Add(installedRow);
        TextBlock Note(string text)
        {
            var note = new TextBlock { Text = text, FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 10, 4, 0) };
            note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return note;
        }
        var estimateNote = Note(LocalizationService.Translate("Calculating download size…"));
        advanced.Children.Add(estimateNote);
        var speedLimit = _vm.Downloads.MaxDownloadBytesPerSecond;
        advanced.Children.Add(Note(speedLimit == 0
            ? LocalizationService.Translate("Speed limit applies to game downloads and dependencies: no limit.")
            : LocalizationService.Format("Speed limit applies to game downloads and dependencies: {0}/s.", DownloadSetupWindow.FormatBytes(speedLimit))));
        panel.Children.Add(advanced);

        // leaving, scheduling or adding
        var footer = new Grid { Margin = new Thickness(FocusOutlineClearance, 20, FocusOutlineClearance, FocusOutlineClearance) };
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        var cancel = Button("Cancel", Dismiss);
        cancel.Tag = "download-setup:cancel";
        cancel.MinHeight = 58;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        var schedule = Button("Schedule", () => OpenConsoleDownloadSchedule(scheduled => _ = Safe(() => addDownload(scheduled))));
        schedule.Tag = "download-setup:schedule";
        schedule.MinHeight = 58;
        schedule.MinWidth = 180;
        schedule.Margin = new Thickness(8, 0, 8, 0);
        var add = AsyncButton("Install", () => addDownload(null));
        add.Tag = "download-setup:install";
        add.MinHeight = 58;
        add.Margin = new Thickness(8, 0, 0, 0);
        add.HorizontalAlignment = HorizontalAlignment.Stretch;
        add.SetResourceReference(StyleProperty, "PrimaryButton");
        add.SetResourceReference(ForegroundProperty, "AccentTextBrush");
        Grid.SetColumn(schedule, 1);
        Grid.SetColumn(add, 2);
        footer.Children.Add(cancel);
        footer.Children.Add(schedule);
        footer.Children.Add(add);

        void UpdateOperation()
        {
            var title = selectedOperation switch { "Update" => "Update game", "Repair" => "Repair game", _ => "Install game" };
            heading.Text = LocalizationService.Translate(title);
            add.Content = LocalizationService.Translate(selectedOperation);
            AutomationProperties.SetName(add, LocalizationService.Translate(selectedOperation));
        }

        void RememberLocation()
        {
            if (!Path.IsPathFullyQualified(location)) return;
            try { if (Path.GetPathRoot(location) is { Length: > 0 } root) locationsByDrive[root] = location; }
            catch (ArgumentException) { }
        }

        string? CurrentRoot()
        {
            try { return Path.IsPathFullyQualified(location) ? Path.GetPathRoot(location) : null; }
            catch (ArgumentException) { return null; }
        }

        void RenderDrives(bool focusRefresh)
        {
            drives.Children.Clear();
            var current = CurrentRoot();
            var found = ReadConsoleDrives();
            if (found.Count == 0)
            {
                var none = Note(LocalizationService.Translate("No fixed or removable drives are available."));
                drives.Children.Add(none);
            }
            foreach (var drive in found)
            {
                var selected = string.Equals(drive.Root, current, StringComparison.OrdinalIgnoreCase);
                var row = RawButton(drive.Name, () =>
                {
                    if (installed) return;
                    location = locationsByDrive.TryGetValue(drive.Root, out var previous) ? previous : Path.Combine(drive.Root, "Games", "LaunchLess");
                    RememberLocation();
                    RenderDrives(focusRefresh: false);
                    UpdateSpace();
                    FocusDrive(drive.Root);
                });
                row.Tag = "download-setup:drive:" + drive.Root;
                row.MinHeight = 64;
                row.Margin = new Thickness(0, 0, 0, 6);
                row.Padding = new Thickness(14, 6, 14, 6);
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                row.IsEnabled = !installed || selected;
                if (selected) row.SetResourceReference(BackgroundProperty, "SelectedBrush");
                else row.Background = Brushes.Transparent;
                var layout = new Grid();
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                layout.ColumnDefinitions.Add(new ColumnDefinition());
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                var icon = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M2,2 L18,2 L22,7 L22,19 L2,19 Z M6,7 L18,7 M7,15 L9,15"), Width = 28, Height = 24, Stretch = Stretch.Uniform,
                    StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, Fill = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center
                };
                icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedBrush");
                layout.Children.Add(icon);
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0) };
                names.Children.Add(new TextBlock { Text = drive.Name, FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var rootText = new TextBlock { Text = drive.RootLabel, FontSize = 16 };
                rootText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                names.Children.Add(rootText);
                Grid.SetColumn(names, 1);
                layout.Children.Add(names);
                var free = new TextBlock { Text = drive.FreeSummary, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
                free.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                Grid.SetColumn(free, 2);
                layout.Children.Add(free);
                if (selected)
                {
                    var mark = new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse("M2,7 L6,11 L14,2"), Width = 18, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 2.4,
                        StrokeLineJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    };
                    mark.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
                    Grid.SetColumn(mark, 3);
                    layout.Children.Add(mark);
                }
                row.Content = layout;
                AutomationProperties.SetName(row, $"{drive.Name} {drive.RootLabel} {drive.FreeSummary}");
                AutomationProperties.SetItemStatus(row, selected ? LocalizationService.Translate("Selected") : "");
                drives.Children.Add(row);
            }
            ApplyConsoleOverlayStyles(drives);
            if (focusRefresh) refresh.Focus();
        }

        void FocusDrive(string root) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            drives.Children.OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "download-setup:drive:" + root))?.Focus()));

        string? InstallPath()
        {
            var requested = Path.GetFullPath(location.Trim());
            return installed ? requested : DownloadInstallPaths.GetGameInstallPath(requested, game.Title);
        }

        void UpdateSpace()
        {
            folderValue.Text = location;
            missingText.Visibility = Visibility.Collapsed;
            reservedText.Visibility = Visibility.Collapsed;
            freeText.Text = "—";
            storage = null;
            var ready = false;
            try
            {
                if (string.IsNullOrWhiteSpace(location)) finalText.Text = LocalizationService.Translate("Select a folder to install the game.");
                else if (!Path.IsPathFullyQualified(location.Trim())) finalText.Text = LocalizationService.Translate("Enter a fully qualified destination path.");
                else
                {
                    var installPath = InstallPath()!;
                    finalText.Text = LocalizationService.Format("Final folder: {0}", installPath);
                    if (!DestinationVolumeService.TryGetAvailableBytes(installPath, out var freeSpace, out var volume))
                        freeText.Text = LocalizationService.Translate("This drive is unavailable.");
                    else
                    {
                        freeText.Text = LocalizationService.Translate("Free") + ": " + DownloadSetupWindow.FormatBytes(freeSpace)
                            + (string.IsNullOrWhiteSpace(volume) ? "" : " · " + volume);
                        var reserved = _vm.GetQueuedVolumeReservedBytes(installPath);
                        if (reserved > 0)
                        {
                            reservedText.Text = LocalizationService.FormatKey("DownloadSpaceReservedByQueue",
                                volume ?? "destination", DownloadSetupWindow.FormatBytes(reserved));
                            reservedText.Visibility = Visibility.Visible;
                        }
                        storage = DownloadStoragePolicy.EvaluateWithQueueReserve(selectedOperation, estimate, freeSpace, reserved, volume);
                        if (storage.State == DownloadStorageState.Insufficient)
                        {
                            var prefix = storage.IsLowerBound ? "At least {0} more is required on {1}." : "Not enough space: missing {0} on {1}.";
                            missingText.Text = LocalizationService.Format(prefix, DownloadSetupWindow.FormatBytes(storage.MissingBytes ?? 0), volume ?? "destination");
                            missingText.Visibility = Visibility.Visible;
                        }
                        ready = estimate is not null && storage.State is DownloadStorageState.Ready or DownloadStorageState.Unknown;
                    }
                }
            }
            catch (InvalidOperationException error) { finalText.Text = LocalizationService.Translate(error.Message); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { finalText.Text = LocalizationService.Translate("The selected folder is not valid."); }
            add.IsEnabled = schedule.IsEnabled = ready && !busy;
        }

        void RecalculateDlcSelection()
        {
            if (inspection is not { SupportsSelectiveDlc: true, Dlcs.Count: > 0 })
            {
                dlcRowButton.Visibility = Visibility.Collapsed;
                dlcSelectionMode = DownloadDlcSelectionMode.SkipAll;
                estimate = inspection?.BaseEstimate;
                ShowEstimate();
                return;
            }
            dlcRowButton.Visibility = Visibility.Visible;
            var count = inspection.Dlcs.Count(dlc => selectedDlcIds.Contains(dlc.Id));
            if (count == 0)
            {
                dlcSelectionMode = DownloadDlcSelectionMode.SkipAll;
                dlcValueText.Text = LocalizationService.TranslateKey("DownloadDlcBaseOnlySummary");
            }
            else if (count == inspection.Dlcs.Count)
            {
                dlcSelectionMode = DownloadDlcSelectionMode.AllOwned;
                dlcValueText.Text = LocalizationService.FormatKey("DownloadDlcAllSelectedSummary", count);
            }
            else
            {
                dlcSelectionMode = DownloadDlcSelectionMode.SelectedOnly;
                dlcValueText.Text = LocalizationService.FormatKey("DownloadDlcPartialSummary", count, inspection.Dlcs.Count);
            }
            estimate = inspection.ComputeEffectiveEstimate(dlcSelectionMode, selectedDlcIds);
            ShowEstimate();
        }

        void OpenConsoleDlcPicker()
        {
            if (inspection is not { SupportsSelectiveDlc: true, Dlcs.Count: > 0 }) return;
            var dlcPanel = new StackPanel();
            dlcPanel.Children.Add(Text(LocalizationService.TranslateKey("DownloadDlcSectionTitle"), 30));
            var listHost = new StackPanel { Margin = new Thickness(0, 12, 0, 12) };
            var rowButtons = new List<(DownloadableContentItem Dlc, Button Button)>();

            string FormatDlcRowLabel(DownloadableContentItem dlc)
            {
                var isChecked = selectedDlcIds.Contains(dlc.Id);
                var sizePart = dlc.InstalledBytes is long d ? DownloadSetupWindow.FormatBytes(d)
                    : dlc.DownloadBytes is long dl ? DownloadSetupWindow.FormatBytes(dl) : "";
                return (isChecked ? "☑ " : "☐ ") + dlc.Title
                    + (dlc.IsInstalled ? " · " + LocalizationService.TranslateKey("DownloadDlcInstalledTag") : "")
                    + (sizePart.Length > 0 ? " · " + sizePart : "");
            }

            void RefreshRowLabels()
            {
                foreach (var (dlc, button) in rowButtons)
                {
                    var label = FormatDlcRowLabel(dlc);
                    button.Content = label;
                    AutomationProperties.SetName(button, label);
                }
            }

            foreach (var dlc in inspection.Dlcs)
            {
                var captured = dlc;
                var label = FormatDlcRowLabel(captured);
                var row = RawButton(label, () =>
                {
                    if (!selectedDlcIds.Add(captured.Id)) selectedDlcIds.Remove(captured.Id);
                    RecalculateDlcSelection();
                    RefreshRowLabels();
                });
                row.HorizontalContentAlignment = HorizontalAlignment.Left;
                row.Margin = new Thickness(0, 0, 0, 6);
                rowButtons.Add((captured, row));
                listHost.Children.Add(row);
            }
            ApplyConsoleOverlayStyles(listHost);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 4) };
            var selectAll = Button(LocalizationService.TranslateKey("DownloadDlcSelectAll"), () =>
            {
                foreach (var dlc in inspection.Dlcs) selectedDlcIds.Add(dlc.Id);
                RecalculateDlcSelection();
                RefreshRowLabels();
            });
            selectAll.Margin = new Thickness(0, 0, 10, 0);
            var baseOnly = Button(LocalizationService.TranslateKey("DownloadDlcBaseOnly"), () =>
            {
                selectedDlcIds.Clear();
                RecalculateDlcSelection();
                RefreshRowLabels();
            });
            actions.Children.Add(selectAll);
            actions.Children.Add(baseOnly);
            dlcPanel.Children.Add(actions);
            dlcPanel.Children.Add(listHost);
            var done = Button(LocalizationService.Translate("Done"), Dismiss);
            done.Margin = new Thickness(0, 10, 0, 0);
            done.SetResourceReference(StyleProperty, "PrimaryButton");
            done.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            dlcPanel.Children.Add(done);
            ShowModal(dlcPanel, pushCurrentModal: true, width: 920);
        }

        dlcRowButton.Click += (_, _) => OpenConsoleDlcPicker();

        void ShowEstimate()
        {
            transferText.Text = estimate?.DownloadBytes is long transfer ? DownloadSetupWindow.FormatBytes(transfer)
                : LocalizationService.Translate(estimate is null ? "Calculating…" : "Not available");
            installedText.Text = estimate?.InstalledBytes is long size ? "≈ " + DownloadSetupWindow.FormatBytes(size) : LocalizationService.Translate("Not available");
            requiredText.Text = estimate?.RequiredFreeBytes is long required ? (estimate.IsExact ? "" : "≈ ") + DownloadSetupWindow.FormatBytes(required)
                : !installed && estimate?.InstalledBytes is long lowerBound ? LocalizationService.Format("At least {0}", DownloadSetupWindow.FormatBytes(lowerBound))
                : LocalizationService.Translate(estimate is null ? "Calculating…" : "Checked by the download engine");
            estimateNote.Text = estimate is null ? LocalizationService.Translate("Calculating download size…")
                : string.IsNullOrWhiteSpace(estimate.Note) ? LocalizationService.Translate("Sizes are estimates. The download engine checks the final requirement before writing.")
                : LocalizationService.Translate(estimate.Note);
            UpdateSpace();
        }

        var estimateRevision = 0;
        var dlcSelectionInitialized = false;
        CancellationTokenSource? inspectionCts = null;
        panel.Unloaded += (_, _) =>
        {
            if (completion.Task.IsCompleted)
            {
                try { inspectionCts?.Cancel(); } catch (ObjectDisposedException) { }
            }
        };
        async Task RefreshEstimateAsync()
        {
            var revision = ++estimateRevision;
            var requested = SelectedLanguage();
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
            var previousCts = inspectionCts;
            inspectionCts = nextCts;
            try { previousCts?.Cancel(); } catch (ObjectDisposedException) { }
            inspection = null;
            estimate = null;
            dlcRowButton.Visibility = Visibility.Collapsed;
            ShowEstimate();
            DownloadContentInspection result;
            try { result = await _vm.InspectDownloadContentAsync(copy, requested, nextCts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception) { result = DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown()); }
            finally
            {
                if (ReferenceEquals(inspectionCts, nextCts)) inspectionCts = null;
                nextCts.Dispose();
            }
            if (revision != estimateRevision || completion.Task.IsCompleted) return;
            inspection = result;
            if (!dlcSelectionInitialized && result.Dlcs.Count > 0)
            {
                dlcSelectionInitialized = true;
                foreach (var dlc in result.Dlcs.Where(d => d.IsInstalled)) selectedDlcIds.Add(dlc.Id);
            }
            RecalculateDlcSelection();
        }

        // the same checks as the desktop window before the download is added
        async Task AddAsync(DateTimeOffset? scheduledForUtc)
        {
            if (busy || estimate is null || completion.Task.IsCompleted) return;
            try
            {
                if (!Path.IsPathFullyQualified(location.Trim()))
                    throw new InvalidOperationException(LocalizationService.Translate("Enter a fully qualified destination path."));
                var selected = Path.GetFullPath(location.Trim());
                var installPath = InstallPath()!;
                var destination = installed ? Path.GetDirectoryName(selected) ?? selected : selected;
                if (!DestinationVolumeService.TryGetAvailableBytes(installPath, out var freeSpace, out var volume))
                    throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
                var reserved = _vm.GetQueuedVolumeReservedBytes(installPath);
                storage = DownloadStoragePolicy.EvaluateWithQueueReserve(selectedOperation, estimate, freeSpace, reserved, volume);
                if (storage.State == DownloadStorageState.Insufficient) { UpdateSpace(); return; }
                if (storage.State == DownloadStorageState.Unavailable)
                    throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
                if (!DestinationVolumeService.TryValidateWritableDirectory(destination, out var writeError))
                    throw new UnauthorizedAccessException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));
                busy = true;
                UpdateSpace();
                await _store.SetPreferenceAsync("downloads.installRoot", installed ? defaultRoot : location.Trim());
                if (copy.Store == "GOG") await _store.SetPreferenceAsync("downloads.language", language);
                var validSelectedDlcs = inspection?.Dlcs
                    .Where(d => selectedDlcIds.Contains(d.Id))
                    .Select(d => d.Id)
                    .ToArray() ?? Array.Empty<string>();
                await _vm.EnqueueDownloadAsync(copy, game.Title, location.Trim(), SelectedLanguage(), selectedOperation, estimate,
                    _discoveryCancellation.Token, priority, scheduledForUtc, dlcSelectionMode, validSelectedDlcs);
                try { inspectionCts?.Cancel(); } catch (ObjectDisposedException) { }
                completion.TrySetResult(true);
                if (_modal?.Tag is DownloadSetupTag) Dismiss();
                _notice.Text = scheduledForUtc is null
                    ? LocalizationService.Format("Se ha añadido {0} a la preparación de descarga.", game.Title)
                    : LocalizationService.FormatKey("ConsoleDownloadScheduled", game.Title);
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or System.Security.SecurityException or InvalidOperationException)
            {
                missingText.Text = LocalizationService.Translate(error.Message);
                missingText.Visibility = Visibility.Visible;
            }
            finally
            {
                busy = false;
                if (!completion.Task.IsCompleted) UpdateSpace();
            }
        }

        renderDrives = RenderDrives;
        changeFolder = () => { RememberLocation(); RenderDrives(focusRefresh: false); UpdateSpace(); };
        updateOperation = () => { UpdateOperation(); UpdateSpace(); };
        refreshEstimate = RefreshEstimateAsync;
        addDownload = AddAsync;
        RememberLocation();
        RenderDrives(focusRefresh: false);
        UpdateOperation();
        UpdateSpace();
        ShowModal(panel, backRow: false, width: 1100, footer: footer);
        // (the dialog styles its buttons as rows and buttons of Console; the main action keeps its accent)
        add.SetResourceReference(StyleProperty, "PrimaryButton");
        add.SetResourceReference(ForegroundProperty, "AccentTextBrush");
        if (_modal is { } modal)
        {
            modal.Tag = DownloadSetupTag;
            // closing it any other way (Back, B) is cancelling
            modal.Unloaded += (_, _) =>
            {
                try { inspectionCts?.Cancel(); } catch (ObjectDisposedException) { }
                completion.TrySetResult(false);
            };
        }
        else completion.TrySetResult(false);
        // the folder is where the person starts: the drive in use is right above it
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_modal?.Tag is not DownloadSetupTag) return;
            var current = CurrentRoot();
            (drives.Children.OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "download-setup:drive:" + current) && button.IsEnabled)
                ?? drives.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled) ?? (Button?)cancel)?.Focus();
        }));
        _ = Safe(RefreshEstimateAsync);
        return await completion.Task;
    }

    private static List<ConsoleDrive> ReadConsoleDrives()
    {
        var drives = new List<ConsoleDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            try
            {
                if (!drive.IsReady) continue;
                var root = drive.RootDirectory.FullName;
                var rootLabel = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rootLabel)) rootLabel = root;
                var name = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? LocalizationService.Translate(drive.DriveType == DriveType.Removable ? "Removable disk" : "Local disk")
                    : drive.VolumeLabel;
                drives.Add(new ConsoleDrive(name, root, rootLabel, LocalizationService.Translate("Free") + ": " + DownloadSetupWindow.FormatBytes(drive.AvailableFreeSpace)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return drives.OrderBy(drive => drive.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The date and time of a scheduled download, chosen from lists: a day of the coming week, an hour and a quarter.
    private void OpenConsoleDownloadSchedule(Action<DateTimeOffset> chosen)
    {
        var suggested = DateTime.Now.AddHours(1);
        var day = 0;
        var hour = suggested.Hour;
        var minute = suggested.Minute / 15 * 15;
        if (suggested.Date > DateTime.Today) day = 1;
        var culture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
        var days = Enumerable.Range(0, 7).Select(offset =>
        {
            var date = DateTime.Today.AddDays(offset);
            var label = offset switch
            {
                0 => LocalizationService.TranslateKey("ConsoleScheduleToday"),
                1 => LocalizationService.TranslateKey("ConsoleScheduleTomorrow"),
                _ => culture.TextInfo.ToTitleCase(date.ToString("dddd d MMMM", culture))
            };
            return (offset.ToString(CultureInfo.InvariantCulture), label);
        }).ToArray();
        var hours = Enumerable.Range(0, 24).Select(value => (value.ToString(CultureInfo.InvariantCulture), value.ToString("00", CultureInfo.InvariantCulture))).ToArray();
        var minutes = new[] { 0, 15, 30, 45 }.Select(value => (value.ToString(CultureInfo.InvariantCulture), value.ToString("00", CultureInfo.InvariantCulture))).ToArray();

        var panel = new StackPanel();
        panel.Children.Add(Text("Schedule download", 32));
        var error = RawText("", 18);
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        error.Visibility = Visibility.Collapsed;
        bool TryRead(out DateTimeOffset utc)
        {
            var local = DateTime.SpecifyKind(DateTime.Today.AddDays(day).AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
            if (DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out utc, out var message))
            {
                error.Visibility = Visibility.Collapsed;
                return true;
            }
            error.Text = LocalizationService.Translate(message);
            error.Visibility = Visibility.Visible;
            return false;
        }
        var dayRow = CreateConsoleValueSelector("download-schedule:day", LocalizationService.TranslateKey("ConsoleScheduleDay"), "", "Descargas", day.ToString(CultureInfo.InvariantCulture), days,
            value => { day = int.Parse(value, CultureInfo.InvariantCulture); TryRead(out _); });
        var hourRow = CreateConsoleValueSelector("download-schedule:hour", LocalizationService.TranslateKey("ConsoleScheduleHour"), "", "Descargas", hour.ToString(CultureInfo.InvariantCulture), hours,
            value => { hour = int.Parse(value, CultureInfo.InvariantCulture); TryRead(out _); });
        var minuteRow = CreateConsoleValueSelector("download-schedule:minute", LocalizationService.TranslateKey("ConsoleScheduleMinute"), "", "Descargas", minute.ToString(CultureInfo.InvariantCulture), minutes,
            value => { minute = int.Parse(value, CultureInfo.InvariantCulture); TryRead(out _); });
        foreach (var row in new[] { dayRow.Row, hourRow.Row, minuteRow.Row })
        {
            row.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(row);
        }
        panel.Children.Add(error);
        var confirm = Button("Schedule", () =>
        {
            if (!TryRead(out var utc)) return;
            Dismiss();
            chosen(utc);
        });
        confirm.Tag = "download-schedule:confirm";
        confirm.MinHeight = 58;
        confirm.Margin = new Thickness(0, 16, 0, 0);
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        confirm.SetResourceReference(ForegroundProperty, "AccentTextBrush");
        panel.Children.Add(confirm);
        ShowModal(panel, pushCurrentModal: true, width: 820);
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        confirm.SetResourceReference(ForegroundProperty, "AccentTextBrush");
    }
}
