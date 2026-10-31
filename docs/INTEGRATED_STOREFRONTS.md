# Integrated storefronts

LauncherLess includes Steam, Epic Games and GOG web stores on desktop and in controller mode. Epic and GOG games can also be installed and updated through LauncherLess; Steam downloads and installations continue to use the official client.

## Behavior

Open **Tiendas**, select a store and use its original website. Official Steam/Epic/GOG offer URLs open the corresponding product here. Intermediaries and additional shops retain external-browser routing. **Abrir fuera** opens the current HTTPS URL in the system browser, whose cookies are independent of WebView2.

## Native game downloads

The **Descargas** section manages native Epic and GOG installs with Legendary and gogdl. It keeps a persistent queue, supports pause/resume/cancel/retry, updates and repairs, and checks available space before starting. Epic uses the validated Epic account session; GOG uses a separate sign-in flow. GOG redistributables declared by a game are installed during setup. Some older GOG titles that require Galaxy-specific setup scripts or temporary installers may still need the official client. Steam remains managed by Steam.

The same `StorefrontBrowserView` instance moves between the desktop and controller shells. Each store retains its main page and up to four popup windows while LauncherLess is running. Switching presentation therefore retains page history, carts and popup state. No purchase or callback URL is restored from disk: after restart the store opens its home page with the persistent web profile.

Controller input reuses the browser's native keyboard-input implementation through `WebViewInput`. Left stick moves the virtual pointer without moving Windows' cursor; right stick scrolls; A clicks; X switches page/toolbar input; Y opens the keyboard; triggers switch stores. B closes the keyboard, then the top popup, then traverses history, and finally focuses the store selector. Account actions are native controls and can be reached with the controller. LB/RB still move through application sections.

## Accounts and persistence

`StorefrontSessionManager` owns the environment/profile mapping and per-provider synchronization gate. It adopts the saved Steam profile, Epic's existing `sign-in` profile and GOG's legacy default profile without copying Chromium databases. The association, account identity and cookie fingerprint use versioned DPAPI-protected preferences. Existing backup redaction excludes these `protected` preferences; browser directories are not backup inputs.

Sign in on the official website, press **Conectar / validar sesión**, review the verified account and press **Activar esta cuenta**. Steam verifies its library token and separately verifies Steam Community identity before capturing achievement cookies; failure to verify Community does not invalidate an otherwise verified library. Epic uses the existing authorization-code exchange, identity validation and paginated inventory. GOG reuses the existing cookie-backed account/inventory reader. Validation never treats a website label alone as verified ownership.

Authentication-cookie changes are checked after navigation and every 15 seconds while the surface is visible. A changed or expired web session suspends synchronization for that provider, including background library/achievement jobs and manual achievement requests. The suspension survives restart. This is deliberately conservative: a rotated cookie can require validation even if the user stayed on the same account. It is not a claim that the account was identified from cookies alone.

**Cambiar cuenta** creates a provisional profile. Validation and cancellation of that provisional profile do not replace or suspend the previous connection. Activation waits for the synchronization maintenance gate. Connector credential and active-account state is captured so an activation/import failure can restore the previous connection. Already committed library observations remain account/history data; restoration does not delete games or sessions. After successful activation, the profile mapping is published and the old profile is cleared and retired after its views release it. Legacy default profile roots are never recursively removed because they may contain newer account profiles.

Disconnecting clears connector access and the shared web profile while retaining the library. Credentials imported through Steam's advanced API-key fields or Epic's code dialog do not synthesize a website login. Epic code access imports its validated inventory and requires the matching web session to be validated before subsequent unified synchronization.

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

The storefront suite uses disposable SQLite databases, unique disposable browser profiles and intercepted local HTML. It checks destination routing and impostor domains, profile-path bounds, DPAPI persistence, suspension across restart, connection restoration, Steam library/Community validation with synthetic identity, changed authentication cookies, actual WebView2 popup/opener behavior, presentation transfer without recreating the page, virtual-keyboard/back behavior and rejection of local-file navigation. Visual captures under `artifacts/storefront-ui` cover desktop/controller sizes and light/dark application chrome. The fixture's web styling represents a test page, not a modification of store websites.

Live validation remains required for each store's current sign-in/MFA and federated providers, real session expiry, free-game checkout, payment providers and return flows. No account was connected, real free game claimed or purchase charged by these tests. A real paid transaction must be initiated by the user. Record embedded success versus required external-browser fallback separately for each provider.
