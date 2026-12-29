---
name: run-app
description: "Build, install, launch, and drive the AniSprinkles MAUI Android app on an emulator — read the MAUI visual tree, tap, type, scroll, screenshot, and inspect logs and network through MAUI DevFlow. Use when asked to run or start the app, take a screenshot, reproduce a UI bug, or confirm a change actually works on device rather than only in tests."
allowed-tools: Bash(pwsh *) PowerShell Bash(adb *) Bash(dotnet *) Bash(maui *) Read Grep Glob
---

# Run AniSprinkles

Android-only .NET MAUI app. There is no desktop target and no web surface — the
only way to see a change is on an emulator or device.

Two tools, split by what each is for (#170):

- **`.claude/skills/run-app/driver.ps1`** — the device and APK lifecycle (SDK
  resolution, boot, build, install, launch), Android key events, whole-screen screenshots,
  and the app-specific broadcasts: fault injection, token seeding, notifications, the airing
  worker, deep links.
- **MAUI DevFlow** — everything about the UI. An agent inside every Debug build (CI builds
  included; never Release) serves the *MAUI* visual tree — types, `AutomationId`s, bound
  property values — plus taps, text entry, scrolling, gestures, screenshots, the app's
  `ILogger` output, captured network traffic, and preferences / secure storage. Drive it with
  the `maui devflow …` CLI, or the `maui-devflow` MCP server that `.mcp.json` registers for
  agent sessions. The `maui-devflow-*` skills are its own reference.

Paths below are relative to the repo root.

---

## Prerequisites

Already present on this machine; listed so you can check them if something breaks.

- .NET 11 SDK (`11.0.100` or any later 11.0 SDK — `global.json` sets that as a floor and rolls forward to the newest installed 11.0 feature band) with the `maui-android` workload
- Android SDK at `C:\Program Files (x86)\Android\android-sdk`
  (platform-tools 37.0.1, emulator 37.2.13, API 37.0 `google_apis_playstore` x86_64 image — CI runs the same
  device and API level, #176)
- An AVD — the driver defaults to `pixel_10_pro_xl_-_api_37`
- The `maui` CLI as a global tool, on the same version as the `Microsoft.Maui.DevFlow.Agent`
  package in `Directory.Packages.props` (both preview, both from `dotnet/maui-labs`):
  `dotnet tool install -g Microsoft.Maui.Cli --version <that version>`

Check all of it at once:

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 env
```

```bash
maui doctor
```

---

## Build

Always build with `-p:CiBuild=true`. That swaps in `CIAuthService` /
`CIAiringNotificationService` and puts `FixtureReplayHandler` at the bottom of the HTTP
pipeline (`src/AniSprinkles/Services/CI/`), so the app launches **already signed in** against
recorded AniList responses (#134): no OAuth round-trip, no real AniList traffic, no
rate-limit budget spent, and a deterministic list every run. Unlike the old
`CIAniListClient`, replay sits *below* the client, so the real `AniListClient` and its
caching decorator run — which is why a CI build now behaves like the app rather than
like a stub.

A plain Debug build drops you on the signed-out screen. `driver.ps1 seed-token` gets you
past that without tapping through `WebAuthenticator` (#160) when you need *real* AniList
data rather than fixtures.

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 build
```

Takes **about a minute and a half** (78 s measured from a wiped `bin`/`obj` on .NET 11, and much the
same warm — packaging dominates, not compiling) and produces a ~150 MB APK
at `src/AniSprinkles/bin/Debug/net11.0-android/com.RainbowSprinkles.AniSprinkles-Signed.apk`.
Skip it if you have not touched `src/` since the last build.

**Build the Android head exactly one way: `driver.ps1 build`.** It is tempting to run a
plain `dotnet build src/AniSprinkles/AniSprinkles.csproj -c Debug -f net11.0-android` to check for
warnings and then `driver.ps1 build` for the APK — that wastes a second build
*and* leaves a broken APK, because the plain build omits `EmbedAssembliesIntoApk` and
overwrites the deployable ~150 MB APK with a ~22 MB Fast Deployment one (see Gotchas). The
driver's build prints the same warning and error counts, so it covers the review pass too.

`dotnet test` does **not** need any of this — the test project targets plain `net11.0`, so
run it directly and never build the Android head just to run tests.

**Do not chain a build with device driving in one shell call.** `build` alone can run 6+
minutes; adding `install`/`launch` and DevFlow calls behind it means one stalled step burns the whole
timeout and takes the completed steps down with it. Build in its own call (background it if
you have other work), then drive in a second.

---

## Run (agent path)

One-shot — claims a device for this worktree (booting one if none is free), installs, starts
DevFlow's broker, launches, and binds the app's DevFlow agent:

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 up
```

`launch` (and so `up`) runs `adb reverse tcp:19223 tcp:19223` and starts the broker before the
app starts, because the agent looks for the broker once, at startup. It then finds this app's
agent and prints its port. Confirm it bound:

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 env
```

### One device per worktree (#203)

Other worktrees' sessions may be driving emulators on this machine at the same time. The
driver keeps them apart; your part is to **send every device call through it**:

- **Device:** `driver.ps1 adb <args>` instead of a bare `adb`. A bare `adb` follows only
  `ANDROID_SERIAL`, which does not survive between tool calls, so it hits whatever adb defaults
  to, or fails with two devices attached.
- **UI:** `driver.ps1 devflow <args>` instead of a bare `maui devflow`. It adds
  `--agent-port` for this worktree's agent and points that port's `adb forward` at this
  worktree's device. stdin passes through, so `… | driver.ps1 devflow batch` works.
- **MCP:** call `maui_select_agent` with the port `launch` printed, before any other
  `maui_*` tool. Without it the MCP server has no way to know which app is yours.
- **Anything else that reads `ANDROID_SERIAL`** (`/device-debug`'s `collect.sh`):
  `ANDROID_SERIAL=$(pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 serial) bash …`.

How the device is chosen:

1. `ANDROID_SERIAL` always wins, and the driver prints a warning if another worktree holds that
   device. It never claims or releases anything, so a one-off `ANDROID_SERIAL=<phone> … shot`
   leaves this worktree's emulator claimed.
2. Then this worktree's claim.
3. Then a free device, which the worktree claims:
   - `boot`/`up` take a free instance of the requested AVD that the driver booted read-only, or,
     with no AVD named, a free physical device.
   - Every other command takes a lone free device of any kind, as before.
4. If `boot`/`up` find nothing free, they start a new instance of the AVD with `-read-only`, on a
   console port chosen and claimed before the boot.

A claim is a file per serial in `%LOCALAPPDATA%\AniSprinkles\device-claims\`. It lasts until the
worktree folder is gone, the device is gone, or `release` / `kill-emu` gives it back. "Gone" is
deliberately hard to reach, so an adb restart or an `offline` blip doesn't hand a device in use
to someone else:

- adb lists it in no state at all;
- for an emulator, its qemu process has exited too;
- for a phone, it has been unlisted for **60 s** (a replug or someone else's adb restart);
- and no claim is cleared while the adb server is under 60 s old, whoever restarted it.

That last rule only ever delays freeing a stale claim.

Every read-decide-write on the claim files runs under one host-wide lock (the
`Global\AniSprinkles-device-claims` mutex, waited on for up to 30 s), so a stale claim can't be
cleared by one session after another has already replaced it. A second lock,
`Global\AniSprinkles-adb-forwards`, covers re-pointing an agent port, so `launch`'s probe of a
port can't be interleaved with another worktree re-pointing it. `launch` never borrows a port
another worktree's `tmp/driver-binding.json` has bound.
A worktree holds one device at a time, so claiming a new one releases the old. `claims` lists
them all.

**A finished session's claim is freed by the next worktree that needs a device** (#209).
Worktrees outlive their PRs, and a session that is done doesn't run `release`, so without this
two finished sessions held both emulators the host can fit. When this worktree needs a device it
doesn't hold and nothing free fits, one other worktree's claim is freed, the first for which all
three hold:

- its tree is clean (`git status --porcelain` is empty);
- its newest Claude Code transcript (`~/.claude/projects/<mangled path>/**/*.jsonl`) is at least
  **15 min** old. A turn writes to it after every tool call, so this only means no turn is running
  there right now. A lunch break counts as finished;
- its branch has a merged PR whose head contains the worktree's `HEAD`, checked through `gh api`
  (10 s timeout). A commit made there after the merge keeps the claim, and so does one never
  pushed.

A fourth rule covers what the transcript can't see, such as a long silent operation, a background
run or a command typed by hand: no driver command may be running in that worktree. Every command
writes `tmp/driver-busy/<pid>.json` while it runs and deletes it on the way out, `exit` and errors
included. The marker is written under the claim lock, so a command that starts while a free is
being decided is either seen by it or finds its claim already gone, never freed mid-command. A
marker whose process is gone is ignored, so a crashed run never pins a claim; one that can't be
read counts while the pid in its file name is alive. The local checks run again under the claim
lock just before the delete, at the `HEAD` the merged-PR check approved, so a worktree that
changes in between keeps its claim.

Anything unreadable (no transcript folder or a listing error, no `gh`, a timeout, a detached HEAD)
keeps the claim.
`boot`/`up` only free a device they can then take: online, and a read-only instance of the AVD
asked for (or a phone, with none named). Its emulator then counts as free, so `boot` reuses it
rather than starting another. `claims` marks finished claims without freeing them, and says when
it finds no Claude session activity for a worktree at all: that worktree is never freed, and on
every worktree it means the transcript folder naming has changed. A session that wanted its
device after all gets a loud "claimed by another worktree" on its next driver command, and `up`
gives it a new one.

Freeing also deletes that worktree's `tmp/driver-binding.json` and its agent port's forward, so
a port the old session still has selected in MCP leads nowhere. One gap is left open: if the
broker hands the new owner's agent that same port, the old session's direct `maui_*` calls reach
the new app. Only DevFlow could close that, and it needs a merged, idle session to come back and
drive by MCP without relaunching.

**Every driver boot is `-read-only`.** That is what lets several instances of one AVD run at
once: two cold-booted side by side in about 20 s each on 2026-11-17. The cost is that nothing is
written back to the AVD, so the installed APK and any `seed-token` sign-in are gone at shutdown.
`up` reinstalls anyway.

**A writable instance blocks all of that.** The emulator refuses every `-read-only` boot of an
AVD while a writable instance of it is running: an emulator started from Device Manager, Visual
Studio, or a driver from before #203. `boot` checks for one and names it rather than hanging,
and never claims one implicitly. Shut it down, or use it on purpose with `ANDROID_SERIAL`.

`boot` also refuses to start another instance with less than **6 GB** of RAM free, plus 6 GB for
every other boot still in progress, since a booting emulator hasn't taken its memory yet. The
check and the booting claim happen together under the claim lock, so two simultaneous boots
can't both spend the same headroom. The AVD is `hw.ramSize=6144`, and one in use runs a 4.3 GB
working set. A failed boot keeps its claim until its emulator has really exited, as `kill-emu`
does.

**The driver starts a missing adb server itself, detached.** An adb call that has to start the
server leaves the daemon holding that call's stdout open, so anything capturing the output —
`$(driver.ps1 serial)`, a pipe — would wait until adb exits.

### The device — `driver.ps1 <command> [args]`

| | |
|---|---|
| `env` | resolved SDK / adb / APK / device / claim / bound DevFlow agent |
| `boot [avd]` | claim a device (booting a read-only instance if none is free), block until `sys.boot_completed`, kill animations |
| `build` / `install` / `launch` | individually; `launch` also binds the app's DevFlow agent |
| `resume` | re-foreground the app **without** restarting it (warm, ~3s) |
| `stop` / `kill-emu` | force-stop the app / shut this worktree's emulator down, and release it once it has actually exited (up to 30 s) |
| `claims` / `release` | every device claim on the machine / give this worktree's back |
| `serial` | this worktree's serial, for `ANDROID_SERIAL=$(…)` |
| `adb <args>` | `adb -s <this worktree's serial> <args>` |
| `devflow <args>` | `maui devflow <args>` against this worktree's own app |
| `shot <name>` | whole-screen PNG → `tmp/driver-screens/<name>.png`, system UI included (notification shade, permission dialogs) |
| `key <KEYCODE>` / `back` | any Android key event; `KEYCODE_` is prefixed for you |
| `logcat [n]` / `applog` | app-PID logcat tail / the on-device rotating file log |
| `fault <op> <kind> [scope]` | arm a fault on the **running** app — no rebuild (#125) |
| `fault clear` | disarm |
| `seed-token [test\|real]` | sign a **real-auth** Debug build in over adb, no OAuth tapping (#160) |
| `dump-token` | read the signed-in token back out to `tmp/dev-token.txt` (gitignored) |
| `notify [media] [ep] [title]` | post a **real** airing notification (#111) — see below |
| `deeplink <media> [nonce]` | fire the notification's deep-link intent without a notification |

`driver.ps1 help` prints the same list.

### The UI — `driver.ps1 devflow …`

Each verb below is a `maui devflow` subcommand. Run it as `driver.ps1 devflow <verb>` so it
reaches this worktree's app; a bare `maui devflow` reaches whichever app the broker offers.

| | |
|---|---|
| `ui tree [--depth N]` | the MAUI visual tree as JSON — types, ids, `AutomationId`, text, bounds |
| `ui query --automationId X` / `--text X` / `--type X` / `--selector CSS` | find elements; `--text` is a substring match, `--selector 'Label[Text^="View All"]'` takes CSS |
| `… --wait-until exists\|gone --timeout N` | add to `ui query` to poll until it appears / disappears |
| `ui tap <elementId>` / `--automationId X [--index N]` / `--text X` | tap the element itself — see the tappability gotcha |
| `ui fill --automationId X <text>` / `ui clear --automationId X` | set / empty an `Entry` |
| `ui scroll --element <id> [--item-index N]` / `--dy N` | scroll an element into view, a `CollectionView` to an item, or by delta |
| `ui gesture longpress --automationId X [--duration ms]` | long press (and swipe / pan / pinch / doubletap) |
| `ui hit-test <x> <y>` | every element at a point, innermost first — how you find who owns a gesture |
| `ui screenshot --output <path>` | the app's window only (use `driver.ps1 shot` for system UI) |
| `ui navigate <route>` | `Shell.GoToAsync` by route |
| `batch` | run several `ui …` lines from stdin in **one** session — required for back-to-back taps (see Gotchas). `MAUI <verb>` is an alias for `ui <verb>` (what `maui-devflow-debug/references/batch.md` shows); `MAUI ui <verb>` is an error |
| `logs [--limit N] [-f]` | the app's `ILogger` output — `NAVTRACE`, `PageState`, `HTTP` |
| `network list` / `network detail <id>` | captured AniList requests, headers and bodies included |
| `storage preferences list` / `storage secure-storage get <key>` | app storage (writes need the MCP server — see Gotchas) |

From an agent session the same operations are MCP tools (`maui_tree`, `maui_query`, `maui_tap`,
`maui_back`, `maui_secure_storage_set`, … — 86 in all), served by `maui devflow mcp` through
`.mcp.json`. The MCP server holds one session, so it has none of the CLI's lease problem. It is
also host-wide: call `maui_select_agent` with the port `launch` printed before anything else,
or it may answer from another worktree's app.

**Ids to drive by** (`AutomationId`, so `ui … --automationId`; also the uiautomator
`resource-id`, so #162's CI script can use the same ones):

| `AutomationId` | Element |
|---|---|
| `MediaCard` | a Library card, in all three layouts (`--index N` picks one) |
| `IncrementProgressPill` | the `+1 EP` / `+1` pill on a Watching / Rewatching card |
| `FavoriteToggle` | the heart on the media, character, staff and studio details pages |
| `RetryButton` | Try Again in `ErrorStateView`, on every page that shows one |
| `DiscoverRowRetry` | the tap-to-retry message on a Discover row that failed; every row has one, hidden until then |
| `SearchEntry` | the Search tab's text field |
| `EntryAction_<action>` | a row of the long-press menu (`MediaListEntryAction`: `MoveToList`, `MarkCompleted`, `Remove`, …) |
| `ListStatusOption_<status>` | a list in the Move to sheet and the details page's status dropdown (`MediaListStatus`: `Current`, `Paused`, …); `RemoveFromList` below them |
| `ListStatusButton` | the details page's status button that opens that dropdown |
| `RatingSkip` | Skip on the rating prompt |
| `UpNextOption`, `UpNextConfirm`, `UpNextNotNow` | an Up Next row, its add button, Not now |
| `ConfirmAccept`, `ConfirmCancel` | the two buttons of a confirm dialog (Remove's, for one) |
| `UpNextDestination_<status>` | Settings' Suggestions Go To chips (`Current`, `Planning`) |

From `EntryAction_` to `ConfirmAccept`, tapping one usually writes list data, which on a live build
changes the signed-in account; `UpNextDestination_` is a device setting only.

Shell tabs need no `AutomationId`: DevFlow names them from their routes — `Tab_library`,
`Tab_discover`, `Tab_search`, `Tab_feed`, `Tab_settings`. Those are **element ids**, so it is
`ui tap Tab_search`, not `--automationId Tab_search`.

Old driver verbs, for muscle memory: `dump` → `ui tree` / `ui query`; `tap "X"` →
`ui tap --text X` (or an id); `tap-desc` → `--automationId`; `tap-prefix` → `--text` (already a
substring match); `wait-for` → `ui query … --wait-until exists`; `scroll-to` → `ui scroll`;
`longpress` → `ui gesture longpress`; `type` / `clear` → `ui fill` / `ui clear`; `goto Tab` →
`ui tap Tab_<route>`; `xml` → `ui tree`.

### Driving error states — `fault`

Error and retry states used to be unreachable on device: the old `-p:ErrorSim=true` build failed
*every* call, so Library and Discover died before you could navigate to the page you wanted to
break. `fault` decorates the client instead of replacing it, so it composes with the CI fixtures —
a real screen loads, then the next call fails.

```powershell
driver.ps1 fault GetMedia ServiceOutage next   # details page → error; Try Again then SUCCEEDS
driver.ps1 fault GetStudio NotFound always     # studio page stays broken until cleared
driver.ps1 fault any delay next -delay 4000    # 4s latency, no failure — opens timing windows
driver.ps1 fault clear
```

- `op` — `any`, or a prefix whose meaning depends on the layer:
  - `-layer client` (default) — an `IAniListClient` method name; `GetStudio` matches `GetStudioAsync`
  - `-layer http` — the GraphQL `operationName`; use `Studio`, `Media`, `MediaCharactersPage`

  **They are not interchangeable, and a miss is silent.** `fault GetStudio … -layer http` matches
  nothing, because over the wire that operation is called `Studio`. Nor does stripping `Get`/`Async`
  save you: `GetMediaListAsync` is `MediaListCollection` and `SearchMediaPageAsync` is `Search`.
  When a targeted http profile misses, the handler logs `FAULT http no match` naming the operation it
  actually saw — grep for that if an armed fault seems to do nothing.
- `kind` — `ServiceOutage` | `Network` | `Authentication` | `RateLimited` | `NotFound` | `Unknown`,
  or `delay` for latency without failure
- `scope` — `next` (default) | `always` | `firstn:N` | `everynth:N`, all deterministic

**`scope next` is the one that proves recovery**, because the fault is spent on the first call and
**Try Again** genuinely succeeds. That path — on all four details pages, plus `FavouriteToggleRunner`
and `ListOperationRunner`'s rollback snackbars — had never run on a device before this existed.

**`-delay` with no kind is how you reproduce lifecycle and debounce bugs.** The CI stubs return
instantly, so cancellation and `IsBusy`/`CanLoadMore` windows are zero-width on device; a delay is
what opens them. Arm one, navigate away mid-load, and watch whether `LoggingHandler`'s `HTTP POST` /
`HTTP 200` lines stop (#132). An abandoned request logs `HTTP cancelled` rather than `HTTP failed` —
on Android it surfaces as `WebException("Socket closed")`, so the token is what tells them apart.

`-layer http` moves injection inside the `HttpClient` pipeline so `AniListRateLimitHandler`,
`SendAsync`'s retry-once and `AniListErrorClassifier` run for real — but it needs a real signed-in
session and does **not** work with a `-p:CiBuild=true` build. Add `-graphql` there to answer HTTP 200
with a GraphQL `errors` array, which is how AniList reports many failures.

Faults are disarmed at every app start, and none of this exists in a Release build.

**The loop that works:** `ui query` (or `ui tree`) to see what is there → `ui tap` an id →
`ui query … --wait-until exists` for what you expect next → `ui screenshot` → query again. Run
the mutating steps of one flow as a single `batch`. Never screenshot straight after a tap that
navigates without the wait between them — the page is still loading.

### Worked example — a full round trip

Run against the emulator on a `driver.ps1 build` (fixtures) on 2026-11-12, output trimmed to the
per-line results. One `batch`, so the two taps share a session:

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 up
```

```bash
printf '%s\n' \
  'ui query --automationId MediaCard --wait-until exists --timeout 60 --format compact' \
  'ui tap --automationId MediaCard --index 0' \
  'ui query --automationId FavoriteToggle --wait-until exists --timeout 45 --format compact' \
  'ui screenshot --output tmp/driver-screens/before.png' \
  'ui tap --automationId FavoriteToggle' \
  'ui screenshot --output tmp/driver-screens/after.png' \
  | pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 devflow batch
```

```
{"command":"ui tap --automationId MediaCard --index 0","exit_code":0,"output":"{\"success\":true,\"action\":\"Tapped\",\"elementId\":\"MediaCard\"}"}
{"command":"ui tap --automationId FavoriteToggle","exit_code":0,"output":"{\"success\":true,\"action\":\"Tapped\",\"elementId\":\"FavoriteToggle\"}"}
```

Then `Read` the two PNGs: the first card (*That Time I Got Reincarnated as a Slime Season 4* in
the current fixtures) with the heart outlined, then filled. Its Favourites count is `5.6k`, so the
`+1` does not show in the number. `batch` stops at the first line that fails and reports its
`exit_code`, so a missing element surfaces as the line that broke rather than as a later
screenshot of the wrong page.

### Driving airing notifications — `notify` and `deeplink`

`CIAiringNotificationService` is a no-op, so a CI build never schedules the worker and never posts
anything. These two commands reach the notification path anyway, without changing that stub and
without any AniList traffic:

```powershell
driver.ps1 notify 16498 25 "Shingeki no Kyojin"   # posts a real notification
driver.ps1 deeplink 21                            # fires the tap's intent, no notification
driver.ps1 deeplink 21 4242                       # same nonce twice = replay; expect it ignored
```

`notify` goes through the production `NotificationHelper.Show`, so tapping the result exercises the
real `PendingIntent`. `deeplink` skips the notification and covers `MainActivity` / `AppShell` /
`PendingDeepLink` only — use it for the state matrix, and `notify` + a real tap to cover the
PendingIntent construction, which has no unit-test reach at all.

**Grant POST_NOTIFICATIONS first, or `notify` silently does nothing.** The CI stub's
`RequestPermissionAsync` returns true without ever asking, so on API 33+ the runtime permission is
never granted and `NotificationManagerCompat.Notify` no-ops — the app logs `NOTIFY posted` and no
notification appears:

```bash
pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 adb shell pm grant com.RainbowSprinkles.AniSprinkles android.permission.POST_NOTIFICATIONS
```

**DevFlow cannot see the notification shade** — it is not the app's window. Expand it with
`driver.ps1 adb shell cmd statusbar expand-notifications`, `driver.ps1 shot` it, and tap by coordinate off the
image with `driver.ps1 adb shell input tap <x> <y>`.

To force the four arrival states, and the replay case that needs a task restore rather than a plain
relaunch:

| State | Setup |
|---|---|
| Process dead | `driver.ps1 stop` first |
| Process alive, activity destroyed | `driver.ps1 adb shell settings put global always_finish_activities 1`, HOME, then fire — **set it back to 0 afterwards** |
| Backgrounded | `driver.ps1 key HOME`, then fire |
| Foreground | fire while it is on screen |
| Task restore replay | `driver.ps1 adb shell am kill <pkg>` — **not** `force-stop`, which drops the task — then reopen from recents |

### Fixture data you can drive against

The recorded fixtures (#134) are a real AniList account, so these strings are findable with
`ui query --text`. They change whenever the fixtures are re-recorded — if a lookup fails, query
the screen rather than trusting this list, and check
`src/AniSprinkles/Fixtures/AniList/MediaListCollection__*.json` for what the Library actually holds.
Prefer the `AutomationId`s above where one exists: they survive a re-recording, and titles do not.

- **Library › Anime** (nav title reads "Library"; sub-tabs are `Anime` / `Manga` — Material 3 keeps the XAML casing, #172) — `Watching`
  (4, as of 2026-11-16): `That Time I Got Reincarnated as a Slime Season 4`, `Sword Art Online`,
  `ONE PIECE`, `Gintama Season 4`. `Completed`, `Planning`, `Dropped` and `Paused` are populated
  too — every status has entries, deliberately. The recorder leaves out Ecchi and 18+ titles even
  when the account has them, so the Library can be shorter than the account itself. The CI build's
  only adult titles are made up and start with `18PLUS CANARY`; with adult content off, which is
  the default, none of them should ever render.
- **Library › Manga**: `Reading` has `Shingeki no Kyojin` and `ONE PIECE`; `Completed` has
  `Chainsaw Man`.
- **Media details** (ONE PIECE): `Luffy D. Monkey`, `Zoro Roronoa` — family-name-first, because
  names render from `userPreferred` resolved against the account's Staff Name Language (#130).
  The heart is `FavoriteToggle`; studio chips carry the accessibility description
  `Open studio <name>`.
- **Discover**: `Currently Airing`, `Trending Now`, `Top Anime`, `View All ›`
- **Search tab**: only recorded queries resolve — `no`, `one`, `ka`. Anything else is a
  `FIXTURE MISS`, not a stub quirk: replay has no recording for it and says so in logcat.
- **Manga** (#12) — also reachable by `driver.ps1 deeplink <id>`, which is the fastest route:

  | id | What it is | Why it exists |
  |---|---|---|
  | `53390` | Shingeki no Kyojin manga, 141ch / 34vol, chapter-tracked | The rich one — tags, rankings, external links, stats, characters, staff, and a relation back to the anime. Drives the completion flow. |
  | `30013` | ONE PIECE manga, RELEASING, volume-tracked | Chapters and volumes both null, which is what AniList returns for *every* publishing series: no cap, no progress bar, unbounded +1, prompt reads "Enter volume". |
  | `105778` | Chainsaw Man, Completed, both counters set | Chapters win over volumes — the case that proves the unit is inferred, not just "has volumes". |
  | `85199` | AoT: No Regrets, off-list | No list entry, so this is the only way to reach the details page's **Add to List**. |
  | `85476` | No Regrets Prologue, ONE_SHOT, 1ch / no volumes | The singular chip (`1 Chapter`) and a Chapters chip with no Volumes chip beside it. |
  | `85470` | Mushoku Tensei, NOVEL, 334ch / 26vol | AniList files novels under type MANGA; proves the page keys off type, not format. |

  Manga search honours `isAdult` exactly as anime search does. The 18+ canary is synthetic and
  spliced into replayed responses by `AdultCanary` (#134), not a recorded fixture.

---

## Run (human path)

Deploy from Visual Studio / `dotnet build -t:Run`, or just `driver.ps1 up` and
look at the emulator window. Useful for OAuth-dependent work — the CI stubs are
the only scriptable way past sign-in, so testing the *real* auth flow means
building without `-p:CiBuild=true` and tapping through the browser yourself.

---

## Test

```bash
dotnet test tests/AniSprinkles.UnitTests/AniSprinkles.UnitTests.csproj -c Debug
```

Pure-algorithm + XAML-well-formedness tests only; no device needed. They do **not**
cover PageModels or any UI, so a green run says nothing about whether the app
works — that is what the driver and DevFlow above are for.

The UI journeys (#131) run against the app this skill launches: after `up`, pass the agent port
`launch` printed and this worktree's device.

```powershell
dotnet test tests/AniSprinkles.UITests/AniSprinkles.UITests.csproj -c Debug --test-parameter AgentPort=<port> --test-parameter Device=<serial>
```

They need adb, found through `ANDROID_HOME`, `ANDROID_SDK_ROOT` or the PATH — locally, set
`ANDROID_HOME` to the SDK `driver.ps1 env` reports. They switch tabs with a real `adb shell input tap`,
because DevFlow's tap on a tab skips a pushed page's `OnNavigatedTo` (`.claude/rules/testing.md`, UI journeys). Use a
`-p:CiBuild=true` build: they refuse to run unless signed in as the test account, and the ones
that move or complete titles skip on any build that does not replay fixtures. About 2 minutes for all 12.

---

## Gotchas

- **A Java GC does not free MAUI views.** `am dumpheap` and Android Studio's "force GC" collect
  only the Java heap, and every MAUI view's native peer is held by a global reference from .NET,
  so a discarded list cell stays in `dumpsys meminfo`'s `Views` count until a .NET collection has
  run as well. Before reading `Views` or PSS for a leak, call the app's `force-full-gc` DevFlow
  action (`maui_invoke_action`; `maui_list_actions` lists it): a .NET full GC then a Java GC, twice.
  #205 read 1,183 views after `am dumpheap` and 543 after this, from the same state.

- **One Android SDK, and everything points at it.** The build and the driver use
  `C:\Program Files (x86)\Android\android-sdk`. `ANDROID_HOME`, PATH's
  `platform-tools` and `JAVA_HOME` (`C:\Program Files\Android\openjdk\jdk-21.0.8`)
  are set to the same install, because that is what the `maui` CLI and a bare `adb`
  read. A second SDK anywhere on PATH means two adb versions, and each one kills the
  other's server on start — dropping every `adb reverse` / `forward` mid-session,
  DevFlow's included. Android Studio's `%LOCALAPPDATA%\Android\Sdk` was exactly that
  until it was removed on 2026-11-12. `maui doctor` shows which SDK and JDK it
  resolved; `driver.ps1 env` shows the driver's.

- **Git Bash rewrites device paths.** `adb shell df /data` from Bash becomes
  `df 'C:/Program Files/Git/data'`. Prefix with `MSYS_NO_PATHCONV=1`, or just use
  the driver (PowerShell, unaffected). This silently returns empty output rather
  than erroring, which is how it burns you.

- **Never pipe `adb exec-out screencap -p` into a PowerShell redirect** — the PNG
  comes out corrupt (text encoding + CRLF). `driver.ps1 shot` writes on-device and
  `adb pull`s it back, which is byte-exact.

- **`adb shell` mangles output you intend to parse** (LF→CRLF). The driver uses
  `exec-out` everywhere it reads.

- **Separate `maui devflow` calls trip a ~10 s mutation lease.** Every CLI invocation is a new
  session, and a tap takes a short lease on the app; the *next* process to mutate inside that
  window is refused with `Another DevFlow session is driving this app (MAUI CLI)` (exit 1,
  `retryable: false`). Put consecutive taps / fills in one `maui devflow batch`, or use the MCP
  server, which is one session. Read-only calls (`ui tree`, `ui query`, `logs`, `network list`)
  never take the lease.

- **`batch` only runs `ui` and `webview` lines.** `storage … set` / `delete` are refused there
  and refused one-shot even with no lease held — secure-storage and preference *writes* go through
  the MCP tools (`maui_secure_storage_set`, `maui_preferences_set`). Reads work from the CLI.

- **Tap the element that owns the gesture.** DevFlow invokes the element's recognizer, not a
  screen coordinate, so a `Label` inside a card answers `400 … not tappable`. Library cards carry
  `MediaCard` on the element with the `TapGestureRecognizer`; anything else, `ui hit-test x y`
  lists the stack at that point and the owner is one of the outer entries.

- **`Tab_<route>` ids are element ids, not `AutomationId`s.** `ui tap Tab_search` works;
  `ui tap --automationId Tab_search` finds nothing. Tab taps go through MAUI, so the Search tab's
  keyboard (which covers the tab bar) does not get in their way.

- **Query output is JSON, and `--format compact` keeps it to id / type / text / automationId /
  bounds.** `bounds` are relative to the parent; `windowBounds` (in the full form) are on screen.

- **`SearchPageModel` is a singleton, so the Search tab keeps its query forever** —
  leaving the tab, backing out of the app entirely, and coming back still shows the
  old query and its results. That is deliberate, not a bug. `ui clear --automationId
  SearchEntry` if a test needs the idle prompt back. Discover no longer has a
  search bar at all, so a `--wait-until` on `Trending Now` timing out there means something
  else went wrong.

- **`back` at a tab root exits the app silently** — no confirm dialog, you just
  land on the launcher and every subsequent lookup fails. `driver.ps1 resume` gets you back in
  ~3s. Prefer `ui tap Tab_<route>` over `back` for switching tabs.

- **Network capture records the `Authorization` header verbatim** — a documented exception to
  "bearer tokens are always redacted" (`AGENTS.md`), as is `storage secure-storage get` on the
  token's key. In a fixtures build that is
  `CIAuthService`'s fake token. In a real-auth Debug build (after `seed-token`) `network detail`
  shows your real AniList token — readable from this PC only (the agent and its forward are on
  loopback; the broker listens on every interface but answers `403 loopback required` to anything
  else, a faked `Host: localhost` included; browser origins are refused). Anything an agent
  session reads, though, is sent to the model with that session.

- **`dotnet watch` hot reload works on small pages only.** A static `Label.Text` edit on
  `FeedPage.xaml` applied in ~5 s and refreshed the open page; the same edit on the 1,330-line
  `MediaDetailsLoadedContentView.xaml` never applies — Roslyn's closure analysis pins a core for
  minutes and the watcher stops picking up saves. Use `driver.ps1 build` for that page. Details on
  #170.

- **A plain `dotnet build` silently clobbers the deployable APK.** Running
  `dotnet build src/AniSprinkles/AniSprinkles.csproj -c Debug -f net11.0-android` to check for
  warnings is fine, but it omits `-p:EmbedAssembliesIntoApk=true` and leaves a
  ~22 MB *Fast Deployment* APK where the ~150 MB one was. Installing that gives a
  process that dies instantly, before any managed code, with no .NET stack trace —
  just `SIGABRT` and, buried in logcat:

  ```
  E monodroid: CLR error: Failed to load System.Private.CoreLib.dll (error code 0x80070002)
  F monodroid: Failed to initialize CoreCLR. Error code: 80070002
  ```

  It reads like a crash in your change and is not one. **Check the APK size** — if
  it is ~22 MB rather than ~150 MB, that is the whole story. Rebuild with
  `driver.ps1 build` (which passes both flags) before installing. Fast Deployment
  keeps its files outside the app (`/data/local/tmp/fastdeploy2/<package>` on .NET 11), so if the
  failure persists after a correct rebuild, uninstall the package before reinstalling.

- **The debug APK is ~150 MB and installs land on `INSUFFICIENT_STORAGE`** once the
  AVD's `/data` gets tight (mine had 570 MB free and still failed). `driver.ps1
  install` detects it, uninstalls the old copy, and retries. Note that `adb install`
  prints `Failure [...]` and can still exit 0 — the driver parses the output text,
  so don't trust a bare `adb install`'s exit code.

- **Every driver command targets one device via `adb -s`**: `ANDROID_SERIAL`, else
  this worktree's claim, else a free device (see *One device per worktree*). With
  several free devices and no claim, it stops and lists them rather than letting
  `adb` fail with a bare "more than one device/emulator" partway through a flow.
  `driver.ps1 env` shows every device, who holds it, and which one this worktree
  resolves to. To pick one by hand:

  ```bash
  ANDROID_SERIAL=emulator-5554 pwsh -NoProfile -File .claude/skills/run-app/driver.ps1 shot home
  ```

- **`boot` reuses a device only if it is the AVD you asked for.** A different
  AVD does not count, so `boot tablet_h-dpi_13_5in_-_api_36_0` starts that tablet
  even with a Pixel online. A worktree holds one device, so that also releases the
  Pixel. It waits for `sys.boot_completed` on reuse too, because `device` state only
  means adb can talk to the emulator, not that Android finished booting.

- **DevFlow's port forwards are host-wide, and nothing ties one to its agent's device.**
  On 2026-11-17 agent port 10243 forwarded to `emulator-5556` while its app ran on
  `emulator-5554`, so `--agent-port 10243` alone failed with `Cannot connect to
  agent`. `launch` and `driver.ps1 devflow` re-point the forward at this worktree's
  device every time. A bare `maui devflow --agent-port` call gets no such guarantee.

- **Cold launch is ~19s** (`TotalTime: 18697`) — Debug MAUI with embedded
  assemblies. `driver.ps1 launch` polls for the process, so it returns before the
  UI has content. `ui query … --wait-until exists` is what tells you the page actually rendered.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| `PANIC: Cannot find AVD system path. Please define ANDROID_SDK_ROOT` | You launched the PATH emulator. Use `driver.ps1 boot`. |
| `adb server version doesn't match this client` | Two adb versions fighting. `adb kill-server`, then let the driver restart the right one. |
| `INSUFFICIENT_STORAGE: Failed to override installation location` | `driver.ps1 install` handles it; if it still fails, wipe the AVD from Device Manager. |
| `Another DevFlow session is driving this app (MAUI CLI)` | Two mutating CLI calls inside the lease window. Put them in one `maui devflow batch`, or wait ~10 s. |
| `… not tappable` (HTTP 400) on a `ui tap` | You tapped a child of the element with the gesture. `ui hit-test x y` and tap the owner. |
| `maui devflow list` shows no agent, or `launch` says `no agent with pid … registered` | The broker was not up when the app started. `driver.ps1 launch` (it starts the broker and the `adb reverse` first); without a broker the agent still answers on `--agent-port 9223` after `adb forward tcp:9223 tcp:9223`. |
| `No elements found matching automationId=…` right after it worked | You probably backed out to the launcher, or are on another page. `ui tree --depth 3` to see where you are, then `driver.ps1 resume`. |
| `maui android sdk …` / `maui doctor --fix` fail with `exit code 255` | The cmdline-tools 23.0 `sdkmanager.bat` shim breaks on the `(x86)` in the SDK path. It was patched locally on 2026-11-12, and a cmdline-tools update reverts the patch. Re-check with `maui android sdk list`. DevFlow itself does not use it. |
| `More than one free device — set ANDROID_SERIAL to choose` | Several unclaimed devices and none is this worktree's. `driver.ps1 up` claims one (or boots its own), or pick with `ANDROID_SERIAL=<serial>`. `driver.ps1 env` lists them. |
| `Every attached device is claimed by another worktree` | Other sessions hold them all, and none counts as finished yet (see *A finished session's claim is freed*). `driver.ps1 up` boots this worktree its own read-only instance. `driver.ps1 claims` shows who holds what, and marks finished claims with the reason. |
| `freed <serial> from finished worktree …`, and that worktree still wanted it | Its PR had merged, its tree was clean and it had gone 15 min without a turn. Run `driver.ps1 up` there to get a device back. If this keeps happening, the rule needs adjusting. |
| `A writable instance of <avd> is running` | An emulator started outside the driver (Device Manager, Visual Studio, or a pre-#203 driver) blocks every `-read-only` boot of that AVD. Shut it down (`ANDROID_SERIAL=<serial> driver.ps1 kill-emu`), or use it deliberately with `ANDROID_SERIAL`. |
| `Only N GB of RAM free; booting another emulator needs M GB` | Too many emulators, a build running, or other boots in progress (each counts as 6 GB until it finishes). Wait for the build, or `driver.ps1 claims` and shut down one nobody needs. A finished session's emulator of the AVD asked for is freed and reused before this check, so those left are live or on another AVD. |
| `Cannot connect to agent at localhost:<port>`, or the UI you see belongs to another build | The agent port's `adb forward` points at another device, or a bare `maui devflow` found another worktree's app. Use `driver.ps1 devflow …`; `driver.ps1 launch` re-binds. |
| `No DevFlow agent is bound to this worktree` | `driver.ps1 launch` (or `up`) has not run since the app started, or the agent never registered. Run `launch`. |
| `Timed out after 30s waiting for the device-claim lock` | Another driver command has held the claim lock for 30 s, usually one stuck on a cold `adb` start. Retry; if it keeps happening, look for a hung `pwsh` running `driver.ps1`. |
| `adb forward tcp:<port> to <serial> failed … refusing to use a forward that may lead to another device` | The forward could not be re-pointed at this worktree's device (device offline, port unbindable), so `devflow` stops rather than drive whatever the old forward reaches. Check `driver.ps1 env`, then `launch` again. |
| `launch` logs `port <n> (pid <p>) is not this device's agent — skipped, …` or `… is bound by the worktree holding <serial> — skipped` | Another emulator's app has the same pid. Expected and harmless: `launch` never touches a port another worktree has bound, checks every other match through this device's forward, binds the one that answers, and puts the borrowed forward back. If the owner has dropped off adb meanwhile, the forward is removed instead, and the log says so. A `WARNING: … still points at this device` means even that failed: run `adb forward --remove tcp:<n>`. |
| `<serial> still running 30s after the kill`, or `adb emu kill on <serial> failed` | `kill-emu` keeps the claim until the emulator is really gone, so a hung one is not handed to another worktree. Close it from its window (or end its `qemu-system-x86_64`), then `driver.ps1 release`. |
| `sys.boot_completed never reached 1 after 180s` | The emulator attached to adb but never finished booting. Check the emulator window; a wipe-data from Device Manager usually clears it. |
| `AVD <name> never attached to adb`, and `emulator`/`qemu-system-x86_64` are running but idle (well under 1s CPU, no port in the 5554-5600 range listening) | A stale AVD lock. qemu starts, finds the AVD claimed, and hangs instead of exiting — so each retry silently adds another hung pair. Kill every `emulator`/`qemu*` process, then delete `~/.android/avd/<name>.avd/*.lock` (`hardware-qemu.ini.lock`, `multiinstance.lock`) and boot again. Run `emulator -verbose` to confirm: it prints `Running multiple emulators with the same AVD`. Check acceleration first with `emulator -accel-check` to rule out WHPX. |
| `df 'C:/Program Files/Git/data': No such file` | Git Bash path mangling — `MSYS_NO_PATHCONV=1`. |
| App runs but shows the signed-out screen | You built without `-p:CiBuild=true`. Rebuild with `driver.ps1 build`. |
| App dies instantly, `SIGABRT`, no .NET stack | APK is ~22 MB not ~150 MB — a plain `dotnet build` overwrote it. `driver.ps1 build`. |

For deeper on-device diagnostics (ANR / jank / Glide cascades / NAVTRACE timings),
switch to **`/device-debug`** — it has the full log-collection and interpretation
workflow. `driver.ps1 logcat` and `driver.ps1 applog` are the quick versions.
