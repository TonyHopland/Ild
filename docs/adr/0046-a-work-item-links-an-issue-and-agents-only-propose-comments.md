# ADR-0046: A work item links one issue; agents read it through tools and comment on it only as far as `issueComments` allows

> **Amended by [ADR-0048](./0048-every-ask-is-one-request.md).** A comment under Ask is a request, not a proposal of its own kind.

Amends [ADR-0025](0025-workitem-server-contract-is-tracker-mappable.md): the linked issue is stored with the work item.

A work item often starts from an issue. Agents need to read that issue and sometimes to answer on it, but a comment posted under a provider's credentials speaks for a person. The issue is not always where the code is: a team keeps its backlog in Azure DevOps after moving the code to GitHub, or has its tasks in one tool and its code in another.

## Decision

- **The link is stored with the work item.** `linkedIssueUrl` is a field of the WorkItem Server's work item; the server stores it and writes a history entry for every change like any other field, and never checks it against a provider. At most one issue per work item, and nothing creates a link by itself.
- **Who sets it.** A person, by pasting or clearing the URL on the work item. An agent, with the optional `issueUrl` of `create_workitem`, `update_workitem` (own items only; omitted leaves it, `""` removes it) and an edit request ([ADR-0022](0022-agent-edits-are-human-approved-proposals.md)). There are no link tools. The edit request carries the requested link and the link as it was, so the compare-and-apply of ADR-0022 covers it: a link a person changed since makes the request Stale, and approving applies every field or none.
- **Where a repository's issues are.** With the code, unless the repository names another provider and a project on it (`owner/repo`, or organisation and project on Azure DevOps). `list_issues` lists that project.
- **A person may link any issue.** An address a provider covers must name an issue there, and is stored in its canonical form. One no provider covers is stored as given, shown, and never called: agents cannot read or comment on it through ILD. An item without a repository can be linked too.
- **A login goes only to its own provider's server.** A provider covers an address on its host and, on Azure DevOps, its organisation. When several do, the repository's issue provider comes first, then its code provider, then the others by name; the first two only in the organisation the repository names. ILD never tries a second login.
- **An agent reaches only the repository's providers.** An address an agent passes, to link or to read, must be on the repository's issue provider or code provider, because ILD may hold logins for several customers' servers. The issue a work item is linked to may be read and commented on through any configured provider, because a person linked it or an agent could only have linked one of the two. A run is held to the providers and organisations of its own repository when it names another repository or reads another item's issue.
- **The server is not trusted to check.** ILD checks a link everywhere it sets one (create, update, requesting, and again when a request is approved, which refuses it and leaves it Pending if the address is no longer valid). Sending the link the item already has changes nothing and checks nothing. Moving an item to another repository keeps the link.
- **Mentions.** `{{WorkItem.IssueRef}}` is the short form (`#42`, `owner/repo#42`) only for an issue on the code's own provider, where it means that issue; anywhere else it is the full web address.
- **Tools, no node.** `get_issue`, `list_issues` and `comment_on_issue` use the server-side provider credentials, follow the `ild` allowlist and exist on every adapter. Issue access is an interface of its own (`IIssueProviderAdapter`), apart from git. There is no Issue node, no webhook or poller, and nothing parks or wakes a run on an issue, so loops and node types are unchanged.
- **Comments follow `issueComments`.** `comment_on_issue` targets only the linked issue. Under `issueComments = allow` ([ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md)) it posts; under `ask` it creates a request of kind `issueComment` ([ADR-0048](0048-every-ask-is-one-request.md)) that posts nothing until a human approves it. A source holds one pending request per work item; a newer one supersedes it. Approval is claim-first: compare-and-set Pending to Approved, then post; a failed post puts the claim back as Stale with the error shown. Reject takes an optional reason. A pending request goes Stale when the link is removed or changed, not when the run ends or the issue closes.
- **No lock.** ILD does not serialise link changes: the server's compare-and-apply is the only guard. A repository move that lands between ILD's check of an address and the server's write can leave a link the agent rule would now refuse, a window the same size as a person adding a dependency edge ([ADR-0022](0022-agent-edits-are-human-approved-proposals.md)); likewise a comment request's approval checks that the work item's link still equals the address it was made for just before posting, but not atomically with the post, so a link changed in that window sends the comment to the issue the person approved it for.

## Considered options

- **An Issue node that parks a run until the issue changes.** Rejected: it needs webhooks or polling and lets a run wait on a third party.
- **Posting comments directly, always.** Rejected as the only mode: the comment would carry the instance's credentials without a person's decision. The item's permission makes it a choice.

## Consequences

- A loop can read an issue but must not rely on its comment being sent.
- A link stored by a client that writes to the server directly is treated like a person's: read through whichever provider covers it.
- A provider that repositories keep their issues on cannot be deleted while they do.
