using LauncherLess.Desktop.Models;
using Microsoft.Win32;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class AddGameWindow : Window
{
    private readonly Game? _existingGame;

    public AddGameWindow(Game? game = null)
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, workArea.Width);
        MaxHeight = Math.Max(1, workArea.Height);
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(480, Height);
        _existingGame = game;
        if (game is null)
        {
            return;
        }

        Title = LocalizationService.Translate("Editar juego");
        DialogHeading.Text = LocalizationService.Translate("Editar juego");
        SaveButton.Content = LocalizationService.Translate("Guardar cambios");
        TitleInput.Text = game.Title;
        PlatformInput.Text = game.Platform;
        ExecutableInput.Text = game.ExecutablePath;
        ArgumentsInput.Text = game.Arguments;
        WorkingDirectoryInput.Text = game.WorkingDirectory;
        CoverInput.Text = game.CoverPath ?? string.Empty;
        CollectionInput.Text = game.Collections;
        TagsInput.Text = game.Tags;

        var emulatorCopy = game.Copies.FirstOrDefault(copy => copy.Store == "Emulador");
        if (emulatorCopy is not null)
        {
            GameTypeInput.SelectedIndex = 1;
            ExecutableInput.Text = emulatorCopy.LaunchTarget;
            ArgumentsInput.Text = emulatorCopy.Arguments;
            WorkingDirectoryInput.Text = emulatorCopy.WorkingDirectory;
            RomInput.Text = emulatorCopy.ExternalId;
        }
    }

    public long? GameId => _existingGame?.Id;

    public GameDraft? Draft { get; private set; }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void BrowseExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Translate("Selecciona el ejecutable del juego"),
            Filter = $"{LocalizationService.Translate("Aplicaciones de Windows")} (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Directory.Exists(WorkingDirectoryInput.Text)
                ? WorkingDirectoryInput.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        ExecutableInput.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(TitleInput.Text))
        {
            TitleInput.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        }

        if (string.IsNullOrWhiteSpace(WorkingDirectoryInput.Text))
        {
            WorkingDirectoryInput.Text = Path.GetDirectoryName(dialog.FileName) ?? string.Empty;
        }
    }

    private void BrowseWorkingDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.Translate("Selecciona la carpeta de inicio"),
            Multiselect = false,
            InitialDirectory = Directory.Exists(WorkingDirectoryInput.Text)
                ? WorkingDirectoryInput.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };

        if (dialog.ShowDialog(this) == true)
        {
            WorkingDirectoryInput.Text = dialog.FolderName;
        }
    }

    private void BrowseRom_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Translate("Selecciona el archivo de juego o ROM"),
            Filter = $"{LocalizationService.Translate("Todos los archivos")}|*.*",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Directory.Exists(WorkingDirectoryInput.Text)
                ? WorkingDirectoryInput.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        RomInput.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(TitleInput.Text))
        {
            TitleInput.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        }
    }

    private void BrowseCover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Translate("Selecciona una imagen de carátula"),
            Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true)
        {
            CoverInput.Text = dialog.FileName;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var isEmulated = GameTypeInput.SelectedIndex == 1;
        var path = ExecutableInput.Text.Trim();
        if (TitleInput.Text.Trim().Length == 0)
        {
            ShowError("Escribe el nombre del juego.");
            TitleInput.Focus();
            return;
        }

        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            ShowError(isEmulated
                ? "Selecciona el ejecutable .exe del emulador."
                : "Selecciona un ejecutable .exe que exista.");
            ExecutableInput.Focus();
            return;
        }

        var romPath = RomInput.Text.Trim();
        if (isEmulated && !File.Exists(romPath))
        {
            ShowError("Selecciona un archivo ROM o de juego que exista.");
            RomInput.Focus();
            return;
        }

        if (isEmulated && string.Equals(PlatformInput.Text.Trim(), "Windows", StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Indica la plataforma emulada, por ejemplo SNES, PlayStation o Game Boy Advance.");
            PlatformInput.Focus();
            return;
        }

        if (!string.IsNullOrWhiteSpace(CoverInput.Text) && !File.Exists(CoverInput.Text.Trim()))
        {
            ShowError("No encuentro la carátula seleccionada. Elige otra imagen o borra la ruta.");
            CoverInput.Focus();
            return;
        }

        var arguments = ArgumentsInput.Text;
        if (isEmulated && !arguments.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
        {
            arguments = string.IsNullOrWhiteSpace(arguments) ? "{rom}" : $"{arguments} {{rom}}";
        }

        var platform = PlatformInput.Text.Trim();
        if (isEmulated && string.Equals(platform, LocalizationService.Translate("Emulación"), StringComparison.OrdinalIgnoreCase)) platform = "Emulación";
        Draft = new GameDraft(
            TitleInput.Text,
            platform,
            path,
            arguments,
            WorkingDirectoryInput.Text,
            string.IsNullOrWhiteSpace(CoverInput.Text) ? null : CoverInput.Text.Trim(),
            TagsInput.Text,
            CollectionInput.Text,
            isEmulated,
            isEmulated ? romPath : string.Empty);
        DialogResult = true;
    }

    private void GameType_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RomLabel is null || RomInput is null || RomBrowseButton is null || ExecutableLabel is null
            || DialogHint is null || PlatformInput is null || ArgumentsInput is null)
        {
            return;
        }

        var isEmulated = GameTypeInput.SelectedIndex == 1;
        var visibility = isEmulated ? Visibility.Visible : Visibility.Collapsed;
        RomLabel.Visibility = visibility;
        RomInput.Visibility = visibility;
        RomBrowseButton.Visibility = visibility;
        ExecutableLabel.Text = LocalizationService.Translate(isEmulated ? "Ejecutable del emulador" : "Ejecutable");
        DialogHint.Text = LocalizationService.Translate(isEmulated
            ? "Usa {rom} en los argumentos para insertar la ruta de la ROM. El tiempo se registrará mientras el emulador permanezca abierto."
            : "LauncherLess registrará el tiempo que el juego de Windows permanezca abierto.");

        if (isEmulated)
        {
            if (string.Equals(PlatformInput.Text.Trim(), "Windows", StringComparison.OrdinalIgnoreCase))
            {
                PlatformInput.Text = LocalizationService.Translate("Emulación");
            }

            if (string.IsNullOrWhiteSpace(ArgumentsInput.Text))
            {
                ArgumentsInput.Text = "{rom}";
            }
        }
        else if (string.Equals(PlatformInput.Text.Trim(), "Emulación", StringComparison.OrdinalIgnoreCase)
            || string.Equals(PlatformInput.Text.Trim(), LocalizationService.Translate("Emulación"), StringComparison.OrdinalIgnoreCase))
        {
            PlatformInput.Text = "Windows";
        }

        if (!isEmulated && ArgumentsInput.Text.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentsInput.Text = ArgumentsInput.Text.Replace("{rom}", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }
    }

    private void ShowError(string message)
    {
        ErrorMessage.Text = LocalizationService.Translate(message);
        ErrorMessage.Visibility = Visibility.Visible;
    }
}
