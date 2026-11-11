using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private sealed record ConsoleGalleryRequest(Game Game, GameCopy? Copy, int Generation, TextBlock Status, WrapPanel Strip);
    private sealed class ConsoleGalleryViewer
    {
        public required IReadOnlyList<GameMediaEntry> Entries { get; init; }
        public required Image Image { get; init; }
        public required TextBlock Counter { get; init; }
        public required Button Previous { get; init; }
        public required Button Next { get; init; }
        public required FrameworkElement Opener { get; init; }
        public required FrameworkElement Overlay { get; init; }
        public required MediaGalleryNavigation Navigation { get; init; }
    }

    private readonly DispatcherTimer _consoleGalleryDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly MediaGallerySelectionGate _consoleGallerySelectionGate = new();
    private ConsoleGalleryRequest? _consoleGalleryRequest;
    private long? _consoleGalleryGameId;
    private ConsoleGalleryViewer? _consoleGalleryViewer;

    private void InitializeConsoleMediaGallery() => _consoleGalleryDebounce.Tick += ConsoleGalleryDebounce_Tick;

    private void DisposeConsoleMediaGallery()
    {
        _consoleGalleryDebounce.Stop();
        _consoleGalleryDebounce.Tick -= ConsoleGalleryDebounce_Tick;
        _consoleGallerySelectionGate.Dispose();
        if (_consoleGalleryViewer is { } viewer)
        {
            viewer.Image.Source = null;
            _consoleGalleryViewer = null;
            _root.Children.Remove(viewer.Overlay);
            if (ReferenceEquals(_modal, viewer.Overlay)) _modal = null;
            _returnFocus = null;
        }
        _consoleGalleryRequest = null;
    }

    private void AddConsoleMediaGallery(StackPanel host, Game game, GameCopy? selectedCopy, int generation)
    {
        var section = new StackPanel { Margin = new Thickness(0, 2, 0, 18) };
        section.Children.Add(RawText(LocalizationService.Translate("MediaGalleryTab"), 23));
        var status = new TextBlock
        {
            Text = LocalizationService.Translate("MediaGalleryLoading"), FontSize = 15,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 10)
        };
        status.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        section.Children.Add(status);
        var thumbnails = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Left };
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var search = RawAsyncButton(LocalizationService.Translate("MediaGallerySearch"), async () =>
        {
            var copy = game.Copies.FirstOrDefault(item => item.Id == _detailPlayCopyId);
            await LoadConsoleGalleryAsync(new ConsoleGalleryRequest(game, copy, generation, status, thumbnails), MediaRequestTrigger.Manual);
        });
        search.MinHeight = 58;
        search.Margin = new Thickness(0, 0, 8, 8);
        actions.Children.Add(search);
        var openDesktop = RawAsyncButton(LocalizationService.Translate("MediaGalleryAddFiles"), async () =>
        {
            var picker = new OpenFileDialog
            {
                Title = LocalizationService.Translate("MediaGalleryAddFiles"),
                Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
                Multiselect = true,
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true || _consoleGalleryRequest is not { } current) return;
            await AddConsoleGalleryFilesAsync(current, picker.FileNames);
        });
        openDesktop.MinHeight = 58;
        openDesktop.Margin = new Thickness(0, 0, 8, 8);
        AutomationProperties.SetHelpText(openDesktop, LocalizationService.Translate("MediaGalleryAddFiles"));
        actions.Children.Add(openDesktop);
        section.Children.Add(actions);
        section.Children.Add(thumbnails);
        host.Children.Add(section);
        _consoleGalleryGameId = game.Id;
        ScheduleConsoleGalleryLoad(new ConsoleGalleryRequest(game, selectedCopy, generation, status, thumbnails));
    }

    private void RefreshConsoleMediaGalleryForCopy(Game game, GameCopy copy, int generation)
    {
        if (_consoleGalleryGameId != game.Id || _consoleGalleryRequest is not { } current
            || current.Generation != generation || _consoleGalleryViewer is not null) return;
        ScheduleConsoleGalleryLoad(current with { Copy = copy });
    }

    private void ScheduleConsoleGalleryLoad(ConsoleGalleryRequest request)
    {
        _consoleGalleryDebounce.Stop();
        _consoleGallerySelectionGate.Cancel();
        _consoleGalleryRequest = request;
        request.Strip.Children.Clear();
        request.Status.Text = LocalizationService.Translate("MediaGalleryLoading");
        _consoleGalleryDebounce.Start();
    }

    private async void ConsoleGalleryDebounce_Tick(object? sender, EventArgs e)
    {
        _consoleGalleryDebounce.Stop();
        if (_consoleGalleryRequest is { } request)
            await LoadConsoleGalleryAsync(request, MediaRequestTrigger.Selection);
    }

    private async Task LoadConsoleGalleryAsync(ConsoleGalleryRequest request, MediaRequestTrigger trigger)
    {
        var service = _mediaGalleryService;
        if (service is null || !IsCurrentConsoleGallery(request)) return;
        var cancellation = BeginConsoleGalleryRequest(request.Game.Id);
        request.Status.Text = LocalizationService.Translate("MediaGalleryLoading");
        try
        {
            var cached = await service.GetCachedAsync(request.Game.Id, cancellation);
            if (!IsCurrentConsoleGallery(request, cancellation)) return;
            await RenderConsoleGalleryAsync(request, cached, cancellation);

            if (trigger == MediaRequestTrigger.Selection)
            {
                var settings = await _vm.MediaPolicy.LoadAsync(cancellation);
                if (!IsCurrentConsoleGallery(request, cancellation) || settings.Images.NetworkMode != MediaNetworkMode.OnSelection) return;
            }

            var result = await service.LoadAsync(request.Game, request.Copy, trigger, cancellation);
            if (!IsCurrentConsoleGallery(request, cancellation)) return;
            await RenderConsoleGalleryAsync(request, result, cancellation);
        }
        catch (MediaPolicyDeniedException)
        {
            if (IsCurrentConsoleGallery(request, cancellation))
                request.Status.Text = LocalizationService.Translate("MediaGalleryNetworkRestricted");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrentConsoleGallery(request, cancellation))
                request.Status.Text = LocalizationService.Translate("MediaGalleryError");
        }
        finally { EndConsoleGalleryRequest(cancellation); }
    }

    private async Task AddConsoleGalleryFilesAsync(ConsoleGalleryRequest request, IReadOnlyList<string> paths)
    {
        var service = _mediaGalleryService;
        if (service is null || paths.Count == 0 || !IsCurrentConsoleGallery(request)) return;
        var cancellation = BeginConsoleGalleryRequest(request.Game.Id);
        request.Status.Text = LocalizationService.Translate("MediaGalleryLoading");
        request.Strip.Children.Clear();
        try
        {
            var result = await service.AddLocalFilesAsync(request.Game.Id, paths, cancellation);
            if (!IsCurrentConsoleGallery(request, cancellation)) return;
            await RenderConsoleGalleryAsync(request, result, cancellation);
            if (IsCurrentConsoleGallery(request, cancellation))
                request.Status.Text = LocalizationService.Translate("MediaGalleryManualAdded");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrentConsoleGallery(request, cancellation))
                request.Status.Text = LocalizationService.Translate("MediaGalleryError");
        }
        finally { EndConsoleGalleryRequest(cancellation); }
    }

    private CancellationToken BeginConsoleGalleryRequest(long gameId) => _consoleGallerySelectionGate.Begin(gameId, _discoveryCancellation.Token);

    private void EndConsoleGalleryRequest(CancellationToken cancellation) => _consoleGallerySelectionGate.Complete(cancellation);

    private bool IsCurrentConsoleGallery(ConsoleGalleryRequest request, CancellationToken cancellationToken = default) =>
        !_closed && !cancellationToken.IsCancellationRequested
        && (!cancellationToken.CanBeCanceled || _consoleGallerySelectionGate.IsCurrent(request.Game.Id, cancellationToken))
        && _detail?.Id == request.Game.Id
        && _consoleGalleryGameId == request.Game.Id && _detailsRenderGeneration == request.Generation
        && ReferenceEquals(_consoleGalleryRequest?.Status, request.Status);

    private async Task RenderConsoleGalleryAsync(ConsoleGalleryRequest request, MediaGalleryLoadResult result, CancellationToken cancellationToken)
    {
        var service = _mediaGalleryService;
        if (service is null || !IsCurrentConsoleGallery(request, cancellationToken)) return;
        request.Strip.Children.Clear();
        var visible = new List<GameMediaEntry>();
        var thumbs = new List<BitmapSource>();
        foreach (var entry in result.Entries)
        {
            if (entry.Asset.Availability != MediaAvailability.LocalReady || string.IsNullOrWhiteSpace(entry.Asset.LocalPath)
                || !File.Exists(entry.Asset.LocalPath)) continue;
            try
            {
                var path = await service.GetThumbnailPathAsync(entry.Asset, 320, cancellationToken);
                if (!IsCurrentConsoleGallery(request, cancellationToken)) return;
                var bitmap = LoadConsoleGalleryBitmap(path, 320);
                if (bitmap is null) continue;
                visible.Add(entry);
                thumbs.Add(bitmap);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }
        if (!IsCurrentConsoleGallery(request, cancellationToken)) return;
        for (var index = 0; index < visible.Count; index++)
        {
            var image = new Image { Source = thumbs[index], Stretch = Stretch.UniformToFill, Width = 196, Height = 112 };
            var capturedIndex = index;
            Button? button = null;
            button = Button(string.Empty, () =>
            {
                if (button is not null) OpenConsoleGalleryViewer(visible, capturedIndex, button);
            }, translate: false);
            button.Content = new Border { Child = image, Width = 196, Height = 112, CornerRadius = new CornerRadius(4), ClipToBounds = true,
                BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)) };
            button.MinWidth = 204;
            button.Width = 204;
            button.MinHeight = 120;
            button.Height = 120;
            button.Margin = new Thickness(0, 0, 10, 10);
            AutomationProperties.SetName(button, LocalizationService.FormatKey("MediaGalleryCounter", index + 1, visible.Count));
            request.Strip.Children.Add(button);
        }
        request.Status.Text = FormatConsoleGalleryStatus(result.State, visible.Count);
    }

    private static string FormatConsoleGalleryStatus(MediaGalleryLoadState state, int count) => state switch
    {
        MediaGalleryLoadState.Ready when count > 0 => LocalizationService.FormatKey("MediaGalleryReady", count),
        MediaGalleryLoadState.Ready or MediaGalleryLoadState.Empty => LocalizationService.Translate("MediaGalleryEmpty"),
        MediaGalleryLoadState.NoConfirmedSource => LocalizationService.Translate("MediaGalleryNoIdentity"),
        MediaGalleryLoadState.NetworkRestricted => LocalizationService.Translate("MediaGalleryNetworkRestricted"),
        _ => LocalizationService.Translate("MediaGalleryError")
    };

    private static BitmapSource? LoadConsoleGalleryBitmap(string path, int decodeWidth)
    {
        if (!File.Exists(path)) return null;
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; bitmap.DecodePixelWidth = decodeWidth;
        bitmap.UriSource = new Uri(path, UriKind.Absolute); bitmap.EndInit(); bitmap.Freeze();
        return bitmap;
    }

    private void OpenConsoleGalleryViewer(IReadOnlyList<GameMediaEntry> entries, int index, FrameworkElement opener)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (entries.Count == 0 || index < 0 || index >= entries.Count || !opener.IsDescendantOf(_root)) return;
        Dismiss();
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var close = Button(LocalizationService.Translate("MediaGalleryClose"), CloseConsoleGalleryViewer, translate: false);
        close.MinHeight = 60;
        close.Margin = new Thickness(10, 0, 0, 8);
        DockPanel.SetDock(close, Dock.Right); heading.Children.Add(close);
        var counter = RawText(string.Empty, 20);
        counter.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(counter);
        layout.Children.Add(heading);
        var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetRow(image, 1); layout.Children.Add(image);
        var controls = new Grid();
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var previous = Button(LocalizationService.Translate("MediaGalleryPrevious"), () => MoveConsoleGalleryViewer(-1), translate: false);
        var next = Button(LocalizationService.Translate("MediaGalleryNext"), () => MoveConsoleGalleryViewer(1), translate: false);
        previous.MinHeight = 60; next.MinHeight = 60;
        previous.Margin = new Thickness(10, 0, 10, 8); next.Margin = new Thickness(10, 0, 10, 8);
        controls.Children.Add(previous); Grid.SetColumn(next, 2); controls.Children.Add(next);
        Grid.SetRow(controls, 2); layout.Children.Add(controls);
        var overlay = new Border { Padding = new Thickness(26), Margin = new Thickness(0), Child = layout };
        overlay.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _returnFocus = opener; _modal = overlay; _consoleGalleryGameId = _detail?.Id;
        _root.Children.Add(overlay); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(overlay, KeyboardNavigationMode.Cycle);
        var viewer = new ConsoleGalleryViewer { Entries = entries, Navigation = new MediaGalleryNavigation(entries.Count, index), Image = image, Counter = counter,
            Previous = previous, Next = next, Opener = opener, Overlay = overlay };
        _consoleGalleryViewer = viewer;
        ShowConsoleGalleryViewerImage(viewer);
        close.Focus();
        ScheduleAccessibilityAppearance();
    }

    private void ShowConsoleGalleryViewerImage(ConsoleGalleryViewer viewer)
    {
        viewer.Image.Source = null;
        var entry = viewer.Entries[viewer.Navigation.Index];
        viewer.Counter.Text = LocalizationService.FormatKey("MediaGalleryCounter", viewer.Navigation.Index + 1, viewer.Entries.Count);
        viewer.Previous.IsEnabled = viewer.Navigation.CanMovePrevious;
        viewer.Next.IsEnabled = viewer.Navigation.CanMoveNext;
        var path = entry.Asset.LocalPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            viewer.Counter.Text = LocalizationService.Translate("MediaGalleryUnavailable");
            return;
        }
        try { viewer.Image.Source = LoadConsoleGalleryBitmap(path, Math.Clamp((int)Width, 1280, 3200)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        { viewer.Counter.Text = LocalizationService.Translate("MediaGalleryUnavailable"); }
    }

    private void MoveConsoleGalleryViewer(int amount)
    {
        if (_consoleGalleryViewer is not { } viewer) return;
        var moved = amount < 0 ? viewer.Navigation.MovePrevious() : viewer.Navigation.MoveNext();
        if (!moved) return;
        ShowConsoleGalleryViewerImage(viewer);
    }

    private void CloseConsoleGalleryViewer()
    {
        if (_consoleGalleryViewer is not { } viewer) return;
        viewer.Image.Source = null;
        _consoleGalleryViewer = null;
        if (ReferenceEquals(_modal, viewer.Overlay)) Dismiss();
    }

    private bool HandleConsoleMediaViewerKey(KeyEventArgs e)
    {
        if (_consoleGalleryViewer is not { } viewer) return false;
        if (e.Key is Key.Escape or Key.Back) CloseConsoleGalleryViewer();
        else if (e.Key == Key.Left) MoveConsoleGalleryViewer(-1);
        else if (e.Key == Key.Right) MoveConsoleGalleryViewer(1);
        e.Handled = true;
        return true;
    }

    private bool HandleConsoleMediaViewerAction(ControllerAction action)
    {
        if (_consoleGalleryViewer is null) return false;
        if (action == ControllerAction.Back) CloseConsoleGalleryViewer();
        else if (action is ControllerAction.Left or ControllerAction.Previous) MoveConsoleGalleryViewer(-1);
        else if (action is ControllerAction.Right or ControllerAction.Next) MoveConsoleGalleryViewer(1);
        else if (action == ControllerAction.Confirm && System.Windows.Input.Keyboard.FocusedElement is Button button)
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        return true;
    }
}
