---
paths:
  - "src/**/*Fault*"
  - "src/AniSprinkles.Core/Services/FaultInjection/**"
  - "tests/**/*Fault*"
  - ".claude/skills/run-app/**"
---

# Fault injection (runtime, no rebuild)

Every **Debug** build compiles in fault injection, **disarmed**. It is armed over adb against the
running app, so changing what fails costs a broadcast rather than a ~3 minute rebuild (#125). It
replaced the `-p:ErrorSim=true` flag, which no longer exists.

```powershell
pwsh .claude/skills/run-app/driver.ps1 fault GetStudio NotFound next          # client layer
pwsh .claude/skills/run-app/driver.ps1 fault Studio NotFound next -layer http # same op, wire name
pwsh .claude/skills/run-app/driver.ps1 fault any delay next -delay 4000
pwsh .claude/skills/run-app/driver.ps1 fault clear
```

- **It decorates `IAniListClient` rather than replacing it**, so it *composes with the CI stubs*: a
  real screen loads from the fixtures and then the next call breaks. `ErrorSim` failed every call, so
  the screen whose error state you wanted was unreachable — which is why the details pages' error and
  retry states had never been seen on a device.
- **Deterministic scopes only** — `next`, `always`, `firstn:N`, `everynth:N`. No randomness: a fault
  you cannot re-run is not a fixture.
- **`Delay` is independent of failure.** Latency with no error kind is the only way to open the
  cancellation and interlock windows that #116's defect family lives in.
- **Two seams.** `-layer client` (default) decorates the client and works with CI stubs.
  `-layer http` injects into the `HttpClient` pipeline so `AniListRateLimitHandler`,
  `SendAsync`'s retry-once and `AniListErrorClassifier` all run for real — that one needs a real
  signed-in session and does **not** work with `-p:CiBuild=true`.
- **`op` means a different thing per layer, and a miss is silent.** At `client` it is the
  `IAniListClient` method name (`GetStudio`); at `http` it is the GraphQL `operationName`
  (`Studio`) — that is all the handler can see in the request body. They do not reduce to one
  another: `GetMediaListAsync` is `MediaListCollection` over the wire and `SearchMediaPageAsync`
  is `Search`, so no `Get`/`Load`/`Async` stripping would unify them and none is attempted. A
  targeted http profile that misses logs `FAULT http no match` with the operation it actually saw.
- **A profile fires at one layer only.** Both seams share one `FaultState`; without the layer tag a
  single armed profile would fire twice for one logical call.
- Everything is behind `#if DEBUG`, including the exported `BroadcastReceiver`, so none of it can
  reach a Release build — hence no Release guard target, unlike `-p:CiBuild=true`.

See `DEVELOPER_NOTES.md` for the scenario recipes and `/run-app` for the driver verbs.
