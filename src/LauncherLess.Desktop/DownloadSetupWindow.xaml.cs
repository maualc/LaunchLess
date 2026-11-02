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
        new("en-US", "English"),
        new("es-ES", "Español"),
        new("pt-PT", "Português (Portugal)"),
        new("fr-FR", "Français"),
        new("ru-RU", "Русский"),
        new("de-DE", "Deutsch"),
        new("it-IT", "Italiano"),
        new("zh-Hans", "简体中文"),
        new("ja-JP", "日本語")
    ];

    private readonly GameCopy _copy;
    private readonly string _initialOperation;
    public DownloadSizeEstimate? Estimate { get; private set; }
    public string InstallLocation => PathInput.Text.Trim();
    public string SelectedLanguage => LanguageInput.IsEnabled
        ? LanguageInput.SelectedValue?.ToString() ?? DownloadContentLanguage.DefaultCode
        : "engine-default";
    public string SelectedOperation => OperationInput.SelectedValue?.ToString() ?? _initialOperation;
    public event EventHandler? ContentLanguageChanged;

    public DownloadSetupWindow(Game game, GameCopy copy, string defaultLocation, string language, string operation)
    {
        InitializeComponent();
        Title = LocalizationService.Translate("Preparar descarga");
        _copy = copy; _initialOperation = operation;
        GameTitleText.Text = game.Title;
        StoreLabelText.Text = copy.DisplayLabel + " · " + LocalizationService.Translate("Descarga integrada");
        EstimateText.Text = LocalizationService.Translate("El tamaño de descarga se calcula al iniciar.");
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
            ? new[] { new OperationOption("Update", LocalizationService.Translate("Actualizar")), new OperationOption("Repair", LocalizationService.Translate("Reparar")) }
            : new[] { new OperationOption("Install", LocalizationService.Translate("Instalar")) };
        OperationInput.ItemsSource = operations;
        OperationInput.SelectedValue = operation;
        if (OperationInput.SelectedItem is null) OperationInput.SelectedIndex = 0;
        if (copy.IsInstalled) BrowseButton.IsEnabled = false;
        UpdateSpace();
    }

    public void SetEstimatedSize(DownloadSizeEstimate? estimate)
    {
        Estimate = estimate;
        if (estimate?.DownloadBytes is > 0)
        {
            var detail = "≈ " + LocalizationService.Translate("Estimated transfer") + ": " + FormatBytes(estimate.DownloadBytes.Value);
            if (estimate.InstalledBytes is > 0)
                detail += " · ≈ " + LocalizationService.Translate("Estimated installed size") + ": " + FormatBytes(estimate.InstalledBytes.Value);
            EstimateText.Text = detail + Environment.NewLine + LocalizationService.Translate(estimate.Note
                ?? "gogdl reports manifest sizes; exact temporary space depends on files already present.")
                + Environment.NewLine + LocalizationService.Translate("Transfer size is not the required free space; the engine checks disk space before installing.");
            return;
        }

        EstimateText.Text = LocalizationService.Translate(estimate?.Note
            ?? "The engine checks disk space before installing; an estimate is not available.");
    }

    private void PathInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateSpace();

    private void UpdateSpace()
    {
        try
        {
            var location = _copy.IsInstalled ? Path.GetDirectoryName(PathInput.Text) : PathInput.Text;
            if (string.IsNullOrWhiteSpace(location)) { FreeSpaceText.Text = LocalizationService.Translate("Selecciona una unidad de destino."); return; }
            var full = Path.GetFullPath(location);
            var root = Path.GetPathRoot(full);
            var drive = DriveInfo.GetDrives().FirstOrDefault(item => item.IsReady && string.Equals(item.RootDirectory.FullName, root, StringComparison.OrdinalIgnoreCase));
            FreeSpaceText.Text = drive is null
                ? LocalizationService.Translate("La unidad seleccionada no está disponible.")
                : LocalizationService.Translate("Espacio libre en la unidad") + ": " + FormatBytes(drive.AvailableFreeSpace);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            FreeSpaceText.Text = LocalizationService.Translate("La carpeta seleccionada no es válida.");
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog { Description = LocalizationService.Translate("Elige dónde guardar los juegos de LauncherLess"), UseDescriptionForTitle = true };
        if (Directory.Exists(PathInput.Text)) dialog.SelectedPath = PathInput.Text;
        if (dialog.ShowDialog() == Forms.DialogResult.OK) PathInput.Text = dialog.SelectedPath;
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PathInput.Text) || !Path.IsPathFullyQualified(PathInput.Text.Trim()))
        {
            MessageBox.Show(this, LocalizationService.Translate("Selecciona una carpeta válida."), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var path = Path.GetFullPath(PathInput.Text.Trim());
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root) || !DriveInfo.GetDrives().Any(drive => drive.IsReady && string.Equals(drive.RootDirectory.FullName, root, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("La unidad seleccionada no está disponible.");
            var freeSpace = new DriveInfo(root).AvailableFreeSpace;
            if (Estimate?.RequiredFreeBytes is > 0 && freeSpace < Estimate.RequiredFreeBytes.Value)
                throw new InvalidOperationException("No hay espacio libre suficiente para el espacio requerido estimado.");
            DialogResult = true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            MessageBox.Show(this, LocalizationService.Translate(error.Message), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var amount = (double)Math.Max(0, bytes); var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{amount:0.#} {units[unit]}";
    }

    private sealed record OperationOption(string Id, string Label);
}
