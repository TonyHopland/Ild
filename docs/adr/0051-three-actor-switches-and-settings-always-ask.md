# ADR-0051: Three actor switches, five item switches, and settings always ask

Amends [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md) and [ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md).

Six actor switches and an item `edit` switch were more than an operator could keep in mind, and some did the same thing: acting, controlling and answering were each Off, Ask or Allow for what is one decision about a run. A chat or grant with everything Off could not even ask to change a variable, while one with the switch on could change it directly.

## Decision

- **Item permissions.** Five, each Ask or Allow: `openPr`, `merge`, `prComments`, `issueComments`, `createWorkItems`. `edit` leaves the item. `createWorkItems` concerns the run only: on Allow it creates into the Backlog and edits the items it created; on Ask each create (`createWorkItem`) and each edit of an item it created (`workItemEdit`) is a request with the run as requester, and the run does not park. A stored block without the key reads as Allow and an old `edit` key is ignored.
- **Actor permissions.** Three, each Off, Ask or Allow, and a scope: `createWorkItems`; `editWorkItems` (title, description, tags, dependencies, deleting an item the actor created); `manageRuns` (queue, start, reorder, pause, resume, stop, answer a run, merge, comment on the pull request and the issue, pull the branch, preview and services, preview config). A new chat or schedule starts at Allow, Allow, Ask, scope `own`; a new grant at all Off, scope `own`.
- **The rule.** (1) Off: refused, no request. (2) Ask, or the item outside the scope: a request. (3) Otherwise the actor acts, except for merge, pull request comment and issue comment, where the item's switch then decides. There is no creator exception besides the scope.
- **Settings always ask.** Changing a global variable or a loop template from a chat or a grant is always a request, whatever the switches say, even with all Off. The direct-change path and the refusal of an actor with everything Off are removed.
- **Acts no request can stand in for** (pull branch, preview and service start and stop, preview config, taking back a queued pull request write): Manage runs Off refuses; a chat on Allow may do them on any item; a chat on Ask inside its scope; a grant on Ask or Allow inside its scope only. An actor may take back a write it queued itself whatever the scope, unless Manage runs is Off.
- **Grant presets** stay: Read only (all Off) and Drive work (all Allow).
- **Migration.** `editWorkItems` takes the old act; `manageRuns` the least of old act, control and answer, except that a schedule that held exactly act Allow, control Off and answer Off gets Ask. The old columns are dropped. The way back never widens: act is the least of edit and manage, control and answer are manage, variables and templates are Ask. Repositories lose `edit` and gain `createWorkItems` = Allow. Pending requests stay valid.
