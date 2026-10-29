using System.Diagnostics;
using System.Windows;
using LauncherLess.Desktop.Services.Offers;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private async void SaveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        var apiKey = IsThereAnyDealApiKeyInput.Password;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            MessageBox.Show(this, "Escribe la clave antes de guardarla.", "Clave de IsThereAnyDeal", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _offersCredentials.SaveAsync(apiKey);
            IsThereAnyDealApiKeyInput.Clear();
            _viewModel.SetIsThereAnyDealApiKeyConfigured(true);
            _viewModel.SetStatusMessage("La clave de IsThereAnyDeal se guardó cifrada para esta cuenta de Windows.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "No se pudo guardar la clave", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RemoveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _offersCredentials.RemoveAsync();
            _viewModel.SetIsThereAnyDealApiKeyConfigured(false);
            _viewModel.SetStatusMessage("Se eliminó la clave de IsThereAnyDeal.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "No se pudo eliminar la clave", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string rawUrl }
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || !IsTrustedOfferUrl(uri))
        {
            MessageBox.Show(this, "El proveedor devolvió un enlace no válido.", "Enlace de oferta", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo abrir la oferta", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task RecordManualOfferRefreshAsync(int items)
    {
        try
        {
            await _syncCoordinator.RecordManualSyncSuccessAsync("offers-refresh", "Offers", items, TimeSpan.FromHours(4), _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { }
    }

    private static bool IsTrustedOfferUrl(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost;
        return host.Equals("itad.link", StringComparison.OrdinalIgnoreCase)
            || host.Equals("isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("gamerpower.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".gamerpower.com", StringComparison.OrdinalIgnoreCase);
    }
}
