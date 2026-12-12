# ADR-0046: A work item links one issue; agents read it through tools and only propose comments

A work item often starts from an issue in the tracker of its repository's provider. Agents need to read that issue and sometimes to answer on it, but a comment posted under the provider's credentials speaks for a person.

## Decision

- **The link lives in ILD.** One row per work item, keyed by the work item id ([ADR-0025](0025-workitem-server-contract-is-tracker-mappable.md)). The WorkItem Server contract has no link field. At most one issue per work item, and nothing creates a link by itself.
- **Who sets it.** A person, by pasting or clearing the URL on the work item. An agent, with the optional `issueUrl` of `create_workitem`, `update_workitem` (own items only; omitted leaves it, `""` removes it) and `propose_workitem_edit` (a human approves, [ADR-0022](0022-agent-edits-are-human-approved-proposals.md)). There are no link tools.
- **Same provider only.** The provider is the remote provider of the work item's repository. The URL must be on its host and, on Azure DevOps, its organisation; the issue may be in another repository or project of it. An item with no repository cannot be linked. The check runs everywhere the link is set, including when a proposal is approved, and the stored URL is the canonical one the adapter builds.
- **Tools, no node.** `get_issue`, `list_issues` and `propose_issue_comment` use the server-side provider credentials, follow the `ild` allowlist and exist on every adapter. There is no Issue node, no webhook or poller, and nothing parks or wakes a run on an issue, so loops and node types are unchanged.
- **Comments are proposals.** `propose_issue_comment` posts nothing and targets only the linked issue. A loop run may propose only for its own run's work item; a chat or grant for any item it can read. A source holds one pending proposal per work item; a newer one supersedes it. The agent is not told the decision. Approval is claim-first: compare-and-set Pending to Approved, then post; a failed post puts the claim back as Stale with the error shown. Reject takes an optional reason. A pending proposal goes Stale when the link is removed or changed, not when the run ends or the issue closes.
- **Serialising the link.** Changing the link, proposing a comment and approving either run under an in-process lock per work item that only the link service holds; callers hand it what to run, and an address is written only once it has been checked, never checked again at the write ([ChatScheduleLocks](0043-chats-are-woken-by-the-items-they-follow.md) is the precedent). ILD runs as one instance, so a database advisory lock would add nothing.

## Considered options

- **A link field on the WorkItem Server.** Rejected by ADR-0025: it carries only what an external tracker also holds.
- **An Issue node that parks a run until the issue changes.** Rejected: it needs webhooks or polling and lets a run wait on a third party.
- **Posting comments directly.** Rejected: the comment would carry the instance's credentials without a person's decision.

## Consequences

- A loop can read an issue but must not rely on its comment being sent.
- Repository moves are refused while the existing link would be invalid for the new repository.
