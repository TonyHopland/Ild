# ADR-0022: An agent's edit to a work item it did not create waits for a human unless the item allows it

> **Amended by [ADR-0051](./0051-three-actor-switches-and-settings-always-ask.md).** the item's `edit` switch is gone; an actor's Edit work items and scope decide, a run edits directly only items it created, and the run's own item's Create follow-up work items can make that a request. A deletion of another's item can be requested ([ADR-0051](./0051-three-actor-switches-and-settings-always-ask.md)).

> **Superseded in part by [ADR-0048](./0048-every-ask-is-one-request.md).** Proposals are now requests.

Agents (loop runs and chat sessions) always edit and delete the work items their own session created. For any other item an agent may edit its title, description, tags, branch overrides, dependencies and linked issue only as far as the item's `edit` permission lets it ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)): under `allow` the edit happens, under `ask` the call creates a request of kind `workItemEdit` ([ADR-0048](0048-every-ask-is-one-request.md)). The request applies nothing. It waits until a human approves or rejects it, and only the human surface can do either: the agent surface has no route that decides one. Status transitions and deletes cannot be requested.

Requests live on the ILD instance, with a snapshot of the editable fields taken when the request is made. Approving is one atomic compare-and-apply on the WorkItem Server ([ADR-0001](./0001-standalone-workitem-server.md)): the item is written only if those fields still equal the snapshot, in the same statement that writes it, and every other pending edit request on the item goes **Stale** in the same transaction. A request whose item a human edited since goes Stale instead of overwriting the edit.

## Considered options

- **Let agents edit any item directly, always.** Rejected as the only mode: an agent could quietly rewrite work a human planned. The item's `edit` permission makes it a choice per item.
- **Approve by reading the item, comparing, then calling the ordinary update.** Rejected: a human edit landing between the compare and the write is overwritten, which is the one outcome approval exists to prevent.
- **Stale when the item's `UpdatedAt` moved.** Rejected: status transitions, conversation turns, PR records and dependency edits all move it, so a request on any active item could never be approved. Staleness is about the fields a request can change.
- **Block the requesting loop run until a human decides.** Rejected: the run would hold its concurrency slot waiting on a human for an edit to some other item. A run asks and carries on; it can read the outcome with `list_requests`.

## Consequences

- A chat learns the decisions on its requests on its next turn; a loop run has no next turn, so it reads outcomes on demand.
- A human sees the pending requests of an item on its Overview and every request in one inbox.
- Each work item holds at most 20 pending requests, so an agent cannot flood one item.

## Amendment: dependencies

An agent changes the dependencies of an item its own session created directly, with `add_workitem_dependency` and `remove_workitem_dependency`. For any other item, an edit request may also add or remove dependencies, alone or with the fields.

- A request that changes dependencies also snapshots the item's dependency set, and approving compares that set in the same statement as the fields: if it changed, the request goes Stale and nothing is applied. Applying writes the snapshot set minus the removals plus the additions.
- A request that leaves dependencies alone takes no dependency snapshot and never goes stale because they changed, for the reason `UpdatedAt` was rejected above: dependency edits on an active item must not make its requests unapprovable.
- The WorkItem Server does not know about cycles; ILD checks them. A request whose addition is unknown, already a dependency or would close a cycle, or whose removal is not a dependency, is refused when it is made. If, at approval, an addition would now close a cycle or names an item that no longer exists, the approve is refused with the reason and the request stays Pending — unless the item no longer matches its snapshot, in which case it goes Stale as any other. That check is not atomic with the write, the same as when a human adds an edge.

## Amendment: the issue link ([ADR-0046](0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md))

An edit request may also carry the linked issue address. It is one more field of the request and of its snapshot, so the compare-and-apply covers it like the rest: a link a person changed since the request makes it Stale, and approving applies every field or none. A request may name only the link, and a blank link removes it.

The server cannot tell whether an address is on the repository's issue or code provider, so ILD checks it when the request is made and again before it forwards the approval. If the address is no longer valid (the provider changed), the approval is refused and the request stays Pending; when the item has also changed since the snapshot, ILD forwards the approval anyway and the server marks it Stale, as it would be anyway. When an approval has applied a link, ILD makes the work item's pending issue comment requests for the old link Stale.
