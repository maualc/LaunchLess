# LaunchLess feature guide

LaunchLess brings your PC games, store accounts and emulated games into one local library. Use **Desktop** with a mouse and keyboard or open **Console** for a fullscreen view you can control from the sofa. Both views use the same local profiles and library. You can start with a single local game without creating a LaunchLess account.

[Install LaunchLess](../README.md#install) · [See the interfaces in action](../README.md#in-motion) · [Check platform support](../README.md#storefronts--libraries)

**Windows and Linux.** This guide uses the English interface labels. Linux support is still in testing. Menus, available actions and device controls vary with the operating system, the selected game copy, connected accounts and installed tools.

## Find a feature

| I want to… | Go to |
| --- | --- |
| Pick a game with friends and message them | [Compare Steam libraries](#compare-steam-libraries) · [Steam Chat](#steam-chat) · [Friends](#friends-across-platforms) |
| Bring my games together | [Connections](#connect-accounts-and-find-games) · [Import and export](#import-and-export-a-library) · [Duplicate copies](#manage-multiple-copies) |
| Choose what to play | [Views and filters](#organize-your-library) · [Surprise me](#pick-a-game-by-duration) · [Game details](#game-details-and-artwork) |
| Get a game running | [Downloads](#downloads-and-storage) · [Launch options](#launch-options-and-companion-tools) · [Linux compatibility](#linux-compatibility) |
| Play from the sofa | [Console](#console-mode) · [Quick Menu](#quick-menu) · [Overlay](#in-game-overlay) · [Shortcuts](#keyboard-shortcuts) |
| Keep my progress | [Saves and sync](#save-data-and-sync) · [Library backups](#backups-and-portable-mode) · [Emulation](#emulation-and-retroachievements) |
| Look back at my games | [Achievements](#achievements-and-platinums) · [Activity](#activity-and-year-in-review) · [Captures](#personal-captures) |
| Discover new games | [Deals and wishlists](#offers-and-price-alerts) · [Stores and browser](#stores-and-browser) · [News](#news-and-patch-notes) |
| Make LaunchLess my own | [Profiles and appearance](#profiles-and-appearance) · [Music](#music-and-sound) · [Plugins](#plugins) · [Settings and privacy](#settings-and-privacy) |

## Friends across platforms

Open **Friends** in the Desktop sidebar or select the **Friends** tile on Console Home. Connect your accounts to bring together contacts from Steam, Epic Games, GOG, Xbox, EA, Ubisoft Connect, Rockstar Games and PlayStation.

- **See who is around.** Expand or collapse the playing, online and offline groups. Search by name, filter by store and refresh the list. Hover over the collapsed Desktop rail for a preview. Status, current game and last seen depend on what each service shares.
- **Go from a friend to a game.** Open a contact to see their linked accounts. If LaunchLess recognizes the game they are playing, jump to its page in your library. Open their platform profile or chat when the provider supplies a link.
- **Keep one entry per person.** Use **Join with…** to group accounts belonging to one friend. Separate an account if you picked the wrong match. Assign a local nickname, set a custom picture, restore the provider picture or mark a friend as a favorite.
- **Control your list.** Remove a contact from the LaunchLess list without ending the friendship on the original platform. Restore removed contacts, forget saved friends or turn on notifications when a friend starts playing under **Settings → Friends**.

### Compare Steam libraries

Use this when several people want to play together and you need to know who already has a game.

1. Connect Steam and refresh **Friends**. In Desktop, open a Steam friend's details and choose **Compare libraries**. On Windows you can also right-click their entry.
2. Select another person under **Steam friends** and choose **Add friend**. Repeat for the rest of the group. Remove someone from the comparison or clear **Include my library** to compare just your friends.
3. Enter a title in **Search games** or choose a filter under **Show**. Check the names on a result to see whose libraries contain it.

| Show | What appears |
| --- | --- |
| **All games** | Every title found in at least one included library |
| **Shared by two or more** | Titles that at least two people have, even if others are missing them |
| **In every library** | Titles present in all included, readable libraries |
| **In one library only** | Titles unique to one participant |

**Example.** You and two friends want to play tonight. Check that all three libraries loaded, then select **In every library**. If the list is short, switch to **Shared by two or more** to see who is missing each game. Check multiplayer support and the edition before settling on a title.

Steam must expose at least two libraries. If a participant shows **Game details hidden on Steam**, their library is excluded from the results. A hidden library can therefore change what “every” means. The comparison matches Steam app IDs, so a copy from another store or a separate Steam edition may be absent.

### Steam Chat

| Where you are | How to open it |
| --- | --- |
| Desktop | Open a Steam contact and choose **Open the chat in Steam**. If Steam opens the full chat list, select the conversation there. |
| Console | Open **Home → Friends → Steam Chat**. Use the pointer and on-screen keyboard to select and type in a conversation. |
| In a game | Open the [overlay](#in-game-overlay), select **Steam Chat**, then return to the game when you are done. |

LaunchLess displays Steam's web chat. Sign in with the Steam account that supplied the contact. If the chat asks you to sign in again, reconnect that account in **Connections** and reopen the chat. A Steam Web API key alone does not sign you in to chat. Other providers can open their own app or website.

### See who plays a game

- Open a Steam game's details to see friends currently playing and look up previous players and their playtime when Steam shares that information. Load more contacts where available.
- On Windows Desktop, open the details of a friend playing a Steam game you also have on Steam. Choose **Compare achievements** for that game to see each player's unlocked and total counts. Sync your achievements if only the other person's result appears.
- Steam can hide game ownership, hours and achievements independently. An unavailable result does not establish that someone has never played.

## Connect accounts and find games

Start in **Connections** to sign in, check the last sync, refresh a library, reconnect an expired session or disconnect a provider. You can discover installed games without importing every online account. A title in account history can still require a purchase, an active subscription or a separate client to play.

| Source | What you can bring into LaunchLess |
| --- | --- |
| Steam | Installed games, account games, playtime, achievements, friends and Steam Families shared copies when available. Use a signed-in Steam session for family sharing. |
| Epic Games and GOG | Account libraries, detected installations, playtime, achievements, friends, managed downloads and supported cloud saves. |
| Amazon Games | Account games and installations managed through the download queue. |
| EA app and Ubisoft Connect | Account games, local copies, available playtime, achievements and friends. The official clients handle installation and updates. |
| Battle.net and Rockstar Games | Account entries and detected copies, client launch and local session tracking. Rockstar also provides friends. |
| Xbox on PC | Account title history, PC Game Pass indicators, available playtime, achievements and friends. On Windows, detect installed packages and open the Xbox app or Microsoft Store. |
| itch.io | Import purchases and claimed game keys with an itch.io API key, or scan the itch app's local library. |
| PlayStation | Friends, store browsing and offers. The PC library does not import a PlayStation console collection. |
| Local games | Add an executable, select its working folder and arguments, or scan supported locations. On Linux, also discover native games, Heroic and Lutris entries. |
| Emulators | Add an emulator profile, scan your ROM folders and keep launch settings per system or game. |

**Add a single game.** Choose **Add game**, search for a title and select a Steam match to fill in details, or enter them manually. Choose the game type, platform, executable or emulator, working directory and cover as appropriate. You can edit the entry later.

**Keep it current.** Run a manual sync or set a background sync interval. Pause automatic work and review connection or download notifications when a provider needs attention. Shopping sessions in **Stores** are separate from library connections.

### Import and export a library

Open **Import or export library** to migrate from Playnite or exchange library data between LaunchLess installations.

1. Detect or choose a Playnite folder, select a Playnite backup ZIP, or open a LaunchLess JSON exchange file. LaunchLess reads the Playnite source without editing it.
2. Preview new titles, matches, possible duplicates, broken paths and entries without a matching provider. Review what will happen before importing.
3. Select the personal fields to bring over, including statuses, tags, collections, favorites, hidden games, notes and local covers. Fill empty fields only or prefer imported values.
4. Create the safety backup and import. Review the result or undo the import by restoring the previous backup.

Use JSON to exchange library records. For a fuller transfer of the local database and artwork, use a [library backup](#backups-and-portable-mode).

## Organize your library

| Task | Controls |
| --- | --- |
| Browse visually | Switch between the cover grid, list and table. Hover over a cover for a media preview. Look for store icons, installed badges and hours played. |
| Compare games | Choose table columns for cover, platform, stores, installation, copy origin, playtime, last played, completion status, favorites and HowLongToBeat estimates. Reset the columns when needed. |
| Organize the sidebar | Create collections and categories, reorder categories, collapse navigation and mark favorites. Hide titles and find them again with the **Hidden** filter. |
| Manage a backlog | Track games you plan to play, are playing, have put on hold, completed, finished at 100% or dropped. A personal status is separate from achievement progress. |
| Narrow the list | Search and sort by title, playtime or recent activity. Filter by installation, store, favorites, unplayed games, emulation, collection or hidden state. |
| Save a search | Combine tags, completion status, controller support, played state and maximum duration. Require all listed tags, preview the match count, name the filter and pin it to the quick filter bar. Linux adds compatibility rules. |
| Edit several games | Select visible games, add or remove tags and collections, replace tags, change status, favorite or hide titles in one pass. Undo or redo a bulk edit from the library. |

Choose the opening view, home layout and sidebar content in Settings. You can remember the last search and filters or start fresh each time. Press **Ctrl+K** to find a game by name or run a command such as opening Downloads, starting a sync or picking a random game.

### Manage multiple copies

Group equivalent editions from different stores under one game. Check the source of each copy, select a preferred copy, or switch the **Start from** selection just for the game you are about to launch. Split an incorrect match and retire a stale copy when needed. Remasters and console editions normally stay separate.

For example, if the Steam copy is installed and the Epic copy is only in your account, choose Steam to play now. Check the selected store again before installing DLC, looking at achievements or setting up save sync.

### Pick a game by duration

Open **Surprise me** to draw from all games, installed titles or games you have never played. Desktop also offers the current filter. Use the HowLongToBeat estimate for the main story or main story plus extras. Choose a duration range and decide whether to include games with unknown times. You can fill in missing estimates, open the result, play it or spin again.

For a short controller game, save a filter for installed titles with controller support, set a five-hour limit and pick from the results. Duration refers to the estimated game length, not the length of your next session.

## Game details and artwork

- **Check the selected copy.** See the launch or install action, last played date, playtime, source, release information, description, genres, ratings and achievements when available.
- **Plan a playthrough.** Compare HowLongToBeat estimates for the main story, extra content and full completion. Add personal notes and interactive checkboxes. Notes save automatically and are available in the overlay.
- **Look up technical details.** Expand **Game details** for PCGamingWiki information on languages, subtitles, display support and save paths. LaunchLess can use a matching article for a local game. Check the platform and store before using a suggested path.
- **Correct a match.** Search by title, platform or year. Review candidates, confirm an association and choose sources for metadata or artwork. Use IGDB credentials for optional lookups. Prioritize sources by field, pin a choice, prepare a batch for filtered games and undo the last supported batch.
- **Browse media.** View promotional screenshots, add local files, step through a gallery, watch trailers and save supported videos for offline playback. Media availability depends on the selected copy and provider.
- **Choose a YouTube trailer.** Assign, edit or remove a video link. Review YouTube's terms before enabling the integration. Optional API search uses your own key. You can remove the key and turn the integration off.
- **Explore related content.** Scroll through a Console game page for captures, achievement progress, patch notes, similar titles already in your library and offers on related games.

## Downloads and storage

LaunchLess manages downloads for **Epic Games**, **GOG** and **Amazon Games** through Legendary, gogdl and Nile. For other stores, use the client or store page that LaunchLess opens. The provider still controls account access, licenses and any required sign-in.

1. Choose a copy, select **Install** and check the destination drive and folder. Review available space, including space reserved for queued jobs. For supported Epic and GOG games, install the base game alone or select owned DLC.
2. Start immediately or schedule a start time. Open **Downloads** to monitor progress, transfer speed and disk activity. Set a bandwidth limit, pause or resume supported jobs, cancel a job or retry a failure.
3. Review the queue and history after restarting LaunchLess. Use the update, repair or uninstall action offered for the selected copy. Confirm the game and location before uninstalling.

**Storage and network.** Refresh the drive inventory and choose an installation folder. The built-in internet speed test measures download, upload and latency both at rest and under load. Use it to distinguish a slow connection from a busy drive or a limit on the queue.

## Launch options and companion tools

- Choose which installed copy to start. Launch a local executable, open the required client or pass a ROM to its emulator. Track the launch, return to a running game or review the session summary after exit.
- Edit extra arguments, the working directory and supported environment overrides. On Windows, use **Launch & tools** to run a local program before launch, alongside the game or after exit.
- Test a tool, set a timeout, decide whether a failed pre-launch step should stop the launch, and inspect the last session's tool log. A companion can close automatically when the game exits.
- Choose how the LaunchLess window behaves during play. On Windows, leave clients open, close only clients started by LaunchLess or close selected clients after exit. Set a delay to give store cloud saves time to finish.
- Enable **Show my game on Discord** to share your current game and session time through a running Discord desktop client. Turn the option off to stop sharing.

## Console mode

Use **Console mode** from Desktop or configure LaunchLess to start fullscreen. Pick a display and use a controller, keyboard or mouse. Button prompts can follow Xbox, PlayStation, Nintendo or Steam Deck layouts.

- **Home.** Move along the game row to change the artwork, preview screenshots and watch available trailers. Pin and unpin games. Open Activity, Surprise me, News or Friends without going through the library.
- **Library.** Browse covers and shelves, move between pages, open filters, use saved presets and choose a copy to play. Open game options for actions that apply to the selected title.
- **Search.** Type with the on-screen keyboard or a physical keyboard. Check recent games and suggestions, then jump to a matching game, offer or setting.
- **Sections.** Switch between achievements, offers, stores, downloads, media, the browser and emulation. Use Connections from the Quick Menu when you need to sign in or sync.
- **Idle screen.** Set an inactivity delay or turn it off. Browse the featured game when you return, open its details or confirm play.

[See Console Home](screenshots/console-home.jpg) · [Watch the search keyboard](readme/console-search.gif) · [See the Desktop library](screenshots/desktop-library.jpg)

### Quick Menu

Open the Quick Menu from Console to switch or edit profiles, change the theme and background, open settings, return to Desktop or manage a running game. Use **Sound** to change volume or output and **Music** to control playback.

The device and power panels depend on the machine. Where supported, check battery and connectivity, adjust brightness and power profiles, manage Wi-Fi and Bluetooth, or use system power actions. On compatible Windows displays, configure automatic HDR switching for Console or games.

### In-game overlay

While LaunchLess is tracking a game, open the overlay with the configured controller or keyboard shortcut. The available panels depend on the game, operating system and active audio sessions.

| Panel | What you can do without leaving the session |
| --- | --- |
| Overview | Check the current game, time this session, total playtime, clock and battery status. Return to the game or open the close-game confirmation. |
| Achievements | Review saved progress for the active copy and look up what remains locked. |
| Friends and Steam Chat | Check who is online, read conversations and type a reply. |
| Browser | Search the web or open a guide with the virtual pointer and keyboard. |
| Notes | Write down a puzzle clue, add a checkbox or tick off an objective. Reopen the notes on the game's Desktop page. |
| Timer | Start a stopwatch or a countdown, use a preset or enter a duration, pause and reset. |
| Audio | Adjust game and system volume, mute an active session and switch output where supported. |
| Performance HUD | Toggle a compact or detailed display, choose a screen corner and check available metrics such as frame time, memory and session length. |
| Emulation | Check RetroAchievements progress, consult a manual or controller map and use supported emulator controls. |

Try normal close first. If the identified process is still running, the overlay can offer a forced close. Unsaved progress may be lost.

### Quick Resume

Enable **Game pause (Quick Resume)** for a compatible offline single-player game on Windows 11 or supported Linux systems. Open the overlay, choose **Pause game** and confirm offline play. Use **Resume game** to continue. The game stays in memory and still occupies system resources. Save normally before closing the game, restarting or turning off the computer. Avoid suspending online sessions.

## Save data and sync

| Goal | Use |
| --- | --- |
| Return to an earlier point in one game | A local save snapshot |
| Keep two machines in sync | A configured cloud provider or shared folder |
| Carry a game's save files to another computer | A portable save ZIP |
| Transfer library organization and artwork | A [LaunchLess library backup](#backups-and-portable-mode) |
| Resume an emulator at a specific instant | A supported [emulator save state](#emulation-and-retroachievements) |

### Back up and restore a game

1. Open **Save data** for the selected game. Review suggested folders or add one manually. Optional Ludusavi integration can download updated definitions, find a matching game and preview the files it recognizes.
2. Use **Back up now** or enable automatic snapshots after the game exits. Choose how many snapshots to keep. Check warnings for incomplete or potentially inconsistent copies.
3. Before restoring, review the files that will be added, replaced or left unchanged. LaunchLess creates a recovery copy before overwriting local saves. Use **Recover previous saves** if you need to roll back or review an interrupted restore.

### Sync or move saves

Enable sync per game. Choose **Epic Games Cloud**, **GOG Cloud** or a folder you control, such as a USB drive, NAS or local sync directory. Check the linked game copy, destination and sync status before running **Sync now**. Provider support varies by game.

When both sides changed, compare the affected files, timestamps and sizes. Keep local files and upload them, back up the local copy and use the remote files, or skip the conflict for now. Use **Export .zip** and **Import .zip** for a one-time transfer.

## Emulation and RetroAchievements

Bring your own games and required system files. LaunchLess does not supply ROMs, BIOS files, firmware, decryption keys or bundled third-party emulators.

### Set up a system

1. Open **Emulation → Guided setup**. Detect installed emulators or choose an executable. Supported installers can use Windows Package Manager or Flathub. On Linux, discovery also covers supported AppImage, EmuDeck and RetroDECK setups.
2. Configure the system, emulator profile, supported extensions and any required core. Validate paths and check your BIOS files against known sizes and hashes.
3. Add ROM folders, exclude unwanted paths and preview the scan. Correct missing executables, unsupported extensions or empty files before importing. Rescan changed folders and group multi-disc games with an M3U playlist.
4. Review title matches and artwork. Import local DAT or MAME XML catalogs, or use supported metadata services such as ScreenScraper and TheGamesDB with the required credentials. Attach a PDF manual or a video preview.

### Play and manage progress

- Set defaults for a profile, override them for a system and refine settings for an individual game. Review changes before syncing emulator configurations. A `.launchless.bak` copy supports rollback.
- Link a RetroAchievements account with your username and Web API key. Match supported ROMs by hash, review unresolved matches, link a game manually where offered and sync progress. Earning achievements during play requires a compatible emulator and configuration.
- Browse save states visually. Review backups before overwriting a state and resume directly where supported. Hardcore mode restricts state loading and other actions that could invalidate progress.
- With compatible RetroArch settings, use the overlay for disc and state controls, shader presets, bezels, manuals and controller diagrams. Apply visual overrides to one game or a system and revert them later.

## Achievements and platinums

Browse achievements across games or open the list for one copy. Search names and descriptions, filter unlocked, pending or secret entries and sort by name or recent unlocks. Review completion percentages, unlock dates and global rarity where the provider supplies them.

Achievement sets remain separate by store. Completing one supported store's full set earns the game a LaunchLess platinum. Unlocking half the set on Steam and the other half on another store does not combine them into a platinum. Use **Close to 100%** to find games with a few objectives left.

## Activity and Year in Review

Open your profile to compare installed and played counts, favorites, collections, genres, tags, stores and playtime. Inspect recent games, rare achievements, completed sets and titles still in progress.

- **Activity** shows sessions over 7 days, 14 days or a 52-week calendar. Inspect individual days, current and longest streaks, active days, average time and longest sessions.
- **Year in Review** lets you select a year, see top games, busiest month, leading store and tags, then copy a summary to the clipboard.
- **Reading the totals.** All-time hours can include store history from before you installed LaunchLess. Local activity uses the sessions LaunchLess recorded. For each copy, a reported store counter takes precedence over local time when available, so the same session is not added twice.

## Personal captures

Open **Captures** or **Media** to browse your own screenshots and video clips. Add folders, review detected Steam screenshot locations, rescan, and filter by game, date or media type. Link an unrecognized capture to a game, change the link, remove it or hide the item from the gallery.

Open an image at full size and move between captures. In the clip player, seek along the timeline, jump backward or forward, change the volume and switch to fullscreen. On Windows you can reveal the original file in Explorer. The gallery reads existing captures from your folders.

## Offers and price alerts

Browse the featured carousel, sales, upcoming games, free games and giveaways. Filter by store, category and country. Change the display currency independently of the interface language. Open an offer for details and follow its store link to check the final price and terms.

- Choose sources such as Steam, Epic Games, GOG, PlayStation Store, Xbox, Green Man Gaming, Humble Bundle and GamerPower.
- Save interesting titles to your wishlist and set target prices. Enable price notifications to hear about matching offers when the catalog refreshes.
- Configure an optional IsThereAnyDeal API key to compare offers across shops and check historical lows where available.
- On a game page, compare related offers with similar titles already in your library before buying another copy.

## Stores and browser

Use **Stores** for Steam, Epic Games, GOG, PlayStation Store, Xbox and Amazon Games. Desktop adds shortcuts for Ubisoft, Battle.net, Rockstar and EA. Move between storefronts, use navigation controls and keep store sessions available as you browse.

Use **Browser** for other sites, guides and news articles. Open, switch, close and reload tabs. Console supports up to eight tabs and provides a controller pointer, scrolling and an on-screen keyboard. Purchases, redemption and account verification take place on the provider's site.

## News and patch notes

Open **News** for the latest articles from gaming publications, esports outlets and official platform feeds. Manage subscriptions, choose suggested feeds, follow a custom RSS or Atom address and remove sources. Open an article in the integrated reader or browser. For updates about a particular game, check its **Patch notes and news** row.

## Profiles and appearance

Create, edit, switch or delete local profiles. Each person can choose a name, picture and appearance. Use the profile selector at startup or switch from the Console Quick Menu. A local profile is separate from the store accounts you connect.

- **Pictures.** Pick an included avatar, browse Xbox gamer pictures, choose a Steam Community avatar or frame, or crop an image or animated GIF. Preview it before saving. [See example profile pictures](readme/profile-pictures.png).
- **Themes.** Choose from 18 dark and 4 light themes. On Desktop, choose a built-in palette, create a custom one or follow the system appearance. Preview how the theme looks before applying it.
- **Console backgrounds.** Choose among 76 wallpapers, stars, colored waves, a solid color, a generated pattern or your own images. Browse available Steam Community backgrounds for your games. Decide whether selecting a title shows its artwork or keeps your chosen background. Adjust shading and preview Home. [See a selection of included wallpapers](readme/console-wallpapers.jpg).
- **Readability and motion.** Adjust text size, bold text, contrast, focus strength and highlight color. On Console, reduce motion, disable cover zoom or background animation, and choose whether to play the entry animation.
- **Controllers.** Adjust button labels, navigation repeat and focus transitions. Follow the prompts at the bottom of each screen for selection, options and back actions.

## Music and sound

Use the Desktop music panel or **Quick Menu → Music** to play ambient tracks or a local collection. Choose a track from the queue, shuffle playback, seek, skip tracks, pause and adjust volume. Edit a track's display name when the file name is hard to read. Set notification sounds separately and switch audio output from the Quick Menu.

## Linux compatibility

Linux is still in testing. A synced Windows game can appear in the library even when it cannot run on the current system.

- **Check a title.** Open the compatibility badge to inspect available native, ProtonDB, Steam Deck and anti-cheat information. Refresh the assessment or set a manual override. Revert to automatic detection when you want to use updated reports.
- **Find playable games.** Use **Playable on Linux** or save a filter for confirmed playable, native or emulated, or unsupported games. Compatibility reports are estimates and can change with game updates.
- **Choose a runtime.** For supported games, choose a native build or run a Windows copy with Proton through `umu-launcher`. Install or remove GE-Proton versions, select a Wine prefix and open its configuration tools. Check the mapped save directory for that prefix.
- **Tune the session.** Configure Gamescope, GameMode, MangoHud and hybrid GPU offload globally or per game where offered. The external tools must be available on the system.
- **Bring an existing setup.** Detect Steam in native, Flatpak or Snap installations and import supported Heroic or Lutris games with their existing prefixes. Use the Gamescope session or start with `--console` for a controller-first setup.
- **Choose the display backend.** Try `--wayland` for native Wayland, `--prefer-x11` for X11 or XWayland, or `--software-rendering` to investigate display problems. Hardware controls and global shortcuts depend on the desktop session and permissions.

## Backups and portable mode

**Library backup.** Export a `.llbackup` file for the library database, local covers, selected artwork and profile pictures. Inspect a backup before choosing to merge with the existing library or replace it. Keep separate copies of installed games, ROMs, personal captures and save files. The archive leaves out account sessions, download jobs and per-game save sync configuration. Reconnect providers and review local paths after moving to another machine.

**Portable copy.** On Windows, use **Create portable copy** to choose a destination or ZIP and decide whether to include the library, artwork and settings. You can also use `portable.marker` beside the executable or AppImage, or start with `--portable`. Portable mode stores data in the adjacent `Data` directory. Windows and Linux paths for the same copy are kept separately.

**Choosing a transfer method.** Use JSON for exchanging catalog entries, a library backup for restoring your collection, a portable copy for carrying the app and its data together, and save ZIPs for moving one game's progress.

## Plugins

Open **Plugins** to install a `.llplugin` package or select a plugin folder. Review the source, requested permissions and any changes since your previous approval. Enable, disable, configure, reload or uninstall a plugin from the manager.

Plugins can add library sources, metadata, offers, friends, achievements, emulator or ROM catalogs, themes and game actions. A plugin may expose a manual sync, an action on a game's menu or a step before launch. Available features depend on the installed plugin.

Declarative packages describe data and settings. .NET plugins run executable code in a helper process with your user privileges. Only enable code from sources you trust. If a plugin repeatedly fails, inspect its status, retry it or use safe mode to disable suspected plugins before resuming the others.

## Settings and privacy

- **Startup and updates.** Choose whether to start at login, start minimized, close to the tray or open Console. Check for updates at startup or manually and review an available release. Update options depend on the installation format.
- **Language and region.** Choose English or Spanish. Configure the store country, currency and supported download language separately.
- **Notifications.** Choose alerts for session summaries, friends starting games, expired connections, prices, completed downloads and failed jobs. Toggle notification sounds.
- **Media and background work.** Decide when images, trailers, music and catalog lookups can use the network. Review active tasks, cancel or retry jobs, change the storage folder and copy existing media. Preview space savings before clearing managed files. Cleanup preserves pinned media and personal originals.
- **Privacy.** LaunchLess keeps the library in local SQLite storage and does not require a public profile. Connected stores, chat, web pages, artwork providers, plugins and other online features communicate with their respective services. Disconnect accounts and remove optional keys you no longer use.
- **Troubleshooting.** Check connection status, refresh a failed source, inspect download or media errors, reset settings or export a diagnostic report. Review the report before sharing it. Include the operating system, LaunchLess version and steps that reproduce the problem.

## Keyboard shortcuts

These are the Windows defaults. Text fields, web pages and open dialogs can handle keys themselves. Console on Linux also accepts **F6** for the Quick Menu.

| Where | Keys | Action |
| --- | --- | --- |
| Desktop | **Ctrl+K** | Open the command palette |
| Desktop or Console | **F11** | Enter or leave Console |
| Library | **Ctrl+A** / **Esc** | Select all visible games or clear selection |
| Library | **Ctrl+Z** / **Ctrl+Y** or **Ctrl+Shift+Z** | Undo or redo a bulk edit |
| Console | **Ctrl+F** | Open search |
| Console | **F10** | Open the Quick Menu |
| Console | **Shift+F10** or the menu key | Open context actions |
| Console | **Page Up** / **Page Down** | Move to the previous or next section where supported |
| Console | **Esc** or **Backspace** | Go back |
| Tracked game | **Ctrl+Alt** | Press and release to open the overlay if enabled. Change the shortcut under Settings. |
| Tracked game | **Ctrl+Alt+Shift+L** | Return to LaunchLess. With the controller shortcut enabled, hold both stick buttons for one second. |

[Back to the feature index](#find-a-feature) · [README](../README.md) · [Architecture](ARCHITECTURE.md) · [Design](DESIGN.md) · [Release notes](releases/)
