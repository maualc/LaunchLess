using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Downloads;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class DownloadSetupWindow : Window
{
    private const int SystemCommandMessage = 0x0112;
    private const long MaximizeSystemCommand = 0xF030;
    internal static readonly LanguageOption[] DownloadLanguages =
    [
        new("en-US", "English"), new("es-ES", "Español"), new("pt-PT", "Português (Portugal)"),
        new("fr-FR", "Français"), new("ru-RU", "Русский"), new("de-DE", "Deutsch"),
        new("it-IT", "Italiano"), new("zh-Hans", "简体中文"), new("ja-JP", "日本語")
    ];

    private readonly Game _game;
    private readonly GameCopy _copy;
    private readonly Dictionary<string, string> _locationsByDrive = new(StringComparer.OrdinalIgnoreCase);
    private bool _estimateLoaded;
    private bool _updatingDriveSelection;
    private bool _isScheduling;
    private DownloadStorageAssessment? _storage;
    private HwndSource? _windowSource;

    public DownloadSizeEstimate? Estimate { get; private set; }
    public DateTimeOffset? ScheduledForUtc { get; private set; }
    public string InstallLocation => PathInput.Text.Trim();
    public DownloadPriority SelectedPriority => PriorityInput.SelectedValue is DownloadPriority value ? value : DownloadPriority.Normal;
    public string SelectedLanguage => LanguageInput.IsEnabled
        ? LanguageInput.SelectedValue?.ToString() ?? DownloadContentLanguage.DefaultCode
        : "engine-default";
    public string SelectedOperation => OperationInput.SelectedValue?.ToString() ?? "Install";
    public event EventHandler? ContentLanguageChanged;

    public DownloadSetupWindow(Game game, GameCopy copy, string defaultLocation, string language, string operation,
        long maxDownloadBytesPerSecond = 0)
    {
        InitializeComponent();
        _game = game;
        _copy = copy;
        DataContext = game;
        ContinueButton.IsEnabled = false;
        ScheduleButton.IsEnabled = false;
        Title = LocalizationService.Translate("Install game");
        StoreLabelText.Text = copy.DisplayLabel + " · " + LocalizationService.Translate("Integrated download");
        EstimateText.Text = LocalizationService.Translate("Calculating download size…");

        PathInput.Text = copy.IsInstalled ? copy.WorkingDirectory : defaultLocation;
        RememberCurrentLocation();
        DriveList.ItemsSource = DriveOptions;
        RefreshDriveList();

        LanguageInput.ItemsSource = DownloadLanguages;
        LanguageInput.SelectedValue = DownloadLanguages.FirstOrDefault(option =>
            string.Equals(option.Code, language, StringComparison.OrdinalIgnoreCase))?.Code ?? DownloadContentLanguage.DefaultCode;
        LanguageInput.IsEnabled = copy.Store == "GOG";
        LanguageHelpText.Text = copy.Store switch
        {
            "GOG" => LocalizationService.Translate("Content language is independent of interface language. The estimate updates when you change it."),
            "Amazon" => LocalizationService.Translate("Nile does not expose verified language or component selection; the game's default settings will be used."),
            _ => LocalizationService.Translate("Legendary does not expose verified language or component selection; the game's default settings will be used.")
        };
        LanguageInput.SelectionChanged += (_, _) => ContentLanguageChanged?.Invoke(this, EventArgs.Empty);

        var operations = copy.IsInstalled
            ? new[] { new OperationOption("Update", LocalizationService.Translate("Update")), new OperationOption("Repair", LocalizationService.Translate("Repair")) }
            : new[] { new OperationOption("Install", LocalizationService.Translate("Install")) };
        OperationInput.ItemsSource = operations;
        OperationInput.SelectedValue = operation;
        if (OperationInput.SelectedItem is null) OperationInput.SelectedIndex = 0;
        OperationInput.Visibility = operations.Length > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (copy.IsInstalled)
        {
            PathInput.IsReadOnly = true;
            BrowseButton.IsEnabled = false;
            PathInput.Background = (System.Windows.Media.Brush)FindResource("CanvasBrush");
        }

        PriorityInput.ItemsSource = new[]
        {
            new DownloadPriorityOption(DownloadPriority.High, LocalizationService.Translate("High priority")),
            new DownloadPriorityOption(DownloadPriority.Normal, LocalizationService.Translate("Normal priority")),
            new DownloadPriorityOption(DownloadPriority.Low, LocalizationService.Translate("Low priority"))
        };
        PriorityInput.SelectedValue = DownloadPriority.Normal;
        SpeedLimitSummaryText.Text = maxDownloadBytesPerSecond == 0
            ? LocalizationService.Translate("Speed limit applies to game downloads and dependencies: no limit.")
            : LocalizationService.Format("Speed limit applies to game downloads and dependencies: {0}/s.", FormatBytes(maxDownloadBytesPerSecond));

        UpdateOperationPresentation();
        UpdateSpace();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(PreventMaximize);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowSource?.RemoveHook(PreventMaximize);
        _windowSource = null;
        base.OnClosed(e);
    }

    private static IntPtr PreventMaximize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == SystemCommandMessage && (wParam.ToInt64() & 0xFFF0) == MaximizeSystemCommand)
            handled = true;
        return IntPtr.Zero;
    }

    private ObservableCollection<DriveOption> DriveOptions { get; } = [];

    public void SetEstimatedSize(DownloadSizeEstimate? estimate)
    {
        Estimate = estimate;
        _estimateLoaded = estimate is not null;
        TransferEstimateText.Text = estimate?.DownloadBytes is long transfer
            ? FormatBytes(transfer)
            : LocalizationService.Translate(estimate is null ? "Calculating…" : "Not available");
        InstalledEstimateText.Text = estimate?.InstalledBytes is long installed
            ? "≈ " + FormatBytes(installed) : LocalizationService.Translate("Not available");
        if (estimate?.RequiredFreeBytes is long required)
            RequiredEstimateText.Text = (estimate.IsExact ? "" : "≈ ") + FormatBytes(required);
        else if (!_copy.IsInstalled && estimate?.InstalledBytes is long lowerBound)
            RequiredEstimateText.Text = LocalizationService.Format("At least {0}", FormatBytes(lowerBound));
        else
            RequiredEstimateText.Text = LocalizationService.Translate("Checked by the download engine");

        EstimateText.Text = estimate is null
            ? LocalizationService.Translate("Calculating download size…")
            : string.IsNullOrWhiteSpace(estimate.Note)
                ? LocalizationService.Translate("Sizes are estimates. The download engine checks the final requirement before writing.")
                : LocalizationService.Translate(estimate.Note);
        UpdateSpace();
    }

    private void PathInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        RememberCurrentLocation();
        SyncDriveSelection();
        UpdateSpace();
    }

    private void DriveList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDriveSelection || _copy.IsInstalled || DriveList.SelectedItem is not DriveOption selected) return;
        var location = _locationsByDrive.TryGetValue(selected.Root, out var previous)
            ? previous
            : Path.Combine(selected.Root, "Games", "LauncherLess");
        PathInput.Text = location;
    }

    private void OperationInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_copy is null) return;
        UpdateOperationPresentation();
        UpdateSpace();
    }

    private void UpdateOperationPresentation()
    {
        var titleKey = SelectedOperation switch
        {
            "Update" => "Update game",
            "Repair" => "Repair game",
            _ => "Install game"
        };
        var operationTitle = LocalizationService.Translate(titleKey);
        OperationTitleText.Text = operationTitle;
        Title = operationTitle;
        ContinueButton.Content = LocalizationService.Translate(SelectedOperation);
    }

    private void RememberCurrentLocation()
    {
        var location = PathInput.Text.Trim();
        if (!Path.IsPathFullyQualified(location)) return;
        try
        {
            var root = Path.GetPathRoot(location);
            if (!string.IsNullOrWhiteSpace(root)) _locationsByDrive[root] = location;
        }
        catch (ArgumentException) { }
    }

    private void SyncDriveSelection()
    {
        if (_updatingDriveSelection || !Path.IsPathFullyQualified(PathInput.Text.Trim())) return;
        string? root;
        try { root = Path.GetPathRoot(PathInput.Text.Trim()); }
        catch (ArgumentException) { return; }

        var row = DriveOptions.FirstOrDefault(drive => string.Equals(drive.Root, root, StringComparison.OrdinalIgnoreCase));
        if (ReferenceEquals(DriveList.SelectedItem, row)) return;
        _updatingDriveSelection = true;
        DriveList.SelectedItem = row;
        _updatingDriveSelection = false;
    }

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => RefreshDriveList();

    private void RefreshDriveList()
    {
        var currentRoot = Path.IsPathFullyQualified(PathInput.Text.Trim()) ? Path.GetPathRoot(PathInput.Text.Trim()) : null;
        var drives = new List<DriveOption>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            try
            {
                if (!drive.IsReady) continue;
                var root = drive.RootDirectory.FullName;
                var rootLabel = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rootLabel)) rootLabel = root;
                var volumeLabel = drive.VolumeLabel;
                var name = string.IsNullOrWhiteSpace(volumeLabel)
                    ? LocalizationService.Translate(drive.DriveType == DriveType.Removable ? "Removable disk" : "Local disk")
                    : volumeLabel;
                var available = drive.AvailableFreeSpace;
                drives.Add(new DriveOption(name, root, rootLabel, available,
                    LocalizationService.Translate("Free") + ": " + FormatBytes(available)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The drive may have been removed between enumeration and inspection.
            }
        }

        DriveOptions.Clear();
        foreach (var drive in drives.OrderBy(option => option.Root, StringComparer.OrdinalIgnoreCase)) DriveOptions.Add(drive);
        NoDrivesText.Visibility = DriveOptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _updatingDriveSelection = true;
        DriveList.SelectedItem = DriveOptions.FirstOrDefault(drive => string.Equals(drive.Root, currentRoot, StringComparison.OrdinalIgnoreCase));
        _updatingDriveSelection = false;
        UpdateSpace();
    }

    private void UpdateSpace()
    {
        MissingSpaceText.Visibility = Visibility.Collapsed;
        FreeSpaceText.Text = "—";
        _storage = null;
        if (string.IsNullOrWhiteSpace(PathInput.Text))
        {
            FinalPathText.Text = LocalizationService.Translate("Select a folder to install the game.");
            ContinueButton.IsEnabled = ScheduleButton.IsEnabled = false;
            return;
        }
        if (!Path.IsPathFullyQualified(PathInput.Text.Trim()))
        {
            FinalPathText.Text = LocalizationService.Translate("Enter a fully qualified destination path.");
            ContinueButton.IsEnabled = ScheduleButton.IsEnabled = false;
            return;
        }

        try
        {
            var requestedPath = Path.GetFullPath(PathInput.Text.Trim());
            var installPath = _copy.IsInstalled
                ? requestedPath
                : DownloadInstallPaths.GetGameInstallPath(requestedPath, _game.Title);
            FinalPathText.Text = LocalizationService.Format("Final folder: {0}", installPath);

            var destination = _copy.IsInstalled ? Path.GetDirectoryName(installPath) ?? installPath : installPath;
            if (!DestinationVolumeService.TryGetAvailableBytes(destination, out var freeSpace, out var volume))
            {
                FreeSpaceText.Text = LocalizationService.Translate("This drive is unavailable.");
                ContinueButton.IsEnabled = ScheduleButton.IsEnabled = false;
                return;
            }

            FreeSpaceText.Text = LocalizationService.Translate("Free") + ": " + FormatBytes(freeSpace)
                + (string.IsNullOrWhiteSpace(volume) ? "" : " · " + volume);
            _storage = DownloadStoragePolicy.Evaluate(SelectedOperation, Estimate, freeSpace, volume);
            if (_storage.State == DownloadStorageState.Insufficient)
            {
                var prefix = _storage.IsLowerBound ? "At least {0} more is required on {1}." : "Not enough space: missing {0} on {1}.";
                MissingSpaceText.Text = LocalizationService.Format(prefix, FormatBytes(_storage.MissingBytes ?? 0), volume ?? "destination");
                MissingSpaceText.Visibility = Visibility.Visible;
            }
            ContinueButton.IsEnabled = ScheduleButton.IsEnabled = _estimateLoaded
                && (_storage.State is DownloadStorageState.Ready or DownloadStorageState.Unknown);
        }
        catch (InvalidOperationException error)
        {
            FinalPathText.Text = LocalizationService.Translate(error.Message);
            ContinueButton.IsEnabled = ScheduleButton.IsEnabled = false;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            FinalPathText.Text = LocalizationService.Translate("The selected folder is not valid.");
            ContinueButton.IsEnabled = ScheduleButton.IsEnabled = false;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = LocalizationService.Translate("Choose where to save LauncherLess games")
        };
        if (Directory.Exists(PathInput.Text)) dialog.InitialDirectory = PathInput.Text;
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            PathInput.Text = dialog.FolderName;
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (!_estimateLoaded) return;
        if (!_isScheduling) ScheduledForUtc = null;
        try
        {
            var requestedPath = PathInput.Text.Trim();
            if (!Path.IsPathFullyQualified(requestedPath))
                throw new InvalidOperationException(LocalizationService.Translate("Enter a fully qualified destination path."));
            var selected = Path.GetFullPath(requestedPath);
            var installPath = _copy.IsInstalled
                ? selected
                : DownloadInstallPaths.GetGameInstallPath(selected, _game.Title);
            var destination = _copy.IsInstalled ? Path.GetDirectoryName(selected) ?? selected : selected;
            if (!DestinationVolumeService.TryGetAvailableBytes(installPath, out var freeSpace, out var volume))
                throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
            _storage = DownloadStoragePolicy.Evaluate(SelectedOperation, Estimate, freeSpace, volume);
            if (_storage.State == DownloadStorageState.Insufficient)
            {
                UpdateSpace();
                return;
            }
            if (_storage.State == DownloadStorageState.Unavailable)
                throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
            if (!DestinationVolumeService.TryValidateWritableDirectory(destination, out var writeError))
                throw new UnauthorizedAccessException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));
            DialogResult = true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                      or System.Security.SecurityException or InvalidOperationException)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), Title, AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private void Schedule_Click(object sender, RoutedEventArgs e)
    {
        if (!_estimateLoaded || !ScheduleButton.IsEnabled) return;
        var schedule = new DownloadScheduleWindow { Owner = this };
        if (schedule.ShowDialog() != true) return;
        _isScheduling = true;
        ScheduledForUtc = schedule.ScheduledForUtc;
        Continue_Click(sender, e);
        if (DialogResult != true) { _isScheduling = false; ScheduledForUtc = null; }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var amount = (double)Math.Max(0, bytes);
        var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{amount:0.##} {units[unit]}";
    }

    private sealed record OperationOption(string Id, string Label);
    private sealed record DriveOption(string Name, string Root, string RootLabel, long AvailableBytes, string FreeSummary)
    {
        public string AutomationLabel => $"{Name} {RootLabel} {FreeSummary}";
    }
}
