# Local playtime correction — 0.8.0-dev.2

## Report and causes

A local game launched through **Jugar** did not show updated playtime. Active sessions were checkpointed but excluded from library/profile totals. The view model refreshed just once after 31 seconds; a game still running at that point received no subsequent UI refresh. Process polling also added its 30-second delay to short sessions and stopped observing when an initial executable handed off to a child.

## Behavior

- Library, copy, rankings, activity and profile queries include checkpointed running sessions, alongside finished/interrupted sessions. Failed launches remain excluded. GOG's remote-counter deduplication is retained.
- Local sessions persist progress every five seconds and notify the UI after launch, checkpoint and completion. Refresh runs database reads off the UI thread, preserves selection/search and does not reset gallery paging. Positive durations below one minute display seconds.
- Windows process snapshots observe descendants of the executable launched by LauncherLess. Only descendants in the configured installation/working directory extend the session; unrelated external helpers do not. Steam/Epic launcher URI behavior remains unchanged.
- Root-process exit is observed asynchronously, and the final duration excludes the polling/grace interval. The observer never kills or changes the game's processes.
- Repeated launch clicks cannot create concurrent sessions for the same local copy. Closing the app cancels tracking, saves the final checkpoint as interrupted, then closes the window; the game can keep running.

This correction applies to games started through LauncherLess. It does not add detection of executables opened outside the app, reconstruct unrecorded historical time, or guarantee tracking of a handoff through an unrelated existing service. The app must be running to observe new playtime.

## Verification

136 checks use synthetic data and disposable databases. Real controlled executable fixtures verify active totals, duplicate clicks, accurate completion of a short game, a parent exiting while its child continues, graceful interruption without killing the process, and failed launch exclusion.

Native WPF tests run typing/deleting, filtering and scrolling against 1,201 games, then launch a fixture from the actual **Jugar** command. The game, selected copy and profile update while playing and on exit without F5; gallery paging remains intact. An active fixture is also used to check that the real window-close path saves the last interval before shutdown. No user game or real library is modified by these tests.

Process enumeration uses the documented [Windows Tool Help API](https://learn.microsoft.com/windows/win32/api/_toolhelp/). Its observations do not modify process jobs, privileges or launch arguments.
