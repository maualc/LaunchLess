using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Downloads;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class DownloadSetupWindow : Window
{
    private static readonly LanguageOption[] DownloadLanguages =
    [
        new("en-US", "English"), new("es-ES", "Español"), new("pt-PT", "Português (Portugal)"),
        new("fr-FR", "Français"), new("ru-RU", "Русский"), new("de-DE", "Deutsch"),
        new("it-IT", "Italiano"), new("zh-Hans", "简体中文"), new("ja-JP", "日本語")
    ];

    private readonly GameCopy _copy;
    private bool _estimateLoaded;
    private DownloadStorageAssessment? _storage;
    public DownloadSizeEstimate? Estimate { get; private set; }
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
        ContinueButton.IsEnabled = false;
        Title = LocalizationService.Translate("Prepare download");
        _copy = copy;
        GameTitleText.Text = game.Title;
        StoreLabelText.Text = copy.DisplayLabel + " · " + LocalizationService.Translate("Integrated download");
        EstimateText.Text = LocalizationService.Translate("Calculating download size…");
        PathInput.Text = copy.IsInstalled ? copy.WorkingDirectory : defaultLocation;
        LanguageInput.ItemsSource = DownloadLanguages;
        LanguageInput.SelectedValue = DownloadLanguages.FirstOrDefault(option =>
            string.Equals(option.Code, language, StringComparison.OrdinalIgnoreCase))?.Code ?? DownloadContentLanguage.DefaultCode;
        LanguageInput.IsEnabled = copy.Store == "GOG";
        LanguageHelpText.Text = copy.Store == "GOG"
            ? LocalizationService.Translate("Content language is independent of interface language. The estimate updates when you change it.")
            : LocalizationService.Translate("Legendary does not expose verified language or component selection; the game's default settings will be used.");
        LanguageInput.SelectionChanged += (_, _) => ContentLanguageChanged?.Invoke(this, EventArgs.Empty);
        var operations = copy.IsInstalled
            ? new[] { new OperationOption("Update", LocalizationService.Translate("Update")), new OperationOption("Repair", LocalizationService.Translate("Repair")) }
            : new[] { new OperationOption("Install", LocalizationService.Translate("Install")) };
        OperationInput.ItemsSource = operations;
        OperationInput.SelectedValue = operation;
        if (OperationInput.SelectedItem is null) OperationInput.SelectedIndex = 0;
        OperationInput.SelectionChanged += (_, _) => UpdateSpace();
        if (copy.IsInstalled) BrowseButton.IsEnabled = false;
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
        UpdateSpace();
    }

    public void SetEstimatedSize(DownloadSizeEstimate? estimate)
    {
        Estimate = estimate;
        _estimateLoaded = estimate is not null;
        TransferEstimateText.Text = estimate?.DownloadBytes is long transfer
            ? FormatBytes(transfer) : LocalizationService.Translate("Not available");
        InstalledEstimateText.Text = estimate?.InstalledBytes is long installed
            ? "≈ " + FormatBytes(installed) : LocalizationService.Translate("Not available");
        if (estimate?.RequiredFreeBytes is long required)
            RequiredEstimateText.Text = FormatBytes(required);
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

    private void PathInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateSpace();
    private void RecheckSpace_Click(object sender, RoutedEventArgs e) => UpdateSpace();

    private void UpdateSpace()
    {
        MissingSpaceText.Visibility = Visibility.Collapsed;
        FreeSpaceText.Text = "—";
        _storage = null;
        if (string.IsNullOrWhiteSpace(PathInput.Text))
        {
            FreeSpaceText.Text = LocalizationService.Translate("Select a destination drive.");
            ContinueButton.IsEnabled = false;
            return;
        }
        if (!Path.IsPathFullyQualified(PathInput.Text.Trim()))
        {
            FreeSpaceText.Text = LocalizationService.Translate("Enter a fully qualified destination path.");
            ContinueButton.IsEnabled = false;
            return;
        }
        try
        {
            var destination = _copy.IsInstalled ? Path.GetDirectoryName(PathInput.Text) ?? PathInput.Text : PathInput.Text;
            if (!DestinationVolumeService.TryGetAvailableBytes(destination, out var freeSpace, out var volume))
            {
                FreeSpaceText.Text = LocalizationService.Translate("The selected drive is unavailable.");
                ContinueButton.IsEnabled = false;
                return;
            }
            FreeSpaceText.Text = FormatBytes(freeSpace) + (string.IsNullOrWhiteSpace(volume) ? "" : " · " + volume);
            _storage = DownloadStoragePolicy.Evaluate(SelectedOperation, Estimate, freeSpace, volume);
            if (_storage.State == DownloadStorageState.Insufficient)
            {
                var prefix = _storage.IsLowerBound ? "At least {0} more is required on {1}." : "Not enough space: missing {0} on {1}.";
                MissingSpaceText.Text = LocalizationService.Format(prefix, FormatBytes(_storage.MissingBytes ?? 0), volume ?? "destination");
                MissingSpaceText.Visibility = Visibility.Visible;
            }
            ContinueButton.IsEnabled = _estimateLoaded && _storage.State is DownloadStorageState.Ready or DownloadStorageState.Unknown;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            FreeSpaceText.Text = LocalizationService.Translate("The selected folder is not valid.");
            ContinueButton.IsEnabled = false;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = LocalizationService.Translate("Choose where to save LauncherLess games"),
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(PathInput.Text)) dialog.SelectedPath = PathInput.Text;
        if (dialog.ShowDialog() == Forms.DialogResult.OK) PathInput.Text = dialog.SelectedPath;
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (!_estimateLoaded) return;
        try
        {
            var requestedPath = PathInput.Text.Trim();
            if (!Path.IsPathFullyQualified(requestedPath))
                throw new InvalidOperationException(LocalizationService.Translate("Enter a fully qualified destination path."));
            var selected = Path.GetFullPath(requestedPath);
            var destination = _copy.IsInstalled ? Path.GetDirectoryName(selected) ?? selected : selected;
            if (!DestinationVolumeService.TryGetAvailableBytes(destination, out var freeSpace, out var volume))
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
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            MessageBox.Show(this, LocalizationService.Translate(error.Message), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var amount = (double)Math.Max(0, bytes); var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{amount:0.##} {units[unit]}";
    }

    private sealed record OperationOption(string Id, string Label);
}
