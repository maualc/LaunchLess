# Amazon Games and Nile integration

## Verified provider behavior

The connector uses Nile v1.2.0, pinned to upstream commit `1ed408ab51709e294034be7b1662288da840ff7f` ([upstream source](https://github.com/imLinguin/nile/tree/v1.2.0)). Nile implements Amazon device authorization, library sync, installation, update, verification, launch and uninstall. Its GPL-3.0 license, unmodified upstream source and the LauncherLess patched source are included with the application.

Amazon sign-in runs in an isolated in-app WebView profile. The authorization response is exchanged directly over HTTPS, the returned account and device identity are checked, and the candidate session is DPAPI protected. The app verifies a complete Nile library sync before storing the account, library and session together. A failed reconnect leaves the previous account and library intact. Each sync checks that the account profile has not changed while it was running.

The user completed real Amazon sign-in and library validation using the bundled hardened Nile executable. Nile returned a complete, explicitly empty library, which the user confirmed is expected. This validates the login, identity, session format, sync and empty-library path. It does not validate game entitlement or a real game download because the account has no games.

## Implemented capabilities

- Import and repeatably sync Amazon account games, preserve other stores and local library organization, and restore retired imports on explicit reconnection.
- Install, update and verify games through Nile, with progress, pause/resume and cancellation handled by the existing download queue. A Nile exit code of zero is not accepted as success if its output reports an error or its installed catalog does not confirm the exact product and selected path.
- Launch managed Nile installations only when their receipt, product, path and current Amazon account match.
- Uninstall only the receipted game folder after checking the Nile account and installed catalog. Remove the matching Nile catalog entry while keeping the library item and play history.
- Exclude achievements and remote playtime as unsupported by the verified data source. Locally observed play sessions remain local.
- Harden Nile against traversal and Windows reparse points in manifest targets and temporary download files, failed HTTP responses, checksum failures, incomplete worker tasks, and repeated or malformed entitlement pages.

The download workflow has offline end-to-end coverage with a fake engine for install, update, repair, launch, cancellation, reported engine failures, receipts and safe uninstall. **Real installation, update, launch and uninstall still require an account with an Amazon game entitlement.** Some Amazon titles that require FuelPump may not work with Nile; check upstream support for the title before treating it as available.

## Bundled engine and rebuild

The bundled Windows x64 executable is built from Nile v1.2.0 with `packaging/nile/harden_nile.py`. Its SHA-256 and source archives are listed in `src/LauncherLess.Desktop/engines/THIRD_PARTY.md`. The updater and install manager use an isolated, restricted temporary profile; the active account profile is encrypted with Windows DPAPI and committed only after verification.

See `packaging/nile/README.md` for pinned build tools and offline hardening tests. Passing those tests does not substitute for a real game install test.
