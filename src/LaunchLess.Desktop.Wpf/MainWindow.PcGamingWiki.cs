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
    private readonly Dictionary<string, (DateTimeOffset ExpiresAt, PcGamingWikiService.Details? Details)> _pcGamingWikiCache =
        new(StringComparer.Ordinal);
    private Expander? _desktopGameDetails;
    private string? _pcGamingWikiTitle;
    private CancellationTokenSource? _pcGamingWikiRequest;

    internal Func<string, CancellationToken, Task<PcGamingWikiService.Details?>> PcGamingWikiLookup { get; set; } =
        PcGamingWikiService.GetDetailsAsync;

    private void DesktopGameDetails_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander details || ReferenceEquals(details, _desktopGameDetails)) return;
        if (_desktopGameDetails is { } oldDetails) DetachDesktopGameDetails(oldDetails);
        _desktopGameDetails = details;
        details.IsVisibleChanged += DesktopGameDetails_IsVisibleChanged;
        _viewModel.PropertyChanged += DesktopGameDetails_PropertyChanged;
        UpdatePcGamingWikiDetails();
    }

    private void DesktopGameDetails_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander details || !ReferenceEquals(details, _desktopGameDetails)) return;
        DetachDesktopGameDetails(details);
        _desktopGameDetails = null;
        UpdatePcGamingWikiDetails();
    }

    private void DetachDesktopGameDetails(Expander details)
    {
        details.IsVisibleChanged -= DesktopGameDetails_IsVisibleChanged;
        _viewModel.PropertyChanged -= DesktopGameDetails_PropertyChanged;
    }

    private void DesktopGameDetails_ExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.Source)) UpdatePcGamingWikiDetails();
    }

    private void DesktopGameDetails_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        UpdatePcGamingWikiDetails();

    private void DesktopGameDetails_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy)
            or nameof(MainViewModel.IsLibraryHome) or nameof(MainViewModel.SelectedPageIndex))
            UpdatePcGamingWikiDetails();
    }

    private void UpdatePcGamingWikiDetails()
    {
        var title = _desktopGameDetails is { IsLoaded: true, IsVisible: true, IsExpanded: true }
            && !_viewModel.IsLibraryHome && _viewModel.SelectedPageIndex == 0
            && !_exitCancellation.IsCancellationRequested
            ? PcGamingWikiService.GetLookupTitle(_viewModel.SelectedGame, _viewModel.SelectedGameCopy) : null;
        if (title == _pcGamingWikiTitle) return;

        _pcGamingWikiTitle = title;
        _pcGamingWikiRequest?.Cancel();
        _pcGamingWikiRequest = null;
        _viewModel.SetPcGamingWikiDetails(null);
        if (title is null) return;
        if (_pcGamingWikiCache.TryGetValue(title, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            _viewModel.SetPcGamingWikiDetails(cached.Details);
            return;
        }

        var request = _pcGamingWikiRequest = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _ = LoadPcGamingWikiDetailsAsync(title, request);
    }

    private async Task LoadPcGamingWikiDetailsAsync(string title, CancellationTokenSource request)
    {
        try
        {
            var details = await PcGamingWikiLookup(title, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(request, _pcGamingWikiRequest)) return;
            _pcGamingWikiCache[title] = (DateTimeOffset.UtcNow.AddMinutes(details is null ? 30 : 480), details);
            _viewModel.SetPcGamingWikiDetails(details);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { AppDiagnosticsLog.Warning("PCGamingWiki", "Could not read game details", error); }
        finally
        {
            if (ReferenceEquals(request, _pcGamingWikiRequest)) _pcGamingWikiRequest = null;
            request.Dispose();
        }
    }

    private void PcGamingWikiSource_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (_viewModel.DesktopWikiArticle is not { } source || e.Uri != source) return;
        try { Process.Start(new ProcessStartInfo(source.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("PCGamingWiki", "Could not open the source article", error); }
    }
}
