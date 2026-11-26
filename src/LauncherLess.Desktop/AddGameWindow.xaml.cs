using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public partial class AddGameWindow : Window
{
    private readonly Game? _existingGame;
    private readonly SteamAddGameLookupService _steamLookup;
    private readonly bool _ownsSteamLookup;
    private readonly ObservableCollection<SteamMatchItem> _steamMatches = [];
    private readonly DispatcherTimer _searchDebounce;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _autofillCts;
    private bool _applyingSteamAutofill;
    private string? _selectedSteamTitle;

    public AddGameWindow(
        Game? game = null,
        string? dataRoot = null,
        SteamAddGameLookupService? steamLookup = null)
    {
        InitializeComponent();
        var resolvedDataRoot = string.IsNullOrWhiteSpace(dataRoot) ? AppDataPaths.ProfileDataRoot : dataRoot;
        _ownsSteamLookup = steamLookup is null;
        _steamLookup = steamLookup ?? new SteamAddGameLookupService(resolvedDataRoot);
        SteamResultsList.ItemsSource = _steamMatches;

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounce.Tick += async (_, _) =>
        {
            _searchDebounce.Stop();
            await ExecuteSteamSearchAsync(SteamSearchInput.Text);
        };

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

    public SteamStoreMetadata? SelectedSteamMetadata { get; private set; }

    public SteamAutofillMedia? SelectedSteamMedia { get; private set; }

    protected override void OnClosed(EventArgs e)
    {
        _searchDebounce.Stop();
        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _autofillCts);
        if (_ownsSteamLookup) _steamLookup.Dispose();
        base.OnClosed(e);
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void SteamSearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SteamSearchInput.Text;
        var hasText = !string.IsNullOrEmpty(text);
        SteamSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        SteamSearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            _searchDebounce.Stop();
            CancelAndDispose(ref _searchCts);
            _steamMatches.Clear();
            HideSteamResultsPanel();
            return;
        }

        if (trimmed.Length < 2)
        {
            _searchDebounce.Stop();
            return;
        }

        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private async void SteamSearchInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _searchDebounce.Stop();
            await ExecuteSteamSearchAsync(SteamSearchInput.Text);
            return;
        }

        if (e.Key == Key.Escape && !string.IsNullOrEmpty(SteamSearchInput.Text))
        {
            e.Handled = true;
            SteamSearchInput.Clear();
        }
    }

    private async void SteamSearchButton_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounce.Stop();
        var query = string.IsNullOrWhiteSpace(SteamSearchInput.Text)
            ? TitleInput.Text
            : SteamSearchInput.Text;
        if (!string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(SteamSearchInput.Text))
        {
            SteamSearchInput.Text = query.Trim();
            SteamSearchInput.CaretIndex = SteamSearchInput.Text.Length;
            _searchDebounce.Stop();
        }

        await ExecuteSteamSearchAsync(query);
    }

    private void SteamSearchClear_Click(object sender, RoutedEventArgs e)
    {
        SteamSearchInput.Clear();
        SteamSearchInput.Focus();
    }

    private void SteamResultsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta == 0 || scroll.ScrollableWidth <= 0.5) return;
        scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset - e.Delta * 0.75, 0, scroll.ScrollableWidth));
        e.Handled = true;
    }

    private async Task ExecuteSteamSearchAsync(string rawQuery)
    {
        var query = rawQuery?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            CancelAndDispose(ref _searchCts);
            _steamMatches.Clear();
            HideSteamResultsPanel();
            return;
        }

        CancelAndDispose(ref _searchCts);
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        ShowSteamResultsPanel();
        SetSteamStatus(LocalizationService.TranslateKey("AddGameSteamSearching"));

        try
        {
            var matches = await _steamLookup.SearchAsync(query, limit: 10, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;

            _steamMatches.Clear();
            if (matches.Count == 0)
            {
                SteamResultsScroll.Visibility = Visibility.Collapsed;
                SetSteamStatus(LocalizationService.TranslateKey("AddGameSteamNoResults"));
                return;
            }

            for (var index = 0; index < matches.Count; index++)
            {
                var match = matches[index];
                var item = new SteamMatchItem(match, index)
                {
                    IsSelected = (SelectedSteamMedia?.AppId ?? SelectedSteamMetadata?.AppId) == match.AppId
                };
                _steamMatches.Add(item);
            }

            SteamResultsScroll.Visibility = Visibility.Visible;
            SteamResultsScroll.ScrollToHorizontalOffset(0);
            SetSteamStatus(LocalizationService.FormatKey("AddGameSteamMatchesCount", matches.Count));

            foreach (var item in _steamMatches.ToArray())
            {
                _ = LoadMatchThumbnailAsync(item, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;
            _steamMatches.Clear();
            SteamResultsScroll.Visibility = Visibility.Collapsed;
            SetSteamStatus(LocalizationService.TranslateKey("AddGameSteamSearchError"));
        }
    }

    private async Task LoadMatchThumbnailAsync(SteamMatchItem item, CancellationToken token)
    {
        try
        {
            var bitmap = await _steamLookup.LoadThumbnailAsync(item.Match, token);
            if (token.IsCancellationRequested || bitmap is null) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested)
                    item.Cover = bitmap;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async void SteamMatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SteamMatchItem selected }) return;

        foreach (var item in _steamMatches)
            item.IsSelected = ReferenceEquals(item, selected);

        CancelAndDispose(ref _autofillCts);
        var cts = new CancellationTokenSource();
        _autofillCts = cts;
        var token = cts.Token;

        if (SelectedSteamMedia?.AppId != selected.Match.AppId
            && SelectedSteamMedia?.LocalCoverPath is { } previousCover
            && string.Equals(CoverInput.Text, previousCover, StringComparison.OrdinalIgnoreCase))
            CoverInput.Clear();
        var coverBeforeAutofill = CoverInput.Text;

        _applyingSteamAutofill = true;
        try
        {
            TitleInput.Text = selected.Name;
            if (GameTypeInput.SelectedIndex == 0 && string.IsNullOrWhiteSpace(PlatformInput.Text))
                PlatformInput.Text = "Windows";
            SelectedSteamMetadata = null;
            SelectedSteamMedia = new SteamAutofillMedia(selected.Match.AppId, null, null, null, null);
            _selectedSteamTitle = selected.Name;
        }
        finally
        {
            _applyingSteamAutofill = false;
        }

        SetSteamStatus(LocalizationService.TranslateKey("AddGameSteamLoadingDetails"));

        try
        {
            var result = await _steamLookup.FetchAutofillAsync(selected.Match, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_autofillCts, cts)) return;

            _applyingSteamAutofill = true;
            try
            {
                TitleInput.Text = result.Title;
                if (GameTypeInput.SelectedIndex == 0 && !string.IsNullOrWhiteSpace(result.Platform))
                    PlatformInput.Text = result.Platform;
                if (string.Equals(CoverInput.Text, coverBeforeAutofill, StringComparison.Ordinal)
                    && File.Exists(result.LocalCoverPath))
                    CoverInput.Text = result.LocalCoverPath;
                if (!string.IsNullOrWhiteSpace(result.Tags))
                    TagsInput.Text = result.Tags;
                SelectedSteamMetadata = result.Metadata;
                SelectedSteamMedia = result.ToMedia();
                _selectedSteamTitle = result.Title;
            }
            finally
            {
                _applyingSteamAutofill = false;
            }

            if (selected.Cover is null && !string.IsNullOrWhiteSpace(result.LocalCoverPath) && File.Exists(result.LocalCoverPath))
            {
                _ = LoadMatchThumbnailAsync(selected, token);
            }

            SetSteamStatus(LocalizationService.FormatKey("AddGameSteamAutofilled", result.Title));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_autofillCts, cts)) return;
            SetSteamStatus(LocalizationService.FormatKey("AddGameSteamAutofilled", selected.Name));
        }
    }

    private void SteamMatchCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button card || card.DataContext is not SteamMatchItem item) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            card.Opacity = 1;
            card.RenderTransform = Transform.Identity;
            return;
        }

        var delay = TimeSpan.FromMilliseconds(Math.Min(item.DisplayIndex * 35, 210));
        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        card.Opacity = 0;
        var opacityAnimation = new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = ease };
        card.BeginAnimation(OpacityProperty, opacityAnimation);

        var transform = new TranslateTransform(0, 10);
        card.RenderTransform = transform;
        var slideAnimation = new DoubleAnimation(10, 0, duration) { BeginTime = delay, EasingFunction = ease };
        transform.BeginAnimation(TranslateTransform.YProperty, slideAnimation);
    }

    private void SteamMatchCover_TargetUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not Image image || image.Source is null) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            image.Opacity = 1;
            return;
        }

        image.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void ShowSteamResultsPanel()
    {
        if (SteamResultsPanel.Visibility == Visibility.Visible) return;
        SteamResultsPanel.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation)
        {
            SteamResultsPanel.BeginAnimation(OpacityProperty, null);
            SteamResultsTransform.BeginAnimation(TranslateTransform.YProperty, null);
            SteamResultsPanel.Opacity = 1;
            SteamResultsTransform.Y = 0;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        SteamResultsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = ease
        });
        SteamResultsTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = ease
        });
    }

    private void HideSteamResultsPanel()
    {
        SteamResultsPanel.BeginAnimation(OpacityProperty, null);
        SteamResultsTransform.BeginAnimation(TranslateTransform.YProperty, null);
        SteamResultsPanel.Opacity = 0;
        SteamResultsTransform.Y = -8;
        SteamResultsPanel.Visibility = Visibility.Collapsed;
        SteamResultsScroll.Visibility = Visibility.Collapsed;
        SteamResultsStatus.Visibility = Visibility.Collapsed;
        SteamResultsStatus.Text = string.Empty;
    }

    private void SetSteamStatus(string text)
    {
        SteamResultsStatus.Text = text;
        SteamResultsStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TitleInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_applyingSteamAutofill || _selectedSteamTitle is null) return;
        if (!string.Equals(TitleInput.Text.Trim(), _selectedSteamTitle, StringComparison.OrdinalIgnoreCase))
        {
            CancelAndDispose(ref _autofillCts);
            if (SelectedSteamMedia?.LocalCoverPath is { } cover
                && string.Equals(CoverInput.Text, cover, StringComparison.OrdinalIgnoreCase))
                CoverInput.Clear();
            SelectedSteamMetadata = null;
            SelectedSteamMedia = null;
            _selectedSteamTitle = null;
        }
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var previous = Interlocked.Exchange(ref cts, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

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

    private void GameType_SelectionChanged(object sender, SelectionChangedEventArgs e)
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

    private sealed class SteamMatchItem(SteamStoreSearchMatch match, int displayIndex) : INotifyPropertyChanged
    {
        private BitmapSource? _cover;
        private bool _isSelected;

        public SteamStoreSearchMatch Match { get; } = match;
        public int DisplayIndex { get; } = displayIndex;
        public string Name => Match.Name;
        public string Initials => BuildInitials(Match.Name);

        public BitmapSource? Cover
        {
            get => _cover;
            set
            {
                if (ReferenceEquals(_cover, value)) return;
                _cover = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private static string BuildInitials(string title)
        {
            var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0) return "?";
            if (words.Length == 1) return words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant();
            return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        }
    }
}
