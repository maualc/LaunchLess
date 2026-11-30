using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<string, (DateTimeOffset ExpiresAt, PcGamingWikiService.Details? Details)> _epicWikiCache =
        new(StringComparer.Ordinal);
    private Expander? _desktopGameDetails;
    private string? _epicWikiTitle;
    private CancellationTokenSource? _epicWikiRequest;

    internal Func<string, CancellationToken, Task<PcGamingWikiService.Details?>> EpicWikiLookup { get; set; } =
        PcGamingWikiService.GetDetailsAsync;

    private void DesktopGameDetails_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander details || ReferenceEquals(details, _desktopGameDetails)) return;
        if (_desktopGameDetails is { } oldDetails) DetachDesktopGameDetails(oldDetails);
        _desktopGameDetails = details;
        details.IsVisibleChanged += DesktopGameDetails_IsVisibleChanged;
        _viewModel.PropertyChanged += DesktopGameDetails_PropertyChanged;
        UpdateEpicWikiDetails();
    }

    private void DesktopGameDetails_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander details || !ReferenceEquals(details, _desktopGameDetails)) return;
        DetachDesktopGameDetails(details);
        _desktopGameDetails = null;
        UpdateEpicWikiDetails();
    }

    private void DetachDesktopGameDetails(Expander details)
    {
        details.IsVisibleChanged -= DesktopGameDetails_IsVisibleChanged;
        _viewModel.PropertyChanged -= DesktopGameDetails_PropertyChanged;
    }

    private void DesktopGameDetails_ExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.Source)) UpdateEpicWikiDetails();
    }

    private void DesktopGameDetails_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        UpdateEpicWikiDetails();

    private void DesktopGameDetails_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy)
            or nameof(MainViewModel.IsLibraryHome) or nameof(MainViewModel.SelectedPageIndex))
            UpdateEpicWikiDetails();
    }

    private void UpdateEpicWikiDetails()
    {
        var title = _desktopGameDetails is { IsLoaded: true, IsVisible: true, IsExpanded: true }
            && !_viewModel.IsLibraryHome && _viewModel.SelectedPageIndex == 0
            && !_exitCancellation.IsCancellationRequested
            ? PcGamingWikiService.GetEpicTitle(_viewModel.SelectedGame, _viewModel.SelectedGameCopy) : null;
        if (title == _epicWikiTitle) return;

        _epicWikiTitle = title;
        _epicWikiRequest?.Cancel();
        _epicWikiRequest = null;
        _viewModel.SetEpicWikiDetails(null);
        if (title is null) return;
        if (_epicWikiCache.TryGetValue(title, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            _viewModel.SetEpicWikiDetails(cached.Details);
            return;
        }

        var request = _epicWikiRequest = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _ = LoadEpicWikiDetailsAsync(title, request);
    }

    private async Task LoadEpicWikiDetailsAsync(string title, CancellationTokenSource request)
    {
        try
        {
            var details = await EpicWikiLookup(title, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(request, _epicWikiRequest)) return;
            _epicWikiCache[title] = (DateTimeOffset.UtcNow.AddMinutes(details is null ? 30 : 480), details);
            _viewModel.SetEpicWikiDetails(details);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { AppDiagnosticsLog.Warning("PCGamingWiki", "Could not read Epic game details", error); }
        finally
        {
            if (ReferenceEquals(request, _epicWikiRequest)) _epicWikiRequest = null;
            request.Dispose();
        }
    }

    private void EpicWikiSource_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (_viewModel.DesktopWikiArticle is not { } source || e.Uri != source) return;
        try { Process.Start(new ProcessStartInfo(source.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("PCGamingWiki", "Could not open the source article", error); }
    }
}
