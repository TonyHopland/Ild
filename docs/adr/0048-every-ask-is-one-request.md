# ADR-0048: Every Ask is one request, decided by a human

Supersedes the proposal parts of [ADR-0022](0022-agent-edits-are-human-approved-proposals.md), [ADR-0027](0027-agents-suggest-global-variable-changes.md), [ADR-0028](0028-agents-propose-loop-template-changes.md), [ADR-0030](0030-agents-suggest-human-input.md) and [ADR-0046](0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md) (comments), and the queue-only mode of pull request writes ([ADR-0004](0004-pr-lifecycle-as-graph-node.md), PR Review Ledger). Model: [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md).

There were five proposal kinds with five tables, five approve/reject flows and five places recording who decided, plus a separate "may this PR be opened" question and merge approval. Under the Ask state of ADR-0047 they are one thing.

## Decision

- **One entity, the request.** Created by an AI action whose permission is Ask, or whose actor is outside its scope. It holds: id, kind (the action, below), work item (when there is one), requester (kind, id, detail: a run, chat or grant), payload (what is to be done), state, decider (kind and detail of the human), decided at, reason (optional, on reject or failed approval) and the snapshot used for staleness.
- **Kinds** (stable identifiers): `openPr`, `merge`, `prComment` (reply, resolve or comment, one request per queued write), `issueComment`, `workItemEdit`, `workItemDelete` (the deletion of a work item that may not be made at once), `createWorkItem` (an actor with `createWorkItems = ask`), `controlRun` (with the action in the payload), `answerRun`, `globalVariable`, `loopTemplate`. Human input is `answerRun`.
- **States.** `pending`, `approved`, `rejected`, `stale`, `withdrawn` (the requester took it back), with `stale` and a failed approval keeping what ADR-0022/0046 settled: approve is claim-first (compare-and-set `pending` → `approved`, then do the action); a failed action puts the claim back as `stale` with the error shown, or leaves it `pending` when the gate (merge) just is not met.
- **Only a human decides.** An agent cannot approve, reject or withdraw another's request. A requester may withdraw its own `pending` request. The AI step cap ([ADR-0018](0018-global-ai-traversal-cap.md)) is unchanged and only the decisions that match today's person actions refill a run's count: a person approving or rejecting an `openPr`, `merge` or `answerRun` request on that run's own item (the person's answer, merge or resume of ADR-0018's amendment). Deciding any other kind refills nothing, and no decision by an agent refills.
- **The requester is told the outcome**, which the old proposal kinds did not do for most kinds: a run through the next tool result or a `list_requests` read (and, for `openPr`, by continuing or by following `on_rejected`), a chat or grant by a woken turn (ADR-0043 follows) or the same read.
- **One tool per action.** An agent calls the action itself (`merge_pull_request`, `update_workitem`, `comment_on_issue`...). Allow: it happens. Ask: the call creates a request and the answer says `request created` with its id. The `propose_*` tools (`propose_workitem_edit`, `propose_global_variable_change`, `propose_loop_template_change`, `propose_human_input`, `propose_issue_comment`) go away, as does the queue-veto-only mode for PR writes: under `prComments = allow` the queue stays as today (queued, sent unless dropped, `withdraw_pr_write`); under `ask` each write is a request, and approving it releases the write to the same queue, which the PR node sends at its next drain; a write that is not approved is never sent.
- **Storage.** Requests are session facts and live on Ild (ILD.Data), keyed by work item id, not on the WorkItem Server ([ADR-0049](0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md)). One hub event pair replaces the `…ProposalsChanged` events.

## Settled points

- **Edit requests move to Ild.** The server's edit-proposal table goes away. Approval keeps ADR-0022's atomic apply through a conditional update on the server: the write carries the expected values of the five editable fields (and the link) and a dependency snapshot, and the server writes all or none, refusing with a conflict if one moved. A conflict makes the request `stale`. This is a field of the contract, see ADR-0049.
- **Limits carried over.** One `pending` request per source (requester) and target (kind plus work item, variable name or template id): a newer one replaces the older, which becomes `stale`. At most 20 `pending` requests per work item. A request goes `stale` under the old rules: edit when the five fields or dependencies moved; global variable when its value changed; loop template when the saved document changed; issue comment when the link changed or was removed; `merge` when the pull request is closed, is merged or its head moved past the pinned commit; `openPr` when its run ends (there is no pull request yet); `prComment` when the thread or comment it answers is gone; a moved head does not make it stale, since a round's answers are sent after the round's push. No other kind goes stale because its requester's run ended.
- **Old rows.** Existing pending proposals are migrated to requests of the matching kind; decided ones keep their decider.
- **Outside scope.** An actor outside its scope creates a request of the kind of its action regardless of the item's permission; the request is decided like any other.
- **Who may decide.** Any signed-in operator, as for proposals today. A grant never decides.

## Considered options

- **Keep the five proposal tables and add merge/open-PR beside them.** Rejected: seven flows, seven staleness rules and seven places to list "what is waiting for me".
- **Let a chat decide a request of another actor.** Rejected: "only a human decides" is what makes Ask meaningful.
- **Keep `propose_*` tools for Ask.** Rejected: the agent would have to know the state to choose a tool, and the state can change mid-run.

## Consequences

- A human sees every Ask in one inbox and the item shows its pending requests.
- The PR write queue is the Allow form of `prComments` only.

## Amendment: an `openPr` request may be decided by a chat or a grant

"Only a human decides" holds for every kind but `openPr`. The ask to open a pull request parks its run, so leaving it to a person blocked a chat that followed the item from sending the run back for fixes. A chat or a grant may now decide a pending `openPr` request, as the actor policy of ADR-0050 and ADR-0052 allows:

- **Send back** (`human_feedback_reject`, or `human_feedback_edge` with `OnFailure`) rejects the request and answers the run along `OnFailure` with the agent's text. It is an answer to the run, so only Manage runs and its scope govern it. On Ask or outside the scope it is an `answerRun` request, and approving that rejects the `openPr` request.
- **Approve** opens a pull request, so it follows merge: Manage runs first, then the item's Open PR permission, which a chat's override (ADR-0052) replaces. A grant has no override. Where the policy does not act, the pending `openPr` request is what a person decides.

The request records the chat or grant as its decider (`decidedBy.kind` `chat` or `externalAgent`). Every other kind stays human-decided.
