# Architecture Decision Records

Short records of architectural decisions that are **hard to reverse, surprising without context, and the result of a real trade-off**. Each captures _that_ a decision was made and _why_ — not implementation detail (that lives in [CONTEXT.md](../../CONTEXT.md)).

| ADR                                                                          | Decision                                                                                                  |
| ---------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------- |
| [0001](./0001-standalone-workitem-server.md)                                 | Standalone WorkItem Server as the work-item source of truth                                               |
| [0002](./0002-manual-api-versioning.md)                                      | Manual `/api/v1` prefix instead of `Asp.Versioning`                                                       |
| [0003](./0003-per-edge-traversal-limits.md)                                  | Runaway-graph safety net is per-edge, not per-node _(superseded by 0018)_                                 |
| [0004](./0004-pr-lifecycle-as-graph-node.md)                                 | PR lifecycle is an explicit graph node, not implicit engine behavior _(amended by 0048)_ |
| [0005](./0005-template-resolved-per-run-from-tags.md)                        | Loop template is resolved per-run from WorkItem tags                                                      |
| [0006](./0006-run-isolation-clean-origin-base.md)                            | Every run starts from a clean `origin/<default>` base                                                     |
| [0007](./0007-ai-execution-delegated-to-adapters.md)                         | AI execution is delegated wholesale to pluggable CLI adapters                                             |
| [0008](./0008-worktree-and-branch-per-run.md)                                | One worktree and branch per run, reclaimed by retention                                                   |
| [0009](./0009-adapter-feature-parity.md)                                     | Every agent adapter stays feature-complete (incl. session fork)                                           |
| [0011](./0011-context-aware-chat.md)                                         | Context-aware chat: fixed scratch cwd, worktree by add-dir, client-applied loop edits                     |
| [0012](./0012-ghcr-image-tagging-strategy.md)                                | GHCR image tagging: `latest` is the newest release, not `main`                                            |
| [0013](./0013-retained-chat-history.md)                                      | Retained chat history: many chats per user, deleted only on demand                                        |
| [0014](./0014-agent-uid-isolation.md)                                        | The coding agent runs under a separate OS user from the orchestrator                                      |
| [0015](./0015-wildcard-subdomain-preview-routing.md)                         | Worktree previews are routed by wildcard subdomain, not by path prefix                                    |
| [0016](./0016-preview-runs-as-the-agent.md)                                  | A Worktree Preview runs as the agent, with an environment ILD constructs                                  |
| [0017](./0017-shutdown-halts-the-in-flight-ai-node.md)                       | A shutdown halts the in-flight AI node rather than letting it finish                                      |
| [0018](./0018-global-ai-traversal-cap.md)                                    | Runaway-graph safety net counts AI steps between human interactions _(amended by 0051)_ |
| [0019](./0019-agent-egress-through-in-container-proxy.md)                    | Agent egress is funnelled through an in-container proxy keyed on the agent uid                            |
| [0020](./0020-raw-tcp-egress-through-declared-forwards.md)                   | Raw-TCP egress is served by a declared, judged relay, not a hole in the firewall                          |
| [0021](./0021-client-state-scoped-to-its-entity.md)                          | Client state is scoped per entity; every in-flight request and event carries identity                     |
| [0022](./0022-agent-edits-are-human-approved-proposals.md)                   | An agent's edit to an item it did not create waits for a human unless the item allows it _(amended by 0047, 0048, 0051)_ |
| [0023](./0023-node-outputs-declared-once.md)                                 | A node declares each of its outputs once, in config                                                       |
| [0024](./0024-pi-ild-tools-through-native-mcp.md)                            | Pi gets ILD tools from its own MCP client, registered by a generated extension                            |
| [0025](./0025-workitem-server-contract-is-tracker-mappable.md)               | The WorkItem Server API is a contract an external tracker can implement _(amended by 0049)_ |
| [0026](./0026-scheduled-jobs-are-chats-that-only-check.md)                   | Scheduled jobs are chats that only check                                                                  |
| [0027](./0027-agents-suggest-global-variable-changes.md)                     | Global variables are human-owned; agents ask for whole-value changes _(amended by 0048, 0050, 0051)_ |
| [0028](./0028-agents-propose-loop-template-changes.md)                       | Loop templates are human-owned; agents ask for changes against the latest version _(amended by 0048, 0050, 0051)_ |
| [0029](./0029-backup-and-restore.md)                                         | Backup and restore are two passphrase-encrypted app-level exports                                         |
| [0030](./0030-agents-suggest-human-input.md)                                 | A human answers a parked Human node; an agent's answer is a request unless the actor may answer _(amended by 0048, 0050, 0051)_ |
| [0031](./0031-model-gateway.md)                                              | The agent holds a placeholder; the ILD model gateway adds the real credential                             |
| [0032](./0032-run-host-interface.md)                                         | Where a run's processes and files live is one interface, the run host                                     |
| [0033](./0033-kubernetes-run-host.md)                                        | A loop run is a pod, owned by one object and swept by label                                               |
| [0034](./0034-container-run-host.md)                                         | A loop run can be a container, with a volume and a network, swept by label                                |
| [0035](./0035-run-toolchains.md)                                             | A run gets its repository's toolchains and ILD's agents from a shared, read-only store                    |
| [0036](./0036-runs-always-in-containers.md)                                  | ILD from its image always runs agents in containers; local runs are for `dotnet run` only                 |
| [0037](./0037-external-agents-use-expiring-revocable-grants.md)              | External agents authenticate with expiring, revocable grants; a grant is its own session _(amended by 0050)_ |
| [0038](./0038-chat-reads-a-worktree-through-fixed-read-only-git-commands.md) | Chat reads a work item's worktree, uncommitted changes included, through fixed read-only git commands     |
| [0040](./0040-a-runs-work-does-not-live-only-in-its-pod.md)                  | A run is made again when its pod is lost, and its work is kept as a hidden checkpoint ref outside the pod |
| [0041](./0041-the-wait-for-background-work-belongs-to-the-agent-cli.md)      | The wait for background work belongs to the agent CLI; ILD keeps no wait and no task list                 |
| [0043](./0043-chats-are-woken-by-the-items-they-follow.md)                   | A chat follows work items and is woken, as a turn of its own, when they change _(amended by 0051)_ |
| [0044](./0044-run-agents-may-write-attachments-and-ild-records-who-uploaded-them.md) | Run agents may attach files to their work item; ILD records which ones, and an agent deletes only those |
| [0045](./0045-test-commands-an-agent-types-go-through-the-check-cache.md) | The test commands an agent types go through the check cache by a `PATH` shim; direct runs past it are counted |
| [0046](./0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md) | A work item links one issue on its repository's provider; agents read issues through tools and comment as far as `issueComments` allows _(amended by 0048, 0049)_|
| [0047](./0047-work-item-and-actor-permissions-are-ask-or-allow.md) | What an AI may do is a set of permissions, each Ask or Allow (or Off), each in one place _(amended by 0051, 0052)_ |
| [0048](./0048-every-ask-is-one-request.md) | Every Ask is one request, decided by a human |
| [0049](./0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md) | Item facts that are Ild's own travel in a versioned Ild block of the WorkItem Server contract |
| [0050](./0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md) | Chats and grants share one actor model, and the agent is told its permissions _(amended by 0051, 0052)_ |
| [0051](./0051-three-actor-switches-and-settings-always-ask.md) | Three actor switches, five item switches, and settings always ask _(amended by 0052)_ |
| [0052](./0052-a-chat-can-override-an-items-ask.md) | A chat can override an item's Ask: an operator-set chat setting that merges and comments without a request |
| [0053](./0053-pr-images-are-hosted-by-the-provider-never-committed.md) | PR images are hosted by the provider, never committed |
| [0054](./0054-ai-providers-have-agents.md) | AI providers have two tiers: a provider with its login, and agents under it |
| [0055](./0055-a-person-can-open-an-agents-own-cli-on-a-parked-run.md)        | A person can open an agent's own CLI on a parked run, which holds the run meanwhile                       |
| [0056](./0056-provider-settings-can-be-made-in-the-clis-own-menus.md)        | A provider's settings can be made in its CLI's own menus, and are saved only after review                 |

New ADRs use the next sequential number; see the format in `.agents/skills/grill-with-docs/ADR-FORMAT.md`.

## Removed

- **0039** (a grant can be given control of work) was replaced by [0050](./0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md): a grant holds actor permissions and a scope.
- **0042** (a chat has a control level and a controlled list) was replaced by [0050](./0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md): a chat holds actor permissions, a scope and a selected list.
