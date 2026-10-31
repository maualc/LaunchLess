# Application performance review

Reviewed on 2026-10-31: desktop startup and refresh, controller navigation, library/profile queries, activity, game details, offers, and image caching.

## Measurements

Run `.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks -c Release -- --performance`.
The benchmark uses a temporary database with 1,000 local games and 20,000 finished sessions, one warm-up and five measured runs. Values below are medians on the development computer, without network requests. They describe data loading, not complete screen presentation or universal startup times.

| Operation | Before | After |
| --- | ---: | ---: |
| Controller library, total | 1,922.63 ms | 33.33 ms |
| Controller library, calling thread occupied before await | 1,922.63 ms | 0.01 ms |
| Profile query, total | 90.95 ms | 71.67 ms |

## Changes

- Schema v11 adds a covering index on session copy, state and duration. Copy playtime totals previously scanned sessions for each copy. The existing migration system backs up older databases before applying the index.
- Controller library queries, trophy loading, offer library reads, activity queries, detail metadata and achievement summaries run outside the WPF thread. Bound collections and visual controls continue updating on the WPF thread.
- Desktop refresh reads visible and hidden games in one database pass instead of two.
- Profile data reuses its completed-games query rather than executing it twice.
- Local-only game queries skip Steam manifest scanning. Steam-containing queries still scan current manifests, so installation detection is preserved.
- Controller section changes no longer immediately rebuild settings, profile or trophies a second time. Trophies no longer load the compatible library before loading the trophy library. Unchanged cached library data no longer forces another render solely because the section changed.
- Controller icon updates visit navigation and utility controls, rather than traversing the full content and browser tree.
- Image converters retain at most 256 weak cache entries, preventing path strings from accumulating indefinitely while browsing large collections.

## Validation and remaining work

The controller checks exercise actual WPF windows with fixture data, including a regression for a single trophy load per section change. Persistence checks cover migration from v10, the backup, and the combined visible/hidden read. Full checks cover library filters, achievements, offers and backup behavior.

Remote provider response time and cold WebView2 startup remain separate from these local measurements. Local image decoding still uses WPF's synchronous converter path; a future asynchronous image loader should be profiled with real artwork before changing that behavior. Large offer catalogs still resolve compatibility by scanning game copies per offer; indexing those identities is a further candidate. No production-library benchmark or physical-controller latency measurement was performed.
