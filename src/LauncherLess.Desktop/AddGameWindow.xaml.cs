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
        _existingGame = game;
        if (game is null)
        {
            return;
        }

        Title = "Editar juego";
        DialogHeading.Text = "Editar juego";
        SaveButton.Content = "Guardar cambios";
        TitleInput.Text = game.Title;
        PlatformInput.Text = game.Platform;
        ExecutableInput.Text = game.ExecutablePath;
        ArgumentsInput.Text = game.Arguments;
        WorkingDirectoryInput.Text = game.WorkingDirectory;
        CoverInput.Text = game.CoverPath ?? string.Empty;
        CollectionInput.Text = game.Collections;
        TagsInput.Text = game.Tags;
    }

    public long? GameId => _existingGame?.Id;

    public GameDraft? Draft { get; private set; }

    private void BrowseExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Selecciona el ejecutable del juego",
            Filter = "Aplicaciones de Windows (*.exe)|*.exe",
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
            Title = "Selecciona la carpeta de inicio",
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

    private void BrowseCover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Selecciona una imagen de carátula",
            Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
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
        var path = ExecutableInput.Text.Trim();
        if (TitleInput.Text.Trim().Length == 0)
        {
            ShowError("Escribe el nombre del juego.");
            TitleInput.Focus();
            return;
        }

        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Selecciona un ejecutable .exe que exista.");
            ExecutableInput.Focus();
            return;
        }

        if (!string.IsNullOrWhiteSpace(CoverInput.Text) && !File.Exists(CoverInput.Text.Trim()))
        {
            ShowError("No encuentro la carátula seleccionada. Elige otra imagen o borra la ruta.");
            CoverInput.Focus();
            return;
        }

        Draft = new GameDraft(
            TitleInput.Text,
            PlatformInput.Text,
            path,
            ArgumentsInput.Text,
            WorkingDirectoryInput.Text,
            string.IsNullOrWhiteSpace(CoverInput.Text) ? null : CoverInput.Text.Trim(),
            TagsInput.Text,
            CollectionInput.Text);
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorMessage.Text = message;
        ErrorMessage.Visibility = Visibility.Visible;
    }
}
