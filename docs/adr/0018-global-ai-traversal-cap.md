# The runaway-graph safety net counts AI steps between human interactions, globally

> **Amendment (webhooks removed):** ILD takes no webhooks, so the heartbeat alone decides whether a review refills the count.

> **Amended by [ADR-0051](./0051-three-actor-switches-and-settings-always-ask.md).** `answerRuns` is now Manage runs: a chat or grant whose Manage runs is Allow may answer a stop.

> **Related to [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md) / [ADR-0048](0048-every-ask-is-one-request.md) (2026-12-12):** unchanged. Only a person deciding an `openPr`, `merge` or `answerRun` request on the run's own item refills the count, as the matching person actions do today; other kinds refill nothing. A run parked on `openPr = ask` does not count toward the cap while parked.


The loop engine bounds a runaway graph with **one** number per run: how many AI
nodes it has executed since a human last touched it, capped by the
`ai.maxTraversals` app setting (default 25). Reaching the cap **parks** the run
for a person — `WaitingHuman` + `IsHalted`, stamped `HaltReason.MaxAiTraversals`
— offering the same continue / continue-with-guidance / abandon controls every
other halt does. It replaces the per-edge limit of [ADR-0003](./0003-per-edge-traversal-limits.md),
which this ADR supersedes.

Per-edge limits were both too weak and too confusing to be the safety net. Too
weak, because the thing worth bounding is spend and unattended drift, and a
cycle through five nodes buys five times its per-edge budget before anything
notices — the number a person configures bears no relation to the number of AI
steps it permits. Too confusing, because the limit lived on the edges of a graph
the person drew, so tuning it meant reasoning about a cycle's shape rather than
about how long they are willing to let an agent run alone.

Counting only AI nodes and resetting on human interaction is what makes a single
global number safe to set. A Cmd or Condition node costs nothing and is not what
runs away; an AI node spends money and can loop unattended. And a conversational
graph — grill-me planning, an AI ↔ Human review loop — legitimately revisits its
nodes forever, which is exactly the case a per-edge count was introduced to
protect and exactly the case a naive global count would break. Resetting the
counter whenever a person answers the run (and when a person resumes it or retries
a node, or reviews or comments on its pull request, see the amendment below)
means the cap measures only stretches no person took part in, so a long
conversation a person answers never approaches it however many turns it runs.
Parking at a Human or PR node does not reset it: a chat or a grant can answer
for the person, and a park they answer would otherwise refill the count for ever.

## Considered options

**Fail the run at the cap, as the per-edge limit did.** Rejected: the cap is not
evidence the run is broken, only that nobody has looked at it lately. Failing
discards a worktree of real work over a number the operator picked by guessing.
Parking asks the question the number actually encodes — "is this still going
somewhere?" — and the resume paths to answer it already existed for the Halt and
provider-throttle parks, so parking added no new API surface.

**Keep the count in memory, rebuilt from `LoopRunNode.IncomingEdgeId` on
recovery.** That was ADR-0003's arrangement and it worked, but a single per-run
integer has somewhere to live: a column on `LoopRun`. Restart-safety then falls
out of the row rather than out of a reconstruction that has to agree with the
counting rule forever.

**A per-node or per-run total execution cap.** Both were rejected in ADR-0003
and are still wrong for the same reason: they cannot tell a productive
conversation from a spin, because they count without asking whether anyone is
watching. Resetting on human interaction is the missing distinction, and once
you have it the count no longer needs to be per-edge to be safe.

## Consequences

- **Resume by a person refills the budget.** Not a convenience: without it "just continue"
  would re-trip the cap on the very next node and the park would be a dead end.
  Continuing therefore buys another full budget, and a person who keeps clicking
  Resume can run indefinitely — which is the correct answer, because they are in
  the loop by definition.
- **This is the one halt that parks before its node starts**, which the resume
  path has to be told about. Every other halt interrupts a node mid-flight and
  resumes against the session it captured; here the captured session belongs to
  the step that already finished, so the park clears it and the pending node
  cold-starts on its own prompt with the human's note appended. Steering into
  that session instead would skip the node's prompt and its session config
  entirely.
- **The counter is visible.** Both run endpoints project `aiTraversalCount`, and
  the steer window shows it on a capped park, so the question a person is being
  asked comes with the number behind it.
- **Existing per-edge values are dropped** with the `LoopNodeEdge.MaxTraversals`
  column. Nothing read them once the global cap landed, and no template's
  behaviour depended on a value the editor offered but few loops set.

## Amendment: only a human answer refills the budget (ADR-0043)

A chat or a grant whose `answerRuns` is `allow` (ADR-0050) can now answer a stop without a person, and a chat can be woken by the run it follows (ADR-0043). Counting parks and answers from them as "a person was here" would let them run a graph for ever, so the budget, still `ai.maxTraversals` applied to each run's own `AiTraversalCount`, is now refilled by a person only:

- **Parking no longer refills it.** A run that parks at a Human or PR node keeps its count. This replaces the bullet "A PR awaiting merge counts as human interaction": a PR node looping through a fix cycle (`on_ci_failed` → AI → PR → …) is now capped like any other unattended stretch.
- **An answer from a person refills it.** The operator's answer to a Human node, and the operator's merge, in ILD. An answer from a chat or from an external-agent grant does not, and neither does a merge either of them makes. `answeredBy` is null for the operator, `Human` for a person acting through ILD, and `Chat` or `ExternalAgent` for the others.
- **A resume of a halted run, and a retry or resume of a failed node, refill it only when a person triggers them.** `ResumeFromHaltAsync` takes a `ResumeTrigger`: `Person` refills, `ThrottleAuto` (the opt-in retry of a provider interruption) adds one to `ThrottleAutoResumeCount` and refills nothing, and `Recovery` (ILD's own resume of a run a shutdown halted) refills nothing. Retries and resumes of a failed node are reached only from the operator's routes.
- **A person acting on the pull request refills it** as the run leaves the PR node by `on_rejected` or `on_comment`. The review ledger records an author only as the forge's login, so a person is told from a bot by that: the author is a person unless the login is empty, ends in `[bot]`, is `Copilot` or starts with `copilot-`, and an item ILD itself posted (its marker, or the id recorded when it posted) is never a person's, whatever account it was posted under. `on_rejected` looks at the author of the latest review that requested changes; `on_comment` at the items handed over, one person among them being enough. A review refills the count once: the run records the time of the newest review that did (`PrReviewCountedAt`), and a review no newer than that, which the forge keeps reporting while it stands, refills nothing on the next lap of a fix loop. The webhook and the heartbeat decide it the same way, from the pull request's own reviews: a rejection whose review the stored result does not show yet is left to the heartbeat, which reads the pull request itself. `on_ci_failed`, `on_merge_conflict`, `on_ci_passed` and `on_approved` refill nothing. A merge on the forge is not an answer in ILD and refills nothing, so the steps after `on_merged` count on top of what came before.
- **`ThrottleAutoResumeCount` is refilled with the AI count**, by the same events.
- **The "Max AI Steps Reached" stop is the operator's.** A chat or a grant that tries to answer it, or to resume the halted run, is refused with the reason ("The run reached the AI step limit (N steps without a person answering); only the operator can continue it"). A chat that follows the item is still told that the run parked there.

The limit stays one instance setting, applied to each run's own count; there is no allowance per work item and the count is not carried to another run. Counting the operator's message in the controlling chat as an answer is not done here. A loop that alternates AI and Human nodes behaves as before when a person answers, since each answer refills the count.
