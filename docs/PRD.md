# ILD — Product Requirements Document

## Purpose

ILD is a local execution system for AI-assisted development loops that coordinates work through a shared WorkItem Server. The product goal is to let one or more developers run their own ILD instances while keeping work-item ownership, execution state, repository worktrees, review steps, and AI activity visible and controllable.

This PRD is aligned to the current implementation rather than the earlier single-container and SQLite-only concept. Where the product still has gaps relative to its desired end state, those gaps are called out explicitly.

## Product Shape

ILD is composed of:

- A local ILD host exposing the taskboard UI, loop-template editor, provider settings, loop-run views, preview controls, and agent-facing API tools.
- A standalone WorkItem Server that owns the shared work-item record and claim semantics.
- A PostgreSQL-backed persistence layer in the supported deployment path.
- Per-run local git worktrees plus ILD-local runtime state for loop runs, templates, event logs, providers, sessions, and previews.

## Primary Outcomes

The product should let a developer:

1. Create, categorize, and prioritize work items in a shared queue.
2. Resolve those work items through reusable loop templates made of [nodes](./domain-model.md#node-types).
3. Run work either manually from the UI or automatically through background polling.
4. Use different AI execution backends through adapters instead of a single hard-coded LLM path.
5. Pause for review, feed back context, inspect run history, and recover safely after restarts.

## Current Requirements

### Shared Work-Item Coordination

- The WorkItem Server is authoritative for work-item state. Its API must stay implementable over an external tracker such as GitHub Issues or Azure DevOps Boards, so Ild-specific state about a work item lives on the ILD instance ([ADR-0025](./adr/0025-workitem-server-contract-is-tracker-mappable.md)).
- Work items carry title, description, status, priority, tags, dependencies, linked pull requests, and repository ID. Repository ID and the existing optional creating loop-run ID and human-feedback actions do not fit that contract and are left for the audit ADR-0025 calls for.
- A work item names its repository by address, so that every ILD on a board finds its own copy of it. Only the address decides: an ILD that has no single repository with that address does not start the item ([ADR-0057](./adr/0057-a-work-item-names-its-repository-by-address.md)). The repository ID is local to the ILD that wrote it.
- A work item stores the name of its loop, chosen by its tags when it is queued. An ILD runs only its own loop of that name; one that lacks it leaves the item `Ready` for another ILD and says why ([ADR-0058](./adr/0058-a-work-item-stores-the-name-of-its-loop.md)).
- `Transition(Running)` of a `Ready` item must remain the only way to claim an item that others may take. The ILD that held an item may take it back while nobody has claimed or moved it.
- A claim belongs to one ILD, and only that ILD's heartbeats keep it. Without them it ends after 15 minutes in any status: a running item returns to `Ready`, or goes to `HumanFeedback` when it has a pull request. Nobody can break a live claim ([ADR-0059](./adr/0059-a-claim-on-a-work-item-belongs-to-one-ild.md)).
- An item another ILD holds must be visible, name its holder, and be read-only for people, chats and external agents alike.
- ILD must confirm its claim before it changes a run, a branch, a pull request or an issue.
- Human responses go only to the item's active run while it waits on a person, and move the item from `HumanFeedback` to `Running` as that run resumes; `WaitingForIld` is only for ILD-internal waits.

### Local ILD Execution

- ILD owns loop templates, loop runs, worktrees, PR state, previews, and AI session snapshots.
- A Ready item can be started manually from the UI.
- A Ready item can also be claimed automatically by the remote poller when concurrency allows.
- An item's loop, repository and pinned AI agent must be found on this ILD before it claims the item. An item that lacks one of them stays `Ready` and is not sent to a person.
- Startup reconciliation must re-check tracked remote items and either resume, re-track, or clean up local state, and must not undo what a person or another ILD did meanwhile.

### Loop Templates and Execution

- Templates are versioned on each save and runs pin the version they started with.
- Validation must enforce exactly one `Start` node, at least one `Cleanup` node, reachability from `Start`, and at least one path to cleanup.
- The loop engine remains sequential per run and acts as the sole state machine: node executors yield `NodeOutcome` values (`NodeStarting`, `Success(EdgeType)`, `Fail(EdgeType)`, `WaitingAction`, `WaitingIld`, `Terminal`) and the engine performs all persistence, routing, and status transitions.
- Failure routing is graph-driven: `Fail` outcomes carry an `EdgeType` — typically `OnFailure`. Human and PR nodes also fail via `OnFailure` when an external reject signal arrives. There are no automatic per-node retries — retry is modeled with `OnFailure` edges back to the same node.
- The runaway-graph safety net is a single per-run count of AI nodes executed since a person last answered, capped by the `ai.maxTraversals` app setting (default 25). Reaching it parks the run for a human (continue / continue with guidance / abandon) rather than failing it; what resets the count is defined in CONTEXT.md under **AI Traversal Cap**. See [ADR-0018](adr/0018-global-ai-traversal-cap.md).
- Pause and cancellation must be cooperative so commands and long-running adapters can stop safely.

### AI Execution Model

- AI nodes resolve an `IAgentAdapter` from the configured `AiProvider.Type`.
- The currently supported provider types are `opencode`, `pi`, `claude-code`, `copilot`, `codex`, and `agy`.
- All providers are CLI-backed: the adapter spawns the provider's CLI inside the worktree and reads structured output.
- The adapter, not the node executor, owns the provider-specific execution lifecycle.
- Prompt templates remain single-field per AI node and support ILD placeholder expansion.
- Session-aware adapters may persist and restore session snapshots across node visits. `copilot` is an exception: its headless mode surfaces no resumable session id, so it runs single-turn (no persist/restore). A `codex` step continuing a session Codex has no transcript for starts a new session instead, with a warning in the log; a fork whose session snapshot cannot be copied fails the step.
- Agent-facing work-item tools are exposed through ILD's local MCP server integration, and the per-node tool allowlist (read/write/execute/ild) gates each adapter. `copilot` and `codex` are exceptions: GitHub's CLI requires `--allow-all-tools` for programmatic use, and Codex runs headlessly with approvals and its own sandbox bypassed (the run's container and the egress proxy are its sandbox), so these providers always run their built-in tools unrestricted, and only the `ild` key applies to them, turning the ILD MCP server on or off. For them an omitted allowlist means ILD on, and an explicit empty list, or one without `ild`, means ILD off; for the other providers an empty list means their defaults.

### Human Review and PR Flow

- Human nodes must suspend execution and surface input controls in the taskboard.
- PR nodes create or reuse pull requests and suspend until merge or rejection is observed.
- Manual PR linking and manual merged-state confirmation remain available as operational fallbacks.
- Failed or cancelled work must support explicit cleanup to either `Done` or `Backlog`.

### UI and Realtime Behavior

- The taskboard remains the main interaction surface.
- Work-item details should expose dependencies, run history, conversation history, preview controls, PR state, and human feedback actions.
- SignalR continues to push work-item changes, run-state changes, event logs, and node progress.
- Settings pages must remain available for backend log level, repositories, remote providers, and AI providers.

### Auth and Security

- User auth remains single-user username/password with PBKDF2 hashing and a persisted session token.
- Frontend sessions persist across reloads through stored auth state.
- WorkItem Server auth remains bearer API-key based.
- Secrets must not be committed in source-controlled config.

### Deployment

- The supported deployment is the repo's compose stack with PostgreSQL, ILD, and the WorkItem Server.
- ILD and the WorkItem Server both run EF Core migrations when connection strings are configured.
- The ILD runtime image may optionally include OpenCode, Pi, Node.js, the .NET SDK, Chrome, and custom CA certificates.

## Implementation Decisions

| Area                      | Decision                                                      |
| ------------------------- | ------------------------------------------------------------- |
| Work-item source of truth | Standalone WorkItem Server                                    |
| Local execution state     | Stored in ILD-local EF Core tables                            |
| Supported deployment      | Multi-service compose stack with PostgreSQL                   |
| Start model               | Manual start and autonomous polling both supported            |
| Loop execution            | Sequential per run                                            |
| Recovery                  | Per-run policy with startup reconciliation                    |
| AI architecture           | Adapter-driven, resolved by provider type                     |
| Tool execution            | Provider-owned: each CLI adapter maps the per-node allowlist  |
| Realtime                  | SignalR hubs for loop-run and work-item streams               |
| Auth                      | Session-token auth in ILD; bearer API keys in WorkItem Server |

## Module Boundaries

1. `ILD.Api` hosts controllers, SignalR hubs, auth middleware, template seeding, and startup recovery.
2. `ILD.Core` owns loop execution, repository management, polling coordination, preview services, recovery, metrics, and AI adapters.
3. `ILD.Data` owns ILD-local entities and store interfaces.
4. `ILD.WorkItemServer` owns remote work-item persistence and server-side claim semantics.
5. `ILD.McpServer` exposes local agent tools against the ILD API.
6. `frontend/` owns the SPA and taskboard surfaces.

## Observability Requirements

- Structured JSON logging remains the default.
- Runtime log-level changes are supported through the ILD API and settings UI.
- A Prometheus-style metrics endpoint remains exposed at `/metrics`.
- The ILD health endpoint currently checks database and disk status.
- Remote-provider connectivity should also be represented in health output, but that requirement is not fully implemented yet.

## Known Gaps

The following items are still desired but not fully delivered in the current codebase:

1. The ILD health endpoint reports database and disk health but does not perform a real remote-provider connectivity probe yet.
2. Documentation and product messaging should continue avoiding references to the removed single-container and SQLite-first architecture.

## Non-Goals

- Multi-tenant product behavior
- OAuth or enterprise identity providers
- Mobile-native clients
- Automatic merge approval
- Plugin marketplaces for custom node types
- General-purpose collaboration editing in the browser

## Validation Philosophy

- Tests should continue to verify external behavior rather than implementation details.
- Business logic should stay covered through unit and integration tests around loop execution, recovery, polling, auth, provider adapters, and repository behavior.
- Frontend tests should continue covering route-level and interaction-level behavior for core taskboard and settings flows.

## Further Notes

- The system is designed for a single developer running it in a container for personal AI-assisted development
- Forgejo is the primary git provider target, but the `IRemoteProvider` interface enables GitHub and GitLab support
- The event log is the source of truth for AI context — keeping it clean and well-structured is important
- Template versioning is critical: started workitems must not break if the template changes
- Recovery is a first-class concern: the system must survive container restarts gracefully
- The visual loop editor (React Flow) is a key UX surface — investing in good custom node rendering and edge UI is important
- Tool access should be conservative by default — read-only unless explicitly granted
- Worktree and branch are one per run, removed with the run's AI session data when the run ends (unless it is pinned); the run record is kept for the retention period (14 days by default) so its history can be reviewed — each new run creates a fresh worktree
- Vite+ is alpha; keep frontend dependencies minimal and be prepared for potential breaking changes
