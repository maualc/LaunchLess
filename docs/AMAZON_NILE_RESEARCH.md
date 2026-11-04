# Amazon Games and Nile: integration research

Research baseline: Nile v1.2.0, upstream commit `1ed408ab51709e294034be7b1662288da840ff7f`.

- Upstream: https://github.com/imLinguin/nile/tree/v1.2.0
- Windows x64 release asset: `nile_windows_x86_64.exe`; SHA-256 `6531790c59f78cea4a8743bf0582d5afda7fb887f5c143391d7339ad0f42ab88`. The downloaded research copy matched the digest in GitHub release metadata and its `--help` ran successfully. It has not been bundled.
- License: GPL-3.0; examine bundled binary dependencies and provide corresponding source before distribution.
- Upstream advertises Amazon sign-in, downloads and launch. Its CLI source contains authentication, library, install, update-list, launch and uninstall handlers. These are implementation references, not proof of successful operation on this machine or of any account's entitlements.
- Online titles requiring FuelPump are explicitly identified by upstream as potentially unsupported.
- Nile registration takes an authorization code, client identifier, verifier and device serial; these are sensitive. A candidate authorization must be bound to the intended account and verified with a complete library before activation. Never write these values to logs or process command lines without reviewing how they are exposed.
- The v1.2.0 executable's `register --help` exposes those values as command-line arguments. An adapter must avoid passing authorization secrets in visible command-line arguments, for example by verifying an upstream-supported protected handoff or implementing a reviewed alternative. A normal process invocation with those flags is not acceptable.
- The executable exposes `library list --json`, `library sync`, `install`, `update`, `verify`, `list-updates`, `launch` and `uninstall`. `uninstall` explicitly deletes files listed by its manifest; it needs the same ownership and path safeguards as existing managed uninstalls.
- The existing LauncherLess engine runner and queue assume exactly Legendary or gogdl. Adding a third engine requires explicit backend routing, separate profile handling, safe identity checks and migrations for the store constraints; falling through to gogdl is incorrect.
- Hours, achievements, library completeness, account switching, cancellation, update and uninstall behavior have not been validated against a real Amazon account. Keep Amazon unavailable until the adapter and real-account checks pass.
