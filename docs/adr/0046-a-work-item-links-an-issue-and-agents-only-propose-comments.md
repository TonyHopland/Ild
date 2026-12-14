# ADR-0046: A work item links one issue; agents read it through tools and comment on it only as far as `issueComments` allows

Amends [ADR-0025](0025-workitem-server-contract-is-tracker-mappable.md): the linked issue is stored with the work item.

A work item often starts from an issue in the tracker of its repository's provider. Agents need to read that issue and sometimes to answer on it, but a comment posted under the provider's credentials speaks for a person.

## Decision

- **The link is stored with the work item.** `linkedIssueUrl` is a field of the WorkItem Server's work item; the server stores it and writes a history entry for every change like any other field, and never checks it against a provider. At most one issue per work item, and nothing creates a link by itself.
- **Who sets it.** A person, by pasting or clearing the URL on the work item. An agent, with the optional `issueUrl` of `create_workitem`, `update_workitem` (own items only; omitted leaves it, `""` removes it) and an edit request ([ADR-0022](0022-agent-edits-are-human-approved-proposals.md)). There are no link tools. The edit request carries the requested link and the link as it was, so the compare-and-apply of ADR-0022 covers it: a link a person changed since makes the request Stale, and approving applies every field or none.
- **Same provider only.** The provider is the remote provider of the work item's repository. The URL must be on its host and, on Azure DevOps, its organisation; the issue may be in another repository or project of it. An item with no repository cannot be linked. ILD checks it everywhere it sets the link (create, update, requesting, and again when a request is approved, which refuses it and leaves it Pending if the address is no longer valid), and sends the canonical address the adapter builds. The server cannot check it, so a client that writes to it directly can store any address; reading and commenting resolve the address against the repository's provider again, so such an address is refused there.
- **Tools, no node.** `get_issue`, `list_issues` and `comment_on_issue` use the server-side provider credentials, follow the `ild` allowlist and exist on every adapter. There is no Issue node, no webhook or poller, and nothing parks or wakes a run on an issue, so loops and node types are unchanged.
- **Comments follow `issueComments`.** `comment_on_issue` targets only the linked issue. Under `issueComments = allow` ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)) it posts; under `ask` it creates a request of kind `issueComment` ([ADR-0048](0048-every-ask-is-one-request.md)) that posts nothing until a human approves it. A source holds one pending request per work item; a newer one supersedes it. Approval is claim-first: compare-and-set Pending to Approved, then post; a failed post puts the claim back as Stale with the error shown. Reject takes an optional reason. A pending request goes Stale when the link is removed or changed, not when the run ends or the issue closes.
- **No lock.** ILD does not serialise link changes: the server's compare-and-apply is the only guard. A repository move that lands between ILD's check of an address and the server's write can leave a link on another provider than the repository's, a window the same size as a person adding a dependency edge ([ADR-0022](0022-agent-edits-are-human-approved-proposals.md)); likewise a comment request's approval checks that the work item's link still equals the address it was made for just before posting, but not atomically with the post, so a link changed in that window sends the comment to the issue the person approved it for.

## Considered options

- **An Issue node that parks a run until the issue changes.** Rejected: it needs webhooks or polling and lets a run wait on a third party.
- **Posting comments directly, always.** Rejected as the only mode: the comment would carry the instance's credentials without a person's decision. The item's permission makes it a choice.

## Consequences

- A loop can read an issue but must not rely on its comment being sent.
- Repository moves are refused while the existing link would be invalid for the new repository.
