using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    public async Task OpenStorefrontAsync(string provider, Uri? destination = null, bool signIn = false)
    {
        if (_storefrontView is null) return;
        // Select the screen directly; Go's default Steam load must not race a requested product URL.
        DismissAllModals();
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (_screen == "Navegador") ReleaseControllerBrowser();
        if (_screen == "Ofertas") SuspendControllerStorePreview();
        if (_screen == SurpriseScreen) CancelSurpriseSpin();
        _screen = "Tiendas"; _detail = null; _storeExpiry.Stop(); Render();
        _storefrontView.ActivatePresentation();
        await _storefrontView.OpenAsync(provider, destination, signIn);
    }

    private void FocusStorefrontNavigation() => FocusCurrentSection();
    private void StorefrontSampled(ControllerSample sample)
    {
        if (_screen == "Tiendas" && _modal is null && !_closed) _storefrontView?.HandleSample(sample);
    }
}
