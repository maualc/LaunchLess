# Achievement validation — 28 October 2026

## Steam diagnosis

The saved Web API key is accepted. Read-only live diagnostics returned HTTP 200 for profile summaries, the owned-game library (42 games) and an achievement schema. The general profile visibility is public. The player-achievement endpoint returned HTTP 403 with JSON explicitly reporting that the profile is not public. General profile visibility and game-details visibility are different settings; the evidence does not justify asking the user to replace an otherwise working key.

The client now accepts only the specific `playerstats.success=false` failure shape on HTTP 400/403 from the player-achievement operation. It preserves the available catalog and previous progress, and distinguishes an explicitly private profile from unavailable statistics. An HTML access rejection remains an error. The UI provides an official privacy-settings link; changing privacy remains the user's decision.

After the user made game details public, the live check succeeded: ten games sampled from the current owned-game library, nine complete progress snapshots, 505 achievement definitions and 179 unlocks. The remaining game exposes no compatible achievement catalog. The Steam access issue is resolved for this account. No privacy setting was changed programmatically and no API key, account ID or raw authenticated response is included in this report.

## Epic expanded sample

All 406 distinct Epic scopes already present in the local library were queried for the connected account:

- 205 returned complete achievement catalogs.
- 19 returned complete player progress, covering 1,127 definitions and 196 unlocked achievements.
- 186 returned a catalog without exposed player progress; 201 exposed no catalog.
- No protocol errors remained after treating a null player-record collection as progress not exposed.
- The API returned zero official awards, including zero platinum awards, for this sample.

No actual platinum import can be claimed from these results. Absence of an exposed award is not proof that an award does not exist, particularly where player progress is unavailable. The user clarified that the requirement is to import achievements and awards returned by the provider, and did not identify an earned platinum for comparison. That comparison is therefore not a prerequisite for importing available data; zero returned awards remains zero, with no inferred platinum.

Separate synthetic tests exercise an official `PLATINUM` payload, its set and timestamp, repeated persistence, multiple artifacts sharing the catalog, and XP deduplication. These tests are not a substitute for a real earned award. Steam confirmed-private and unavailable-statistics responses, rejected HTML credentials and Epic null records also have regression coverage.

## Completed local import

At the user's request, the available data was imported into the local library after a consistent SQLite backup. The maintenance command does not run the startup recovery routine while the desktop app is open, so it does not interrupt running play sessions. Each catalog uses the normal transactional store and account-specific queue.

The final pass covered 472 distinct Steam/Epic scopes: 255 reused recent data, 16 were classified as having no compatible achievements, and 201 exposed no catalog/progress. There were zero failed items. The saved profile contains 494 unlocked achievements out of 4,129 definitions with complete progress, one game at 100%, 3,970 Epic achievement XP and zero official platinum awards. A prior pass's three Steam edge cases were resolved by honoring complete schemas without achievements and avoiding the unnecessary player request.

No achievements or awards were inferred for unavailable scopes. Artwork downloads are not part of this maintenance import; the regular in-app synchronization can populate the icon cache. The open desktop window can reload the imported data with Actualizar.

## Reproducing checks

Use the bundled SDK and `tests/LauncherLess.Checks`:

- Default execution: deterministic regression (115 checks).
- `-- --steam-access`: sanitized endpoint and privacy diagnosis.
- `-- --steam-achievements-live`: bounded sample from the account's current owned-game library; stops when privacy is explicitly confirmed.
- `-- --import-achievements`: explicit maintenance import into the local library with a consistent SQLite backup first; does not run as part of the default checks and refuses an already-running achievement queue.
- `-- --achievement-live`: up to 60 Epic scopes and a bounded Steam sample.
- `-- --achievement-live --all`: up to 500 imported Epic scopes, with progress every ten and an explicit flag if the complete local sample was covered.

Live reports are generated under `artifacts/` and excluded from version control. The diagnostic commands read remote data; token renewal, when needed, uses the existing local Epic session store. They do not overwrite the user's local achievement history.

The corrected build is `0.7.0-dev.6`. Steam live unlocks are now verified. Epic imports exposed achievements and official awards without requiring the account to own a platinum. Synthetic coverage of awards remains explicitly separate from the real-account sample. Games whose complete Steam schema exposes no achievements no longer trigger a player-stat request; observed empty-success responses and an unnecessary HTTP 500 on such titles are avoided.
