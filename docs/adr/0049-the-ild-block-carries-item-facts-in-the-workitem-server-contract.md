# ADR-0049: Item facts that are Ild's own travel in a versioned Ild block of the WorkItem Server contract

> **Amended by [ADR-0057](0057-a-work-item-names-its-repository-by-address.md).** Block version 3 adds `repositoryAddress`. A default write now fills in only what an item's block lacks, the permissions or the address, where it used to skip every item that had a block; it still never overwrites. An ILD writes no default permissions for an item whose repository it does not have.

> **Amended by [ADR-0058](0058-a-work-item-stores-the-name-of-its-loop.md).** Block version 4 adds `loopName` and `agentName`. A default write fills them in too where they are absent. Unlike the address, a block that replaces another may leave them out.

Supersedes the rule of [ADR-0025](0025-workitem-server-contract-is-tracker-mappable.md) that all Ild-specific data lives on the Ild instance; generalises [ADR-0046](0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md)'s `linkedIssueUrl`. Model: [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md).

Work item permissions are facts about the item: they have to be read with it, change with it and show in its history. Keeping them on Ild keyed by id (ADR-0025) would mean a second store for every item read, an approval spanning two stores (the reason ADR-0046 moved the issue link onto the server) and no history.

## Decision

- **A split by kind of fact.** *Item facts* go in the **Ild block** of the work item: permissions now, later Ild-specific item facts. *Session facts*, those about what Ild is doing with an item (runs, chats, follows, requests, attachment records), stay on Ild, keyed by work item id. Actor permissions and repository defaults are neither item nor session facts of a tracker: they live in ILD.Data.
- **Shape.** The work item has one optional object `ild`: `{ "version": 2, "permissions": { "openPr": "allow", "merge": "ask", "prComments": "allow", "issueComments": "ask", "createWorkItems": "allow" } }`. Identifiers are those of ADR-0047. `linkedIssueUrl` stays a top-level field for now and may move into the block by a later version.
- **Versioned and additive.** `version` is an integer. A reader ignores unknown keys and a writer preserves keys it does not know. Adding a field to the block is a version bump of the block, not of `/api/v1`, and is allowed without a new ADR when it is an item fact. A missing block reads as "no permissions yet": ILD writes the repository defaults (ADR-0047).
- **Written whole, conditionally.** The block is written as one value in the ordinary update (`PATCH`/`PUT`), with the history entry and `X-ILD-Actor` every field gets. It takes an optional expected block (compare-and-set) so a human change and a default write cannot overwrite each other.
- **Atomic request apply.** The conditional update used to apply an approved edit (expected values of the editable fields and a dependency snapshot) is part of the contract; see ADR-0048.
- **Adapters.** An adapter over an external tracker maps the block if the tracker has a place for it, otherwise keeps it in its own side table keyed by the tracker's item id. The built-in server stores it as a column. An adapter must return the block it was given.
- **Who writes.** Only a human *chooses* a permission value. The only other writers are ILD's own default write on discovery (ADR-0047) and the one-off tag migration; both run under Ild's service credential. The WorkItem Server accepts the block from that credential only, and Ild exposes no agent route or tool that sets it ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)). Agents' `create_workitem` and `update_workitem` have no permission fields.

## Settled points

- `permissions` holds every key its block version defines or none; a block that lacks one of them is refused. A later version may add a key, and a block written before it reads that permission as the repository default.
- Default write on discovery is a conditional write (expected block absent), so a race with a person's write loses cleanly.
- A repository change does not rewrite items; an item moved to another repository keeps its block, except the address, which becomes the new repository's (ADR-0057).
- Deleting an item deletes its block; history keeps the changes.

## Considered options

- **Keep permissions on Ild by id (ADR-0025).** Rejected: two stores and no history for a fact about the item.
- **Tags or labels.** Rejected: an agent writes tags, which is the problem ADR-0047 removes.
- **One field per permission in the contract.** Rejected: five tracker mappings now, more with every later fact. One block maps once.

## Consequences

- [AGENTS.md](../../AGENTS.md) no longer tells agents to refuse Ild-specific item fields; it tells them to use the block.
- The contract grows by the block and the conditional update; external adapters must implement both.
