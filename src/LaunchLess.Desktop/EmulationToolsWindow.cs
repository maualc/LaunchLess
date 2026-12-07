using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

public enum EmulationToolsPage { Bios, Installation, Configuration, Catalogs, SaveStates, RetroReview, LayeredConfig }

/// <summary>
/// Native LaunchLess advanced emulation hub covering:
/// 1) Offline local BIOS/firmware MD5 verifier (zero download links)
/// 2) Official OS package installer (winget / official HTTPS site, zero hosted binaries)
/// 3) Opt-in emulator config &amp; RetroAchievements propagation (with diff preview &amp; .bak restore)
/// 4) Local DAT / MAME -listxml importer &amp; opt-in ScreenScraper / TheGamesDB credentials
/// 5) Visual Save States browser &amp; emulator save target registration for snapshots/BYO sync.
/// </summary>
public sealed partial class EmulationToolsWindow : Window
{
    private readonly LibraryStore _store;
    private readonly EmulatorDetectorService _detector;
    private readonly BiosVerificationService _biosService = new();
    private readonly OfficialEmulatorInstallerService _installer = new();
    private readonly RomDatCatalogService _datService;
    private readonly RetroScraperCredentialStore _retroCreds;
    private readonly RetroAchievementsBacklogSyncService _raBacklogSync;
    private readonly CancellationTokenSource _cts = new();

    private readonly TextBlock _statusText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _biosList = new() { Height = 360 };
    private readonly ListBox _installerList = new() { Height = 320 };
    private readonly ComboBox _configProfileCombo = new() { Height = 34 };
    private readonly CheckBox _cfgFullscreen = new() { Content = "Pantalla completa recomendada", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _cfgUdp = new() { Content = "Comandos de red de RetroArch para el overlay", IsThreeState = true, IsChecked = null, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _cfgCleanExit = new() { Content = "Habilitar cierre limpio con Esc / combo de mando", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _cfgRaHardcore = new() { Content = "Propagar modo Hardcore de RetroAchievements", IsChecked = false, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _cfgRaAutoBacklog = new() { Content = "Marcar automáticamente Completado / 100% según RetroAchievements", Margin = new Thickness(0, 4, 0, 6) };
    private readonly ComboBox _cfgAspect = new() { Height = 32, Width = 180 };
    private readonly TextBox _cfgRaUser = new() { Height = 32, Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBox _cfgUnifiedSaves = new() { Height = 32, Margin = new Thickness(0, 4, 0, 6) };
    private string? _cfgRaToken;
    private readonly TextBox _cfgDiffPreview = new() { IsReadOnly = true, AcceptsReturn = true, Height = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11.5 };
    private readonly WrapPanel _saveStatesGallery = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBlock _saveStatesSummary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
    private readonly CheckBox _datExclBios = new() { Content = "Excluir BIOS", IsChecked = true, Margin = new Thickness(0, 0, 12, 4) };
    private readonly CheckBox _datExclClones = new() { Content = "Excluir clones", IsChecked = true, Margin = new Thickness(0, 0, 12, 4) };
    private readonly CheckBox _datExclNonWorking = new() { Content = "Excluir no funcionales", IsChecked = true, Margin = new Thickness(0, 0, 12, 4) };
    private readonly CheckBox _datExclMahjong = new() { Content = "Excluir Mahjong/Casino", IsChecked = true, Margin = new Thickness(0, 0, 12, 4) };
    private readonly ListBox _datSourcesList = new() { Height = 120 };
    private readonly ComboBox _datSystemCombo = new() { Height = 32, Width = 220 };
    private readonly TextBox _ssUser = new() { Height = 32 };
    private readonly PasswordBox _ssPass = new() { Height = 32 };
    private readonly PasswordBox _tgdbKey = new() { Height = 32 };

    private IReadOnlyList<EmulatorProfile> _profiles = [];
    private EmulatorConfigDiffPreview? _lastDiffPreview;
    private readonly long? _initialProfileId;
    public bool LibraryChanged { get; private set; }

    public EmulationToolsWindow(Window? owner, LibraryStore store, EmulatorDetectorService detector, string? raUsername = null,
        EmulationToolsPage initialPage = EmulationToolsPage.Bios, long? profileId = null)
    {
        if (owner is { IsLoaded: true }) Owner = owner;
        _store = store;
        _detector = detector;
        _initialProfileId = profileId;
        _datService = new RomDatCatalogService(store);
        _retroCreds = new RetroScraperCredentialStore(store, new Services.Plugins.DpapiPluginSecretProtector());
        _raBacklogSync = new RetroAchievementsBacklogSyncService(store);

        Title = "Herramientas avanzadas de emulación";
        Width = 940;
        Height = 720;
        MinWidth = 720;
        MinHeight = 560;
        WindowStartupLocation = owner is { IsLoaded: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: true, allowMaximize: true);
        if (owner is not null) DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);

        if (!string.IsNullOrWhiteSpace(raUsername)) _cfgRaUser.Text = raUsername;

        var root = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock { Text = "Herramientas de emulación (100% local y oficial)", FontSize = 22, FontWeight = FontWeights.SemiBold });
        var sub = new TextBlock
        {
            Text = "Verificación offline de BIOS por hash MD5, instalación vía winget/web oficial, ajustes seguros con copia .bak, DATs locales y Save States.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        header.Children.Add(sub);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = new Button { Content = "Cerrar", IsCancel = true, MinWidth = 100, Padding = new Thickness(14, 7, 14, 7) };
        closeBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_statusText);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var tabs = new TabControl();
        tabs.Items.Add(BuildBiosTab());
        tabs.Items.Add(BuildInstallerTab());
        tabs.Items.Add(BuildConfigSyncTab());
        tabs.Items.Add(BuildDatAndScrapersTab());
        tabs.Items.Add(BuildSaveStatesTab());
        tabs.Items.Add(BuildRetroReviewTab());
        tabs.Items.Add(BuildLayeredConfigTab());
        tabs.SelectedIndex = Math.Clamp((int)initialPage, 0, tabs.Items.Count - 1);
        root.Children.Add(tabs);
        Content = root;

        Loaded += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(LoadInitialDataAsync, "EmulationTools", SetStatus, _cts.Token);
        Closed += (_, _) => { try { _cts.Cancel(); } catch (ObjectDisposedException) { } };
    }

    private TabItem BuildBiosTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        bar.Children.Add(MakeButton("Verificar BIOS locales (MD5 / SHA-1)", async () => await RunBiosCheckAsync(), primary: true));
        bar.Children.Add(MakeButton("Abrir carpeta de BIOS local", () => OpenLocalBiosDirectory()));
        panel.Children.Add(bar);

        var note = new TextBlock
        {
            Text = "LaunchLess solo comprueba archivos que ya tengas en tu equipo mediante hashes MD5/SHA-1 y tamaño exacto. Nunca descarga ni enlaza archivos BIOS propietarios.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(note);
        panel.Children.Add(_biosList);
        return new TabItem { Header = "Verificador BIOS", Content = panel };
    }

    private TabItem BuildInstallerTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        var note = new TextBlock
        {
            Text = "Instala emuladores open-source usando el gestor oficial de Windows (winget) o abre su página web oficial HTTPS. LaunchLess nunca redistribuye binarios de terceros.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(note);
        panel.Children.Add(_installerList);

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(MakeButton("Instalar con winget", async () => await InstallSelectedAsync(), primary: true));
        actions.Children.Add(MakeButton("Abrir web oficial", () => OpenSelectedOfficialWebsite()));
        actions.Children.Add(MakeButton("Re-detectar instalados", async () => await RedetectInstalledAsync()));
        panel.Children.Add(actions);

        return new TabItem { Header = "Instalador oficial", Content = panel };
    }

    private TabItem BuildConfigSyncTab()
    {
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var panel = new StackPanel { Margin = new Thickness(10) };
        panel.Children.Add(new TextBlock { Text = "Perfil de emulador a configurar:", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _configProfileCombo.DisplayMemberPath = nameof(EmulatorProfile.Name);
        panel.Children.Add(_configProfileCombo);

        _cfgAspect.Items.Add("core");
        _cfgAspect.Items.Add("4:3");
        _cfgAspect.Items.Add("16:9");
        _cfgAspect.SelectedIndex = 0;

        panel.Children.Add(_cfgFullscreen);
        panel.Children.Add(_cfgCleanExit);
        panel.Children.Add(_cfgUdp);
        panel.Children.Add(_cfgRaHardcore);
        panel.Children.Add(_cfgRaAutoBacklog);

        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
        row.Children.Add(new TextBlock { Text = "Relación de aspecto: ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(_cfgAspect);
        row.Children.Add(new TextBlock { Text = "   Usuario RA: ", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
        _cfgRaUser.Width = 170;
        row.Children.Add(_cfgRaUser);
        row.Children.Add(MakeButton("Cargar cuenta RA conectada", async () => await LoadConnectedRaAccountIntoConfigAsync()));
        panel.Children.Add(row);

        panel.Children.Add(new TextBlock { Text = "Carpeta unificada de partidas guardadas (opcional):", FontSize = 12, Margin = new Thickness(0, 2, 0, 2) });
        var savesRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var pickSavesBtn = MakeButton("Examinar…", () =>
        {
            var picker = new OpenFolderDialog { Title = "Selecciona carpeta unificada de partidas guardadas" };
            if (picker.ShowDialog(this) == true) { _cfgUnifiedSaves.Text = picker.FolderName; InvalidateConfigPreview(); }
        });
        pickSavesBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(pickSavesBtn, Dock.Right);
        savesRow.Children.Add(pickSavesBtn);
        savesRow.Children.Add(_cfgUnifiedSaves);
        panel.Children.Add(savesRow);

        var btns = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
        btns.Children.Add(MakeButton("Previsualizar cambios (diff)", () => BuildConfigDiffPreview(), primary: false));
        btns.Children.Add(MakeButton("Aplicar con copia .bak", async () => await ApplyConfigDiffAsync(), primary: true));
        btns.Children.Add(MakeButton("Restaurar backup .bak", () => RestoreConfigBackup()));
        panel.Children.Add(btns);

        panel.Children.Add(new TextBlock { Text = "Vista previa exacta de cambios:", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(_cfgDiffPreview);

        scroll.Content = panel;
        return new TabItem { Header = "Config y RA", Content = scroll };
    }

    private TabItem BuildDatAndScrapersTab()
    {
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var panel = new StackPanel { Margin = new Thickness(10) };

        panel.Children.Add(new TextBlock { Text = "DATs locales (No-Intro / Redump) y MAME -listxml", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var sys in EmulationSystemCatalog.All)
            _datSystemCombo.Items.Add(new ComboBoxItem { Tag = sys.Key, Content = sys.DisplayName });
        if (_datSystemCombo.Items.Count > 0) _datSystemCombo.SelectedIndex = 0;

        var datRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        datRow.Children.Add(_datSystemCombo);
        datRow.Children.Add(MakeButton("Importar archivo .dat XML", async () => await ImportDatFileAsync(), primary: true));
        datRow.Children.Add(MakeButton("Leer desde mame.exe local", async () => await ImportMameLocalAsync()));
        panel.Children.Add(datRow);
        var datFilters = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        datFilters.Children.Add(_datExclBios);
        datFilters.Children.Add(_datExclClones);
        datFilters.Children.Add(_datExclNonWorking);
        datFilters.Children.Add(_datExclMahjong);
        panel.Children.Add(datFilters);
        panel.Children.Add(_datSourcesList);

        panel.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 14) });
        panel.Children.Add(new TextBlock { Text = "Scrapers retro opcionales (tus propias credenciales cifradas localmente)", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });

        var ssGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        ssGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ssGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        ssGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var ssLeft = new StackPanel();
        ssLeft.Children.Add(new TextBlock { Text = "ScreenScraper · Usuario", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) });
        ssLeft.Children.Add(_ssUser);
        var ssRight = new StackPanel();
        ssRight.Children.Add(new TextBlock { Text = "ScreenScraper · Contraseña", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) });
        ssRight.Children.Add(_ssPass);
        Grid.SetColumn(ssLeft, 0);
        Grid.SetColumn(ssRight, 2);
        ssGrid.Children.Add(ssLeft);
        ssGrid.Children.Add(ssRight);
        panel.Children.Add(ssGrid);

        panel.Children.Add(new TextBlock { Text = "TheGamesDB · API Key pública (opcional)", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) });
        panel.Children.Add(_tgdbKey);

        var credBtns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        credBtns.Children.Add(MakeButton("Guardar credenciales retro", async () => await SaveRetroScraperCredentialsAsync(), primary: true));
        credBtns.Children.Add(MakeButton("Borrar credenciales retro", async () => await ClearRetroScraperCredentialsAsync()));
        panel.Children.Add(credBtns);

        scroll.Content = panel;
        return new TabItem { Header = "DATs y Scrapers", Content = scroll };
    }

    private TabItem BuildSaveStatesTab()
    {
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var panel = new StackPanel { Margin = new Thickness(10) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(MakeButton("Escanear Save States locales", () => RefreshSaveStates(), primary: true));
        panel.Children.Add(bar);
        _saveStatesSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(_saveStatesSummary);
        panel.Children.Add(_saveStatesGallery);
        scroll.Content = panel;
        return new TabItem { Header = "Save States y Saves", Content = scroll };
    }

    private async Task LoadInitialDataAsync()
    {
        _profiles = await _store.GetEmulatorProfilesAsync(_cts.Token);
        _configProfileCombo.ItemsSource = _profiles;
        if (_profiles.Count > 0)
            _configProfileCombo.SelectedItem = _profiles.FirstOrDefault(profile => profile.Id == _initialProfileId) ?? _profiles[0];
        _configProfileCombo.SelectionChanged += (_, _) => InvalidateConfigPreview();
        _cfgRaUser.TextChanged += (_, _) => InvalidateConfigPreview();
        _cfgUnifiedSaves.TextChanged += (_, _) => InvalidateConfigPreview();
        _cfgAspect.SelectionChanged += (_, _) => InvalidateConfigPreview();
        _cfgFullscreen.Click += (_, _) => InvalidateConfigPreview();
        _cfgCleanExit.Click += (_, _) => InvalidateConfigPreview();
        _cfgUdp.Click += (_, _) => InvalidateConfigPreview();
        _cfgRaHardcore.Click += (_, _) => InvalidateConfigPreview();

        _cfgRaAutoBacklog.IsChecked = await _raBacklogSync.IsEnabledAsync(_cts.Token);
        await LoadConnectedRaAccountIntoConfigAsync(silent: true);

        var plans = OfficialEmulatorInstallerService.GetAvailableInstallPlans();
        _installerList.ItemsSource = plans.Select(p => new InstallerListItem(p)).ToArray();

        await RefreshDatSourcesAsync();
        var ss = await _retroCreds.GetScreenScraperAsync(_cts.Token);
        if (ss is not null) _ssUser.Text = ss.UserName;

        await RunBiosCheckAsync();
        RefreshSaveStates();
    }

    private async Task RunBiosCheckAsync()
    {
        var dirs = BiosVerificationService.DiscoverBiosSearchDirectories(_profiles);
        var results = await _biosService.VerifyLocalBiosAsync(dirs, ct: _cts.Token);
        await _store.SaveBiosVerificationResultsAsync(results, _cts.Token);

        _biosList.ItemsSource = results.Select(r =>
        {
            var (badge, colorHex) = r.Status switch
            {
                BiosVerificationStatus.Verified => ("✔ Verificado", "#4ADE80"),
                BiosVerificationStatus.HashMismatch => ("⚠ Hash distinto", "#FBBF24"),
                _ => ("✕ Ausente", "#F87171")
            };
            var detail = r.Status == BiosVerificationStatus.Missing
                ? $"MD5 esperado: {r.Requirement.ExpectedMd5}" + (r.Requirement.ExpectedSizeBytes is { } sz ? $" · {sz:N0} B" : "")
                : $"Hallado: {r.FoundPath}" + (r.ActualSizeBytes is { } actualSz ? $" · {actualSz:N0} B" : "");

            var row = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
            var top = new WrapPanel();
            top.Children.Add(new TextBlock
            {
                Text = badge,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex)),
                Margin = new Thickness(0, 0, 8, 0)
            });
            top.Children.Add(new TextBlock
            {
                Text = $"[{r.Requirement.SystemDisplayName}] {r.Requirement.FileName} — {r.Requirement.Description}",
                TextWrapping = TextWrapping.Wrap
            });
            row.Children.Add(top);
            var sub = new TextBlock { Text = detail, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            row.Children.Add(sub);
            return row;
        }).ToArray();

        var okCount = results.Count(r => r.Status == BiosVerificationStatus.Verified);
        SetStatus($"Verificación local de BIOS completada: {okCount}/{results.Count} verificados en {dirs.Count} carpeta(s).");
    }

    private void OpenLocalBiosDirectory()
    {
        var dir = BiosVerificationService.ResolvePrimaryLocalBiosDirectory(_profiles);
        if (string.IsNullOrWhiteSpace(dir))
        {
            SetStatus("No se detectó ninguna carpeta local de BIOS. Configura primero RetroArch, DuckStation o PCSX2.");
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true })?.Dispose();
            SetStatus($"Carpeta local de BIOS abierta: {dir}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus($"No se pudo abrir la carpeta de BIOS ({dir}): {ex.Message}");
        }
    }

    private async Task LoadConnectedRaAccountIntoConfigAsync(bool silent = false)
    {
        try
        {
            var creds = await new RetroAchievementsCredentialStore(_store).GetAsync(_cts.Token);
            if (creds is null)
            {
                if (!silent) SetStatus("No hay ninguna cuenta de RetroAchievements conectada en Conexiones.");
                return;
            }
            _cfgRaUser.Text = creds.UserName;
            _cfgRaToken = creds.ApiKey;
            var prefMode = await _store.GetPreferenceAsync("achievements.retroachievements.mode", _cts.Token);
            _cfgRaHardcore.IsChecked = string.Equals(prefMode, Models.Achievements.AchievementMode.Hardcore, StringComparison.OrdinalIgnoreCase);
            InvalidateConfigPreview();
            if (!silent) SetStatus($"Cuenta de RetroAchievements «{creds.UserName}» cargada (modo {(_cfgRaHardcore.IsChecked == true ? "Hardcore" : "Softcore")}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!silent) SetStatus($"No se pudo leer la cuenta RA conectada: {ex.Message}");
        }
    }

    private async Task InstallSelectedAsync()
    {
        if (_installerList.SelectedItem is not InstallerListItem { Plan: var plan })
        {
            SetStatus("Selecciona un emulador de la lista.");
            return;
        }
        if (!plan.CanExecutePackageManager)
        {
            OpenSelectedOfficialWebsite();
            return;
        }

        var confirm = DialogService.Confirm(
            this,
            $"Se ejecutará el gestor oficial del sistema:\n\n{plan.CommandPreview}\n\n¿Deseas continuar?",
            $"Instalar {plan.DisplayName}",
            "Instalar",
            AppDialogKind.Question);
        if (!confirm) return;

        var result = await _installer.ExecutePackageInstallAsync(plan, new Progress<string>(SetStatus), _cts.Token);
        SetStatus(result.Summary);
        if (result.Succeeded) await RedetectInstalledAsync();
    }

    private void OpenSelectedOfficialWebsite()
    {
        if (_installerList.SelectedItem is not InstallerListItem { Plan: var plan } || string.IsNullOrWhiteSpace(plan.OfficialWebsiteUrl))
        {
            SetStatus("Selecciona un emulador con web oficial HTTPS.");
            return;
        }
        if (!EmulationCompliancePolicy.IsSafeExternalUrl(plan.OfficialWebsiteUrl)) return;
        Process.Start(new ProcessStartInfo(plan.OfficialWebsiteUrl) { UseShellExecute = true })?.Dispose();
        SetStatus($"Abierta web oficial: {plan.OfficialWebsiteUrl}");
    }

    private async Task RedetectInstalledAsync()
    {
        var detected = await Task.Run(() => _detector.DetectInstalledEmulators(), _cts.Token);
        foreach (var profile in detected)
            await _store.SaveEmulatorProfileAsync(profile, _cts.Token);
        _profiles = await _store.GetEmulatorProfilesAsync(_cts.Token);
        _configProfileCombo.ItemsSource = _profiles;
        LibraryChanged = true;
        SetStatus($"Autodetección finalizada: {detected.Count} perfil(es) encontrados.");
    }

    private void BuildConfigDiffPreview()
    {
        if (_configProfileCombo.SelectedItem is not EmulatorProfile profile)
        {
            SetStatus("Selecciona un perfil de emulador.");
            return;
        }
        var opts = new EmulatorConfigSyncOptions(
            RetroAchievementsUsername: string.IsNullOrWhiteSpace(_cfgRaUser.Text) ? null : _cfgRaUser.Text.Trim(),
            RetroAchievementsToken: string.IsNullOrWhiteSpace(_cfgRaToken) ? null : _cfgRaToken,
            RetroAchievementsHardcore: _cfgRaHardcore.IsChecked == true,
            EnableFullscreen: _cfgFullscreen.IsChecked == true,
            AspectRatioMode: _cfgAspect.SelectedItem as string,
            EnableRetroArchLocalhostUdp: _cfgUdp.IsChecked,
            EnableCleanExitHotkey: _cfgCleanExit.IsChecked == true,
            UnifiedSavesDirectory: string.IsNullOrWhiteSpace(_cfgUnifiedSaves.Text) ? null : _cfgUnifiedSaves.Text.Trim());
        _lastDiffPreview = EmulatorConfigSyncService.BuildPreview(profile, opts);
        if (_lastDiffPreview is null || _lastDiffPreview.Changes.Count == 0)
        {
            _cfgDiffPreview.Text = "Sin cambios pendientes o formato de configuración no aplicable a este perfil.";
            SetStatus("Sin cambios que aplicar.");
            return;
        }

        var lines = new List<string>
        {
            $"Archivo destino: {_lastDiffPreview.TargetFilePath}",
            $"Copia de seguridad: {_lastDiffPreview.BackupFilePath}",
            ""
        };
        foreach (var c in _lastDiffPreview.Changes)
        {
            var sec = string.IsNullOrEmpty(c.Section) ? "" : $"[{c.Section}] ";
            var val = c.IsSecret ? "••••••••" : c.NewValue;
            var old = c.PreviousValue is null ? "(sin definir)" : c.IsSecret ? "••••••••" : c.PreviousValue;
            lines.Add($"  {sec}{c.Key}: {old}  →  {val}");
        }
        _cfgDiffPreview.Text = string.Join(Environment.NewLine, lines);
        SetStatus($"Vista previa lista ({_lastDiffPreview.Changes.Count} ajuste(s)).");
    }

    private async Task ApplyConfigDiffAsync()
    {
        await _raBacklogSync.SetEnabledAsync(_cfgRaAutoBacklog.IsChecked == true, _cts.Token);
        if (_lastDiffPreview is null)
        {
            BuildConfigDiffPreview();
            return;
        }
        if (_lastDiffPreview.Changes.Count == 0) return;

        var applied = await EmulatorConfigSyncService.ApplyPreviewAsync(_lastDiffPreview, _cts.Token);
        SetStatus(applied
            ? $"Configuración aplicada con backup .bak en {_lastDiffPreview.BackupFilePath}."
            : "No se aplicaron cambios.");
        _lastDiffPreview = null;
    }

    private void InvalidateConfigPreview()
    {
        _lastDiffPreview = null;
        _cfgDiffPreview.Clear();
    }

    private void RestoreConfigBackup()
    {
        if (_configProfileCombo.SelectedItem is not EmulatorProfile profile) return;
        var path = EmulatorConfigSyncService.ResolveConfigFilePath(profile);
        if (path is not null && EmulatorConfigSyncService.RestoreBackup(path))
            SetStatus($"Copia de seguridad restaurada correctamente en {path}.");
        else
            SetStatus("No se encontró ninguna copia .launchless.bak para este perfil.");
    }

    private DatImportFilterOptions CurrentDatFilters() => new(
        ExcludeBios: _datExclBios.IsChecked == true,
        ExcludeClones: _datExclClones.IsChecked == true,
        ExcludeNotWorking: _datExclNonWorking.IsChecked == true,
        ExcludeMahjongCasino: _datExclMahjong.IsChecked == true);

    private async Task ImportDatFileAsync()
    {
        var picker = new OpenFileDialog
        {
            Title = "Seleccionar archivo DAT XML (No-Intro / Redump / MAME)",
            Filter = "Archivos DAT / XML (*.dat;*.xml)|*.dat;*.xml|Todos (*.*)|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        var systemKey = (_datSystemCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "arcade";
        var source = await _datService.ImportDatFileAsync(systemKey, picker.FileName, CurrentDatFilters(), _cts.Token);
        await RefreshDatSourcesAsync();
        SetStatus($"DAT importado offline ({source.EntryCount} entradas) para {systemKey}.");
    }

    private async Task ImportMameLocalAsync()
    {
        var mame = _profiles.FirstOrDefault(p => p.PresetKey.Equals("mame", StringComparison.OrdinalIgnoreCase) && File.Exists(p.ExecutablePath));
        string? exe = mame?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            var picker = new OpenFileDialog { Title = "Seleccionar mame.exe local", Filter = "MAME (mame*.exe)|mame*.exe|Ejecutables (*.exe)|*.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            exe = picker.FileName;
        }
        SetStatus("Ejecutando mame.exe -listxml localmente…");
        var source = await _datService.ImportFromLocalMameExecutableAsync(exe, "arcade", CurrentDatFilters(), _cts.Token);
        await RefreshDatSourcesAsync();
        SetStatus($"Catálogo local MAME importado ({source.EntryCount} juegos según filtros activos).");
    }

    private async Task RefreshDatSourcesAsync()
    {
        var sources = await _store.GetUserDatSourcesAsync(_cts.Token);
        _datSourcesList.ItemsSource = sources.Select(s => $"[{s.SystemKey}] {s.Format} · {s.EntryCount} entradas · {s.FilePath}").ToArray();
    }

    private async Task SaveRetroScraperCredentialsAsync()
    {
        var saved = 0;
        if (!string.IsNullOrWhiteSpace(_ssUser.Text) && !string.IsNullOrWhiteSpace(_ssPass.Password))
        {
            await _retroCreds.SaveScreenScraperAsync(new ScreenScraperCredentials(_ssUser.Text.Trim(), _ssPass.Password), _cts.Token);
            _ssPass.Clear();
            saved++;
        }
        if (!string.IsNullOrWhiteSpace(_tgdbKey.Password))
        {
            await _retroCreds.SaveTheGamesDbAsync(_tgdbKey.Password, _cts.Token);
            _tgdbKey.Clear();
            saved++;
        }
        SetStatus(saved > 0 ? "Credenciales de scrapers retro guardadas y cifradas localmente." : "Introduce usuario/contraseña de ScreenScraper o clave API de TheGamesDB.");
    }

    private async Task ClearRetroScraperCredentialsAsync()
    {
        await _retroCreds.RemoveScreenScraperAsync(_cts.Token);
        await _retroCreds.RemoveTheGamesDbAsync(_cts.Token);
        _ssUser.Clear();
        _ssPass.Clear();
        _tgdbKey.Clear();
        SetStatus("Credenciales de scrapers retro eliminadas.");
    }

    private void RefreshSaveStates()
    {
        var states = EmulatorSaveManagerService.ScanSaveStates(_profiles);
        _saveStatesGallery.Children.Clear();
        _saveStatesSummary.Text = states.Count == 0
            ? "No se encontraron save states locales en los emuladores configurados."
            : $"Encontrados {states.Count} save state(s) locales. Puedes abrir su carpeta o respaldar un archivo antes de sobrescribirlo.";

        foreach (var s in states.Take(80))
        {
            var entry = s;
            var card = new Border
            {
                Width = 264,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");

            var stack = new StackPanel();
            var thumbBox = new Border
            {
                Height = 112,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 8),
                ClipToBounds = true
            };
            thumbBox.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
            if (!string.IsNullOrWhiteSpace(entry.ThumbnailPath) && File.Exists(entry.ThumbnailPath))
            {
                try
                {
                    if (new FileInfo(entry.ThumbnailPath).Length <= 4 * 1024 * 1024)
                    {
                        using var fs = File.OpenRead(entry.ThumbnailPath);
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelWidth = 260;
                        bmp.StreamSource = fs;
                        bmp.EndInit();
                        bmp.Freeze();
                        thumbBox.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    AppDiagnosticsLog.Warning("EmulationTools", "Could not decode save state thumbnail.", ex);
                }
            }
            thumbBox.Child ??= new TextBlock
            {
                Text = entry.EmulatorKey.ToUpperInvariant(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.5
            };
            stack.Children.Add(thumbBox);

            stack.Children.Add(new TextBlock
            {
                Text = entry.FileName,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = entry.FilePath
            });
            var meta = new TextBlock
            {
                Text = $"[{entry.EmulatorKey}] · {(entry.SlotNumber is { } n ? $"Slot {n}" : "Auto")} · {entry.SizeBytes / 1024.0:N1} KB\n{entry.ModifiedAtUtc.ToLocalTime():g}",
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 8)
            };
            meta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            stack.Children.Add(meta);

            var cardActions = new WrapPanel();
            cardActions.Children.Add(MakeButton("Copia seguridad", () => BackupSingleSaveState(entry)));
            cardActions.Children.Add(MakeButton("Carpeta", () =>
            {
                var dir = Path.GetDirectoryName(entry.FilePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FilePath}\"") { UseShellExecute = true })?.Dispose();
            }));
            stack.Children.Add(cardActions);

            card.Child = stack;
            _saveStatesGallery.Children.Add(card);
        }
        SetStatus($"Encontrados {states.Count} save state(s) locales.");
    }

    private void BackupSingleSaveState(EmulatorSaveStateEntry entry)
    {
        if (!File.Exists(entry.FilePath))
        {
            SetStatus("El archivo de estado ya no existe en disco.");
            return;
        }
        var backupDir = Path.Combine(AppDataPaths.ProfileDataRoot, "SaveStateBackups", entry.EmulatorKey);
        Directory.CreateDirectory(backupDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dest = Path.Combine(backupDir, $"{stamp}_{entry.FileName}");
        File.Copy(entry.FilePath, dest, overwrite: true);
        if (!string.IsNullOrWhiteSpace(entry.ThumbnailPath) && File.Exists(entry.ThumbnailPath))
            File.Copy(entry.ThumbnailPath, dest + Path.GetExtension(entry.ThumbnailPath), overwrite: true);
        SetStatus($"Copia de seguridad creada en {dest}");
    }

    private Button MakeButton(string label, Func<Task> onClick, bool primary = false)
    {
        var btn = new Button { Content = label, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
        btn.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        btn.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(onClick, "EmulationTools", SetStatus, _cts.Token);
        return btn;
    }

    private Button MakeButton(string label, Action onClick, bool primary = false)
    {
        var btn = new Button { Content = label, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
        btn.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetStatus(string? message) => _statusText.Text = message ?? "";

    private sealed record InstallerListItem(EmulatorInstallPlan Plan)
    {
        public override string ToString() =>
            $"{Plan.DisplayName}  ·  {(Plan.CanExecutePackageManager ? $"[{Plan.Method}] {Plan.PackageId}" : $"[Web oficial] {Plan.OfficialWebsiteUrl}")}";
    }
}
