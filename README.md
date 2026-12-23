<div align="center">
  <img src="StoreImages/AppIcon.png" width="140" alt="AniSprinkles app icon — a ginger cat sleeping on a pile of rainbow sprinkles" />

# AniSprinkles

A colourful .NET MAUI Android app for tracking your anime and manga with [AniList](https://anilist.co).

[![CI Build & UI Preview](https://github.com/zhollis21/AniSprinkles/actions/workflows/ci-build-and-preview.yml/badge.svg)](https://github.com/zhollis21/AniSprinkles/actions/workflows/ci-build-and-preview.yml)
[![Android Release](https://github.com/zhollis21/AniSprinkles/actions/workflows/android-release.yml/badge.svg)](https://github.com/zhollis21/AniSprinkles/actions/workflows/android-release.yml)
![Platform](https://img.shields.io/badge/platform-Android-3ddc84?logo=android&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-11-512bd4?logo=dotnet&logoColor=white)

</div>

---

## Screenshots

| Anime Library | Manga Library | Media Details | Character | Staff | Settings |
| :---: | :---: | :---: | :---: | :---: | :---: |
| ![Anime Library](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/anime_library.png) | ![Manga Library](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/manga_library.png) | ![One Piece Details](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/one_piece_details.png) | ![Luffy](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/character_details.png) | ![Mayumi Tanaka](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/staff_details.png) | ![Settings](https://raw.githubusercontent.com/zhollis21/AniSprinkles/ci-screenshots/main/latest/settings.png) |

> Screenshots generated automatically by CI from the most recently merged PR, using compile-time stub services — no OAuth token required. Earlier sets are kept in [`ci-screenshots/main` → `history/`](https://github.com/zhollis21/AniSprinkles/tree/ci-screenshots/main/history).

---

## Features

- **Library** — your anime and manga lists grouped by status (Watching/Reading, Rewatching/Rereading, Planning, Completed, Paused, Dropped) with collapsible sections, sort controls, and pull-to-refresh; an Anime/Manga sub-tab strip switches between them, and each half keeps its own sort
- **Discover** — Currently Airing, Trending Now, Top Anime, Top Movies, All Time Popular, and Upcoming Next Season rows (plus optional 18+ rows) with infinite scrolling and "View All" browse lists; works signed-out, and shows your list status on every card when signed in
- **Search** — debounced search across all of AniList on its own tab, with All/Anime/Manga type pills and infinite scrolling; works signed-out, and shows your list status on every result when signed in
- **Quick list actions** — long-press any title (in your list, Discover, browse, or search) to add it to a list or edit progress, rating, and status without leaving the page
- **Media details** — full AniList metadata for anime and manga alike: synopsis with Read more/Show less, scores, airing schedule or chapter/volume counts, genres, tags, rankings, studios, staff, related media, external links, and trailer
- **List entry editing** — update progress, score, and status directly from the details page; manga counts chapters, or volumes when that is what you track. Changes sync back to AniList
- **AniList sign-in** — OAuth implicit grant via the system browser; token stored in Android SecureStorage
- **Settings** — title language, score format, adult content toggle, notification preferences; settings synced from and saved to your AniList account
- **Airing notifications** — background WorkManager job polls AniList's public airing schedule every 15 minutes and posts local notifications when tracked episodes air
- **Error handling** — classified error views with retry across all pages; technical details toggle for debugging

---

## Planned

See the [open feature backlog](https://github.com/zhollis21/AniSprinkles/issues?q=is%3Aopen+label%3Afeature+sort%3Areactions-desc) on GitHub Issues.

---

## Building

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download) and the `maui-android` workload:

```powershell
dotnet workload install maui-android
```

```powershell
# Debug compile (type-check + analyzers). NOT an installable APK: without
# EmbedAssembliesIntoApk this leaves a ~22 MB Fast Deployment package that aborts
# at launch with no managed stack trace.
dotnet build src/AniSprinkles/AniSprinkles.csproj -c Debug -f net11.0-android

# Debug APK you can actually install (~150 MB)
dotnet build src/AniSprinkles/AniSprinkles.csproj -c Debug -f net11.0-android -p:EmbedAssembliesIntoApk=true

# Release AAB
dotnet publish src/AniSprinkles/AniSprinkles.csproj -c Release -f net11.0-android -p:AndroidPackageFormat=aab -o output

# CI build — compile-time stub services, no OAuth token required
dotnet build src/AniSprinkles/AniSprinkles.csproj -c Debug -f net11.0-android -p:EmbedAssembliesIntoApk=true -p:CiBuild=true
```

---

## Architecture

| Concern    | Choice                                                                                     |
| ---------- | ------------------------------------------------------------------------------------------ |
| Platform   | .NET MAUI Android-only (`net11.0-android`, min SDK 31)                                     |
| Pattern    | MVVM — CommunityToolkit.Mvvm (`[ObservableProperty]`, `[RelayCommand]`)                    |
| Navigation | Shell bottom tab bar + programmatic details routes (`media-details`, `character-details`, `staff-details`, `studio-details`) |
| Auth       | AniList OAuth implicit grant; redirect URI `anisprinkles://auth`; token in `SecureStorage` |
| HTTP       | Singleton `HttpClient` with `LoggingHandler` (Bearer token redaction)                      |
| Background | WorkManager periodic job for airing notifications                                          |
| Telemetry  | Sentry crash reporting (`SendDefaultPii = false`, no performance tracing)                  |
| Logging    | `ILogger` + rotating async file log (Debug only); minimum level `Information`              |

---

## CI & Release

- **`ci-build-and-preview.yml`** — runs on every PR: builds and unit-tests, builds a Release APK and launches it on the emulator, then builds with `-p:CiBuild=true` and captures and commits UI screenshots
- **`android-release.yml`** — triggers on GitHub Release publication: builds a signed AAB, uploads artifact and ProGuard mapping
- **`promote-release.yml`** — promotes between Play Console tracks (internal → alpha → beta → production)
- Version scheme: `ApplicationDisplayVersion` from release tag (`v1.2.3` → `1.2.3`); `ApplicationVersion` (versionCode) from `YYMMDDNNN`. Other builds show the nearest tag, branch and commit in Settings instead (e.g. `v0.15.0+12 · my-branch @ 6f69547`)

---

## Docs

| File                                       | Purpose                                                                                                                    |
| ------------------------------------------ | -------------------------------------------------------------------------------------------------------------------------- |
| [`AGENTS.md`](AGENTS.md)                   | Architecture reference, conventions, build commands, and AI agent instructions                                             |
| [`.claude/rules/`](.claude/rules/)         | Conventions for one area each (AniList API, UI, tests, CI fixtures and so on), loaded when that area is touched            |
| [`DEVELOPER_NOTES.md`](DEVELOPER_NOTES.md) | Local dev notes: error simulation, troubleshooting tips                                                                    |
| [`.claude/skills/`](.claude/skills/)       | Workflow slash commands: `/kickoff`, `/create-issue`, `/run-app`, `/device-debug`, `/self-review`, `/pr-feedback`, `/project-architecture`, `/airing-notifications` |
| [`.claude/hooks/`](.claude/hooks/)         | Claude Code hooks: `build-on-stop.ps1` builds whatever the session's changes can affect before handing back, and blocks on any error or warning |
