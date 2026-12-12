# ADR-0022: An agent edits a work item it did not create only through a proposal a human approves

Agents (loop runs and chat sessions) may edit or delete only the work items their own session created: `update_workitem` and `delete_workitem` answer 403 for anything else, so a human stays in control of the backlog. That rule stays. What changes is that an agent may now **propose** an edit to any work item — its title, description, tags and branch overrides — through `propose_workitem_edit`. A proposal applies nothing. It waits, as a **Work Item Edit Proposal**, until a human approves or rejects it, and only the human surface can do either: the agent surface has no route that decides one. Status transitions and deletes cannot be proposed.

Proposals live on the WorkItem Server beside the items they edit ([ADR-0001](./0001-standalone-workitem-server.md)), with a snapshot of the five editable fields taken when the proposal is made. Approving is one atomic compare-and-apply on the server: the item is written only if those fields still equal the snapshot, in the same statement that writes it, and every other pending proposal on the item goes **Stale** in the same transaction. A proposal whose item a human edited since goes Stale instead of overwriting the edit.

## Considered options

- **Let agents edit any item directly.** Rejected: an agent could quietly rewrite work a human planned, and nothing would ask the human first.
- **Approve by reading the item, comparing, then calling the ordinary update.** Rejected: a human edit landing between the compare and the write is overwritten, which is the one outcome approval exists to prevent.
- **Stale when the item's `UpdatedAt` moved.** Rejected: status transitions, conversation turns, PR records and dependency edits all move it, so a proposal on any active item could never be approved. Staleness is about the five fields a proposal can change.
- **Block the proposing loop run until a human decides.** Rejected: the run would hold its concurrency slot waiting on a human for an edit to some other item. A run proposes and carries on; it can read the outcome with `list_workitem_edit_proposals`.

## Consequences

- A chat learns the decisions on its proposals on its next turn, in the prompt; the notice is marked delivered only once a turn reached the agent, so a turn that failed to launch announces it again. A loop run has no next turn, so it reads outcomes on demand.
- A human decides a proposal where it was asked for: a loop run's in the Action tab of the work item whose run made it, whichever item it edits, and a chat's inline in that chat. The edited item shows its pending count on its board card and lists its pending proposals, each with its source, on its Overview. Deleting a loop run rejects its still-pending proposals, so none is left with nowhere to be decided.
- Each work item holds at most 20 pending proposals, so an agent cannot flood one item.

## Amendment: dependencies can be proposed

An agent changes the dependencies of an item its own session created directly, with `add_workitem_dependency` and `remove_workitem_dependency`, under the same ownership rule as `update_workitem`. For any other item, `propose_workitem_edit` now also carries `addDependencies` and `removeDependencies`, alone or with the five fields.

- A proposal that changes dependencies also snapshots the item's dependency set, and approving compares that set in the same statement as the five fields: if it changed, the proposal goes Stale and nothing is applied. Applying writes the snapshot set minus the removals plus the additions.
- A proposal that leaves dependencies alone takes no dependency snapshot and never goes stale because they changed, for the reason `UpdatedAt` was rejected above: dependency edits on an active item must not make its proposals unapprovable. Proposals made before this amendment are such proposals.
- The WorkItem Server does not know about cycles; ILD checks them. A proposal whose addition is unknown, already a dependency or would close a cycle, or whose removal is not a dependency, is refused when it is made. If, at approval, an addition would now close a cycle or names an item that no longer exists, the approve is refused with the reason and the proposal stays Pending — unless the item no longer matches its snapshot, in which case it goes Stale as any other. That check is not atomic with the write, the same as when a human adds an edge.

## Amendment: the issue link can be proposed ([ADR-0046](0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md))

`propose_workitem_edit` may also carry `issueUrl`. The link is ILD's, not the WorkItem Server's, so it is not in the five-field compare-and-apply.

- ILD stores the proposed URL and the link as it was when the proposal was made in a companion row keyed by the server proposal id. The server proposal itself carries only the fields it knows. The server gains two generic things that never mention the link: a `hasExternalChanges` flag that lets a proposal with none of its own fields exist, and `POST workitems/{id}/edit-proposals/{proposalId}/stale`.
- Approving runs under the per-work-item link lock. If the link differs from the snapshot, ILD marks the proposal Stale through the stale endpoint and applies nothing. If the proposed URL no longer validates (the provider changed), the approval is refused and the proposal stays Pending; when the item's own fields have also changed since, the proposal is marked Stale instead, as it would be anyway. Otherwise ILD approves on the server and, only when that returned Applied, writes the address it has just checked under the same lock, with no second look at the provider, so once the server has applied the fields the link write cannot be refused: all fields apply or none.
- The server calls that commit the proposal or its approval are made with no cancellation token on the link path, and the companion row and the link write after them are too, so a request that is cancelled mid-flight cannot leave the server committed with the link missing. If the companion row still cannot be written, the server proposal is marked Stale, so a proposal that lost its link record cannot be approved; if marking it Stale fails as well, both errors are thrown together and the proposal is left Pending without its link record. That remaining gap is not closed: approving it would apply the other fields without the link. The repository the link is checked against is read under the same lock.
- A crash between the server's apply and the link write is the other gap: the fields stay applied, the link unchanged, and the proposal reads Approved. The same gap exists in ADR-0030.
