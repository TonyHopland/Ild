# Architecture

ILD is split into a **local ILD instance** that owns loop execution, repository operations, previews, and the realtime UI, and a **standalone WorkItem Server** that owns the work-item source of truth so multiple ILD instances can coordinate safely.

```text
Browser (React 19 + Vite+)
  -> ILD.Api (/api/v1, /hubs)
       -> ILD.Core services
            - LoopEngine
            - WorkItemManager (remote-backed)
            - RepositoryManager
            - RecoveryManager
            - WorkItemScheduler / RemoteWorkItemCoordinator / RemoteWorkItemStartupReconciler
            - Adapter registry + AI node executors
       -> ILD.Data (EF Core stores)
       -> PostgreSQL in the supported compose stack
       -> worktrees and local runtime files under /worktrees and /data

ILD.Api <-> ILD.WorkItemServer (HTTP + API key)
ILD.WorkItemServer -> PostgreSQL in the supported compose stack
ILD.McpServer -> local ILD API for agent-facing work-item tools
```

## Module boundaries

- **`ILD.WorkItemServer`** is authoritative for work-item state, dependencies, tags, repository association, and claim semantics. Its API is a contract that may be implemented over an external tracker, so what is Ild's own about a work item goes in its versioned Ild block ([ADR-0049](./adr/0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md)), and what belongs to a run, chat or request stays in `ILD.Data` ([ADR-0025](./adr/0025-workitem-server-contract-is-tracker-mappable.md)). An item names its repository by address, in the Ild block, and each ILD maps that to its own repository ([ADR-0057](./adr/0057-a-work-item-names-its-repository-by-address.md)); the repository id beside it is one of the existing fields ADR-0025 leaves for a later audit. Its loop and pinned AI agent are stored there by name ([ADR-0058](./adr/0058-a-work-item-stores-the-name-of-its-loop.md)). Each claim belongs to one ILD, and the server alone decides when it ends ([ADR-0059](./adr/0059-a-claim-on-a-work-item-belongs-to-one-ild.md)).
- **`ILD.Api`** is the main host for auth, controllers, SignalR hubs, startup seeding, and recovery.
- **`ILD.Core`** owns loop execution, repository operations, polling orchestration, preview control, metrics generation, and AI adapter selection.
- **`ILD.Data`** stores loop runs, templates, repositories, providers, users, event logs, adapter session snapshots, and other ILD-local state.
- **`ILD.McpServer`** exposes the agent tools against the ILD API: as a stdio server for ILD's own agents, and, hosted by `ILD.Api` at `/mcp`, over Streamable HTTP for external agents holding a grant ([ADR-0037](./adr/0037-external-agents-use-expiring-revocable-grants.md)).
- **`frontend/`** is the React SPA surfaced at runtime from `wwwroot/` and proxied through Vite+ during development.

## Realtime channel

State changes reach the browser over the SignalR hubs mapped in `ILD.Api/Program.cs`, each as a named event with a payload. The events and their payload types are the `SignalREventPayloads` map in `frontend/src/types/signalr.ts`. Delivery is best-effort: an event is a hint, and clients recover from a snapshot read ([ADR-0021](./adr/0021-client-state-scoped-to-its-entity.md)). ILD asks the WorkItem Server every 15 seconds what others changed on the board, and announces those items like its own changes.

## Why it's shaped this way

The decisions behind this architecture — the WorkItem Server split, manual API versioning, the global AI-traversal cap, the explicit PR node, the loop name on a work item, claims that belong to one ILD, the clean-origin run isolation invariant, and adapter-owned AI execution — are recorded as [ADRs](./adr/).

## Deeper internals

For the full engineering reference — node execution semantics, recovery policies, edge-traversal limits, storage layout, and the auth/webhook enforcement model — see [CONTEXT.md](../CONTEXT.md). For the API design and conventions, see [api.md](./api.md). For product scope and requirements, see [PRD.md](./PRD.md).
