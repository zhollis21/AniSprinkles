---
name: self-review
description: "Run automatically after any code changes in this session. One full pass: fix the clear issues, re-check what the fixes touched, then present a summary that says what was found and fixed. The fresh-eyes review is /code-review, run once before a PR. Ask the user immediately at any genuine decision point or unexpected discovery before proceeding."
allowed-tools: Read Glob Grep Skill Bash(dotnet *)
---

# Review

Make one full pass, fix the clear issues, then re-check only what the fixes touched, with the build and tests green. Do not loop the whole review: the session that wrote the code keeps missing the same things, and the independent look is `/code-review`, run once before the PR opens (`AGENTS.md`, Before opening a PR). If at any point you reach a decision where the correct fix is unclear or has significant consequences, stop and ask the user before continuing.

Review all code written in this session against the checklist below. Fix every clear issue before presenting, and keep a short note of each for the summary.

**Run this generatively, not confirmationally.** The failure mode is reading the code and tests you just wrote and asking "does this look right?" — that question can only confirm what is there. It cannot find what is missing, because what is missing is not in the list you are reading. For every checklist item, derive from the code what *should* exist, write that down, and diff it against what does. Items that are binary and greppable (a suppression, a stale reference, an unused using) survive the lazier reading; items needing enumeration — test coverage above all — do not.

## Checklist

**Async paths**

- No fire-and-forget where the result matters
- No redundant awaits
- No unobserved task exceptions on background paths

**Concurrent paths**

- When background tasks exist, trace each concurrent execution path
- Ask: "if path A skips work because path B started, is the data path B produces guaranteed to be ready before path A uses it?"

**UI-thread safety**

- Every `[ObservableProperty]` or bound property is set from the UI thread
- After `await` with `ConfigureAwait(false)`, continuation may be on a pool thread — check all failure/revert paths that set bound properties

**XAML / styling**

- Implicit styles (`<Style TargetType="X">` with no `x:Key`) apply to **every** matching element — a locally-set property can be silently overridden. Verify each local style value actually takes effect.
- **MAUI `Background` (Brush) always wins over `BackgroundColor` (Color).** The app's implicit `<Style TargetType="Border">` sets `Background`, so any `Border` needing a custom fill must set `Background` (e.g. a `SolidColorBrush`), **not** `BackgroundColor` — otherwise the accent silently renders as the default card background. For dynamic colors, the binding/converter must produce a `Brush`.
- New views are not in the CI screenshot set by default — visual-only regressions (wrong/missing accent colors) won't be caught by screenshots, so check styling by reading, not just by trusting the build.
- **A change that alters what is drawn has been looked at, not just compiled.** Launch it with `/run-app`, navigate to the changed screen, take the screenshot and open it. Say in the summary which screen was looked at and what it showed — or, if no device was available, say that plainly rather than letting a clean build stand in for it. Reading the XAML catches the `Background`-vs-`BackgroundColor` class; it does not catch a label clipped by its row, a view that never becomes visible, or text the user finds missing before you do

**Execution trace**

- Walk the happy path end-to-end
- Walk every failure path end-to-end

**State lifecycle**

- State written on happy path (caches, Preferences, files) is cleaned up on sign-out, user switch, and toggle-off
- No orphaned visible state (e.g. posted notifications remaining in the shade after sign-out)

**Resource cleanup**

- All resources written on the happy path are handled in cleanup paths
- Cleanup not gated behind `if (changed)` when pruning/expiry should be unconditional

**Populate-from-server guards**

- Loading server state into bound properties uses a suppress flag to prevent side effects during population
- Side effects (permission dialogs, scheduling) handled explicitly after population completes

**API contracts**

- Verified what exceptions methods actually throw before catching them

**Public API surface**

- Changes to public/internal types considered for callers inside and outside the session's scope
- Breaking changes to shared types flagged explicitly

**Error handling**

- Failures visible to the user (via `ErrorReportService` / Sentry / UI state) rather than silently swallowed
- `catch { }` and `catch (Exception) { logger.LogDebug(...) }` patterns scrutinized — is swallowing actually correct here?

**Logging**

- New error paths have log statements at the right level
- No logging inside tight loops or hot paths that could flood logcat/file log
- Log messages use structured parameters, not string interpolation

**Sentry breadcrumbs**

- Breadcrumbs are added at decision points and major state transitions (auth, navigation, list mutations, settings changes, notification scheduling), not on every method entry
- Auth and permission decisions trace **both** branches of the dialog — confirmed and canceled — because "did the user actually sign out / grant permission" is high-value context for crash reports and support
- Reversible or repeatable user actions (delete-from-list, mark-complete) breadcrumb the **confirmed** branch only — skip the cancel breadcrumb to avoid breadcrumb buffer noise from accidental opens
- Categories are consistent with existing usage: `auth`, `navigation`, `settings`, `notification`, `list`, `http`, `state`
- Type tag matches the source: `user` for user-initiated actions, `state` for system/automatic transitions, `http` for network
- Breadcrumb messages include enough identifying context to be useful in a trace (e.g. entry id, media id) without leaking PII (no titles, no usernames in the message)

**Tests**

Judge coverage from the API surface, never from the test list. **Full coverage is not the same as tested** — coverage measures which lines *ran*, not which inputs were *considered*, so a page model can be at 100% line coverage and still accept values nobody thought about. Before deciding the tests are thorough, **build the matrix**: every public entry point down one axis, every class of input a caller can actually pass across the other — valid, sentinel (`default`, `null`, the empty collection), boundary (zero, one, one-past-the-last, `MaxValue`), malformed, and stale. Tick the cells that have a real test. Then name the empty cells out loud and decide deliberately which to fill and why the rest can stay empty. An empty cell nobody named is an oversight; an empty cell with a stated reason is a decision.

- New behavior has new tests; changed behavior has updated tests
- **Bug fixes include a regression test written first and seen to fail.** If the fix landed first anyway, revert it, confirm the test goes red, and restore — that is worth the two minutes (`.claude/rules/testing.md`). A test that has never failed is indistinguishable from one asserting the wrong thing
- **Mutation-check every assertion that protects an invariant that matters.** Break the invariant on purpose — weaken a comparison, delete a guard clause, drop half a compound condition — confirm the test goes red, then restore. This applies to new code, not only to bug fixes: a test that has never been seen to fail may be passing for a reason unrelated to what it claims, and coverage will not reveal that, since the lines still run. Say in the summary which invariants were mutation-checked and what the mutation was
- Tests cover failure paths, not just the happy path — and *every* failure path the code can take, not one representative sample. Four classifier branches want four cases, not one that happens to hit the first
- **Destructive operations get their own invalid-input tests, separate from the read operations.** A stale or malformed id that reads the wrong entry is a bug; one that deletes or overwrites an entry is a worse bug, it runs through different code, and afterwards it looks like legitimate behaviour. Testing the read path does not cover the write path
- **Where two branches interact, test the crossing in a single sequence** — a cache that fills and then expires, a page that seeds and then re-seeds under a changed setting, a save that fails and is then coalesced into a second pass. Each branch tested alone can pass while the handover between them is broken
- **Invariants that hand-maintained bookkeeping can violate get asserted directly** — a count kept alongside a collection, a dirty-marker set kept beside the values it tracks, a parallel index. Drive a mixed sequence of operations, then assert the two agree, rather than trusting each operation to have maintained it
- Values round-trip at the extremes of their own type, not just at comfortable mid-range values — this is what catches a narrowing cast or a silent clamp
- **An enum parameter is an `int` with names.** `(MediaKind)999` casts in silently, and full coverage will not catch it because the lines still run. Any public API or converter taking an enum has a case for an undefined value
- A collection handed out through a read-only interface can still be downcast and mutated unless it is genuinely read-only — test that, rather than trusting the declared type
- **Ask what is untested that could have been testable, not just whether what you wrote is tested.**
  `tests/` references `src/AniSprinkles.Core/` only, so anything left in the MAUI app project is
  unreachable — and that is where bugs hide, because nothing is watching. For each piece of new or
  moved logic sitting on the app side, ask whether it is genuinely platform-bound (WorkManager, a
  `PendingIntent`, an Activity callback) or merely *next to* something that is. Parsing, windowing,
  branching and failure classification are almost never platform-bound, and pulling them into Core
  behind a delegate or an `HttpMessageHandler` seam is usually a few lines. Existing fakes —
  `ScriptedGraphQlHandler`, `FakePreferences`, `ManualTimeProvider` — mean the seam is normally the
  only work.
- **Check the Core-side call sites of anything you changed, not only the code you wrote.** A page
  model that writes a preference, or a service wired through DI, is testable even when the thing
  consuming it is not — and those wiring tests are what stop a rename passing green while the
  feature is dead.
- **A guard that cannot be reached, and cannot be reached in a test either, is unverifiable code** —
  prefer deleting it over shipping it, unless a seam that exists for real reasons already makes it
  testable. A defensive branch nobody can drive is one nobody has seen work, and every later reviewer
  will spend time reasoning about it

**Build & test health**

- `dotnet build` passes with zero warnings
- `dotnet test` green locally before presenting
- **No `#pragma warning disable`, `#nullable disable` or `!` null-suppressions — at all, without explicit approval.** A justifying comment is not enough; ask first. Restructure instead: an early return, an `is not X y` pattern, or a guard clause almost always removes the need.

**Dead code**

- After refactors: removed usings, unreferenced private members, unused parameters, orphaned files
- No commented-out code left behind

**Did we build what was asked?**

- Go back to the issue and the approved plan and check each acceptance criterion, agreed number and out-of-scope line against the diff. `/code-review` looks for bugs in the code, not for a requirement nobody built, so this is the only step that catches one

**Scope discipline**

- Change stays within what the task required — no opportunistic renames, reorders, or unrelated fixups bundled in. If unrelated issues are spotted during the work, note them and consider filing an issue rather than fixing them in the same change
- No half-finished work (stubbed methods, `throw new NotImplementedException()`, empty branches) unless tracked by an issue referenced in a comment

**Conventions**

- New code matches surrounding style (naming, file organization, access modifiers, async patterns)
- New abstractions follow existing patterns rather than introducing parallel ones
- Simplest implementation that does the job — no caching, hand-tuning or lower-level work without a specific identified need (`AGENTS.md`, Engineering principles)
- **Verify claimed precedent instead of recalling it.** Before a decision rests on "the neighbouring code does this" — go read that code. Precedent recalled from memory is usually right about the pattern and wrong about the detail, and the detail is what settles the question: whether that continuation is actually on the UI thread, whether that surface actually pins the flag, whether that suppression was actually approved. One grep, before the justification, not after someone challenges it

**Comments and docs**

- Match the final code, not an earlier draft
- **Widening what something accepts or reports includes its documentation.** When a rule starts firing for a second case, or a type starts accepting a third kind of caller, the summary that named the first one becomes wrong in the same change — and wrong in the way nobody notices, because it still reads as a sentence about the code. Re-read the doc comment of anything whose reach you changed, and audit the whole set rather than the line you touched

**TODOs**

- No new `TODO` / `FIXME` / `HACK` left behind unless tracked in an issue (reference the issue number)

**All callers/call sites**

- Checked existing code that interacts with what changed

**Commit-readiness**

- If multiple commits are planned, each builds and tests green on its own

**Documentation**

- Check all repo docs for sections that need updating based on the changes: `README.md`, `AGENTS.md`, `CLAUDE.md`, the area rules in `.claude/rules/`, and any relevant skill files under `.claude/skills/` (e.g. `project-architecture`, `airing-notifications`, `device-debug`)
- Look for stale references to architecture, services, conventions, build steps, or patterns touched in this session
- If updates are needed, make them before presenting the summary

## Summary Format

Present:

1. What was done and why (brief)
2. Architectural tradeoffs or non-obvious decisions
3. How the work was verified — which invariants were mutation-checked and what the mutation was, plus any matrix cell left deliberately untested and why; for a visual change, which screen was looked at on device and what it showed
4. What the review found and what was done about it, one line each; "nothing found" if so
5. Residual concerns where the right approach is genuinely unclear

Do NOT ask for approval on obvious decisions.
