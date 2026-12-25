---
paths:
  - "tools/**"
  - ".claude/skills/**"
---

# Calling the GitHub API from a Claude Code cloud session

Cloud sessions (claude.ai/code, the mobile app) reach GitHub through a proxy that
holds the real credentials outside the container. Its restrictions change how
tooling here has to be written, and none of them is configurable — setting
`GH_TOKEN` to a personal token lifts none of them. Ported from KingdomWatch,
which hit each of these first.

**GraphQL is refused**, except a pinned set of pull-request operations. Review
threads have no REST equivalent on github.com, so the proxy adds its own routes
(`GET .../pulls/{n}/ccr/review_threads`, `POST .../pulls/{n}/ccr/comments/{id}/resolve`
and `/unresolve`) keyed by comment id. github.com answers those with `404`, so
`Get-ReviewThreads` and `Resolve-ReviewThread` in `tools/GitHubApi.psm1` try the
`ccr/` route and fall back to GraphQL on that `404` — go through them (or
`Resolve-PrThread.ps1`) rather than calling either transport directly.

**`gh --paginate` breaks past the first page.** It follows GitHub's
`Link: rel="next"`, which points at the numeric-id form (`/repositories/{id}/...`),
and the proxy rejects that. It only fails once a collection outgrows one page,
so tooling looks healthy until it suddenly isn't. `Get-Paged` (and
`Get-GhPages.ps1` for the skills) walk `&per_page=100&page=N` by hand and throw
rather than truncate. **Cross-repository endpoints** (`search/issues` and
friends) are refused as well: use a repo-scoped endpoint and filter client-side.

**A skill cannot page in a shell loop.** The command-prefix allow rules match the
first word, so `for … do gh api … done` starts with `for` and gets bounced to the
permission classifier. `Get-GhPages.ps1` starts with `pwsh`, and its `-Format` /
`-Contains` filters stand in for `jq`, which is not installed on the Windows dev
machine.

`tools/` and `.claude/skills/` are clear of all of the above; keep them that way.
A `gh issue`/`gh pr` one-liner from memory is the likely way it creeps back in.
