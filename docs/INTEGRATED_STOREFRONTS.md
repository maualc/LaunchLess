# Integrated storefronts

LauncherLess includes Steam, Epic Games and GOG web stores on desktop and in controller mode. Epic and GOG games can also be installed and updated through LauncherLess; Steam downloads and installations continue to use the official client.

## Behavior

Open **Tiendas**, select a store and use its original website. Official Steam/Epic/GOG offer URLs open the corresponding product here. Intermediaries and additional shops retain external-browser routing. **Abrir fuera** opens the current HTTPS URL in the system browser, whose cookies are independent of WebView2.

## Native game downloads

The **Descargas** section manages native Epic and GOG installs with Legendary and gogdl. It keeps a persistent queue, supports pause/resume/cancel/retry, updates and repairs, and checks available space before starting. Epic uses the validated Epic account session; GOG uses a separate sign-in flow. GOG redistributables declared by a game are installed during setup. Some older GOG titles that require Galaxy-specific setup scripts or temporary installers may still need the official client. Steam remains managed by Steam.

The same `StorefrontBrowserView` instance moves between the desktop and controller shells. Each store retains its main page and up to four popup windows while LauncherLess is running. Switching presentation therefore retains page history, carts and popup state. No purchase or callback URL is restored from disk: after restart the store opens its home page with the persistent web profile.

Controller input reuses the browser's native keyboard-input implementation through `WebViewInput`. Left stick moves the virtual pointer without moving Windows' cursor; right stick scrolls; A clicks; X switches page/toolbar input; Y opens the keyboard; triggers switch stores. B closes the keyboard, then the top popup, then traverses history, and finally focuses the store selector. LB/RB still move through application sections.

## Accounts and persistence

`StorefrontSessionManager` retains the environment/profile mapping for shopping. It adopts existing saved profiles without copying Chromium databases. Existing encrypted mappings remain readable, but old verification flags no longer gate synchronization. Browser directories are not backup inputs.

**Tiendas** has navigation controls and the original websites only. It does not validate account ownership, activate connectors, disconnect library accounts or synchronize games. Store login/logout and cookie rotation affect browsing only. Saved shopping sessions remain available after restarting.

Connect Steam, Epic and GOG from **Conexiones**. Each opens a separate authentication dialog. Steam verifies the library token and separately checks Steam Community before capturing achievement cookies. Epic exchanges its authorization code, verifies identity and reads the paginated inventory. GOG reads the account inventory from its official signed-in page. Library profiles are separate from shopping: Steam uses an isolated candidate profile; Epic and GOG use `library-sign-in` profiles. Connector activation waits for synchronization maintenance and restores the previous credentials/account if activation fails.

Federated `window.open` requests use a popup on the authentication environment, preserving the opener. Same-window federated redirects open a separate window and resume in the parent when the provider returns. Official Epic pages in either parent or popup can complete code capture. Google requires an external user agent: Epic opens its full authorization flow in the system browser and asks the user to paste the resulting `authorizationCode` locally. This return is manual, not automatic. GOG's library dialog explains that Google requires an external browser and offers the official GOG email/password route instead; external GOG library import is not implemented.

Disconnecting in **Conexiones** clears connector access while retaining the library, history and shopping profile. Steam API-key and Epic code connections can synchronize immediately without validating a store page.

## Web boundaries and recovery

Browsing accepts HTTPS without embedded credentials or non-default ports. Identity and token capture is restricted to the existing official-provider authentication paths. External payment and identity pages run as web content without a native command or credential bridge. The only page message understood by the host is a bounded editable-field boolean used to show the controller keyboard.

`NewWindowRequested` creates a fresh WebView2 core on the opener's environment and supplies it through `NewWindow` after an asynchronous deferral. It does not replace window creation with a `Navigate` call, so opener communication and popup form state remain available. Empty popup documents are permitted for the initial `window.open` document; subsequent top-level navigation must satisfy the HTTPS policy.

Device permissions, browser-initiated downloads, developer tools, password autosave and general autofill are disabled in store views. Popup, navigation and process failures expose recovery controls. **Inicio** reconstructs a failed view at the store home; recovery never automatically replays the last payment request. Normal user-requested reload remains available. Runtime failures and store-specific restrictions may require opening the system browser; session transfer to that browser is not promised.

## Validation

```powershell
dotnet build tests/LauncherLess.Checks/LauncherLess.Checks.csproj --configuration Release
dotnet run --project tests/LauncherLess.Checks --configuration Release --no-build
dotnet run --project tests/LauncherLess.Checks --configuration Release --no-build -- --offers
dotnet run --project tests/LauncherLess.Checks --configuration Release --no-build -- --controller
dotnet run --project tests/LauncherLess.Checks --configuration Release --no-build -- --browser-runtime
dotnet run --project tests/LauncherLess.Checks --configuration Release --no-build -- --storefronts
```

The storefront suite uses disposable SQLite databases, unique disposable browser profiles and intercepted local HTML. It checks destination routing and impostor domains, profile-path bounds, DPAPI profile persistence, connection restoration, Steam library/Community validation with synthetic identity, shopping account changes without replacing library connections, actual WebView2 popup/opener behavior, presentation transfer without recreating the page, virtual-keyboard/back behavior and rejection of local-file navigation. Visual captures under `artifacts/storefront-ui` cover desktop/controller sizes and light/dark application chrome. The fixture's web styling represents a test page, not a modification of store websites.

Live validation remains required for each store's current sign-in/MFA and federated providers, real session expiry, free-game checkout, payment providers and return flows. No account was connected, real free game claimed or purchase charged by these tests. A real paid transaction must be initiated by the user. Record embedded success versus required external-browser fallback separately for each provider.
