# ADR-0058: A work item stores the name of its loop, and of the AI agent it is pinned to

Supersedes [ADR-0005](./0005-template-resolved-per-run-from-tags.md), which kept the loop off the work item. Amends [ADR-0049](./0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md): the Ild block gets version 4.

An item's tags said which loop runs it, and each run looked that up again among the loops of its own ILD. With one ILD that works. On a shared board every ILD has its own loops, and the same tags can mean something else on each of them. A tag such as `Docs` may be a label on one ILD and the name of a loop on another, which would then run the item with a loop nobody chose for it. And an ILD that found no loop moved the item to Needs you, taking it away from the ILD that has the loop. The choice was made once, by whoever queued the item, but it was written down nowhere.

## Decision

- **The item stores its loop's name**, as `loopName` in the Ild block. Tags still choose the loop. The name is recorded when the item is queued, and chosen again when a change of tags gives another loop or takes off the tag that names it.
- **A name, not an id.** An id belongs to one ILD's database, as with repositories ([ADR-0057](./0057-a-work-item-names-its-repository-by-address.md)). People give loops their names, and a card can say which one is missing. Names are compared trimmed and without regard to case.
- **An ILD runs only the loop with that name**, and never another one that happens to match a tag.
- **Only the name is stored.** Each run uses the newest version of that loop on its own ILD and pins it, so an edit to a loop still reaches the next run without touching any item.
- **No loop means no start, and nothing else.** An item whose loop this ILD lacks, that has no loop name, or whose tags name several loops stays Ready, and its card says so. It does not go to Needs you: another ILD may be able to run it.
- **A rename on an ILD goes along to the unfinished items that name the loop**, unless another loop there still has the old name. An item that another ILD holds is not changed and keeps the old name. It is best effort: an item that could not be updated shows "Missing loop" until another loop is picked for it.
- **A pinned AI agent works the same way**, as `agentName`. The agent's id stays on the item for older ILDs and does not pick an agent, with one exception: an item that was in progress before names were stored has no `agentName`, and still uses its stored id when that agent exists on this ILD. Otherwise the upgrade would break a run half way.
- **An older ILD that changes the tags or the pinned agent clears the name.** It knows only its own ids and tags, so the stored name would be the previous choice.
- **Existing items get their names when a person confirms their repository** ([ADR-0057](./0057-a-work-item-names-its-repository-by-address.md)), from the loops and AI agents of that ILD, and only where exactly one matches. An item that gets none says so on its card, and a person picks the loop or the agent on it.

## Considered options

- **Keep resolving from tags on each ILD (ADR-0005).** Rejected: what an item does would depend on which ILD happens to take it.
- **Synchronise loops between ILDs.** Rejected: loops name agents, tags and checks that exist on one ILD only, and people want to try a loop on one machine without changing the other.
- **Store the loop itself, or its version, on the item.** Rejected: an edit to a loop would no longer reach the items that wait, and another ILD could not run a version it does not have.
- **Send an item without a loop here to Needs you.** Rejected: it asks a person about something that another ILD solves by itself.

## Consequences

- Two ILDs may have loops with the same name and different content. Each runs its own.
- A loop has to be renamed on every ILD that has it. After a rename on one, the others show "Missing loop" for the items that got the new name, and the one that renamed it shows it for an item that another ILD held at that moment.
- Queueing an item that has no loop name yet needs its loop on that ILD, so queue it from an ILD that has the loop.
- After the upgrade, items already in the Work queue do not start until a person has confirmed their repository.
- A run in progress is not affected by any of this: it pinned its loop and version when it started.
