# ADR-0047: What an AI may do is a set of permissions, each Ask or Allow, each in one place

> **Amended by [ADR-0051](0051-three-actor-switches-and-settings-always-ask.md).** Three actor switches, five item switches, settings always ask. And by [ADR-0052](0052-a-chat-can-override-an-items-ask.md): a chat can override an item's Ask.

Amends [ADR-0018](0018-global-ai-traversal-cap.md) (relation only), supersedes parts of [ADR-0022](0022-agent-edits-are-human-approved-proposals.md), [ADR-0037](0037-external-agents-use-expiring-revocable-grants.md) and the control level and control scope of the grant and chat ADRs that this one replaced. First of four records: this one is the model; [ADR-0048](0048-every-ask-is-one-request.md) is the request, [ADR-0049](0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md) the storage of item permissions, [ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md) the actor model.

The same kind of decision ("may the AI do this without a person?") was made in many ways: the `AutoMerge` and `HIL` tags, a Human node wired into a loop, five proposal kinds, a pull request write queue that could only be vetoed, a chat control level and a grant scope. The operator could not see in one place what an AI may do, a chat was never told (ADR-0042), and an agent could give an item `AutoMerge` because it may set any tag on an item it creates.

## Decision

- **Two states, plus Off.** A permission is **Ask** (the AI requests, a human approves or rejects) or **Allow** (the AI acts without approval). A permission held by a chat or a grant (an *actor permission*) can also be **Off**: the AI can neither do nor ask.
- **Each permission lives in exactly one place.** Work item permissions live on the work item; actor permissions on the chat or grant. The lists do not overlap, so there is no precedence rule. A work item permission says whether an act on the item needs approval; the actor permission `actOnWorkItems` says whether that actor may act on work items at all.
- **Stable identifiers.** Used verbatim in code, the API and the database (camelCase in JSON, the same words as strings in storage):
  - States: `off`, `ask`, `allow`. Work item permissions never take `off`.
  - Work item permissions: `openPr`, `merge`, `prComments`, `issueComments`, `edit`.
  - Actor permissions: `actOnWorkItems`, `createWorkItems`, `controlRuns`, `answerRuns`, `changeGlobalVariables`, `changeLoopTemplates`.
  - Scope: `own`, `selected`, `all`.
- **Work item permissions** apply to whichever AI acts on the item: a run, a chat or a grant.

| Permission | Ask | Allow | Default | Replaces |
|---|---|---|---|---|
| `openPr` | the run parks until a human approves opening it | the run opens the pull request | `allow` | the `HIL` tag with a Human node before the PR node |
| `merge` | a human approves the merge | merges when the merge gate passes | `ask` | the `AutoMerge` tag |
| `prComments` | each reply, resolve or comment is approved | queued and sent unless a human drops it (today's queue) | `allow` | the veto-only queue as the only mode |
| `issueComments` | each comment is approved | posted | `ask` | issue comment proposals as the only mode |
| `edit` | an edit by an AI that did not create the item is approved | applied | `ask` | edit proposals as the only mode |

- **Actor permissions** (held by a chat or an external-agent grant; `off`, `ask` or `allow`): `actOnWorkItems` (every act a work item permission covers: edit, pull request comments, issue comments, merge), `createWorkItems`, `controlRuns` (start, queue, reorder, pause, resume, stop), `answerRuns` (answer a waiting run), `changeGlobalVariables`, `changeLoopTemplates`.
- **Scope** is a separate actor setting: `own` (items the actor created), `selected` (today's controlled list, plus its own), or `all`. Inside its scope an actor follows the item's permissions. Outside its scope it can only ask: whatever the item says, the call creates a request. An actor edits items it created itself without asking, as today (ADR-0022), unless its `actOnWorkItems` is `off`.
- **`actOnWorkItems`** gates every act on a work item. `off`: the call is refused and no request is made, in or out of scope, so an actor with every permission `off` writes nothing. `ask`: every such call creates a request, also inside scope and whatever the item says. `allow`: the scope rule above applies.
- **Defaults.** Each repository holds default work item permissions (the defaults in the table until changed), stored in ILD.Data. A new item, or one first seen by ILD that carries none, gets its repository's defaults written to it. After that the item changes on its own; changing the repository's defaults does not touch existing items. An item without a repository uses the table's defaults.
- **Only a human changes permissions.** No agent route or tool sets any permission, on any item, including one the agent creates; a tag no longer grants anything. A run is bound only by its own work item's permissions. What a run may do outside its item (create work items into the Backlog, ask) is unchanged.
- **One merge gate.** The operator's merge, an actor's merge and the automatic merge (`merge = allow`) all use the same checks: pull request open, not draft, no conflict, CI passed, no changes requested, head pinned to the commit that was checked. Under `merge = ask` approving runs the same gate; a failed gate leaves the request Pending with the reason shown. Under `merge = allow` only ILD merges: the PR heartbeat merges once the gate passes, reading the permission again right before its merge call, so a switch to Ask needs nothing cancelled and a switch to Allow needs nothing armed. The provider's own auto-merge is never turned on. It makes at most one attempt per pull request head: a failed one is never repeated on that head and is left to a person, with the provider's own reason where it gives one, and a new head commit gets one attempt of its own. Nothing merges while ILD is down.
- **The step cap stays.** [ADR-0018](0018-global-ai-traversal-cap.md) is unchanged. An Ask parks nothing except `openPr`; other Asks let the run carry on.

## Settled points

Later work items follow these and do not decide them again.

- **Old tags.** On migration an item tagged `AutoMerge` gets `merge = allow`; an item tagged `HIL` gets `openPr = ask`. The tags then grant nothing and remain ordinary labels. Tags still choose an item's loop ([ADR-0058](0058-a-work-item-stores-the-name-of-its-loop.md)).
- **Old chat settings.** Every level gets `actOnWorkItems` = `allow`. Level 1 (`CreateAndPropose`) → scope `own`, `createWorkItems` from `AllowCreateWorkItems` (true → `allow`, false → `off`), everything else `ask`. Level 2 → scope `selected`; level 3 → scope `all`; both with `controlRuns` and `answerRuns` = `allow`. At every level `createWorkItems` follows `AllowCreateWorkItems`; the other permissions not named are `ask`.
- **Old grant scopes.** Read only → every actor permission `off`, scope `own`. Full → scope `own`, `actOnWorkItems` and `createWorkItems` = `allow`, the rest `ask`. Control → scope `all`, `actOnWorkItems` and `createWorkItems` = `allow`, `controlRuns` and `answerRuns` = `allow`, the rest `ask`.
- **Outside scope.** An actor outside its scope can only create a request, whatever the item's permission is. Actor permission `off` wins over everything: no call and no request.
- **Run vs. actor.** A loop run is not an actor with a scope; it acts on its own item under that item's permissions, and on others only as today (create into the Backlog, ask).
- **Asking to open a pull request.** Under `openPr = ask` the PR node parks the run in `WaitingHuman` with a pending request and the run does not count toward the step cap, like any human wait. Approve opens the pull request and continues; the person may change its title and description first, and it opens with exactly the approved text, kept on the request (the work item is not changed and its title and description are not read again), even after a retry or a restart, as long as no other node of the run started after the approval; reject fires the PR node's `on_rejected` output with the reason as its feedback, as a review that asks for changes does.
- **No provider auto-merge.** An earlier version turned on the provider's auto-merge under `merge = allow`. Keeping that setting in step with the switch took three rounds of fixes and still left corner cases (an error answer after the provider had turned it on, a restart in the middle of a cancel, false requests to cancel it on pull requests already merged), so it was removed: only ILD merges. A pull request an earlier version armed is cancelled at the provider once, an auto-merge found already off counting as cancelled; a cancel that fails on an open pull request is retried, and a person is told when it keeps failing; a merged or closed one is settled without a word. Until it is cancelled, ILD does not merge it and the work item warns that the provider may still merge it. A pull request the gate refuses (no CI, a required review or branch rule outstanding) is not tried and the work item shows why; a repository that requires the provider's merge queue refuses ILD's direct merge, which is reported once and left to a person.
- **Defaults on discovery.** An item an external tracker reports for the first time gets the repository defaults written on the first read ILD makes of it.

## Considered options

- **Keep the tags and add Ask/Allow beside them.** Rejected: it is the overlap that caused the problem, and an agent could still write a tag.
- **One global policy.** Rejected: an operator wants `merge = allow` on a trivial item and `ask` on a risky one.
- **A precedence rule between item and actor.** Rejected: with each permission in one place there is nothing to order. An actor adds only its scope and whether it may act on work items at all.

## Consequences

- A permission the item has no field for (an old item on an external tracker) reads as the repository default until written.
- Later items add the code, API and UI; they name the identifiers above.
