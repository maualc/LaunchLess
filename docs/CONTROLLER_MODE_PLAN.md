# Fullscreen controller mode

Status: implemented in 0.10.1, with physical-controller acceptance still pending. Visual direction: PS5-inspired horizontal recent games and selected-game background, with Steam Big Picture-style controller navigation. This is a separate presentation of the existing local library.

## Confirmed controller compatibility

Only copies with confirmed controller support appear, including Home, library, search and saved filters. Both full and partial support are included by default; users can restrict the view to full support. Partial support is preserved as such because storefront login/setup can require keyboard input even when the game is playable with a controller. Unsupported and unknown copies remain excluded.

Steam store categories and Epic store feature tags supply support during synchronization. Controller mode also performs a bounded background discovery pass for missing Steam/Epic metadata, using the existing Epic session manager, at most two concurrent requests, a 45-second window and a six-hour retry cooldown. A small publisher-verified catalogue supplies evidence for exact Epic identities of Fortnite, Rocket League and GTA V editions, without waiting for another full library synchronization. Its sources live beside the matching rules in `VerifiedControllerCatalog`; title similarity or a shared sandbox cannot enable other products such as Unreal Editor. Manual overrides take priority. Grouped games expose only eligible copies.

Home uses compact square cover artwork, vector navigation icons and a selected-game backdrop with a contrast scrim. It falls back to compatible games when recent-session dates are unavailable, rather than reporting a falsely empty library. Desktop and controller filters share the same inclusion defaults.

## Delivery evidence and limits

- `--controller` runs 26 deterministic/native checks: compatibility, publisher evidence, Epic feature parsing and persistence, account/copy validation, manual priority, preset persistence, deleted collections, corrupt data, foreground gating, held actions, SDL initialization, icon navigation, empty-recents fallback and a WPF library containing 1,001 synthetic compatible games. Native renders are local ignored artifacts under `artifacts/controller-ui/`. The explicit `--controller-library` diagnostic reads the existing library without initializing or modifying it; the current sample recognizes Fortnite, Rocket League and both GTA V editions.
- The library materializes twelve covers per page, with controller-accessible paging, rather than keeping the whole grid realized. Home is a horizontally scrollable recent row. The input backend uses SDL3 3.2.30 Windows x64; its license ships beside the executable. Binary SHA-256: `B110BB37842216818FFE49F35CDF72D68BB5D0F26CA5FD963DBF5C7C3E6BCDD9`.
- Release compilation passes. The general regression suite fails at the existing Epic assertion `401 renueva una vez y repite inventario`; the same failure was reproduced against an isolated archive of the preceding HEAD.
- Actual Xbox/DualSense/DualShock USB/Bluetooth operation, TV-distance readability, ultrawide/4K and all DPI combinations remain physical acceptance work. SDL initialization and simulated inputs do not establish that hardware coverage.

## Experience

- Enter from a fullscreen button in the desktop header, Settings or F11. Offer an explicit start-in-controller-mode preference and a dedicated exit-to-desktop action. Remember the selected display and restore desktop window bounds, state and chrome when leaving. If the display disappears, use an available display.
- Home has a horizontal recent-games row, selected-game artwork, title, source, installed state and playtime. Below it: Play/Open store, game details and Browse library. Initial focus is the first recent game, falling back to the library when there are no recent games. Highlighting a cover changes the preview; confirming opens details; launching requires confirming the launch action.
- Full library uses a virtualized cover grid, search, filters and sort controls. Keep the sidebar out of this layout. Provide explicit destinations for Home, Library, Profile and Settings.
- Game details expose copy selection, the existing launch/install action, favorite, summary and achievements. Each achievement list supports controller scrolling, filtering and readable text. Use the same verified platinum semantics as desktop.
- A quick menu exposes navigation, sync status, refresh, controller settings and Exit fullscreen. It is an in-app panel, available while LauncherLess has focus.
- Profile exposes the existing activity periods and statistics. Controller settings expose display, startup mode, theme, input labels, confirm/cancel swap and reduced motion. Authentication, file paths, backup and advanced editing use an explicit return-to-desktop path, restoring the previous controller screen afterward.

## Visual and focus contract

- Preserve LauncherLess artwork, accent and light/dark theme roles. Use a large selected-game backdrop with a contrast scrim, restrained chrome and a bottom action-hint strip. Missing artwork uses a themed title placeholder.
- Design the reference composition at 1920x1080, adapting to 1280x720, ultrawide and 4K using WPF device-independent layout. Target at least 24-unit body text and 56-unit controls at the reference composition; scale layout without shrinking text below its readable minimum. Long titles wrap or trim with an accessible full title.
- The focused cover has a stable accent outline and subtle enlargement without changing layout bounds. Selection and focus remain distinct. Respect reduced motion; load artwork asynchronously and cancel stale requests while browsing rapidly.
- Explicit focus regions: header, cover row/grid, detail actions, detail content and modal panel. Directional movement is deterministic, stops at boundaries and scrolls the focused item into view. Preserve preferred grid column, including an incomplete final row.
- Store return targets by screen, game ID, copy ID and filter ID, never only by visual index. Restore focus after Back, dialogs, refresh and game exit; if a target disappears, choose a nearby valid item or the empty-state action.
- A modal traps navigation and restores focus on dismissal. Disabled actions are never activated and their reason remains available through the focused row's help text. Empty results always expose Clear filters and Back.
- Mouse hover does not steal controller focus. Switch action hints according to the latest real input; hide the cursor only after controller activity and restore it on mouse movement. Keyboard navigation and screen-reader labels remain available.

## Input

| Action | Xbox-style | PlayStation-style | Keyboard |
| --- | --- | --- | --- |
| Navigate | D-pad / left stick | D-pad / left stick | Arrows |
| Confirm | A | Cross | Enter |
| Back / dismiss | B | Circle | Escape |
| Search / contextual action | Y | Triangle | Ctrl+F / labeled shortcut |
| Change top-level section | LB / RB | L1 / R1 | Ctrl+Tab / Ctrl+Shift+Tab |
| Context menu | X | Square | Shift+F10 |
| Quick menu | Menu | Options | F10 |
| Leave fullscreen | Quick-menu action | Quick-menu action | F11 |

- Search/contextual hints depend on the current screen and must not assign two operations to the same button in the same context. Escape dismisses the innermost panel before navigating Back; at Home it opens the exit menu.
- Start with one active controller. The first deliberate input claims it; changing controller is explicit, or possible after disconnection. Show the active device and retain keyboard/mouse fallback when it disconnects.
- Define semantic actions independent of hardware. Implement `IGamepadBackend`, `ControllerInputService`, `InputRouter` and a deterministic `FocusNavigationService`. Dispatch actions to WPF on its UI thread, without injecting system keyboard events.
- Use SDL3 as the proposed hardware backend for Xbox, DualShock 4 and DualSense, with a version-pinned Windows x64 native dependency and required license notices. First validate WPF initialization/event pumping and actual USB/Bluetooth devices; report supported combinations based on that evidence. Do not require Steam Input or another remapping application for the supported native paths.
- Query controller type/button labels, with a manual Xbox/PlayStation label override for virtual devices. Labels must match the active confirm/cancel preference.
- Apply stick deadzones, directional hysteresis and controlled navigation repeat. Confirm, Back, launch and destructive actions are edge-triggered and never repeated by holding a button.
- Process navigation only while the controller surface owns foreground focus. Clear held-state/repeat timers on deactivation, launch, sleep and disconnection. Require release before accepting an already-held button after reactivation. Validate the background behavior explicitly with WPF's native window and SDL initialized without an SDL rendering window.
- Reserve PS/Guide for the operating system or storefront. Do not intercept it globally. No in-game overlay, controller remapping for games or system power controls are part of this delivery.
- Search includes an in-app keyboard navigable with D-pad/stick, with text, space, delete, clear and submit. Physical keyboard input remains supported. Saved-filter naming uses the same keyboard.

## Shared state and saved filters

- Share the existing `LibraryStore`, `GameLaunchService`, sync coordinator, artwork resolver and achievement services. The application owns those services once; changing presentation must not start duplicate synchronization or session tracking.
- Extract reusable library query/selection state from `MainViewModel` behind `LibraryQueryService` and shared game commands. Add `ControllerShellViewModel` plus Home, Library and GameDetail view models. Share game/copy identities and refresh notifications; keep desktop/controller navigation state separate.
- Add `LibraryFilterPreset`: stable ID, name, schema version, provider IDs, collection IDs, favorite/hidden/installed flags, search text and sort. Apply one preset at a time. Combine selected providers with OR, selected collections with OR, and different filter dimensions with AND; hide hidden games unless explicitly requested.
- Store a versioned JSON preset list under a namespaced key in the existing `Preferences` table through `GetPreferenceAsync`/`SetPreferenceAsync`. No database schema migration is required for this approach. Validate bounds, unknown versions, missing collection IDs and corrupt values before applying. Surface missing references instead of silently widening results.
- Presets can be created, renamed, updated and deleted in both desktop and controller interfaces. Built-in views such as All, Installed and Favorites are separate immutable definitions. Shared filters cover current library data; completion states and controller-support filters wait for their own verified data models.
- Persist fullscreen startup, preferred monitor, input-label override, confirm/cancel order, reduced motion and last preset. Verify existing backup/restore treatment of Preferences: include portable presets, keep monitor and hardware preferences local and reconcile missing preset references after restore.

## Launch and return

- Reuse existing per-copy installed-state decisions: Play for a usable installed copy; the appropriate install/open-store operation otherwise. Changing a focused game must not silently change the copy acted upon by an already-open action panel.
- Disable repeat launch requests and show Launching with the selected game and copy. If a native client needs installation or login, explain that handoff and preserve the return location.
- Keep LauncherLess behind the launched game, suspend its input routing and preserve existing session tracking. Do not infer game exit from a storefront URI process terminating.
- Restore fullscreen focus when the user returns to LauncherLess, refreshing installation/session information and selecting the previous game. Only perform automatic return for a tracked game whose exit is known and when another foreground application would not be interrupted.
- Context actions reuse the existing game services. Uninstall retains confirmation, exact-copy targeting, running-game checks and verified native mechanisms. Never assume that the selected artwork or game title identifies an installation.

## Delivery sequence

1. **Input and shell foundation:** validate SDL3/WPF, USB and Bluetooth paths; implement semantic actions, focus gating, device connection handling, enter/exit and display restoration. Exit criterion: a real controller can navigate a small shell and return to desktop without phantom inputs.
2. **Shared queries and presets:** extract the minimum query/command boundary, persist presets, expose desktop preset management and preserve all existing desktop filters. Exit criterion: both surfaces produce the same unique game IDs for a preset and share updates.
3. **Home and library:** implement the PS5-inspired recent row, background transitions, virtualized grid, filters, search keyboard, action hints and focus restoration. Exit criterion: browse, search, save a filter and open a game without keyboard or mouse.
4. **Details and game handoff:** connect copy selection, launch/install, favorites, context actions, achievements, profile and quick settings. Exit criterion: launch an installed game, return and recover selection; uninstalled and unavailable copies show the right action.
5. **Hardening and delivery:** run focused regression and native interaction checks, validate real devices, build Release and generate a new installer. Document hardware coverage and limits. Commit and push require separate user authorization under local repository rules.

## Acceptance

- Automated synthetic input sequences cover navigation, short/held presses, deadzones, reconnect, focus loss and regain, modal priority, stale targets, empty results and no duplicate launches.
- Persistence checks cover presets with overlapping collections, deleted collections, unknown providers, invalid JSON, restore and desktop/controller result parity.
- Native WPF interaction covers window/display restoration, virtualized focus across more than 1,000 games, live refresh, keyboard fallback, on-screen text entry and return from a controlled fixture process. Automated checks never uninstall real games.
- Physical-device validation covers an Xbox-compatible controller and DualSense, USB and Bluetooth where available, plus a real DualShock 4 before claiming its coverage. Test with Steam running, disconnection, sleep/resume and multiple controllers.
- Visual review covers 720p, 1080p, 4K, ultrawide, Windows scaling at 100/125/150%, both themes, reduced motion, long titles, missing images and large achievement lists. Confirm readability on a TV at normal viewing distance.
- Success: from a configured account, a player can enter fullscreen, find/filter a game, choose its installed copy, launch it, return to the same position and exit to desktop using only the supported controller. Native store login/install handoffs remain explicitly identified.

## References

- [Steam Big Picture](https://help.steampowered.com/en/faqs/view/3725-76D3-3F31-FB63): TV readability and controller-oriented fullscreen navigation.
- [PS5 control center](https://www.playstation.com/en-us/support/games/customize-ps5-control-center/): compact contextual access to actions. The recent row/backdrop composition is the chosen LauncherLess direction.
- [SDL3 gamepad API](https://wiki.libsdl.org/SDL3/CategoryGamepad), [button labels](https://wiki.libsdl.org/SDL3/SDL_GetGamepadButtonLabel), [background events](https://wiki.libsdl.org/SDL3/SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS): proposed input backend; foreground ownership still requires application-level enforcement.
