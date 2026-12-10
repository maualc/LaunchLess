using System.Collections.Specialized;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Media = System.Windows.Media;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private bool _taskbarJumpListReady;
    private bool _taskbarJumpListRefreshQueued;

    private void DesktopQuickLaunchGames_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleTaskbarJumpListRefresh();

    private void EnableTaskbarJumpListRefresh()
    {
        _taskbarJumpListReady = true;
        ScheduleTaskbarJumpListRefresh();
    }

    private void ScheduleTaskbarJumpListRefresh()
    {
        if (!_taskbarJumpListReady || _taskbarJumpListRefreshQueued || _exitCancellation.IsCancellationRequested) return;
        _taskbarJumpListRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _taskbarJumpListRefreshQueued = false;
            if (_exitCancellation.IsCancellationRequested) return;
            RefreshTaskbarJumpList();
        }));
    }

    private void AppearancePalette_Changed(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => AppearancePalette_Changed(sender, e)));
            return;
        }
        if (_taskbarJumpListReady) RefreshTrayContextMenu();
    }

    private void RefreshTaskbarJumpList()
    {
        if (!Infrastructure.AppDataPaths.IsPortable) _taskbarJumpList.Refresh(_viewModel.DesktopQuickLaunchGames);
        RefreshTrayContextMenu();
    }

    private void RefreshTrayContextMenu()
    {
        var menu = _trayContextMenu;
        if (menu is null || menu.IsDisposed) return;

        ApplyTrayContextMenuPalette(menu);

        foreach (var existingItem in menu.Items.Cast<Forms.ToolStripItem>().ToArray())
        {
            menu.Items.Remove(existingItem);
            existingItem.Dispose();
        }
        DisposeTrayContextMenuImages();

        var paused = _viewModel.GameLauncher.GetPausedLaunches();
        foreach (var launch in paused)
        {
            var item = new Forms.ToolStripMenuItem(LocalizationService.FormatKey("QuickResumeActionNamed", launch.GameTitle));
            item.Click += (_, _) => ResumeQuickGameFromDesktop(launch.LaunchId);
            menu.Items.Add(item);
        }
        if (paused.Count > 0) menu.Items.Add(new Forms.ToolStripSeparator());

        var games = _viewModel.DesktopQuickLaunchGames.Take(5).ToArray();
        foreach (var game in games)
        {
            var thumbnail = TaskbarJumpListService.CreateGameThumbnail(game, 32);
            var image = thumbnail ?? CreateTrayGamePlaceholder(game);
            _trayMenuImages.Add(image);
            var item = new Forms.ToolStripMenuItem(game.Title)
            {
                Tag = $"--jump=game:{game.Id}",
                AutoSize = false,
                Size = new Drawing.Size(300, 40),
                Padding = new Forms.Padding(4, 2, 8, 2),
                Image = image,
                ImageScaling = Forms.ToolStripItemImageScaling.SizeToFit,
                ImageAlign = Drawing.ContentAlignment.MiddleLeft,
                TextAlign = Drawing.ContentAlignment.MiddleLeft,
                TextImageRelation = Forms.TextImageRelation.ImageBeforeText,
                ForeColor = TrayPaletteColor("TextBrush", Drawing.Color.White),
                BackColor = TrayPaletteColor("SurfaceBrush", Drawing.Color.FromArgb(29, 29, 29))
            };
            item.Click += TrayJumpTask_Click;
            menu.Items.Add(item);
            if (thumbnail is null && Uri.TryCreate(game.ArtworkSource, UriKind.Absolute, out var artworkUri)
                && artworkUri.Scheme == Uri.UriSchemeHttps)
                _ = LoadTrayArtworkAsync(item, artworkUri);
        }

        if (games.Length > 0) menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(CreateTrayTask("Tiendas", "--jump=stores"));
        menu.Items.Add(CreateTrayTask("Biblioteca", "--jump=library"));
        menu.Items.Add(CreateTrayTask("Descargas", "--jump=downloads"));
        menu.Items.Add(CreateTrayTask("Sincronizar ahora", "--jump=sync"));
        menu.Items.Add(CreateTrayTask("Salir", "--jump=exit"));
    }

    private async Task LoadTrayArtworkAsync(Forms.ToolStripMenuItem item, Uri uri)
    {
        try
        {
            using var store = new Services.Metadata.MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
            var source = await store.LoadPreviewAsync(uri.AbsoluteUri, _exitCancellation.Token, allowSteamArtwork: true);
            if (item.IsDisposed || _trayContextMenu is null || _trayContextMenu.IsDisposed) return;
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            stream.Position = 0;
            using var decoded = new Drawing.Bitmap(stream);
            var image = new Drawing.Bitmap(decoded);
            _trayMenuImages.Add(image);
            item.Image = image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException
                                      or OperationCanceledException or ArgumentException or NotSupportedException
                                      or System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            // Keep the local fallback if artwork is unavailable.
        }
    }

    private Forms.ToolStripMenuItem CreateTrayTask(string title, string command)
    {
        var icon = CreateTrayTaskIcon(command);
        _trayMenuImages.Add(icon);
        var item = new Forms.ToolStripMenuItem(LocalizationService.Translate(title))
        {
            Tag = command,
            AutoSize = false,
            Size = new Drawing.Size(300, 38),
            Padding = new Forms.Padding(4, 0, 8, 0),
            Image = icon,
            ImageScaling = Forms.ToolStripItemImageScaling.SizeToFit,
            ImageAlign = Drawing.ContentAlignment.MiddleLeft,
            TextAlign = Drawing.ContentAlignment.MiddleLeft,
            TextImageRelation = Forms.TextImageRelation.ImageBeforeText,
            ForeColor = TrayPaletteColor("TextBrush", Drawing.Color.White),
            BackColor = TrayPaletteColor("SurfaceBrush", Drawing.Color.FromArgb(29, 29, 29))
        };
        item.Click += TrayJumpTask_Click;
        return item;
    }

    private Drawing.Bitmap CreateTrayTaskIcon(string command)
    {
        var iconName = command switch
        {
            "--jump=stores" => "Tiendas",
            "--jump=library" => "Biblioteca",
            "--jump=downloads" => "Descargas",
            "--jump=sync" => "Actualizar",
            _ => "Exit"
        };
        var color = TrayPaletteColor("TextBrush", Drawing.Color.White);
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(color.A, color.R, color.G, color.B));
        brush.Freeze();
        var path = Presentation.ControllerIcons.Create(iconName, 18);
        path.Stroke = brush;
        path.StrokeThickness = 1.7;
        var host = new System.Windows.Controls.Grid { Width = 32, Height = 32 };
        path.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
        path.VerticalAlignment = System.Windows.VerticalAlignment.Center;
        host.Children.Add(path);
        host.Measure(new System.Windows.Size(32, 32));
        host.Arrange(new System.Windows.Rect(0, 0, 32, 32));
        host.UpdateLayout();
        var rendered = new System.Windows.Media.Imaging.RenderTargetBitmap(32, 32, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rendered.Render(host);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rendered));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        using var decoded = new Drawing.Bitmap(stream);
        return new Drawing.Bitmap(decoded);
    }

    private Drawing.Bitmap CreateTrayGamePlaceholder(Game game)
    {
        var bitmap = new Drawing.Bitmap(32, 32, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        graphics.Clear(TrayPaletteColor("RaisedBrush", Drawing.Color.FromArgb(40, 40, 40)));
        var initials = game.Initials;
        using var fontFamily = new Drawing.FontFamily("Segoe UI");
        using var font = new Drawing.Font(fontFamily, 13, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Point);
        Forms.TextRenderer.DrawText(graphics, initials, font, new Drawing.Rectangle(1, 1, 30, 30),
            TrayPaletteColor("AccentBrush", Drawing.Color.Gainsboro),
            Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter
            | Forms.TextFormatFlags.SingleLine | Forms.TextFormatFlags.EndEllipsis);
        return bitmap;
    }

    private void ApplyTrayContextMenuPalette(Forms.ContextMenuStrip menu)
    {
        menu.BackColor = TrayPaletteColor("SurfaceBrush", Drawing.Color.FromArgb(29, 29, 29));
        menu.ForeColor = TrayPaletteColor("TextBrush", Drawing.Color.White);
        var renderer = new Forms.ToolStripProfessionalRenderer(new LaunchLessToolStripColorTable());
        renderer.RoundedEdges = false;
        menu.Renderer = renderer;
    }

    private static Drawing.Color TrayPaletteColor(string key, Drawing.Color fallback)
    {
        if (System.Windows.Application.Current?.TryFindResource(key) is Media.SolidColorBrush brush)
            return Drawing.Color.FromArgb(brush.Color.A, brush.Color.R, brush.Color.G, brush.Color.B);
        return fallback;
    }

    private void DisposeTrayContextMenuImages()
    {
        foreach (var image in _trayMenuImages) image.Dispose();
        _trayMenuImages.Clear();
    }

    private sealed class LaunchLessToolStripColorTable : Forms.ProfessionalColorTable
    {
        public LaunchLessToolStripColorTable() => UseSystemColors = false;

        public override Drawing.Color ToolStripDropDownBackground => TrayPaletteColor("SurfaceBrush", Drawing.Color.FromArgb(29, 29, 29));
        public override Drawing.Color MenuBorder => TrayPaletteColor("LineBrush", Drawing.Color.FromArgb(69, 69, 69));
        public override Drawing.Color MenuItemSelected => TrayPaletteColor("HoverBrush", Drawing.Color.FromArgb(51, 51, 51));
        public override Drawing.Color MenuItemBorder => TrayPaletteColor("AccentBrush", Drawing.Color.Gainsboro);
        public override Drawing.Color ImageMarginGradientBegin => ToolStripDropDownBackground;
        public override Drawing.Color ImageMarginGradientMiddle => ToolStripDropDownBackground;
        public override Drawing.Color ImageMarginGradientEnd => ToolStripDropDownBackground;
        public override Drawing.Color SeparatorDark => TrayPaletteColor("LineBrush", Drawing.Color.FromArgb(69, 69, 69));
        public override Drawing.Color SeparatorLight => TrayPaletteColor("SurfaceBrush", Drawing.Color.FromArgb(29, 29, 29));
        public override Drawing.Color MenuItemPressedGradientBegin => TrayPaletteColor("SelectedBrush", Drawing.Color.FromArgb(61, 61, 61));
        public override Drawing.Color MenuItemPressedGradientMiddle => TrayPaletteColor("SelectedBrush", Drawing.Color.FromArgb(61, 61, 61));
        public override Drawing.Color MenuItemPressedGradientEnd => TrayPaletteColor("SelectedBrush", Drawing.Color.FromArgb(61, 61, 61));
    }

    private async void TrayJumpTask_Click(object? sender, EventArgs e)
    {
        if (sender is Forms.ToolStripItem { Tag: string command })
            await AppDiagnosticsLog.RunSafelyAsync(() => HandleTaskbarCommandAsync(command), "Taskbar");
    }

    public async Task HandleTaskbarCommandAsync(string commandArgument)
    {
        if (!TaskbarJumpListService.TryParseCommandArgument(commandArgument, out var action, out var gameId)) return;

        if (action == "exit")
        {
            await ExitFromTrayAsync();
            return;
        }

        try
        {
            await Initialization;
            switch (action)
            {
                case "sync":
                    await _syncCoordinator.SyncNowAsync(_exitCancellation.Token);
                    break;
                case "downloads":
                    NavigateFromTaskbar(6);
                    break;
                case "library":
                    NavigateFromTaskbar(0);
                    break;
                case "stores":
                    NavigateFromTaskbar(5);
                    break;
                case "game":
                    await LaunchQuickLaunchGameAsync(gameId);
                    break;
            }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            StartupDiagnostics.ReportFailure(error);
        }
    }

    private void NavigateFromTaskbar(int page)
    {
        _controllerWindow?.Close();
        _viewModel.NavigateCommand.Execute(page);
        if (!IsVisible) Show();
        if (WindowState == System.Windows.WindowState.Minimized) WindowState = System.Windows.WindowState.Normal;
        Activate();
    }

    private async Task LaunchQuickLaunchGameAsync(long gameId)
    {
        var game = _viewModel.FindLibraryGame(gameId);
        var copy = game?.Copies
            .OrderByDescending(candidate => candidate.IsInstalled)
            .ThenByDescending(candidate => candidate.LastPlayedAtUtc)
            .FirstOrDefault();
        if (game is null || game.IsHidden || copy is null)
        {
            var message = LocalizationService.Translate("No available copy");
            _viewModel.SetStatusMessage(message);
            ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"), message);
            return;
        }

        _viewModel.SelectedGame = game;
        _viewModel.SelectedGameCopy = copy;
        await _viewModel.LaunchGameCommand.ExecuteAsync();
    }
}
