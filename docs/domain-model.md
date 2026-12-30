# Domain Model

| Concept                    | Meaning                                                                                                                   |
| -------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| `WorkItem`                 | Shared remote unit of work stored on the WorkItem Server                                                                  |
| `LoopTemplate`             | Named workflow definition with immutable saved versions                                                                   |
| `LoopRun`                  | One local execution of a template version against a work item                                                             |
| `LoopRunNode`              | One visited node execution within a run                                                                                   |
| `RemoteProvider`           | Git provider settings                                                                                                     |
| WorkItem Server connection | App-wide URL, API key, and poll/grace cadence for reaching the WorkItem Server (stored in app settings, not per provider) |
| `AiProvider`               | A login (type, sign-in or token, base URL) with the default settings and the parallel limit of its agents                 |
| `AiAgent`                  | What work runs on: a name, tags, an optional default mark, limit and settings of its own, under one `AiProvider`          |
| `AiAgentTag`               | User-chosen label on at most one `AiAgent`; an AI node's `aiProviderTag` runs it there, else on the default agent         |
| `RecoveryPolicy`           | `AutoResume`, `NeedsReview`, or `Cancel` after restart                                                                    |
| `UserSession`              | One signed-in device. Distinct from a Chat Session (a transcript) and from an agent/adapter session                       |
| Active Work Item Set       | Work items behind this instance's live runs; derived per poll pass, and both the heartbeat list and the concurrency gate  |
| Claim                      | One ILD's sole right to work on an item, with a number; ends by its holder or after 15 minutes without a heartbeat        |
| ILD identity               | An id in the ILD's data folder, never shown, and a readable name such as "Gaming PC"                                      |

## Node types

Loop templates are directed graphs built from these node types:

| Node          | Role                                                                                                           |
| ------------- | -------------------------------------------------------------------------------------------------------------- |
| `Start`       | Entry point; creates the worktree and branch from `origin`, and can run the repo install                       |
| `Cmd`         | Runs a shell command in the worktree, where the agent runs                                                     |
| `AI`          | Delegates to an `IAgentAdapter` resolved by `AiProvider.Type`                                                  |
| `Human`       | Pauses for human input, which becomes `{{Node.Input}}` downstream                                              |
| `Prompt`      | Renders a templated prompt and emits it as output (composes prompts for AI nodes)                              |
| `SetVariable` | Writes loop variables from templated values and passes its input on unchanged                                  |
| `Check`       | Runs the repository's checks at the current tree and routes on whether all passed; its output is their summary |
| `PR`          | Creates or reuses a pull request and waits for it to be merged or rejected                                     |
| `Condition`   | Routes on the first of its cases that holds, or its default edge, without running anything                     |
| `Cleanup`     | Terminal sink node; ends the run, and its worktree and session data are removed                                |

## AI execution model

An AI node picks an `AiAgent` (by tag, the default, or the work item's override) and resolves an `IAgentAdapter` from its `AiProvider.Type`. The adapter is given one finished set of settings: the agent's own laid over the provider's ([ADR-0054](./adr/0054-ai-providers-have-agents.md)). The currently registered provider types are **`opencode`**, **`pi`**, **`claude-code`**, **`copilot`**, **`codex`**, and **`agy`** (Google Antigravity) — all are CLI-backed: the adapter spawns the provider's CLI inside the worktree and reads its structured output. The adapter, not the node executor, owns the provider-specific execution lifecycle, including multi-turn loops and session handling.

Each AI node has a single `prompt` field. When first-turn and follow-up prompts need to differ, model that explicitly with an upstream `Prompt` node.

## Key behaviors

- Work-item tags choose the loop, and the item stores that loop's name when it is queued. An ILD runs only its own loop of that name. An item whose loop is not on this ILD, that has no loop name, or whose tags name several loops stays Ready and says so on its card; it never goes to `HumanFeedback` for it. The AI agent an item is pinned to is stored by name too. See [ADR-0058](./adr/0058-a-work-item-stores-the-name-of-its-loop.md).
- Templates are versioned on every save; a run pins the version it started with, so editing a template mid-run does not disturb it. The next run uses the newest version of the item's loop.
- A work item names its repository by address (`github.com/example/widgets`), never by an id, since an id is local to one ILD. A repository matches by the address of its clone URL. An item with a repository but no address, or whose address matches none of this ILD's repositories, or several of them without saying which, is not started and says so on its card. See [ADR-0057](./adr/0057-a-work-item-names-its-repository-by-address.md).
- Ready items can be claimed automatically by the scheduler or started manually from the UI.
- A claim belongs to one ILD. It ends when that ILD's run ends or the item moves on, or after 15 minutes without a heartbeat from it, whatever the item's status; nobody else can end it. Until then the item is read-only on every other ILD. After a timeout a running item returns to Ready, or goes to `HumanFeedback` when it has a pull request; one waiting for a person stays there and can be moved from any ILD. The ILD that held it takes it back if nobody claimed or moved it meanwhile, and otherwise ends its run. See [ADR-0059](./adr/0059-a-claim-on-a-work-item-belongs-to-one-ild.md).
- ILD asks the WorkItem Server whether it still holds an item before it changes anything about it, here or at the git provider. A refusal or no answer changes nothing, and a run waits for the answer. A run is completed only after the server took the move to `Done`. What a command or an AI agent does over the network by itself is not covered.
- A human answer goes only to the work item's active run, and only while that run waits at a Human, PR or Check node; the run resumes and the item moves from `HumanFeedback` to `Running`. An answer naming any other run is refused. `WaitingForIld` is only for ILD's own waits, such as an AI provider at capacity.
- Each run gets its own worktree and branch (`ild/wi-<workItemId>-run-<runId>`). When the run ends (Completed or Cancelled), its worktree, local branch and AI session snapshots are removed once no loop drives it; the run row — node path, event log, feedback, PR snapshot — stays until the `WorktreeRetentionSweeper` deletes it, once the work item is Done and the run finished more than `run.retentionDays` days ago (default `14`), or a manual run delete. A Failed run keeps its worktree while its item is in play, and a run that lost its work item (to another ILD, a person's move or a deletion) keeps it for the retention time. The sweeper also removes whatever a finished run left behind. A run pinned with `Retain` keeps its worktree, branch, sessions and history until it is unpinned; the next sweep then removes its leftovers.
- A work item may also carry a `BaseBranchOverride`: the ref its runs branch from, and the branch their PRs target. Blank means the repository's default branch, which is the only base runs had before. It lets an item continue, review, or hotfix a branch. The value is pinned on the `LoopRun` at creation, so editing it only redirects the item's next run, and a run whose base is not on `origin` fails at the Start node rather than quietly falling back to the default. See [ADR-0008](./adr/0008-worktree-and-branch-per-run.md).
- A `BranchNameOverride` that is already on `origin` is continued: the Start node resets to `origin/<branch>` and never rebases onto the base, the PR node pushes fast-forward only and reuses an open PR for the branch, and the base branch is only the PR target. One that is not on `origin` is created from the base. The answer is taken once, when the run starts, and pinned as `LoopRun.UseExistingBranch`; an `origin` that does not answer starts no run. The base and default branch are refused. ILD never force-pushes or deletes a remote branch.
- A run continuing a branch that has an open PR into its base branch is linked to that PR when it starts, and pushes to it without the Open PR question. See [Reviewing a co-worker's branch](#reviewing-a-co-workers-branch).
- A work item may carry a `BranchNameOverride`, which then **is** the branch name for every run of that item — verbatim, with no per-run suffix. Because the branch is no longer unique per run, the engine refuses to start a run on a name that another run holds, or that is a local branch `origin` lacks: the item parks in `HumanFeedback` before any run row or worktree exists. Across ILDs, the WorkItem Server lets only one item of a repository with that branch be claimed at a time. A re-run of a custom-named item therefore parks while its predecessor's branch is still held — a pinned run, or a Failed one whose item is in play, keeps it, and retention never releases it while the item is not Done, so a human deletes that run or runs a Run Cleanup on it — and either releases the local branch only — ILD never deletes remote branches. See [ADR-0008](./adr/0008-worktree-and-branch-per-run.md).

- A user has as many `UserSession` rows as they have signed-in devices, so logging in on one never disturbs another and each can be signed out on its own. The bearer token is stored only as a hash — an HMAC-SHA256 keyed on the `ILD_SESSION_TOKEN_PEPPER` server secret where one is configured, an unkeyed SHA-256 otherwise — and rows are addressed by that hash; the plaintext exists solely in the client. Under a pepper, a party that can write the table but not read the pepper cannot produce a row that authenticates. Signing out stamps `RevokedAt` rather than deleting the row. A session dies when it is revoked, when it has gone unused for `session.idleDays`, or when it passes the `ExpiresAt` stamped from `session.maxDays` at sign-in.

For the full glossary, relationships, lifecycle states, and execution/recovery semantics, see [CONTEXT.md](../CONTEXT.md).

## Reviewing a co-worker's branch

The `Review` example loop reviews a branch someone else made and, when you say so, posts the findings on its open pull request. Set up the work item with:

- **Loop:** `Review`.
- **Branch name:** the co-worker's branch.
- **Base branch:** the pull request's target (blank when that is the default branch). With another base the run is not linked, and the review only shows its findings.
- **Merge:** Ask, so that ILD does not merge the co-worker's pull request.

A run continuing a branch with an open pull request pushes to it without the Open PR question, so in any loop, commits the run makes reach the co-worker's branch. A branch that another run on the same ILD still uses is refused; improve the loop that writes the code instead.
