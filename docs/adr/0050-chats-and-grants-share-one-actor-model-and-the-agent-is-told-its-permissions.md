# ADR-0050: Chats and grants share one actor model, and the agent is told its permissions

> **Amended by [ADR-0051](0051-three-actor-switches-and-settings-always-ask.md).** Three actor switches, five item switches, settings always ask. And by [ADR-0052](0052-a-chat-can-override-an-items-ask.md): a chat can override an item's Ask.

Supersedes ADR-0042 (control level, controlled list, and "the level stays out of the agent API"), [ADR-0037](0037-external-agents-use-expiring-revocable-grants.md) (grant scopes) and ADR-0039 (Control scope). Model: [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md).

A chat has a control level and a controlled list; a grant has the scopes Read only, Full and Control. They answer the same question differently. ADR-0042 also kept the level out of the agent API, so a chat did not know why a call was refused.

## Decision

- **One actor model.** A chat and a grant each hold the six actor permissions of ADR-0047 (`off`, `ask`, `allow`) and a scope (`own`, `selected`, `all`). The controlled list of ADR-0042 is the list of `selected`, with the same rows and the same single indexed lookup, for chats and for grants. A done or deleted item leaves the list by itself, and a reopened one is not put back: the person selects it again. The levels 1/2/3 and the scopes Read only / Full / Control go away; a read-only grant is a grant with every actor permission `off`, which, with `actOnWorkItems` among them, writes nothing and asks for nothing. Following items (ADR-0043) is allowed to a chat whose scope is not `own`, as at level 2 and 3 today.
- **Read at every check, never carried in the token**, as ADR-0042 decided: the check reads the actor row afresh. Changes are written in one transaction with their transcript line (chats) or audit entry (grants), and apply from the next call.
- **Decision order of a call.** (1) Actor permission for the action `off` → refused, no request; for an act on a work item (edit, pull request comment, issue comment, merge) that permission is `actOnWorkItems`. (2) `actOnWorkItems` = `ask`, or the item is outside the actor's scope → request. (3) Inside scope with `actOnWorkItems` = `allow`: the item's permission (ADR-0047) decides: `allow` acts, `ask` requests. Actor permissions `ask` produce a request for the actor-level action (create, control, answer, variable, template) even in scope; `allow` acts.
- **The agent is told.** The prompt of a chat turn and of a run carries a short block listing each permission and its state (for a run: the five item permissions of its item; for a chat or grant: the six actor permissions, its scope and, when known, the item permissions of the item in question). A tool `get_permissions` (optional `workItemId`) returns the same, on every adapter and for grants through MCP. The block is rendered from the rows at the start of the turn; the tool reads them fresh.
- **Humans see and set them** in the chat settings and the grant dialog; changing them mid-chat is visible in the transcript as today.

## Settled points

- Old values map as in [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md) "Settled points"; the migration is one-off and the old columns are dropped after it.
- **Scope gates actions and what a grant reads beyond the backlog.** Every grant reads the backlog and work items, a read-only one included. Its deeper reads (conversation, preview, pull request review, CI log, attachments) are allowed for the items it created and the items inside its scope: `selected` adds the selected items and `all` adds every item. Its worktree reads (ADR-0038) are allowed inside scope `selected` or `all`, never for scope `own`. A chat reads any item, worktree included, whatever its scope. No actor permission gates a read, and one gate in `ActorPolicy` answers every read route. For an action, scope decides whether it follows the item's permissions (inside) or can only create a request (outside).
- **Preview start and stop, and the other acts that change running state, count as acting.** Pulling a run branch, starting and stopping a preview or one of its services, changing a service's config and taking back a queued pull-request write need `actOnWorkItems` not `off` and the item inside the actor's scope (own, selected or all; own is the items it created). No request can stand in for them, so `ask` counts as `allow` for these; the item's own permission does not apply. Reading a preview, its logs and its config stays a read. Their tools are listed only while `actOnWorkItems` is not `off`.
- **Loop run reads are reads.** `get_loop_run` (full text included) and `list_loop_runs` follow the one read gate: a grant reads the runs of an item it created or one in its scope, and lists runs across items only with scope `all`; a chat reads any. No control permission is needed to read a run.
- A grant's own items are those it created. Its expiry and revocation are unchanged (ADR-0037).
- Defaults for a new chat: scope `own`, `actOnWorkItems` = `allow`, `createWorkItems` per the existing `AllowCreateWorkItems` default, every other actor permission `ask`. For a new grant: scope `own`, every actor permission `off` until the operator picks.
- `answerRuns` covers answering the Human node and the halt controls (continue, with guidance, abandon) of a waiting run.
- The prompt block is short (one line per permission) and does not carry other items' permissions.

## Considered options

- **Keep the levels as named presets of the model.** Rejected: two vocabularies for one thing; the UI may still offer presets that set the fields.
- **Keep the level out of the agent API.** Rejected: an agent that does not know its limits asks for what it cannot have and a human cannot tell why.

## Consequences

- The grant dialog and chat settings become one component of the same fields.
- Existing grants map as in ADR-0047, with one deliberate change of capability on the day of migration: a `Control` grant's direct merge (ADR-0039) now follows the item's `merge` permission, like every other actor's: `allow` merges behind the gate, `ask` (the default) creates a merge request. The migration does not write `merge = allow` for grants; an operator who wants the old behaviour sets it on the items. The one other change is the next point.
