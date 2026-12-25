---
name: pr-feedback
description: "Pull and evaluate open PR review comments for this repository. Use when asked to address PR feedback, review open comments, or work through reviewer notes."
allowed-tools: Bash(pwsh "${CLAUDE_SKILL_DIR}/../../../tools/Get-OpenPrComments.ps1") Bash(pwsh "${CLAUDE_SKILL_DIR}/../../../tools/Resolve-PrThread.ps1":*) Bash(gh api repos/:*) Bash(git *) Bash(dotnet *) Read Glob Grep Edit Write AskUserQuestion
---

# PR Feedback

## PR Comments

!`pwsh "${CLAUDE_SKILL_DIR}/../../../tools/Get-OpenPrComments.ps1" && cat "${CLAUDE_SKILL_DIR}/../../../tools/pr-comments.md"`

The session may have started outside this repo, such as in its parent folder. Run every
command below from the checkout that has the PR branch, which may be a worktree.

## Sync before you evaluate anything

The comments above came from GitHub. Your working tree did not. Evaluating remote
feedback against a stale local checkout is the fastest way to reach a confident
wrong answer — you tell the user a reviewer is mistaken, when the code they are
describing is real and simply isn't on your disk.

```bash
git fetch origin --quiet
# REST, not `gh pr view`: every `gh pr`/`gh issue` subcommand is GraphQL-backed and
# is refused from a Claude Code cloud session. See AGENTS.md, "Calling the GitHub
# API from a Claude Code cloud session".
gh api repos/zhollis21/AniSprinkles/pulls/<pr> \
  --jq '{headRefName: .head.ref, headRefOid: .head.sha, baseRefName: .base.ref}'
git log --oneline -1 HEAD                  # compare against headRefOid above
git rev-list --count HEAD..origin/<headRefName>   # 0 = you have every pushed commit
```

Three ways this bites here specifically:

- **Suggestions committed in the GitHub UI.** Accepting a reviewer's suggested
  change creates a commit directly on the PR branch. It exists on the remote and
  nowhere locally, so the fix looks unapplied and you "fix" it a second time.
- **A comment that is already addressed.** A later push can resolve feedback that
  the thread list still shows as open. Check whether the cited line still says what
  the comment quotes before deciding the concern is live.
- **A moved base.** Reasoning like "this conflicts with how `main` does it" is only
  as good as your `origin/main`. Fetch before making that argument.

If local is behind the PR branch, pull before evaluating. If you cannot — dirty
tree, mid-rebase — say so explicitly and treat every code claim as provisional
rather than quietly reasoning from the stale copy.

## Suppressed comments are not optional reading

Copilot posts some findings as inline threads and files the rest under
**Suppressed comments** inside its review body — findings it generated but chose
not to raise as threads. They appear nowhere in the PR's comment list, so nothing
marks them read, nothing resolves them, and they are easy to never see at all.

They are often the sharpest ones, because the suppression is about Copilot's
confidence, not the finding's importance. A suppressed comment on #161 was the
only thing that caught `SaveMediaListEntry` recording deletes but not saves.

`Get-OpenPrComments.ps1` now unwraps the `<details>` block these live in, so they
land in the report under a `Suppressed comments` heading. Read that section with
the same seriousness as the inline threads.

Two things to know when acting on one:

- **There is no thread to resolve.** Suppressed comments have no `databaseId` and
  no `reviewThread`, so the reply/resolve flow in Step 3 does not apply. Address
  the finding in code, and say what you did in the PR description or a general PR
  comment instead — otherwise there is no record that it was considered.
- **They can be stale in a way threads are not.** A thread gets marked Outdated
  when its line moves; a suppressed comment never does. Check the cited code
  before assuming the concern is still live.

## Step 2: Evaluate Each Comment

**Present the whole picture before asking anything.** Write an overview in the
conversation first, one entry per comment, so the user reads every finding with
its evaluation before a single question lands. A question arriving cold asks the
user to re-derive the reviewer's point and your view of it before they can
answer; the same question after the overview is answerable in a word.

For each comment, the entry says:

1. **What the reviewer found**, in a sentence — not a paste of the comment.
2. **Whether it is valid**, and why. Reviewers can be wrong: check the cited line
   against the synced checkout, check whether a later push already addressed it,
   and check the claim against the code rather than accepting it. Say "not an
   issue — here's why" as readily as "valid".
3. **If valid, what to do about it.** Match the depth to the decision:
   - **Open-and-shut** — one obviously right fix and nothing to weigh (a missing
     guard, a stale comment, a test the rule plainly requires): state the fix in
     a line and move on. Do not manufacture alternatives for it.
   - **A real choice** — two or more fixes that lead to different code, or a fix
     with a cost worth knowing about: say in prose what each direction costs and
     which you recommend, and leave the choosing to the popup below rather than
     rendering a menu here.

Then ask. Use `AskUserQuestion` for the real choices, batched into one call; for
the open-and-shut ones and the non-issues, ask for a single go-ahead rather than
a question apiece. Wait for the answer before implementing anything — do not
silently fix a comment, and do not assume a comment is valid because a reviewer
posted it.

## Step 2b: Hunt for the siblings of every valid finding

A reviewer's finding is one instance of a class. The reviewer cited the line it
happened to notice, not every line the same reasoning applies to — and a fix that
covers only the cited line leaves the rest of the class in place, now with a
false sense that it was looked at.

So for each finding you judge valid, before the overview goes to the user, name
the class it belongs to and search the branch for other members — the siblings
belong in the overview, so the one go-ahead covers them too:

- **Name the class in one line.** Not "the missing `Referer` on line 412" but
  "any path that reaches AniList without the header its filter accepts". Not
  "`SearchPageModel` re-reads the adult flag per page" but "any surface that
  pages without pinning the flag its page 1 was seeded under". Not "this
  `catch (OperationCanceledException)` won't fire" but "any cancellation path
  that reads the exception type rather than the token".
- **Enumerate, don't skim.** For a "this seam is bypassed" class, list every
  caller of the thing being bypassed. For a UI-thread class, list every
  continuation that writes bound state, not just the one cited. For a
  hard-coded-constant class, `grep` the literal across
  `src/AniSprinkles.Core/`, `src/AniSprinkles/` and `tests/`, not just the file
  cited. For a filter class, check all four browse surfaces — Library included,
  since it is the one that filters client-side.
- **Include the code the PR did not write.** The class rarely stops at the diff.
  The `Referer` header sits in two places on purpose (#160) precisely because the
  class is "every path to AniList", and a worker that has always bypassed the
  client is the same finding as a new path that does.

Report the siblings alongside the original in the overview — "Copilot found X at
A; the same class also lives at B and C; D looked like a member and is not,
because …" — and fix them under the same go-ahead. A sibling that is a judgment
call rather than open-and-shut goes to the user like any other real choice. Each
fixed sibling gets its own failing test first where the boundary allows one; a
sibling nobody tested is a sibling nobody proved.

This is where the review pays for itself: the cited line is almost never the only
one, and the siblings are never in a comment.

## Step 3: Resolve threads and keep the PR current

Don't leave handled comments open — the open-comment list should only ever show feedback you haven't dealt with yet.

- **Non-issue (after the user agrees it isn't one):** reply explaining why, then resolve the thread.
- **Fixed:** once the fix is pushed, changing the line usually makes the bot auto-mark the thread Outdated/Resolved; if a thread is still open, resolve it explicitly.

> **Run each `gh` write as its own standalone command.** The permission system matches on the
> command prefix, so a single `gh api repos/…` / `pwsh tools/Resolve-PrThread.ps1 …` call is auto-approved by the
> repo's allow rules. Wrapping calls in a `for … do … gh api … done` loop (or piping/`&&`-chaining
> them) makes the command start with `for`/another binary instead of `gh`, so it no longer matches
> the rule and gets bounced to the interactive classifier. Resolve threads one call at a time.

Threads are addressed by **comment id**, not by a GraphQL thread id: the report
above prints each thread's opening comment as `(comment <id>)`, and that id is
what both the reply and the resolve call take. Thread state has no REST endpoint
on github.com — the report and the resolve script get it from the proxy's `ccr/`
route in a cloud session and from GraphQL everywhere else (`Get-ReviewThreads`
and `Resolve-ReviewThread` in `tools/GitHubApi.psm1`), so the commands below are
the same on either.

- **Reply to a review comment** (one standalone call):
  ```
  gh api repos/zhollis21/AniSprinkles/pulls/<pr>/comments/<commentId>/replies -f body='<reply text>'
  ```
- **Resolve a thread** (one standalone call per thread, keyed by that same comment id):
  ```
  pwsh "${CLAUDE_SKILL_DIR}/../../../tools/Resolve-PrThread.ps1" -PullNumber <pr> -CommentId <commentId>
  ```
  `-Unresolve` reopens one.

**Keep the PR description up to date as you go.** Whenever the branch changes meaningfully (a fix lands, scope shifts, a new behavior is added), write the new body to a scratch file and update it with `gh api repos/zhollis21/AniSprinkles/pulls/<num> -X PATCH -F body=@<file>` so it always reflects what's actually in the PR. Reviewers and the squash-merge record should never read a stale description.

## Rules

- Do not silently fix comments without presenting them to the user first
- Evaluate reviewer comments independently — reviewers can be wrong
- Every valid finding is a class, not a line: search the branch for its siblings before fixing it (Step 2b)
- Skip threads already marked resolved unless the user asks to revisit them
- Resolve each thread as you finish with it (fixed or agreed non-issue), and keep the PR description current
