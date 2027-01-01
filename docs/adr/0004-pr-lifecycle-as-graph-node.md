# ADR-0004: PR lifecycle is an explicit graph node, not implicit engine behavior

> **Amendment (webhooks removed):** ILD takes no webhooks. A parked PR node learns about merges and rejections from the heartbeat alone.

> **Amended by [ADR-0048](./0048-every-ask-is-one-request.md).** A queued pull request write under Ask is a request, not only something that can be withdrawn.

Creating a pull request, pushing the branch, waiting for merge/rejection webhooks, and routing on the outcome are modelled as a first-class **PR node** in the loop graph rather than baked into the engine as automatic end-of-run behavior. Making it explicit lets a template decide _whether_, _where_, and _how many times_ PR interaction happens — some work items never open a PR, others loop through review repeatedly — and keeps the engine agnostic about git-hosting concerns. A reader expecting the engine to "just open a PR when the run finishes" should know this was rejected in favour of graph control.

## Consequences

- While parked at the PR node, a background heartbeat poller (`PrStatusPoller`) polls real PR state and fires named custom edges on transitions: `on_rejected`, `on_merge_conflict`, `on_ci_failed`, `on_comment`, `on_approved`, `on_ci_passed`, `on_merged`, `on_abandoned` (priority order). Only a **connected** edge routes the run, and only the single highest-priority state that newly became true that tick fires; unconnected states just refresh the persisted snapshot. See the **PR Heartbeat** entry in [CONTEXT.md](../../CONTEXT.md).
- `on_comment` is the one of those eight not derived from the snapshot: it fires from a per-run ledger of which review items the run has already been handed, which is also what stops anything the round itself writes — its answers, and the general comment it chooses to post — from starting the next one. See the **PR Review Ledger** entry in [CONTEXT.md](../../CONTEXT.md).
- Under the item's `merge = allow` the same heartbeat is what merges the pull request, once the merge gate passes and ahead of the edges; ILD never hands the merge to the provider's own auto-merge ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)).
- There is **no fallback** to `on_success`/`on_failure` for any PR state. A PR that merges (or is abandoned) with no `on_merged`/`on_abandoned` edge wired leaves the run parked indefinitely — by design — so the graph author must wire those edges to reach a terminal/Cleanup path.
- A no-changes guard fails the node when the branch has zero commits ahead of the target, so an empty PR is never opened.
- Opening the pull request is gated by the item's `openPr` permission ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)): under `ask` the node waits for a human to approve the request. The writes a round queues for the pull request (replies, resolves, comments) are sent at the node's next drain under `prComments = allow`; under `ask` each one is a request, released to the same queue once approved ([ADR-0048](0048-every-ask-is-one-request.md)).
