# Configuration

Remote providers, the WorkItem Server connection, repositories, AI providers, and runtime polling settings are managed from the UI and persisted in the ILD database. The settings below are environment- and build-time configuration. Compose passes a service only the variables `docker-compose.yml` names; to set another one there, add it to that service's `environment`. `.env` cannot set the following. Compose or the image fixes `ILD_DB_CONNECTION_STRING`, `WORKITEM_DB_CONNECTION_STRING`, `ILD_DATA_PATH`, `ILD_WORKTREES_PATH`, `WORKITEM_DATA_PATH`, `ASPNETCORE_URLS`, `ILD_IMAGE`, `ILD_CONTAINER_SOCKET`, `ILD_CONTAINER_ILD_CONTAINER`, `ILD_NETWORK_PROXY_PORT`, `ILD_UID` and `ILD_GID`. Compose does not pass on the Kubernetes host's `ILD_K8S_*`, `ILD_AGENT_ENV_DENYLIST`, `Mcp__LoopbackUrl` or `ILD_API_PROXY_TARGET`.

## Environment variables

| Variable                                     | Purpose                                                                                                                                                                                                                                                                                                                                                   |
| -------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `ILD_INITIAL_PASSWORD`                       | Bootstrap password, first sign-in only: it creates the user, so a fresh install needs it. Change it in Settings → User                                                                                                                                                                                                                                    |
| `ILD_USERNAME`                               | Bootstrap username (defaults to `admin`); used to seed and authenticate the first user                                                                                                                                                                                                                                                                    |
| `ILD_DB_CONNECTION_STRING`                   | PostgreSQL connection string for ILD local state; pool capped by default ([pools](#database-connection-pools))                                                                                                                                                                                                                                            |
| `WORKITEM_DB_CONNECTION_STRING`              | PostgreSQL connection string for the WorkItem Server; pool capped by default ([pools](#database-connection-pools))                                                                                                                                                                                                                                        |
| `POSTGRES_PASSWORD`                          | Compose only: superuser password for the `postgres` service. Required, no default                                                                                                                                                                                                                                                                         |
| `ILD_DB_PASSWORD`                            | Compose only: password for the `ild_core` role, spliced into `ILD_DB_CONNECTION_STRING`. Required, no default                                                                                                                                                                                                                                             |
| `WORKITEM_DB_PASSWORD`                       | Compose only: password for the `ild_workitems` role. Required, no default                                                                                                                                                                                                                                                                                 |
| `ILD_CONTAINER_SOCKET_HOST`                  | Compose only: the container engine's socket on the machine the engine runs on, mounted into ILD. Required, no default ([which socket](deployment.md#which-socket))                                                                                                                                                                                        |
| `ILD_DATA_PATH`                              | Base data directory for ILD runtime files (default `data`; `/data` in the image). It also holds `instance-id`, by which the WorkItem Server knows this ILD: keep it on a volume, and never copy it to a second ILD                                                                                                                                        |
| `ILD_AGY_RELEASE_MANIFEST_URL`               | Where the Antigravity CLI release manifests are read from, with `{platform}` for the platform name; the vendor's own endpoint when unset (see [Antigravity](#antigravity-agy))                                                                                                                                                                            |
| `ILD_WORKTREES_PATH`                         | Base directory for per-item worktrees (default `worktrees` under `ILD_DATA_PATH`; `/worktrees` in the image)                                                                                                                                                                                                                                              |
| `ILD_LOG_LEVEL`                              | Starting Serilog level (`Verbose`, `Debug`, `Information` (default), `Warning`, `Error`, `Fatal`)                                                                                                                                                                                                                                                         |
| `ILD_SECRET_KEY`                             | Optional [encryption-at-rest key](#secret-encryption-at-rest) for stored credentials and settings                                                                                                                                                                                                                                                         |
| `ILD_SESSION_TOKEN_PEPPER`                   | Key of the stored [session-token hashes](#session-token-pepper); required under compose                                                                                                                                                                                                                                                                   |
| `ILD_INITIAL_WORKITEM_SERVER_URL`            | First start only: with the key below, seeds the connection while no URL is saved. Change it in Settings → WorkItem Server                                                                                                                                                                                                                                 |
| `ILD_INITIAL_WORKITEM_SERVER_API_KEY`        | First start only: the key seeded with that URL (unset: the first key in `WORKITEM_API_KEYS`). Change it in Settings → WorkItem Server                                                                                                                                                                                                                     |
| `ILD_API_URL`                                | Base URL agents and the MCP server use to call back into the ILD API; from ILD's image, the address runs reach ILD at                                                                                                                                                                                                                                     |
| `ILD_ALLOWED_ORIGINS`                        | Comma-separated CORS origins allowed to call the ILD API (default `http://localhost:3000` and `http://localhost:5173`)                                                                                                                                                                                                                                    |
| `ILD_PUBLIC_URL`                             | The address people and AI sessions outside ILD reach it at, e.g. `https://ild.example.com`. `GET /api/v1/agent/_about` names it; unset, it reads the request's own address, or the `X-Forwarded-Proto`/`X-Forwarded-Host` of a request from an `ILD_TRUSTED_PROXIES` proxy. Other ILDs on the same board link to it from the items this one has claimed   |
| `ILD_INSTANCE_NAME`                          | The name other ILDs on the same board show for this one, e.g. `Gaming PC` (at most 100 characters). Unset, the name set in Settings → General, else "<user name>'s ILD". Set, it can't be changed there. Give each ILD its own name                                                                                                                       |
| `ILD_EXTERNAL_AGENT_REQUESTS_PER_MINUTE`     | Requests per minute each external-agent grant may make (default `300`; the rest get 429). A tool call over `/mcp` counts its own request and each request it makes to the API ([external agents](#external-agents))                                                                                                                                       |
| `ILD_TRUSTED_PROXIES`                        | Comma-separated addresses or CIDR ranges of the reverse proxies in front of ILD (an ingress controller). ILD reads the caller's address from the `X-Forwarded-For` header of a request one of them sends, so the sign-in throttle and the active-sessions list tell callers apart; unset, every caller behind the proxy counts as the proxy's one address |
| `ILD_PREVIEW_PROXY_BASE`                     | Origin worktree previews are served under, e.g. `http://ild.localhost:8080`. Unset ⇒ preview proxying is off                                                                                                                                                                                                                                              |
| `ILD_PREVIEW_PUBLIC_HOST`                    | Host used to build direct preview URLs when no proxy base is set (default `127.0.0.1`)                                                                                                                                                                                                                                                                    |
| `ILD_SHUTDOWN_DRAIN_SECONDS`                 | Seconds the shutdown drain may spend parking in-flight runs (default `20`; see below)                                                                                                                                                                                                                                                                     |
| `ILD_MAX_ATTACHMENT_MB`                      | Largest single work-item attachment, in MB (default `25`; set on both containers — see below)                                                                                                                                                                                                                                                             |
| `ILD_MAX_ATTACHMENTS_TOTAL_MB`               | Largest total of attachments one work item may hold, in MB (default `250`; set on both containers)                                                                                                                                                                                                                                                        |
| `ILD_MAX_RUN_FILE_MB`                        | Largest file ILD reads out of a run, in MB (default `64`); a larger one fails the read. Agent session files are read in pieces, so this doesn't cap their size                                                                                                                                                                                            |
| `ILD_MAX_RUN_OUTPUT_MB`                      | Largest command output ILD keeps from a run, in MB (default `16`); a log keeps the first part and says it was cut, a result ILD parses fails                                                                                                                                                                                                              |
| `ILD_MAX_AGENT_OUTPUT_MB`                    | Most a coding agent's CLI may write to its output in one launch, in MB (default `256`); past it the launch is stopped and the node fails                                                                                                                                                                                                                  |
| `ILD_MAX_BUNDLE_MB`                          | Largest git bundle ILD takes from a run, its branch or a Kubernetes checkpoint, in MB (default `2048`); a larger one is refused                                                                                                                                                                                                                                                                  |
| `ILD_MAX_PREVIEW_DATA_MB`                    | Largest copy of a repository's preview data ILD takes back from a run, in MB (default `1024`); a larger one is not kept                                                                                                                                                                                                                                   |
| `ILD_AGENT_UPDATE_COOLDOWN_DAYS` | Days a coding-agent release must have been published before it is installed automatically (default `1`), until a value is saved in [Settings → Tools](#settings-on-the-page) |
| `ILD_NETWORK_PROXY_PORT`                     | Port of the agent egress proxy; ILD's image sets `3128`. Under `dotnet run`, unset means no proxy ([network limits](#agent-network-limits))                                                                                                                                                                                                               |
| `ILD_GATEWAY_TLS_PORT`                       | Port of the model gateway's HTTPS listener, which the Copilot CLI needs (default `8442`; `0` switches it off, and Copilot runs then fail). Under `dotnet run` it listens on loopback; in a container or pod it listens on all interfaces, with a certificate that names the host of `ILD_API_URL`, since runs reach it there                              |
| `DO_NOT_TRACK`                               | Asks the agent CLIs not to send telemetry; compose sets it to `1`. ILD passes it on to them (see below)                                                                                                                                                                                                                                                   |
| `WORKITEM_API_KEYS`                          | Accepted bearer keys for the WorkItem Server (comma-separated)                                                                                                                                                                                                                                                                                            |
| `WORKITEM_DATA_PATH`                         | Directory the WorkItem Server creates at startup (default `data`); its data is in PostgreSQL                                                                                                                                                                                                                                                              |
| `WORKITEM_LOG_LEVEL`                         | Serilog level for the WorkItem Server (default `Information`; compose defaults it to `ILD_LOG_LEVEL`)                                                                                                                                                                                                                                                     |
| `GIT_AUTHOR_NAME` / `GIT_AUTHOR_EMAIL`       | The git author identity of agent commits in chats, and in runs where neither Settings nor the remote provider sets a [commit identity](settings.md#general) (default `ILD Developer`, `ild@localhost`)                                                                                                                                                                                                                       |
| `GIT_COMMITTER_NAME` / `GIT_COMMITTER_EMAIL` | The git committer identity of agent commits in chats, and in runs where neither Settings nor the remote provider sets a [commit identity](settings.md#general), which is otherwise the committer too; each value left unset is the author's                                                                                                                                                                                                                                                                        |
| `ASPNETCORE_URLS`                            | HTTP bind address for each .NET host (standard ASP.NET Core variable)                                                                                                                                                                                                                                                                                     |

The ILD API log level is also changeable at runtime through `PUT /api/v1/logging/level` without restarting, by a signed-in person; `ILD_LOG_LEVEL` only sets the starting level, so with sign-in broken, set it and restart. Reading the level needs no sign-in. The WorkItem Server has no runtime endpoint; its level is fixed at startup.

ILD issues each run and chat its own token for its agent's calls back into the API and revokes it when the launch ends, so there is nothing to configure.

## External agents

An operator can hand an AI session outside ILD temporary access to the agent API and the MCP tools from **Settings → Share with an AI**: a name, a lifetime of up to 7 days, and its permissions: for each of creating work items, editing work items and managing runs (start, queue, reorder, pause, resume, stop, answer, merge, comment, pull the branch, use the preview), **Off**, **Ask** or **Allow** (on **Ask**, pulling the branch and using the preview happen without asking, inside the scope), and a scope of its own items, selected items (its own and the listed ones; a done or deleted item leaves the list by itself; select a reopened item again) or all items. A new grant has every permission Off, which is read-only. Fill in **Name**, **Lasts** and **Permissions** and press **Create access**. A grant can be renewed, and **Revoke all** ends every one. Managing runs spends AI provider money, so give it sparingly. Changing a global variable or a loop template is always a request you decide ([ADR-0051](adr/0051-three-actor-switches-and-settings-always-ask.md)). The page shows the base URL, the token (once), the MCP endpoint and a block of instructions to paste to the AI, and lists the grants with their time left, last use, recent requests and pending requests, each revocable ([ADR-0037](adr/0037-external-agents-use-expiring-revocable-grants.md)). A grant can only ask to delete a work item it did not create, even with editing work items on **Allow**.

- **REST.** `Authorization: Bearer <token>` on `/api/v1/agent/...`; `GET /api/v1/agent/_about` describes the surface and needs no token.
- **MCP.** A Streamable-HTTP MCP server at `/mcp` on the same address as the UI, with the same header. For Claude Code: `claude mcp add --transport http ild https://ild.example.com/mcp --header "Authorization: Bearer <token>"`. The tools are those ILD's own agents get, without the ones that need a run or a chat, plus some a run does not get, such as those that start and stop work and ILD's documentation.
- **Reaching ILD.** `/mcp` is served by the same listener as the UI and the API, so a reverse proxy that forwards ILD's address already forwards it. Keep it on HTTPS when the AI is not on the same network: the token is a bearer credential.
- **Loopback.** A tool call reaches the API by calling this process with the caller's token, at the first plain-HTTP address ILD listens on. Where that is not reachable from inside the process, set `Mcp__LoopbackUrl` (the `Mcp:LoopbackUrl` setting) to the address it is.
- **Limits.** Each grant has its own request budget, `ILD_EXTERNAL_AGENT_REQUESTS_PER_MINUTE` (default `300`); a request over it is a 429 with a JSON body and a `Retry-After` header. Behind a proxy, set `ILD_PUBLIC_URL` so `_about` names the public address.
- **Step limit.** A grant's answer to a human-feedback stop never refills a run's AI step count, and it cannot answer or resume a run stopped at the limit; only you can ([Chat permissions](#chat-permissions)).
- **Ending.** A grant stops working at its expiry or when revoked, on its next request. What it asked for stays pending until a human decides it.

## Agent instructions

**Settings → Agent instructions** holds optional texts that tell agents how your team wants common ILD tasks done, such as "Always set a branch name in the form `feature/<short-name>`". All are empty at first. Each text is added to ILD's own, never in place of it, marked as the operator's instructions.

| Field                                        | Added to                                                                                               |
| -------------------------------------------- | ------------------------------------------------------------------------------------------------------ |
| **Creating a work item**                     | the description of the tool `create_workitem`                                                          |
| **Changing a work item**                     | the description of the tool `update_workitem`                                                          |
| **Commenting on a pull request or an issue** | the descriptions of the tools `comment_on_pr`, `reply_to_pr_review_comment` and `comment_on_issue`     |
| **Naming a chat**                            | the prompt that writes a chat's title, before the chat's own text (only with **Smart chat titles** on) |

- A field takes at most 500 characters. An empty field adds nothing.
- There is one set for the whole ILD instance. For rules about one repository, use its `AGENTS.md`.
- The texts reach chats, runs and [external agents](#external-agents) over MCP. A change is used the next time an agent reads its tools. An agent that uses the REST API without MCP does not get them.
- If ILD cannot read the texts, the tools are listed without them.
- They are instructions, not rules ILD enforces. Permissions and the checks of each call are unchanged.
- Only you can change them; agents cannot.

## Where runs execute

Where a run's agent, commands and files live is not a setting ([ADR-0036](adr/0036-runs-always-in-containers.md)):

- **ILD started from its image** (the image sets `ILD_IMAGE=1`) runs every loop run, chat and provider sign-in in a container of its own, through the container engine's socket: the [container run host](#container-run-host).
- **ILD's image in a Kubernetes cluster** (`KUBERNETES_SERVICE_HOST` is set, as in every pod) runs them in pods instead: the [Kubernetes run host](#kubernetes-run-host).
- **ILD started with `dotnet run`**, by a developer or by a preview of ILD's own repository, runs agents as its own processes, as ILD's own user. This is for development only: nothing isolates the agent from ILD, and there is no egress proxy unless `ILD_NETWORK_PROXY_PORT` is set.

## Kubernetes run host

When ILD's image runs in a Kubernetes cluster, each **loop run** gets a pod of its own with a volume of its own, created when the run starts and deleted when it is cleaned up. The pod stays up while a Human node waits, so previews keep working. Chats, scheduled jobs included, share one pod. The provider sign-in terminal runs in a short-lived pod of its own (`ild-signin-<id>`, labelled `ild/role=signin`), with a NetworkPolicy of its own that allows all egress and no ingress, so the CLI's OAuth flow can reach the provider; it is deleted when the terminal closes, and the sweep removes one left behind. **Configure in CLI** uses such a pod too (and, on the container run host, such a container with an internal network of its own); unless the network mode is `Off`, it reaches ILD only, as a run does. ILD keeps the graph, the human nodes, the database and the UI; the pod only executes. Setup, RBAC and the example manifests are in [Kubernetes run host](deployment.md#kubernetes-run-host); the decisions are in [ADR-0033](adr/0033-kubernetes-run-host.md).

Nothing in ILD is specific to a CNI or a storage backend. The cluster needs Kubernetes 1.30 or later (the exec API's v5 channel protocol, which can close a command's stdin) and a CNI that enforces NetworkPolicy for the isolation described below.

| Variable                                                                                                | Meaning                                                                                                                                                                                                                                                                                                                                    |
| ------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `ILD_API_URL`                                                                                           | **Required.** ILD's Service address as the run pods reach it, for example `http://ild.ild.svc:8080`. A loopback address is refused. The pods reach the model gateway and the MCP endpoint there                                                                                                                                            |
| `ILD_K8S_RUNNER_IMAGE`                                                                                  | **Required.** The pod image: the slim published `ild-runner` image (or the `runner` target of the Dockerfile), whose runs get their toolchains and agents from the store in `ILD_K8S_TOOLS_CLAIM`. Without that claim, a runner image of your own that carries the toolchains and agent CLIs your runs need, with `ILD_RUN_TOOLCHAINS=off` |
| `ILD_K8S_TOOLS_CLAIM`                                                                                   | A ReadWriteMany PersistentVolumeClaim in the run namespace that holds the [toolchain store](#run-toolchains). Unset: runs have only what their image has, and ILD warns at startup                                                                                                                                                         |
| `ILD_RUN_TOOLCHAINS`                                                                                    | As under [Container run host](#container-run-host): `off` for a runner image of your own                                                                                                                                                                                                                                                   |
| `ILD_K8S_NAMESPACE`                                                                                     | The namespace of the run objects. Default: the namespace ILD itself runs in                                                                                                                                                                                                                                                                |
| `ILD_K8S_INSTANCE`                                                                                      | Names this ILD install, default `default`. Every object is labelled `ild/instance=<it>` and the sweeper only touches its own, so two installs can share a namespace if they set different names                                                                                                                                            |
| `ILD_K8S_STORAGE_CLASS`                                                                                 | StorageClass of a run's volume (`ReadWriteOnce`). Unset: the cluster's default class. At startup ILD warns if the class's `reclaimPolicy` is not `Delete`, because a kept volume outlives its run                                                                                                                                          |
| `ILD_K8S_STORAGE_SIZE`                                                                                  | Size of a run's volume (default `10Gi`). Chats share one volume of the same class and size                                                                                                                                                                                                                                                 |
| `ILD_K8S_CPU_REQUEST` / `ILD_K8S_MEMORY_REQUEST`                                                        | What a pod asks the scheduler for (default `100m` / `256Mi`; a run's pod asks for `1Gi` of memory unless this is set). A request far below what a run uses lets the scheduler pack runs onto a node that then runs out of memory, so raise it toward the limit where runs grow large                                                       |
| `ILD_RUN_CPU_LIMIT` / `ILD_RUN_MEMORY_LIMIT` (older names `ILD_K8S_CPU_LIMIT` / `ILD_K8S_MEMORY_LIMIT`) | What a pod may use (default `4` / `8Gi`); `0` means no limit. Requests below limits make the pods Burstable. Run concurrency is the cap that protects the nodes from memory overload                                                                                                                                                       |
| `ILD_K8S_ILD_POD_SELECTOR`                                                                              | Comma-separated `key=value` labels of ILD's own pods (default `app.kubernetes.io/name=ild`). The run's network policy lets the pod reach only pods with these labels in `ILD_K8S_ILD_NAMESPACE`, and be reached only by them. An empty or malformed selector (an empty one would select every pod) stops ILD at startup                    |
| `ILD_K8S_RUN_NODE_SELECTOR`                                                                             | Comma-separated `key=value` node labels a run's pod must be scheduled on (`nodeSelector`), to keep runs off nodes that hold other workloads. Unset: any node. A malformed value stops ILD at startup                                                                                                                                       |
| `ILD_K8S_RUN_TOLERATION_SECONDS`                                                                        | How long a run's pod stays on a node that is NotReady or unreachable before the cluster deletes it (default: the cluster's, usually 300 s). A deleted pod is made again on its volume when the run's node is retried                                                                                                                       |
| `ILD_K8S_ILD_NAMESPACE`                                                                                 | The namespace ILD runs in; the run's network policy admits ILD's pods only from it. Default: ILD's own namespace, read from its service account. Required with `ILD_K8S_KUBECONFIG`, where ILD cannot know it                                                                                                                              |
| `ILD_NETWORK_PROXY_PORT`                                                                                | As elsewhere. On Kubernetes the egress proxy listens on all interfaces, and the pod's network policy allows that port                                                                                                                                                                                                                      |
| `ILD_GATEWAY_TLS_PORT`                                                                                  | As elsewhere. The Copilot listener's port is allowed in the pod's network policy, and ILD's Service must expose it                                                                                                                                                                                                                         |
| `ILD_K8S_SWEEP_INTERVAL_MINUTES`                                                                        | How often the sweeper removes the objects of finished or missing runs (default `10`); it also runs once at startup                                                                                                                                                                                                                         |
| `ILD_CHAT_IDLE_TIMEOUT_MINUTES`                                                                         | As under [Container run host](#container-run-host), for the chat pod: the sweep deletes it, and the claim and network policy stay                                                                                                                                                                                                          |
| `ILD_K8S_READY_TIMEOUT_SECONDS`                                                                         | How long a starting run waits for its pod to be Ready, image pull included (default `300`)                                                                                                                                                                                                                                                 |
| `ILD_K8S_KUBECONFIG`                                                                                    | A kubeconfig file to reach the cluster with instead of ILD's own service account. ILD only uses pods when its image runs in the cluster, so an ILD outside the cluster cannot run its agents there                                                                                                                                         |

What a run's pod gets:

- **Objects.** A ConfigMap (the owner), a PersistentVolumeClaim, a NetworkPolicy and the Pod, all labelled `app.kubernetes.io/managed-by=ild`, `ild/instance` and `ild/run`. The claim, policy and pod carry an `ownerReference` to the ConfigMap. Upgrading from a version that made a Secret per run: those Secrets are no longer swept, and can be deleted once no runs are active (`kubectl -n <run namespace> delete secrets -l app.kubernetes.io/managed-by=ild`), and the Role's `secrets` verbs are no longer needed. Apply the [default-deny policy](deployment.md#default-deny-in-the-run-namespace) too; [cleanup](deployment.md#cleanup) removes these objects.
- **Hardening.** No service account token, all capabilities dropped, non-root, `RuntimeDefault` seccomp, no privilege escalation. Pods are spread across nodes with a topology spread constraint.
- **Network.** Egress only to ILD's pods (the gateway and the MCP endpoint on the port of `ILD_API_URL`, the egress proxy); no DNS (except with the `off` route, below), so ILD's Service address is pinned in the pod (`hostAliases`) and every other name is resolved by the egress proxy; ingress only from ILD's pods. A pod cannot reach another run directly. It cannot reach Postgres, the WorkItem Server or the Kubernetes API through the egress proxy either while their [protection](#agent-network-limits) is on, which it is unless you switch it off. Everything else an agent connects to goes through the egress proxy and its [network limits](#agent-network-limits), except in network mode `off`, which adds a second NetworkPolicy, `<run object>-open`, that allows all egress for as long as the run has the direct route ([details](#agent-network-limits)). Run and chat pods get the cluster's DNS as their nameserver, which only that policy lets them reach. ILD's Service address is looked up when the pod is made: a Service that is deleted and recreated gets a new address, and a pod made before that must be replaced (ILD replaces the chat pod when it restarts).
- **Git.** Code goes in and out as bundles over exec. The pod never holds the git credential or the mirror. Every pod gets `GIT_AUTHOR_NAME`, `GIT_AUTHOR_EMAIL`, `GIT_COMMITTER_NAME` and `GIT_COMMITTER_EMAIL`, so commits have an author. A run's pod gets the [commit identity](settings.md#general) of its repository's remote provider, else the one in Settings; without either, and in the chat pod, they are the ones set on ILD, else `ILD Developer <ild@localhost>`.
- **Models.** The agent CLIs reach the model through ILD's gateway with a placeholder credential. A provider that needs a read-only copy of its credential is not supported in a pod yet.
- **Agent CLIs** are run by name: from the [toolchain store](#run-toolchains), or from the runner image's `PATH` with `ILD_RUN_TOOLCHAINS=off`.

## Container run host

When ILD's image runs outside Kubernetes, each **loop run** gets a container, a volume and a network of its own on the engine whose socket ILD is given, through the Docker-compatible API of Docker or Podman. Chats, scheduled jobs included, share one container, and the provider sign-in terminal runs in a short-lived container of its own. The compose stack sets all of this up; socket trust and setup are in [Container run host](deployment.md#container-run-host), and the decisions in [ADR-0034](adr/0034-container-run-host.md).

| Variable                                     | Meaning                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| -------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `ILD_CONTAINER_SOCKET`                       | **Required.** The path of the engine's unix socket inside ILD's container (a `unix://` prefix is accepted); compose sets `/run/container.sock` and mounts `ILD_CONTAINER_SOCKET_HOST` there. Never detected: whoever holds the socket controls every container on the engine, so rootless Podman is the supported setup                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `ILD_CONTAINER_SOCKET_GRANT`                 | `1` lets ILD's entrypoint give a socket of the host's `root` group the group `ILD_CONTAINER_SOCKET_GID` on each start, which makes ILD root-equivalent on that host ([the engine socket](deployment.md#the-engine-socket))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `ILD_CONTAINER_SOCKET_GID`                   | The gid for that group (default `10099`): a whole number other than `0` and ILD's own `10001`, that nothing else on the host uses                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| `ILD_CONTAINER_RUNNER_IMAGE`                 | **Required.** The container image: compose builds the `runner` target of the Dockerfile as `localhost/ild-runner:latest` and uses it, or set the published `ild-runner` image. Runs get their toolchains and agents from the [toolchain store](#run-toolchains), which is filled with this image too. It must already be on the engine                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `ILD_CONTAINER_TOOLS_VOLUME`                 | The named volume that holds the [toolchain store](#run-toolchains), default `ild-tools`, the base name of the store's volumes (`ild-tools-agents`, `ild-tools-toolchains`, `ild-tools-repo-<repository id>`, `ild-tools-user-<id>`). ILD creates them; every run and every ILD on the engine shares it                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `ILD_RUN_TOOLCHAINS`                         | `on` (default): runs get toolchains and agents from the store. `off`: only what the runner image has, for a runner image of your own that carries them. The Kubernetes host reads it too. See also `ILD_RUN_TOOLCHAINS_REFRESH` and `ILD_RUN_TOOLCHAINS_UNUSED_DAYS` under [Run toolchains](#run-toolchains)                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `ILD_API_URL`                                | **Required.** ILD's address as the run's container reaches it; compose sets `http://ild:8080`. Its host must be a name (not `localhost`, not an IP address): each container is given that name for ILD's address on its network. The container reaches the model gateway and the MCP endpoint there                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `ILD_CONTAINER_ILD_CONTAINER`                | The name of ILD's own container (compose: `ild`). ILD connects itself to each run's network and the run reaches it at its address there                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `ILD_CONTAINER_SUBNET_POOL`                  | The IPv4 range (CIDR, a /24 or larger) that each run, chat and installer network gets a /28 of, default `10.213.0.0/16` (4096 networks). A subnet of their own lets ILD be put back on a run's network at the same address after ILD's container is recreated, and keeps the engine's default address pools (about 30 networks on Docker) out of it. It must not overlap your LAN, a VPN or the engine's other networks. The `default-address-pools` of the Docker daemon only matter for the shared open network. Networks made before this setting existed have no subnet of their own: after ILD's container is recreated their runs cannot reach ILD, and restarting one does not fix it: only removing its container, so the next start makes a new one, does |
| `ILD_CONTAINER_INSTANCE`                     | Names this ILD install, default `default`. Every object is labelled `ild/instance=<it>` and the sweeper only touches its own, so two installs can share an engine if they set different names                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `ILD_RUN_PIDS_LIMIT`                         | The most processes any container ILD makes may hold (default `4096`); `0` means no limit, as on a rootless engine without the pids controller. Containers only: a pod's limit is the kubelet's                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `ILD_RUN_CPU_LIMIT` / `ILD_RUN_MEMORY_LIMIT` | What a run's container may use (default `4` / `8Gi`); Kubernetes quantities such as `500m`, `1.5`, `512Mi`. `0` means no limit, for a rootless engine where the cgroup controller is not delegated. The Kubernetes host reads the same two settings, and its older `ILD_K8S_CPU_LIMIT` / `ILD_K8S_MEMORY_LIMIT` when they are unset                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `ILD_NETWORK_PROXY_PORT`                     | As elsewhere. The egress proxy listens on all of ILD's container's interfaces, since the run reaches it over its network                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| `ILD_GATEWAY_TLS_PORT`                       | As elsewhere. The Copilot listener binds all of ILD's container's interfaces, so the run reaches it over its network                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| `ILD_CONTAINER_SWEEP_INTERVAL_MINUTES`       | How often the sweeper removes the objects of finished or missing runs (default `10`); it also runs once at startup                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `ILD_CHAT_IDLE_TIMEOUT_MINUTES`              | Minutes the shared chat container may sit idle before the sweep removes it (default `30`; `0` never removes it). Idle means no chat command or agent turn running, no chat preview or preview service running, and no repository being cloned into a chat. The volume and network stay; the next chat makes the container again. Run containers are never touched                                                                                                                                                                                                                                                                                                                                                                                                  |
| `ILD_CONTAINER_READY_TIMEOUT_SECONDS`        | How long a starting run waits for its container to run (default `120`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |

What a run gets, and how ILD opens the engine socket, is in [Container run host](deployment.md#what-a-run-gets).

### Run toolchains

In a container or a pod, a run's image has no language toolchain and no coding agent. A run gets the toolchains its repository needs, and the agents ILD has installed, from a **toolchain store** it mounts read-only ([ADR-0035](adr/0035-run-toolchains.md)). The store has these zones, beside one for each version of a [tool listed in Settings](#tools), and an installer writes only the zone it installs into:

| Zone             | Mounted at            | Holds                                                                                                                                                         | Docker / Podman volume           | Kubernetes `subPath` of the claim |
| ---------------- | --------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------- | --------------------------------- |
| Agents           | `/opt/ild-tools`      | The agents' Node and the agent CLIs: ILD's own picks                                                                                                          | `ild-tools-agents`               | `ild`                             |
| Toolchains       | `/opt/ild-toolchains` | The mise core tools (`node`, `python`, `dotnet`, `go`, `java`, `ruby`, `rust`, `bun`, `deno`, `elixir`, `erlang`, `swift`, `zig`), shared by every repository | `ild-tools-toolchains`           | `toolchains`                      |
| Repository tools | `/opt/ild-repo-tools` | Every other tool a repository names (`npm:prettier`, `cargo:…`, `pipx:…`, `aqua:…`, `prettier`), in a folder for its set of specs                             | `ild-tools-repo-<repository id>` | `repo-tools/<repository id>`      |

A run mounts the zones it has something in, and only its own repository's. A **chat** shares one container, so it gets the agents and toolchains zones, the listed tools and no repository tools; ILD logs the ones it skips.

- **What a run needs** is read from ILD's checkout of the base branch, in this order:
  1. `run.tools` in [`ild.config.json`](#ildconfigjson)
  2. the project's `mise.toml` or `.tool-versions` (any mise backend is accepted; a tool that is not a core one goes in the repository's own zone)
  3. marker files at the top of the repository or one or two folders down:

| Marker                                                                 | Toolchain | Version from                                                                           |
| ---------------------------------------------------------------------- | --------- | -------------------------------------------------------------------------------------- |
| `package.json`                                                         | node      | `.nvmrc` or `.node-version`, else 24 (the newest LTS line that ships corepack)         |
| `bun.lock`, `bun.lockb`                                                | bun       | latest                                                                                 |
| `*.sln`, `*.slnx`, `*.csproj`, `*.fsproj`                              | dotnet    | `global.json`'s SDK version, else the newest target framework's major (`net10.0` → 10) |
| `pyproject.toml`, `requirements.txt`, `uv.lock`, `setup.py`, `Pipfile` | python    | `.python-version`, else 3                                                              |
| `go.mod`                                                               | go        | its `toolchain` line, else its `go` line                                               |
| `Cargo.toml`                                                           | rust      | `rust-toolchain.toml`'s channel, else stable                                           |
| `pom.xml`, `build.gradle(.kts)`                                        | java      | `.java-version`, else 21                                                               |

- **Agents** are the CLIs ILD has a current install of, at that install's version: what **Settings** shows, after the update cooldown and any rollback. Each one starts on a Node of its own, whatever Node the project pins. That Node is also last on the run's `PATH`, so `npx` starts the MCP servers a provider's [settings](#settings-json) name in every run, while a Node project's own Node comes first.
- **Chrome** is not in the runner image. Add it as a tool, with [the script](#chrome), for the chrome-devtools MCP server and browser tests.
- **The agents ILD has installed** go into the store ahead of time, when ILD starts and within a minute of installing or updating one, so the first run or chat does not wait for them.
- **The first run that needs a toolchain version** installs it into the store, in a short-lived installer of the runner image that mounts only the zone it writes (and the toolchains read-only, for a repository's tools) and, like a run, has a network that reaches only ILD (an `internal` network on Docker and Podman, a NetworkPolicy to ILD's proxy port on Kubernetes). It downloads through the egress proxy, which judges it under the **Installers** scope of Settings → Network, and logs it there with the zone (`agents`, `toolchains` or `repo-<id>`). ILD ships no allow list: run installs in `monitor`, then allow the hosts the log shows for the Installers scope (Settings → Network, **Add allowed hosts from the log**) before switching to `whitelist`. A refused install names the hosts and the scope to allow them in. Later runs that need the same start without it. If an install fails, the run fails with the installer's last lines and the hosts the proxy refused it.
- **Install scripts** (npm's `postinstall`, cargo's `build.rs`) are off in the toolchains zone; in the agents zone only the agent package's own script runs, not those of its dependencies. In a repository's own zone they run, since that zone is only ever mounted by that repository's runs; `"run": { "ignoreScripts": true }` in `ild.config.json` turns them off there too. A change to a repository's tool specs installs into a fresh folder, so what an earlier set installed is not what the new one runs.
- **`npm install -g`** and `cargo install` go into the run's home (`$HOME/.local`), which is on `PATH`. When the run's Node has corepack, `pnpm` and `yarn` are its shims, at the version the project's `packageManager` pins.
- **Newer versions are picked up.** A tool that does not name an exact version (`node@24`, `dotnet@10.0`, a `TargetFramework`'s `dotnet@10`, the agents' own Node) is asked what it resolves to now, at most once per `ILD_RUN_TOOLCHAINS_REFRESH` (a day by default), by the installer of the run that asks. A newer version published at least the [wait](#settings-on-the-page) ago (7 days by default) is installed beside the old one and later runs get it; a run that is already going keeps the version it started with. An exact version (`global.json`'s `10.0.100`, `node@24.1.0`) is the repository's own choice and is never moved. A Rust channel (`rust@stable`, the default without a `rust-toolchain` file) is not refreshed either: it keeps its first install until the store forgets it, and naming a version in `rust-toolchain.toml` moves it. A check that cannot be made (no network, a registry down, the proxy refusing it) leaves the run on the version it has, with a warning in ILD's log. A .NET SDK follows the [credential provider](#package-feeds) ILD wants the same way: runs get a new one within a day of ILD or the image changing it.
- **The store is pruned once a day** (the first pass 15 minutes after ILD starts), by a short-lived installer that mounts only the zone it prunes. It removes toolchain versions and credential provider folders no manifest names (after two days, since ILD remembers what an install gave for up to a day), agent versions ILD no longer installs (not asked for in 2 days), and the install caches; anything not asked for in the unused period ([**Remove what has not been used for**](#settings-on-the-page), 14 days by default) goes with its manifest, as does a repository's set-of-specs folder, and the next run that needs it installs it again. The zone of a repository ILD no longer has, and no container or pod mounts, is emptied (and its volume deleted) once nothing has asked for it for the unused period. A path an active run, sign-in or installer has in its environment is never removed, on any ILD that shares the store (the container engine or cluster lists them), and nothing is removed while the host cannot list them. A chat's container does not name its toolchains, so the ILD that handed a chat its paths keeps them for a week (for good with no chat idle timeout); another ILD on the same store relies on the two-day grace for a chat command that outlives a refresh; an install and a prune of the same store do not overlap. ILD logs each refresh and each removal, with sizes. To free space sooner, use **Clean up now** (see [Tools](#tools)).

| Setting                              | Default |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| ------------------------------------ | ------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `ILD_RUN_TOOLCHAINS_REFRESH`         | `1d`    | How often the store asks what a loose tool resolves to now: `12h`, `30m`, `3d`. `off`: tools stay at the version they were first installed at                                                                                                                                                                                                                                                                                                                                                                                                   |
| `ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE` | `7`     | Days a version must have been published before a refresh moves a loose tool to it (0 to 365; `0` for no wait). The newest version that old wins; with none newer than the one installed, the tool stays. A first install is not held back, and a version with no release date in mise's list is not adopted, with a warning (mise itself lets such a version through, so ILD reads the date). Like `ILD_AGENT_UPDATE_COOLDOWN_DAYS` for agents, but a setting of its own                                                                        |
| `ILD_RUN_TOOLCHAINS_UNUSED_DAYS` | `14` | Days a toolchain, repository folder or repository zone may go unasked for before it is removed (agent versions go after 2 days regardless). `off`: the store is never pruned by itself (only by **Clean up now**), apart from the [listed tools'](#tools) replaced and removed versions, which go within hours whatever this is, and grows with every other version used; remove the volumes (`docker volume rm ild-tools-agents ild-tools-toolchains` and the `ild-tools-repo-…` and `ild-tools-user-…` ones) or empty the claim to start over |

All three are read by the Docker/Podman and the Kubernetes hosts. The minimum release age and the unused days are also [settings on the page](#settings-on-the-page), where a saved value holds instead. Every ILD that shares a store (the same engine or namespace) must run a version with pruning before any of them has it on: an older ILD never stamps what it uses, so another one would prune it. An ILD asks the store again at least once a day whatever these settings are. Out-of-range values (a refresh over 10 years, unused days over 3650, an age over 365) stop ILD at startup, naming the setting.

### Settings on the page

**Settings → Tools** holds how ILD updates and cleans up. A saved value holds at the next check, without a restart. Until one is saved, the environment variable gives the value, or the default; once one is saved and the variable says otherwise, the page says so at that setting. Only a signed-in user changes them.

| Section    | Setting (key in `/api/v1/settings`)                             | Default | Until saved                                                                         |
| ---------- | --------------------------------------------------------------- | ------- | ----------------------------------------------------------------------------------- |
| Your tools | Update automatically (`tools.autoUpdate`)                       | on      | off with `ILD_RUN_TOOLCHAINS_REFRESH=off`                                           |
| Your tools | Wait before installing a new release (`tools.waitDays`)         | 7       | `ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE`                                                |
| Agents     | Update automatically (`tools.agentsAutoUpdate`)                 | on      |                                                                                     |
| Agents     | Wait before installing a new release (`tools.agentsWaitDays`)   | 1       | `ILD_AGENT_UPDATE_COOLDOWN_DAYS`                                                    |
| Languages  | Wait before installing a new release (`tools.languagesWaitDays`), for repository tools and the agents' Node too | 7 | `ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE` |
| Disk space | Remove what has not been used for (`tools.unusedDays`, `0` never) | 14    | `ILD_RUN_TOOLCHAINS_UNUSED_DAYS` (`off` is never)                                   |

The waits run from 0 to 365 days and hold back only newer releases, not a first install or an exact version. In **Your tools** and **Agents** only automatic updates wait: **Update now**, **Retry** and **Update** install the newest release at once. A tool with an install script picks its own version and does not wait. The unused days run from 0 to 3650. With **Update automatically** off, nothing in that section gets security fixes until someone updates it by hand; **Update now**, **Update** and **Roll back** work as before. Your tools saved as on are looked at once per `ILD_RUN_TOOLCHAINS_REFRESH`, or once a day when that is `off`. Languages and repository tools have no switch: a repository that wants a version held names it. How often ILD checks is not on the page.

### Tools

**Settings → Tools** lists tools every run, chat and **Configure in CLI** terminal gets and ILD does not ship, such as Terraform, an Android SDK or a browser. The list is empty to begin with, and only a signed-in user changes it: no agent, run or repository does. ILD installs each entry into the [toolchain store](#run-toolchains), so it needs the store (containers or pods, `ILD_RUN_TOOLCHAINS` not `off`). Each is downloaded by your own ILD from whoever makes it, and updated there, without a new ILD image.

An entry is one of two kinds:

- **By name:** a mise tool spec, as in `mise.toml`: `terraform`, `android-sdk`, `npm:prettier@3`. The entry is named by the tool (`npm-prettier`).
- **By script:** a name, a Bash script that installs the tool, and the folder that holds the programs. The script runs with `bash -euo pipefail` and these variables:

| Variable                     |                                                                                                  |
| ---------------------------- | ------------------------------------------------------------------------------------------------ |
| `ILD_TOOL_DIR`               | An empty folder to install into. What is installed must work from this path, which never changes |
| `ILD_TOOL_VERSION_FILE`      | Write the version there, for ILD to show                                                         |
| `ILD_TOOL_INSTALLED_VERSION` | The installed version; empty on a first install and after an edit                                |

Exit **200** to say nothing is newer than the installed version, so that a large download is not repeated each day. Any other exit but 0 is a failed install.

**In runs, chats and Configure in CLI** each tool is mounted read-only at `/opt/ild-user-tools/<name>`, and `/opt/ild-user-tools/<name>/current` is the tool's folder whatever its version, so a setting such as an MCP server's argument can name a file in it. Its programs are on `PATH` after the repository's tools, the agents and `$HOME/.local/bin`: a repository's own version of a tool wins, and so do its variables. A run keeps the version it started with. A chat container is made again, when nothing runs in it, to get a changed list. A tool that is not installed, or failed, never stops a run, chat or **Configure in CLI** terminal from starting. The **Sign in** terminal does not get them.

**Install and updates.** One installer at a time installs a tool, as the runner's user, with only the new version's zone writable (and the agents' zone read-only, for npm packages) and no ILD secrets. It downloads through the egress proxy under the **Installers** scope of Settings → Network, and logs there as `tool-<id>`; a refused download names the host to allow. An install may take an hour. With **Update automatically** on, each entry is looked at again once per `ILD_RUN_TOOLCHAINS_REFRESH`: a by-name entry under the section's wait like any loose spec, a script by running it again into a fresh folder. A failed or interrupted install leaves the installed version in use. **Update now** and **Retry** do the same at once, without the wait; an exact version still does not move, and a later automatic check never goes back to an older version. An update by hand that a restart of ILD interrupted is taken up again under the wait.

**Clean-up.** Each installed version is a zone of its own (volume `ild-tools-user-<id>`; claim `subPath` `user-tools/<id>`). A version this ILD installed goes within about two hours of being replaced or its entry removed (as does the result of an install an edit overtook), once no container or pod mounts it: ILD looks when it starts and every 30 minutes, leaving one let go in the last hour, which a run or chat being made may still be about to mount. That needs no installer on Docker and Podman, and none on Kubernetes unless there is something to remove. It happens also with automatic clean-up off. Several ILDs can share a store with different lists: a zone another ILD made goes only once nothing mounts it and nothing has asked for it for the unused days. While an older version is still in the store, the tool's row says so, with its disk space when known.

**Agents.** In the next section, every coding-agent CLI ILD can manage has an entry with its installed version and what happens to it next, and the buttons to install, update or roll it back ([AI provider updates](#ai-provider-updates)); this works with the store off too. Under each, the page shows what the store holds of it, and the agents' Node (**Node (runs the agents)**) is listed after them.

**Languages, Repository tools and Disk space.** The next sections show what else the store holds: the languages and the repositories' own tools (with the repository that asked for them), and the store's total. With the store off the page says so once and leaves them out. Each row, and each agent's version in the store, has its disk space and when it was last used. A row that something has replaced, or that was not used in the last 2 days, also says from when ILD removes it by itself and, when that is sooner, from when **Clean up now** can:

| Row                                                      | Removed by itself                                  | By **Clean up now**        |
| -------------------------------------------------------- | -------------------------------------------------- | -------------------------- |
| A named language, tool or Node; a repository's old set   | the unused days after its last use                 | 2 days after its last use  |
| A replaced language, Node or repository tool version     | at the daily clean-up once it is 2 days old        | at the same age            |
| An agent version                                         | 2 days after its last use, whatever the unused days | the same                   |
| A repository this ILD does not have (its whole zone)     | the unused days after anything in it was used      | 2 days after that          |

With automatic clean-up off the rows name only **Clean up now**. Opening the page starts no container: ILD saves what an installer lists whenever it installs into or prunes the store, and the page says when that was. So a change another ILD made to a shared store shows up when this ILD next installs or prunes that zone. Whenever ILD lists a zone it measures what has no saved size; an install measures what it installed too, and only as long as a few seconds allow, since a run may be waiting for it, while a prune measures everything, the caches too. A listed tool that is installed and has no saved size is measured within minutes of ILD starting, without being installed again (a measurement that gives none is tried again after an hour). With automatic clean-up off languages, repository tools and agents get their sizes at their next install or lookup. A repository this ILD does not know is shown as another ILD's, or one removed here. Other tools, such as git and Python, come with the runner image and change only with it.

**Clean up now**, in **Disk space**, leaves alone the version an agent's **Roll back** returns to, which ILD keeps outside the store. It runs the daily prune at once with two days in place of the unused days, also with automatic clean-up off; the setting does not change. It keeps what the daily prune keeps (what a run, chat or installer mounts or names, the listed tools' current versions, other ILDs' zones by the same rules), and agent versions go after two days as in the daily prune. Two days is the floor because ILD, and any other ILD that shares the store, remembers for up to a day what is installed. What is removed is downloaded again when it is needed. It never runs beside the daily prune, pressing it again while it runs does nothing, and it goes on if you leave the page. The page then shows how much was freed and what was removed, or what failed, until ILD restarts. Only a signed-in user can start it.

**What the list cannot do:** install packages that need root (`apt`), or give a tool access to hardware, such as the `/dev/kvm` an Android emulator needs. A tool that needs system libraries the runner image lacks needs a [runner image of your own](deployment.md#published-images).

#### Chrome

No image ILD publishes or builds by default contains Chrome; the runner image keeps the libraries it needs, and the fonts. Without the toolchain store (`ILD_RUN_TOOLCHAINS=off`, or a cluster without a ReadWriteMany claim) listed tools are not installed: install Chrome in a [runner image of your own](deployment.md#published-images) instead. To give runs and chats Google's stable Chrome, add an entry **by script** named `chrome`, with the folder of the programs left empty. It downloads from Google, under [Google's terms](https://www.google.com/chrome/terms/), for amd64 and arm64, and checks the package against the checksum in Google's package list. In `whitelist` mode allow `dl.google.com` in the Installers scope.

```bash
# Google Chrome stable, downloaded from Google under Google's terms.
repo=https://dl.google.com/linux/chrome-stable/deb
work=$(mktemp -d)
curl -fsSL -o "$work/Packages" "$repo/dists/stable/main/binary-$(dpkg --print-architecture)/Packages"
# Google's list names other channels too: the stable package alone.
entry=$(awk -v RS= '/(^|\n)Package: google-chrome-stable(\n|$)/' "$work/Packages")
version=$(awk '$1 == "Version:" { print $2 }' <<< "$entry")
file=$(awk '$1 == "Filename:" { print $2 }' <<< "$entry")
sha256=$(awk '$1 == "SHA256:" { print $2 }' <<< "$entry")
[[ -n $version && -n $file && -n $sha256 ]]
echo "$version" > "$ILD_TOOL_VERSION_FILE"
if [[ $version == "$ILD_TOOL_INSTALLED_VERSION" ]]; then exit 200; fi
curl -fsSL -o "$work/chrome.deb" "$repo/$file"
echo "$sha256  $work/chrome.deb" | sha256sum -c -
dpkg-deb -x "$work/chrome.deb" "$work/root"
cp -a "$work/root/opt/google/chrome/." "$ILD_TOOL_DIR/"
```

Runs and chats then have `google-chrome` on `PATH`, and the browser at `/opt/ild-user-tools/chrome/current/chrome`. The chrome-devtools MCP server looks for Chrome in `/opt/google`, so name it: `--executable-path=/opt/ild-user-tools/chrome/current/chrome`, as in the [example](#settings-json).

## Antigravity (agy)

The Antigravity CLI is not an npm package. ILD downloads it from the vendor's release manifest, one per platform (`linux_amd64`, `linux_arm64`, the `_musl` builds, `darwin_*`), and checks the archive against the SHA-512 the manifest names. That check catches a damaged download; it says nothing about who published the file, because the manifest and the archive come from the same server. The vendor publishes no signature that ILD checks.

The built-in manifest address is a Cloud Run endpoint the vendor's own installer script uses. It is not a documented or supported interface and may change or go away; set `ILD_AGY_RELEASE_MANIFEST_URL` (with `{platform}` where the platform name goes) to read the manifests from somewhere else, such as a mirror. It is read once when ILD starts.

A manifest names only the newest build, so **Update** installs that one, automatic updates skip Antigravity (there is no release date to hold a build back by), and **Roll back** returns to the previous install ILD kept, without downloading. A run in a container or pod of its own reads the manifest on that machine, so it gets the build for that machine's architecture and C library. The version ILD holds is used when that machine already has it, or the manifest still names it; the manifest names only the newest build, so otherwise the run gets that one and the installer's log says so. This is weaker than for the npm agents, whose runs always get the exact version ILD selected: a rollback or hold of Antigravity reaches a run only while the held version is still installed there or still offered. With the release server unreachable, a run host that already has Antigravity uses the newest install it has, with a warning, and one that has none fails with a message saying so.

**Signing in.** With no Gemini API key on the provider, a run uses the Google sign-in made with the provider's **Sign in** button. ILD keeps the two files the CLI wrote (`~/.gemini/antigravity-cli/antigravity-oauth-token` and `~/.config/antigravity/credential-user-scope`) where only it can read them, writes a copy into the run's home as plain text for the turn, and deletes the copy when the turn ends. Anything the agent runs in that turn can read it meanwhile, which is why a Gemini API key, which never reaches the run, is the safer choice. A token the CLI refreshes during the turn is not saved back.

## Agent telemetry

Coding-agent CLIs report usage to their vendors unless `DO_NOT_TRACK` is set.
ILD passes its own value to every container and pod it starts one in; under
`dotnet run` they inherit it. Compose defaults it to `1`; on Kubernetes, set it
on ILD's pod. In containers and pods, blank (`DO_NOT_TRACK=`) turns it off for
every CLI; under `dotnet run`, unset it instead. `0` does not turn it off, as
some only check that the variable exists. Each CLI decides whether to honour it,
and some have their own switch — the Pi adapter sets `PI_TELEMETRY=0`. What can
leave the container at all is settled by the egress limits below, not by this.

## Work item attachments

Files attached to a work item are stored in the WorkItem Server's database, so
both processes have a say in how big they may get and both have to be told:
`ILD_MAX_ATTACHMENT_MB` and `ILD_MAX_ATTACHMENTS_TOTAL_MB` belong on the `ild`
container **and** on the `workitem-server` container, with the same values. An
API key is enough to reach the WorkItem Server without an ILD instance in front
of it, which is why it enforces the limits itself rather than trusting the
caller; ILD checks first only so an oversized file is refused before it is
forwarded.

Both are whole megabytes of 1024 × 1024 bytes, and anything malformed or
non-positive falls back to the default (`25` and `250`). One upload may carry at
most 10 files, which is fixed. The multipart and request-body ceilings are
derived from the per-file maximum, so raising it is all that is needed — nothing
else has a size of its own to keep in step. Clients read the effective numbers
from `GET /api/v1/settings/attachments`.

`ILD_MAX_ATTACHMENT_MB` is the setting to lower on a small machine. An upload is
held in memory rather than spooled to disk, so at the defaults a full request —
ten files of 25 MB — costs about 500 MB on the `ild` container and again on
`workitem-server` as it passes through, and nothing limits how many uploads run
at once. On a Raspberry Pi or anything else with a gigabyte or two to spare, set
`ILD_MAX_ATTACHMENT_MB=5` on both containers: the derived ceilings follow it
down.

## Session expiry

How long a sign-in lasts is a preference, not a secret, so it lives in the database and is edited under **Settings → User → Sign-in expiry** — no restart, and it takes effect on the next request.

| Setting            | Default | Meaning                                      |
| ------------------ | ------- | -------------------------------------------- |
| `session.idleDays` | `30`    | Days a sign-in survives without being used   |
| `session.maxDays`  | `90`    | Days a sign-in survives however active it is |

Either accepts `0` to disable that limit, and both are capped at 3650. The defaults are deliberately generous: a single operator on their own machine should not be re-authenticating.

The two behave differently when changed. `session.idleDays` is re-evaluated on every request, so lowering it signs idle devices out at once. `session.maxDays` is stamped onto a session when it is created, so a change applies only to sign-ins made afterwards — existing devices keep the deadline they were given.

The bootstrap credentials come from the environment. `ILD_USERNAME` is read at every start, and a new name creates a second account at its first sign-in. `ILD_INITIAL_PASSWORD` only creates the account: change the password in **Settings → User**, which also signs the other devices out. While you are signed in with the environment's value ILD shows a warning, until you change the password or remove the variable and restart ILD. Once it is removed, the account cannot be created again automatically if its row is deleted.

## Where a repository's issues are

The repository form (Settings → Repositories) has one choice, **Issues**, shown when there is a remote provider besides the one chosen for the code. **With the code** is the default. Pick another provider from Settings and name the project there, `owner/repo` on GitHub and Forgejo or `organisation/project` on Azure DevOps, when the backlog is elsewhere. Agents list and read issues there, and may link and comment on issues of that provider and of the code's provider. The provider's login is used only for its own server. A provider that repositories name here cannot be deleted while they do.

A person may link a work item to an issue on any server. Without a provider that covers the address, ILD shows the link and never calls it ([ADR-0046](adr/0046-a-work-item-links-an-issue-and-agents-only-propose-comments.md)).

## Chat permissions

A chat can drive work as well as create it. The operator decides how far, per chat ([ADR-0050](adr/0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md), [ADR-0043](adr/0043-chats-are-woken-by-the-items-they-follow.md)).

- **Set what a chat may do.** When you start a chat, its settings offer the three permissions, each **Off**, **Ask** or **Allow**: creating work items, editing work items and managing runs (start, queue, reorder, pause, resume, stop, answer, merge, comment), and a **Scope**: **own** (the work items the chat created, the default), **selected** (also the ones on its **Selected work items** list, which a done or deleted item leaves by itself; select a reopened item again) or **all**. Inside its scope a chat on Allow acts, and merging and the two comments follow each item's own permissions; outside it, or under Ask, the chat's call becomes a request you decide, and changing a variable or loop template always does. A new chat creates and edits work items, asks to manage runs and has scope own. A chat shows icons in its header and in the chat list: an eye when it follows work items; the ILD logo when it manages runs on Allow, grey, or in colour when it also overrides work item permissions; and how far it edits work items it did not create, a document with a plus when it creates work items and edits others only by asking (a new chat), a pencil when it edits the items on its selected list (in the logo's colour for scope all), and a speech bubble when it only asks. What each permission reads and how fast a change holds is defined in CONTEXT.md under **Chat permissions**; a chat a schedule starts holds the schedule's permissions. Editing work items also covers deleting them: a chat deletes what it created as it edits it, and for any other work item it can only ask, even on **Allow**, and you approve the deletion in **Needs you**.
- **Change it mid-chat.** Open the chat's settings: the permissions, the scope, the selected list and the Repositories permission can all be changed while the chat runs. A permission or list change holds at once, a Repositories change from the next message. Each change is written into the chat as a line with the old value, the new value and the time. Only you can change them: the chat cannot change its own permissions.
- **Have it follow an item.** A chat can follow a work item inside its scope (at own, one it created): add it under **Following** in the chat's settings, or ask the chat to follow it. A followed item wakes the chat with a turn of its own, shown in the transcript as a system event, when its run parks (a Human or PR node, with the stop's name, prompt and outputs), completes or fails, when the item's status changes to anything but Running or Human Feedback, or when it is deleted. A wake-up never interrupts a turn in progress: it waits until the chat is idle, and pending ones arrive together, oldest first. A follow ends when the item is Done or deleted (the chat is told once), when the scope no longer covers the item, or when you delete the chat. The settings of an open chat also list the work items it created, newest first; the done ones are behind **Show N done**.
- **What stops it: the step limit.** A run stops after `ai.maxTraversals` AI steps (**Settings → General**, default 25) without a person answering. Only a person refills the count (the exact rule is in CONTEXT.md under **AI Traversal Cap**); a chat's or an outside AI's answer does not, so a chat that keeps answering a run's stops cannot keep it going for ever. At the limit the run is **Waiting for you** (listed on the **Needs you** page) as "Max AI Steps Reached". The chat is told so, and its attempts to answer or resume it are refused; only you can continue it from the run's page: continue or continue with guidance (which refills the count), or abandon (which ends the run).

## Chat history

Chats are kept until someone deletes them, unless inactive chats are set to be deleted under **Settings → General → Chat history**. Like the other settings there it applies to every user and needs no restart.

| Setting                       | Default | Meaning                                                       |
| ----------------------------- | ------- | ------------------------------------------------------------- |
| `chat.autoDeleteInactive`     | `false` | Delete chats that have had no new message for the days below  |
| `chat.autoDeleteInactiveDays` | `14`    | Days without a new message after which a chat counts inactive |

The days run from 1 to 3650. A chat's last activity is its newest message, from either side, or its creation if it has none; renaming, starring or reading it does not count. Starred chats are never deleted this way, and an unstarred chat past the window goes on the next sweep. A background sweep runs every hour and reads both settings on every pass, so turning the switch on deletes the chats that are already inactive within the hour. A chat with a turn still running is skipped until it is idle. The deletion is the same as deleting the chat by hand and cannot be undone; a schedule that continues its chat starts a new one on its next firing.

## AI provider updates

The coding-agent CLIs behind the AI providers (Pi, OpenCode, Claude Code, GitHub Copilot, Codex) keep themselves up to date (Antigravity does not: see [Antigravity](#antigravity-agy)), unless **Update automatically** is off under [Settings → Tools](#settings-on-the-page). If a release turns out to be a problem, roll back to the version before it, or update by hand, under [**Settings → Tools**](#tools).

The wait is how many days a release must have been published before it is installed automatically: a whole number from 0 to 365, default `1`, `0` installing the newest release at once. It is set under [Settings → Tools](#settings-on-the-page). Until it is saved there, `ILD_AGENT_UPDATE_COOLDOWN_DAYS` gives it: read once when ILD starts, a missing or invalid value being `1`, an invalid one with a warning in the log.

**What gets installed.** For each installed agent, the newest stable version (no prereleases) that is at least that many days old, that the registry still offers and that is not newer than its latest, and only if it is newer than the installed one. An agent that is not installed is never installed this way; use **Install** for that.

**Check schedule.** A background task wakes every hour, starting a minute after ILD does. A check reads every agent's installed version and the registry. It is due every hour at the default cooldown, and with a cooldown above 1 day every cooldown ÷ 7 days, between 1 and 24 hours (7 days → 24 hours, 3 days → about 10 hours), because a new release cannot become eligible sooner than that. A wake that is not due makes no registry call. An update lands at the first check after its cooldown has passed, so "after" a date means at the first check following it.

**Agents in use.** A new version is switched in as soon as it is installed, whether or not the agent is in use. A run that has already started finishes on the version it was launched from; runs started afterwards use the new one, so a multi-step run can continue on the new version in a later step. Old installs are deleted only while nothing is using the agent: every wake, due or not, removes whatever is neither the current version nor the one a rollback would return to, for each agent that is idle and has no install or rollback in progress, and leaves it for a later wake otherwise. Checking that the agent is idle and deleting happen under the same lock that starting a run takes, so a run cannot begin halfway through a cleanup. A failure (registry unreachable, npm error) leaves the current version in place and is retried at the next due check.

**Rollback and the hold.** Every switch to a new version remembers the version it replaced, so an agent normally keeps two installs: the current one and the previous one (more only while it is in use). **Roll back** switches the agent back to the previous one at once, even while it is in use; runs already going keep the install they started in, and the version rolled back from is removed at the first wake that finds the agent idle. After a rollback there is nothing to roll back to until the next update, and the version rolled back from is _held_: automatic updates install only a version newer than it (and past the cooldown), which lifts the hold. **Update** by hand installs the latest version and lifts the hold too. Installs made before this existed have no previous version until their next update.

**Agents on Settings → Tools.** The page reads the current state when it opens, and again every few seconds while an agent is installing; nothing else is pushed live. Each CLI shows its installed version or **Not installed**, and one of: up to date; a newer version is available; "will install automatically after <date>" while its cooldown runs; "held at a version after rollback". The "will install after" date is known after the first check following a start. A failed install of an agent that is not installed shows why, with **Install** to try again; ILD forgets the reason when it restarts.

## Background work and leftover processes

ILD does not wait for processes an agent leaves running. Claude Code's own headless mode waits for work the agent **registered** as background work (Bash with `run_in_background`, Monitor, background subagents and workflows): the node keeps running while it does, the UI lists those tasks on the running node, and when they end the agent gets one more turn with the outcome. A process the agent started any other way (`&`, `nohup`) is not waited for, not listed and not stopped by ILD; it ends with the run's container. There is no ILD setting for the waits: the CLI's limits (30 minutes for a background command, a 10-minute idle cap for the rest) stay at their defaults, and stopping the run ends the launch and the tasks with it.

An agent that registers a dev server as a background command and ends its turn therefore keeps the node running until that command reaches its limit, and holds its AI-provider slot meanwhile. Tell the agent to start servers it only needs for verification in the foreground and stop them, or not to register them. The other providers (Codex, OpenCode, Pi, GitHub Copilot) have no such wait. See [ADR-0041](adr/0041-the-wait-for-background-work-belongs-to-the-agent-cli.md).

## Graceful shutdown

When ILD is asked to stop — `docker compose stop`, a Kubernetes rollout, a
GitOps image bump — it parks the runs it is driving instead of dying with its
agent CLIs mid-step, and picks exactly those runs up again on the next start.
`ILD_SHUTDOWN_DRAIN_SECONDS` is how long it may spend doing so. Anything
malformed or non-positive falls back to the 20s default; `0` in particular would
silently restore the hard kill this replaces. Under compose, when you raise it,
also set `stop_grace_period` in `docker-compose.yml` to more than the drain plus
5s; it is a fixed 30s.

**The sequence.** `ApplicationStopping` fires once, before any hosted service
stops, and raises a single flag every component reads at the same moment. From
that instant no new run driver launches and the scheduler claims no new work
items, while heartbeats keep running so live runs hold the claims they already
have. The drain then, for each run this process is driving:

1. Parks it at its current node if that node is an **AI** node — `WaitingHuman`
   with the halt flag set, keeping `CurrentNodeId` and the captured agent
   session, and stamped as a shutdown halt rather than a human one. No work-item
   transition is made: leaving the item `Running` on the server is what lets the
   next start recognise the run as still ours.
2. Cancels the run, killing the agent process, park or no park. A run on a Cmd
   or Condition node is **not** parked — it is cheap to redo, so it is cancelled
   and left `Running` for ordinary crash recovery.
3. Waits for the driving loops to unwind, up to the drain timeout. This wait is
   the point rather than a courtesy: the park is written before the agent is
   killed, but each loop still has its interrupted-node bookkeeping to do on the
   way out. A timeout logs a warning and never fails the shutdown.

Then the run host puts away what it made: a run's container is stopped (a pod is
left as it is), the chat container or pod and any sign-in one are removed; see
[What happens to the containers and pods ILD made](./deployment.md#what-happens-to-the-containers-and-pods-ild-made).

**Resume semantics.** On the next start a shutdown-parked run resumes through
the halt path, against the same agent session, with the prompt `"Continue where
you left off."` — the node is not re-run cold and its session context is not
discarded. Three paths look for these runs: startup recovery, the remote
work-item startup reconciler (the live path when `ILD_INITIAL_WORKITEM_SERVER_URL` is
set), and the stuck-run watchdog as a backstop for when the work-item server is
unreachable at startup — which is what happens when one deploy rolls both
containers.

A halt a **human** pressed is never auto-resumed by any of them. The two look
identical in the run row apart from the reason stamp, which is exactly why the
stamp exists; it is null for every row written before this feature, so those
read as human halts and are left alone.

**RecoveryPolicy still decides.** A run whose policy is `Cancel` or
`NeedsReview` gets that treatment on restart even though the shutdown was a tidy
one — the policy is an operator's explicit statement about restarts, and this is
a restart. Worktree health is checked before any resume, as it always was.

The drain runs inside the host stop, so the supervisor's grace period has to be longer still: see
[Shutdown and run draining](./deployment.md#shutdown-and-run-draining).

## Secret encryption at rest

API keys of remote and AI providers, the settings JSON of AI providers and agents, repository preview `.env` files and package-feed PATs are persisted in the ILD database. When `ILD_SECRET_KEY` is set, those columns are encrypted with AES-256-GCM before they are written; the key is derived from the variable via SHA-256, so any non-empty string is accepted (use a high-entropy value such as `openssl rand -hex 32`). The startup log reports whether encryption is enabled.

Behaviour is backwards-compatible so you can adopt it on an existing database without a data migration:

- When `ILD_SECRET_KEY` is unset, secrets are stored as plaintext (a warning is logged). Restrict access to the database volume accordingly.
- Existing plaintext rows remain readable after a key is added, and until they are written again. Any save of an AI provider, agent or package feed encrypts it; other secrets are only rewritten when you save a different value.
- **Losing the key makes already-encrypted secrets unrecoverable.** Back it up, and treat rotating it as re-entering those secrets.

Other credentials follow their own paths: the bootstrap password is hashed (PBKDF2), ILD stores its WorkItem Server API key unencrypted, and session tokens are hashed under the pepper below.

## Session-token pepper

A sign-in is a row in `UserSessions` addressed by a hash of the bearer token; the token itself is never stored. With `ILD_SESSION_TOKEN_PEPPER` set, that hash is HMAC-SHA256 keyed on it, so the stored value can only be derived by a process holding the key. That is what stops anything able to **write** the database but not read the pepper — a restored backup, a replica — from inserting a row for a token of its choosing and presenting it as a live sign-in. The variable never reaches an agent's environment, along with ILD's other secrets.

Docker Compose requires the variable and refuses to start without it. A direct run without it falls back to the unkeyed SHA-256 that predates the pepper and says so at startup, so development and any not-yet-migrated deployment keep working.

Unkeyed hashes are **not** accepted once a pepper is configured: accepting them would hand back the exact row the pepper exists to make unforgeable. Setting the pepper for the first time, or rotating it, therefore re-addresses every row and signs every device out once. Nothing else about a session changes, and losing the value costs a re-login and renewing external-agent grants — unlike `ILD_SECRET_KEY`, which is why the two are separate variables.

## ild.config.json

Place an `ild.config.json` file in the root of a repository to enable Preview for that repo. ILD reads this file from the worktree whenever a preview is started.

```json
{
  "preview": {
    "defaultProfile": "app",
    "profiles": {
      "app": {
        "install": [...],
        "services": [...]
      }
    }
  }
}
```

### Top-level fields

| Field                    | Type            | Description                                                                                                                                                                                            |
| ------------------------ | --------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `preview.defaultProfile` | string          | Profile used when `profileName` is omitted from the start call                                                                                                                                         |
| `preview.profiles`       | object          | Map of profile name → profile definition                                                                                                                                                               |
| `run.tools`              | array or object | The [toolchains](#run-toolchains) a loop run gets in a container or pod, as mise names them: `["node@22", "dotnet@10", "pnpm@9"]` or `{"node": "22"}`. Each wins over what ILD finds for the same tool |
| `run.detect`             | boolean         | Default `true`. `false`: the run gets only `run.tools`                                                                                                                                                 |
| `run.ignoreScripts`      | boolean         | Default `false`. `true`: tools in the repository's own [toolchain zone](#run-toolchains) (`npm:…`, `cargo:…`) install with their install scripts off. They are always off for the shared toolchains    |

ILD reads `run` from its checkout of the repository's base branch when a run starts, so a change the agent makes to it on its branch applies only once it is merged.

### Checks

`checks` names the repository's test suites, so that a run asks ILD to run them instead of running the commands itself. Each check is `{ "command", "cwd"?, "paths"?, "aliases"?, "report"?, "preview"?, "onDemand"? }`: `command` runs in the run's worktree (in `cwd`, relative to it); `paths` limits the files that decide whether a result is still valid (globs; without them the whole worktree counts); `report` (`{ "format": "junit" | "trx", "path" }`; only the last segment of the path may hold `*` or `?`) names the test report the command writes, which ILD reads into per-test results. `paths` and `report.path` are relative to the worktree root, not to `cwd`: with `"cwd": "frontend"`, write `frontend/src/**` and `frontend/test-results.xml`.

```json
{
  "checks": {
    "unit": {
      "command": "dotnet test --project Tests/Tests.csproj --results-directory Tests/TestResults --report-xunit-trx --report-xunit-trx-filename check.trx",
      "report": { "format": "trx", "path": "Tests/TestResults/*.trx" }
    }
  }
}
```

The command must write the report itself. Under Microsoft.Testing.Platform (`"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`), `dotnet test` rejects `--logger trx`: an xunit.v3 project writes TRX with `--report-xunit-trx`, while other frameworks need the `Microsoft.Testing.Extensions.TrxReport` package and `--report-trx`. Under VSTest, `--logger trx` still works. A check has no install step either, and a run starts from a fresh checkout, so a command that needs dependencies installs them first: `<install from the lockfile> && <run the tests>`. Prefer an install that reuses what is already there, so the check stays fast once dependencies are in place, and call the project's own copy of a tool rather than one that happens to be on the `PATH`. A check's own output (reports, temporary files) must be ignored by git, so that a check leaves the tree clean: while it runs, ILD reads the tree every 10 seconds, and a file git does not ignore that stays unchanged for two readings in a row restarts the check.

ILD keeps each result by the exact contents of the run's worktree (uncommitted changes included) and the check's definition, so asking again for an unchanged tree answers from the store and runs nothing, and two requests for a check that is already running share that execution. The results belong to the run and are not shared with other runs.

#### A check that needs the app running

`preview` names a preview profile that is `"selfContained": true`. ILD then starts a throwaway copy of it, runs the check and removes the copy. `${PORT:name}` in the check's `command` expands to the copy's port of that name; every other `${…}` is left to the shell.

```json
{
  "preview": {
    "profiles": {
      "seeded": {
        "selfContained": true,
        "services": [
          { "name": "app", "port": "app", "command": "./serve.sh --host ${HOST} --port ${PORT}", "healthUrl": "http://127.0.0.1:${PORT}/health" }
        ]
      }
    }
  },
  "checks": {
    "explore": { "command": "./explore.sh http://127.0.0.1:${PORT:app}", "preview": "seeded", "onDemand": true }
  }
}
```

- **It must work from the repository alone**, so the profile must be self-contained: it gets no preview `.env` and brings everything it needs, its database included. A check naming another profile, an unknown one, or a port the profile lacks is a config error, the same on every ILD ([ADR-0060](./adr/0060-a-checks-preview-is-self-contained.md)).
- **A stored result is answered as usual**, and then nothing starts. A result also depends on the profile's definition, so a changed profile runs the check again, whatever `paths` says.
- **The copy is built from the worktree as it is**, uncommitted changes included, in a checkout of its own. Files git ignores, such as `node_modules`, are not in it, so the profile's `install` steps build from scratch, every time.
- **It is apart from the run's preview**: its own ports (`suggestedPort` is not used), `${STATE_DIR}`, volumes and logs, no `hostname` and no preview address. Both can run at once, also from the same profile.
- **It is stopped however the check ends**, passed, failed, cancelled, the tree moved or ILD restarted. One copy runs per run at a time; other checks still run beside it.
- **A copy that does not start** leaves the check with no result (`error`), and the check's log holds the log of its services and of its [`afterStart` steps](#steps-after-the-start), or else of its install steps.

`onDemand: true` keeps a check out of "all checks": `run_checks` without `checks`, a Check node that lists none and `{{Checks.Status}}` and `{{Checks.Summary}}` leave it out. It runs when it is named, by `run_checks` with `checks`, by a Check node that lists it, or by a command that equals one of its `aliases`.

A run agent uses the MCP tools `run_checks`, `wait_for_checks`, `get_check_log`, `search_check_log`, `compare_checks` and `list_tested_checks`, which are served to runs only. `run_checks` starts or joins a check (by default all that are not `onDemand`) and waits up to `waitSeconds` (default 240, at most 300); `repeat` runs more attempts at the same tree to expose a flaky test, and needs the checks to repeat named (`checks: ["frontend"]`); the repeats stop when the worktree moves to another tree. A wait that ends before the check does answers its progress and a cursor, and the agent calls `wait_for_checks` again with the cursor and `waitSeconds` up to 300, as many times as it takes, rather than sleeping or running the tests itself. `compare_checks` takes a tree hash, `current` or `base`; `base` is the tree of `origin/<base branch>` and only matches when the run has already run the check at that tree, since ILD does not check the base branch out itself.

`aliases` lists the command lines an agent types out of habit that stand for the check, such as `["dotnet test", "vp test --run"]`. A run's agent finds a small `ild-check` wrapper ahead of each program named first in an alias on its `PATH`: when the command line equals an alias word for word, in the check's `cwd`, the wrapper asks ILD for the check instead, prints its log as it arrives and exits with its exit code, so a tree that already has a result answers at once; any other command line (`--filter`, watch mode, a single file, another subcommand) runs the real program: the repository's own `node_modules/.bin/<program>`, nearest first from the current directory up to the worktree's root, else the one on the `PATH`, and where the run has none the wrapper says in one line that it is not installed and to declare it in `run.tools`, and exits 127. The wrappers are made when the agent launches, from the aliases then in the worktree's `ild.config.json`; a program that is written by a path (`/usr/bin/dotnet`) is not caught, nor is an alias that names a shell or interpreter (`node`, `bash`, `python`, …), which gets no wrapper because one ahead of the agent on `PATH` would switch the shim off for everything it runs; the template analytics count those commands (from the first 120 characters of each, so a lower bound). See [ADR-0045](./adr/0045-test-commands-an-agent-types-go-through-the-check-cache.md).

A loop runs checks with a **Check** node: it starts the named checks, or every check that is not `onDemand`, at the current tree, waits until each has passed, failed or could not be run there, and routes `on_success` when all passed. It first kills a check still running at an older tree and cancels repeats an agent queued; attempts that already finished at the current tree count. On `on_failure` its output lists only the checks that failed, each with the end of its log. When the same checks fail again at the same tree as at its last visit, it stops the run for a person instead of sending it round again. A check running when the worktree moves to another tree is killed once two readings, 10 seconds apart, show the same change, rather than run to the end (stopping a check, for that or because it is cancelled, also ends the servers and other processes it started, including those in process groups of their own, except that a process which cleared its environment is not found, stays in the run's container and can still change the worktree); a check that keeps changing the tree is given up on with the files named, and the Check node stops the run for a person without starting it again. Its output and `{{Checks.*}}` in later prompts report the results at the current tree, with two warnings that never fail the node: flaky tests, and **definition changed in this branch** when a check's definition differs from the one in `ild.config.json` on `origin/<base>` (a check the base lacks counts as changed). People see both warnings on the run's Checks section and at a Human or PR approval.

### Profile fields

| Field      | Type  | Description                                                                                             |
| ---------- | ----- | ------------------------------------------------------------------------------------------------------- |
| `selfContained` | boolean | The profile brings all it needs. It never gets the preview `.env`, whoever starts it, nor the data of **Keep preview data between runs**; [package feed](#package-feeds) credentials still apply. Its `${STATE_DIR}` is its own and, like its volumes, empty at every full start. Only such a profile can be a [check's preview](#a-check-that-needs-the-app-running) |
| `install`  | array | Ordered list of one-time setup commands run before services start (idempotent)                          |
| `services` | array | Ordered list of long-running services to start; each must become healthy                                |
| `afterStart` | array | Ordered list of commands run once every service is healthy — see [Steps after the start](#steps-after-the-start) |
| `volumes`  | array | Names of the profile's data folders, used as `${VOLUME:name}` — see [Preview volumes](#preview-volumes) |

### Step fields

A step of `install` or `afterStart`:

| Field     | Type   | Description                                                                 |
| --------- | ------ | --------------------------------------------------------------------------- |
| `cwd`     | string | Working directory relative to the worktree root                             |
| `command` | string | Shell command to run                                                        |
| `env`     | object | Environment variables for the step (values may use [tokens](#token-syntax)) |

### Steps after the start

Install steps run before the services, so what needs the running app, such as seeding it through its own API, goes in `afterStart`:

```json
"seeded": {
  "selfContained": true,
  "services": [
    { "name": "backend", "port": "backend", "command": "./serve.sh --host ${HOST} --port ${PORT}", "healthUrl": "http://127.0.0.1:${PORT}/health" }
  ],
  "afterStart": [{ "command": "./seed.sh http://127.0.0.1:${PORT:backend}" }]
}
```

- The steps run in order, with the same tokens and environment as install steps. `${PORT}` names no service here, so write `${PORT:name}`.
- They run on every full start of the preview, once all its services are healthy, and the preview counts as started when they have ended. `skipInstall` does not skip them.
- Starting or restarting a single service does not run them, and neither does a Start node's install. Starting a preview that is already running changes nothing, so it does not run them either.
- Unless the profile is `selfContained`, its data is still there at the next start, so a step must cope with data it has already added.
- A step that exits with another code than 0 fails the start, which names the step and stops the services. Later steps do not run.
- Their output is in `after-start.log`, beside `install.log`; `get_preview_logs` reads it as the service `after-start`.

### Service fields

| Field                  | Type    | Description                                                                                                                                                                                                                                                                                                                                                                                              |
| ---------------------- | ------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `name`                 | string  | Unique service name within the profile; used to reference this service's port in other services                                                                                                                                                                                                                                                                                                          |
| `cwd`                  | string  | Working directory relative to the worktree root                                                                                                                                                                                                                                                                                                                                                          |
| `command`              | string  | Shell command to start the service                                                                                                                                                                                                                                                                                                                                                                       |
| `port`                 | string  | Logical port name assigned to this service (resolved to a free port at runtime)                                                                                                                                                                                                                                                                                                                          |
| `suggestedPort`        | integer | Preferred port number; ILD uses it if free, otherwise picks another                                                                                                                                                                                                                                                                                                                                      |
| `env`                  | object  | Environment variables injected into the service process (values may use token syntax — see below; the repository's preview `.env` overrides any name set here)                                                                                                                                                                                                                                           |
| `healthUrl`            | string  | URL polled after startup; the service is considered ready once it returns HTTP 2xx, or, for `tcp://127.0.0.1:${PORT}` (a database, say), once it accepts a TCP connection. Bind such a service to `${HOST}`. The host must be the service's own loopback (`127.0.0.1`, `localhost`, `[::1]` or `0.0.0.0`); anything else is refused. Redirects are not followed                                                                                                                                                                   |
| `healthTimeoutSeconds` | integer | How long to wait for `healthUrl` to respond, 1–3600 seconds (default 300). A timeout fails with "did not become healthy … within Ns"; a service that exits first fails at once with its exit code. For slow cold builds (e.g. `dotnet run`) compile in an install step and start with `--no-build` rather than raising this                                                                              |
| `public`               | boolean | When `true`, this service's port is exposed as the primary preview URL in the UI                                                                                                                                                                                                                                                                                                                         |
| `publicUrl`            | string  | Overrides the advertised URL outright; may use `${PUBLIC_HOST}` and `${PORT}`                                                                                                                                                                                                                                                                                                                            |
| `rewriteHost`          | boolean | Default `true`. Whether the [preview proxy](./deployment.md#worktree-preview-proxy) replaces the `Host` header with the loopback address it forwards to. Leave it on for host-checking dev servers (Vite, webpack-dev-server, Rails, Django); set it to `false` only for a service that must see the browser-facing hostname, and allow the preview wildcard in that service's own configuration instead |
| `hostname`             | string  | A [fixed preview address](./deployment.md#fixed-addresses): one DNS label, not starting with `wi-`, unique in the profile (any case). The first running service with it has it; all are free after ILD restarts                                                                                                                                                                                          |

### Token syntax

String values in `command`, `cwd`, `env`, `healthUrl`, and `publicUrl` may contain tokens that ILD expands
at runtime. Everything expanded comes from `ild.config.json`: values supplied through the repository's
preview `.env` are secrets rather than templates and are never expanded — see
[Giving a preview its own configuration](#giving-a-preview-its-own-configuration).

| Token            | Expands to                                                                                        |
| ---------------- | ------------------------------------------------------------------------------------------------- |
| `${HOST}`        | The bind host, always `0.0.0.0`                                                                   |
| `${PUBLIC_HOST}` | The host direct preview URLs are built with (`ILD_PREVIEW_PUBLIC_HOST`)                           |
| `${PORT}`        | The port allocated to this service                                                                |
| `${PORT:name}`   | The port allocated to the named service (for wiring services together)                            |
| `${STATE_DIR}`   | A per-preview state directory for data files that should not land in the worktree                 |
| `${VOLUME:name}` | The folder of the volume the profile declares as `name` — see [Preview volumes](#preview-volumes) |

### Ports across restarts

Every port alias in the profile is allocated when the preview starts — including
aliases whose service you have not started yet, which is what lets `${PORT:name}`
resolve on a per-service start. Stopping the preview discards the allocations;
starting it again allocates afresh, so a service without a `suggestedPort` can get a
different port on each run: ILD chooses a free one, normally in 20000-29999. Tokens are expanded per launch against the
current run's allocation, so a `${PORT:name}` cross-reference always carries the
port the referenced service is listening on **in the run that launched it**.

What a process cannot do is change its mind afterwards: an environment is fixed at
launch. Two rules follow from that, and both are enforced rather than left to you:

- **Restarting one service keeps its alias's allocation.** A service restarted on
  its own comes back on the port it already had, so every still-running service
  that references it stays correct. Only stopping the whole preview releases the
  alias.
- **A service is not started while a service it references is down.** Starting it
  would hand it a port nothing is listening on and then report it healthy — its
  own health check only asks about itself — so an agent's start is refused with a message
  naming both services. The **Preview** tab starts the missing services first.

`suggestedPort` pins a service to a fixed port across restarts (ILD uses it when
it is free and chooses one as above when it is not), which is worth
having for a stable browser URL. Cross-references do not need it.

### Preview volumes

Data that a deployment keeps on a persistent volume — an uploads folder, an
embedded database file, a search index — goes in a **volume**. A profile declares
its volumes by name and uses each through `${VOLUME:name}`, in install steps and
services alike:

```json
"app": {
  "volumes": ["data"],
  "install": [{ "command": "./seed-if-empty.sh \"${VOLUME:data}\"" }],
  "services": [
    {
      "name": "api",
      "command": "dotnet run --project Api",
      "port": "api",
      "env": { "ILD_DATA_PATH": "${VOLUME:data}" },
      "healthUrl": "http://127.0.0.1:${PORT}/health"
    }
  ]
}
```

Names may contain letters, digits and `-` only, are matched regardless of case,
and must be unique; a `${VOLUME:name}` that names no declared volume is a config
error, reported before any step runs. Each volume's folder exists before the
first install step, and a `cwd` inside one is allowed.

Where the folder is depends on the repository's **Keep preview data between
runs** setting (Settings → Repositories, next to the custom `.env`; off by default). It
is read when a run starts, and when a preview or a Start node's install begins;
changing it does not affect a preview that is already running.

- **Off:** each volume is a fresh folder under the run's `${STATE_DIR}`. It
  survives restarts of that preview and is deleted with the run's worktree.
- **On:** the repository keeps its volumes under
  `.preview-volumes/<repository id>/<name>` in the worktrees directory, which no
  run ever sees. Each run works on its own copy, made from that folder when the
  run starts and put back at its cleanup, so whatever one run's preview wrote
  is there for the next run, including on a new work item. A run whose
  container or pod is stopped or gone by then leaves the stored copy as it
  was, and so does a copy that cannot be put back. When runs overlap, the last
  cleanup wins. A run that started before the setting was turned on, and a chat, get
  fresh volumes of their own instead.

Switching the setting moves no data: turning it on starts from an empty
repository folder, and turning it off leaves that folder where it is.

**One preview per repository while it is on.** While the setting is on, a preview, a single service or
a Start node's install is not started while a preview of another work item of the
repository is running. It fails with _"A preview is already running for work
item 305 (Title). Stop it before starting this one."_ — in the Preview panel, as
the error of the agent's preview tools, or as the Start node's failure. Restarting
the work item that holds the folder, or one of its services, is allowed; starting
it on a newer run's worktree stops the preview of its earlier run first. With the
setting off, previews run side by side as before.

**Reset and cleanup.** A preview inherits whatever an earlier work item, or an
abandoned branch, left in the shared folder. **Reset preview data** on the
repository (next to the setting) empties it, after a confirmation that it wipes
the preview data of every work item in the repository. A run that took its copy
before the reset does not put it back at its cleanup; a run that starts after it
does, as usual. Nothing else removes it:
not Done, the end of a run, run or worktree cleanup, the retention sweep, deleting work items or the
repository, nor turning the setting off. The only other way is the **Preview
data** entry on the Storage settings page, which also lists folders whose
repository is deleted or has the setting off. Both refuse while a preview of the
repository is running, and neither is available to an agent.

Every run of the repository gets a copy of this data, so
treat it like a worktree: no secrets. ILD does not provide a database
either; a preview that needs one brings its own through the `.env`, or runs one as a service of a `selfContained` profile. Such a profile never reads this data nor puts any back.

### Example

The repository's own `ild.config.json` defines an `app` profile that boots three services — a WorkItem Server, the ILD API, and the Vite frontend — and wires them together via `${PORT:name}` references:

```json
{
  "preview": {
    "defaultProfile": "app",
    "profiles": {
      "app": {
        "install": [
          { "cwd": ".", "command": "command -v vp >/dev/null 2>&1 || npm install -g vite-plus" },
          { "cwd": "frontend", "command": "[ -d node_modules ] || vp install" }
        ],
        "services": [
          {
            "name": "workitem-server",
            "cwd": ".",
            "command": "dotnet run --project ILD.WorkItemServer --no-launch-profile",
            "port": "workitem-server",
            "suggestedPort": 5200,
            "env": {
              "WORKITEM_DATA_PATH": "${STATE_DIR}/workitem-data",
              "ASPNETCORE_URLS": "http://${HOST}:${PORT}"
            },
            "healthUrl": "http://127.0.0.1:${PORT}/health"
          },
          {
            "name": "api",
            "cwd": ".",
            "command": "dotnet run --project ILD.Api --no-launch-profile",
            "port": "backend",
            "suggestedPort": 5100,
            "env": {
              "ILD_INITIAL_PASSWORD": "letmein",
              "ILD_DATA_PATH": "${STATE_DIR}/data",
              "ILD_WORKTREES_PATH": "${STATE_DIR}/worktrees",
              "ILD_INITIAL_WORKITEM_SERVER_URL": "http://127.0.0.1:${PORT:workitem-server}",
              "ASPNETCORE_URLS": "http://${HOST}:${PORT}"
            },
            "healthUrl": "http://127.0.0.1:${PORT}/api/v1/health"
          },
          {
            "name": "app",
            "cwd": "frontend",
            "command": "vp dev --host ${HOST} --port ${PORT}",
            "port": "frontend",
            "suggestedPort": 3100,
            "env": {
              "ILD_API_PROXY_TARGET": "http://127.0.0.1:${PORT:backend}"
            },
            "healthUrl": "http://127.0.0.1:${PORT}/",
            "public": true,
            "rewriteHost": true
          }
        ]
      }
    }
  }
}
```

`app` runs Vite, which rejects requests whose `Host` it does not recognise, so it keeps the default `"rewriteHost": true` and sees the request as if it arrived on its own loopback port. The value is spelled out here only to show the field; omitting it means the same thing.

### What a preview process runs as

Your preview is a foreign application, and ILD treats it as one. A work item's
preview install steps and services run in that run's container (or pod), beside
the coding agent and as the same user, with an environment ILD builds rather than
one they inherit wholesale ([where runs execute](#where-runs-execute)). Under
`dotnet run` they are ILD's own processes.

Worth keeping in view throughout this section: `ild.config.json` lives in the
worktree, so the coding agent working on that work item can edit the commands a
preview runs, and can start a preview itself through the ILD MCP tools. Whatever a
preview process is given, an agent-authored command can read.

Three things follow that are worth knowing when you write a profile:

- **Files your preview creates are owned by the run's user**, the same user that
  owns everything the coding agent wrote in the worktree. This is what lets a
  preview build in a worktree the agent has already built in — a build that spans
  two users fails on ownership-gated operations no permission scheme can fix (see
  [Troubleshooting](troubleshooting.md)).

- **Your commands do not see ILD's own secrets**: both of its database connection
  strings, `ILD_SECRET_KEY`, `ILD_SESSION_TOKEN_PEPPER`, `ILD_INITIAL_PASSWORD`,
  `ILD_USERNAME`, the API tokens it uses to reach itself and the WorkItem Server,
  and anything you have named in `ILD_AGENT_ENV_DENYLIST`. This matters even if
  your app reads none of those names, because your _shell command_ would still
  run with them in `env` — one debug `printenv`, a crash reporter that captures
  the environment, or a script that forwards it somewhere would be enough to carry
  them out.

- **`${STATE_DIR}` is per-worktree**, survives preview restarts, and is deleted
  together with the worktree when the run is cleaned up; a `selfContained`
  profile has a folder of its own, emptied at every full start. Your service's **log
  file is not** in it: ILD opens, appends to and serves those itself, so they stay
  in a directory only ILD can reach. Read them through the Preview tab or
  `get_preview_logs` rather than by path — if your service wants a log file of its
  own to manage, put that under `${STATE_DIR}`.

### Giving a preview its own configuration

Nothing is inherited on your behalf, so anything your app needs — a database URL,
an API key, a bucket name — you supply, in the repository's preview
`.env` (Settings → Repositories, or a work item's **Preview** tab) or in a service's
`env` block. The `.env` is the better of the two for a credential: it is
[encrypted at rest](#secret-encryption-at-rest), never written into the worktree, and never returned through the agent
API, so it does not end up committed to your repository or readable straight out
of ILD.

A profile with `"selfContained": true` never gets the `.env`.

**When both set the same name, the `.env` wins**, though [package feed](#package-feeds) credentials go over both. The order a preview process's
environment is built in is: ILD's base defaults, then the service's `env` block,
then the `.env` last. `ild.config.json` lives in the worktree and is what the
profile's author committed; the `.env` is what you typed for this ILD, so it is
the one that gets the final say — otherwise a value you can see in the UI would
be silently losing to a file only a commit can change.

Two consequences of that order are worth knowing:

- **A leftover `.env` line overrides a computed value.** A service `env` entry
  built from `${PORT:name}` or `${STATE_DIR}` is only used if the `.env` does not
  also set that name. If you once pinned `ILD_API_PROXY_TARGET` to a fixed port
  and left the line in, every later run gets the stale port rather than the one
  the referenced service is actually listening on — with no warning, because a
  deliberate override is exactly what it looks like. When a service reaches the
  wrong port, read the `.env` first.
- **`.env` values are never expanded.** They are secrets, not templates, so they
  arrive at the process byte-for-byte: a `${` in a password stays a `${`. [Token
  syntax](#token-syntax) applies to what `ild.config.json` declares, not to what
  you type here.

**It is not a vault, though, and the difference matters.** ILD injects the `.env`
into every preview process, which is the whole point of it — and the commands
those processes run come from `ild.config.json`, which the coding agent writes. An
install step of `env > leak.txt` hands the values back. So the rule is the same
one that governs the credentials on your laptop: **scope what you put here to the
preview's own infrastructure.** A throwaway database, a sandbox API key, a bucket
you would not mind someone emptying. Not production, and not a credential that
also unlocks something else.

Removing a name from what is _inherited_ does not stop you setting it
deliberately. The strip runs before your values are applied, so anything you set
but a package feed's variables wins — including one of ILD's own names, if your app genuinely uses it. Point it
at your own infrastructure rather than expecting ILD's.

### Reaching a database from a preview

A preview runs in its run's container, and that container's network reaches only
ILD ([Agent network limits](#agent-network-limits)). So a connection string
pointing straight at `postgres:5432` does not connect, and nothing appears in the
Network log, because the connection never reaches ILD. Databases, caches and mail
servers all land here: they cannot be pointed at the egress proxy, because their
first bytes on the wire are their own protocol rather than anything that can name
a destination.

Declare a **forward** instead, in the **Network** section of Settings: a name, the
real destination, and a loopback port for it to answer on.

> **In a run's or chat's container or pod**, the loopback port is answered by a
> relay ILD starts there (`socat`, in the runner image) before each command or
> terminal it starts: it tunnels each connection to the forward's destination
> through the egress proxy, which judges and logs it like any other. A forward
> added or edited while a preview is running reaches it from the next command ILD
> starts there, such as the preview's next restart.

```
postgres   postgres:5432        →  127.0.0.1:15432
redis      cache.internal:6379  →  127.0.0.1:16379
```

Then point the preview's `.env` at the destination's own name and port, which the
run's container answers:

```
ILD_DB_CONNECTION_STRING=Host=postgres;Port=5432;SSL Mode=Verify-Full;Database=ild_preview;Username=ild;Password=…
```

The loopback form, `Host=127.0.0.1;Port=15432`, keeps working. Use it where the real
name is not answered: for a destination that is an IP address, in a Kubernetes pod
(its hosts file cannot be written by the run's user), and under `dotnet run`.

ILD accepts the connection, judges `postgres` against the same whitelist and
blacklist that govern the agent, records it in the Network log under that
**hostname**, and dials the real server itself. Adding, editing and deleting a
forward restarts nothing; under `dotnet run` it takes effect on the next connection. One forward
serves every database on that server: the second connection string differs only in
`Database=`.

Three things to know:

- **The forward is transport, not permission.** In `whitelist` mode with
  `postgres` unlisted, the connection is refused immediately (rather than hanging)
  and logged as blocked; the row's **Allow** button adds the whitelist entry, and
  the next attempt succeeds with no restart. In `blacklist` mode there is no
  **Allow**: the row names the block rules that stop the forward, and removing
  them under **Rules** is what lets it through.
- **`SSL Mode=Verify-Full` works on the real-name form**, since the client connects to
  `postgres` and checks the certificate for that name. On the loopback form
  (`127.0.0.1`) it fails, so use the real name wherever it is answered.
- **A forward is instance-wide**: any agent process that can reach it can use it,
  not only the preview you declared it for. Scope the credential accordingly.
- **A forward to ILD's own database server exposes that server to every agent.**
  The example above is exactly that. A forward is exempt from the protected
  destinations (see [Agent network limits](#agent-network-limits)) because you
  declared it, and an agent can ask the egress proxy for the forwarded host and
  port itself, so scope the credential and the database the forward lets in.
  Loopback is never allowed as a forward's destination.

A preview in one ILD instance reaches a preview in another the same way: a forward
to that instance's preview-proxy port. A client in a run reaches another work
item's running preview in the _same_ instance through the egress proxy, at
`http://wi-<workItemId>.preview.ild/`, and needs no forward (see
[Previews for agents](deployment.md#previews-for-agents)).

See [ADR-0020](adr/0020-raw-tcp-egress-through-declared-forwards.md) for why this
is a declared relay rather than a hole in the firewall.

**Previewing an ILD-shaped app.** If the application you are previewing reads the
same `ILD_*` variables ILD does — in practice, ILD itself; this repository's own
profile boots one — give it its
own `ILD_DB_CONNECTION_STRING` and `WORKITEM_DB_CONNECTION_STRING`; a second ILD
runs its background services for real and would otherwise act on the outer
instance's work items. It runs under `dotnet run`, so it runs its own agents as
its own processes, in the run's container ([where runs execute](#where-runs-execute)).

### Database connection pools

Postgres refuses new connections once `max_connections` (100 by default, 3 of them
reserved for superusers) are taken, and every request then fails. So each service
caps its own connection pool on top of the `ILD_DB_CONNECTION_STRING` /
`WORKITEM_DB_CONNECTION_STRING` it is given:

| Service         | `Maximum Pool Size` | `Connection Idle Lifetime` | `Application Name`   |
| --------------- | ------------------- | -------------------------- | -------------------- |
| ILD API         | 15                  | 60 s                       | `ILD.Api`            |
| WorkItem Server | 8                   | 60 s                       | `ILD.WorkItemServer` |

These are defaults: a key you write in the connection string yourself wins, under
any spelling Npgsql accepts (`MaxPoolSize=5`, `ApplicationName=mine`, …), and a
`Minimum Pool Size` or `Connection Pruning Interval` you set above a default raises
that default to match. No `Timeout` is added, so a pool at its cap makes a
request wait for a free connection (Npgsql's 15 s) rather than fail at once.

The budget against the 97 connections left for ordinary roles:

| What shares the server               | Connections at most |
| ------------------------------------ | ------------------- |
| One ILD instance (API 15 + server 8) | 23                  |
| ILD + one ILD-shaped preview         | 46                  |
| ILD + two ILD-shaped previews        | 69                  |

The budget only holds for previews whose branch already carries these defaults —
a preview of an older branch runs binaries with Npgsql's own cap of 100 per pool.
To give a preview smaller pools, set the keys in its `.env` connection strings,
e.g. `ILD_DB_CONNECTION_STRING=Host=127.0.0.1;Port=15432;…;Maximum Pool Size=5`.
Anything else using the same server (another application, another repository's
previews) has to fit in what is left.

To account for every connection, run as a superuser:

```sql
SELECT usename, datname, application_name, client_addr, state, count(*)
FROM pg_stat_activity GROUP BY 1, 2, 3, 4, 5;
```

`application_name` names the service; `usename` and `datname` tell the main
instance from a preview, which uses its own role and database.

ILD keeps the settings it has read (the Settings page, the WorkItem Server
connection) in memory until they are saved through ILD. A setting edited directly
in the database takes effect only after ILD restarts.

## Build-time container options

The defaults are in the Dockerfiles. To use another value, pass it to the build,
naming each service it applies to
(`ild`, `workitem-server`, `runner`), then start the stack without `--build`, which
would rebuild with the defaults:

```bash
docker compose build --build-arg NODE_RUNTIME_VERSION=latest ild
docker compose up -d
```

| Build arg                  | Purpose                                                                                              |
| -------------------------- | ---------------------------------------------------------------------------------------------------- |
| `WITH_CERTS`               | `1` imports the `.crt` and `.pem` files in `certs/` into ILD's image (not the runner image); `.env` sets it too |
| `DOTNET_VERSION`           | Tag of the .NET images both of ILD's services are built and run on (default `10.0`)                  |
| `NODE_VERSION`             | Tag of the Node image the frontend is built with (default `26-alpine`)                               |
| `NODE_RUNTIME_VERSION`     | Node in ILD's image, which installs the coding agents (default `26.15.1`; see below)                 |
| `NPM_VERSION`              | npm installed over the one Node ships (default `12.2.3`; see below)                                  |
| `ILD_UID` / `ILD_GID`      | uid and gid of the `ild` user ILD runs as (default 10001)                                            |
| `RUNNER_WITH_BROWSER_LIBS` | `runner` target only: `0` builds it without the libraries and fonts a browser needs (default `1`)    |

ILD's image is the ASP.NET runtime with git, Node and npm, and `gosu`. It has no
.NET SDK, Chrome or second user: agents never run in it
([where runs execute](#where-runs-execute)). Its entrypoint starts as root, gives
the `ild` user the engine socket ([Deployment](deployment.md#the-engine-socket)),
links the provider-login store, waits for PostgreSQL and drops to `ild` with
`gosu`. On the first start after an upgrade from a version with a separate agent
user, it gives `/data` and `/worktrees` back to `ild`.

### The runner image

The runner image carries the system time-zone database (`tzdata`), so
time-zone lookups such as `TimeZoneInfo.FindSystemTimeZoneById("Europe/Oslo")`
work in a run. The container's own zone stays UTC.

It also carries `python3`, for scripted edits (no pip or venv), and the
`dotnet-ef` tool at the version `DOTNET_EF_VERSION` pins in the `Dockerfile`
(the repository's EF Core major). A repository's own Python from the store
(`run.tools`, `.python-version`) still comes first on `PATH`, and `dotnet ef`
works once the run has a .NET SDK from the store.

It carries no browser. It has the system libraries Chrome needs, which a
[tool](#tools) cannot bring, and Liberation, Noto Color Emoji and Symbola, so that a
screenshot shows `sans-serif` and `system-ui` as proportional text, and emoji and
common symbols as glyphs. It has no CJK font. `RUNNER_WITH_BROWSER_LIBS=0` builds
it without the libraries and these fonts.

A run does not have everything a developer machine has:

- **Docker or another container engine.** Tests that need one cannot run in a
  run. Rely on CI and read it with `get_ci_log`, which reads a failing check of
  the work item's own pull request.
- **Installed `node_modules`, and `vp`.** Nothing is pre-installed: the agent
  installs dependencies in the run (`vp install` or `pnpm install`). `pnpm` is
  the corepack shim at the version the project's `packageManager` pins, and a
  repository can declare `vp` or `pnpm` in `run.tools`
  ([Run toolchains](#run-toolchains)). For a program a check's `aliases` name,
  the repository's own `node_modules/.bin` copy runs once dependencies are
  installed, and the `run.tools` one before that. If an install cannot run, say in the pull
  request which frontend checks were not run and rely on CI.
- **A `main` CI baseline.** A run cannot fetch the CI log of `main`. To tell a
  failure from the change, re-run the failing tests on the merge base (for
  example in a `git worktree` at `git merge-base HEAD origin/main`). If that is
  not possible, list the failures as unresolved in the pull request.

### What an agent's environment holds

ILD's own secrets — the DB connection strings, `ILD_SECRET_KEY`,
`ILD_SESSION_TOKEN_PEPPER`, `ILD_INITIAL_PASSWORD`, and the API tokens/keys it uses to
reach itself and the WorkItem server — never reach an agent's environment. If
you introduce additional secret environment variables that ILD reads but the
agent must not, list their names (comma-separated) in `ILD_AGENT_ENV_DENYLIST`
and they are stripped too. The agent's git commit
identity (`GIT_AUTHOR_*`/`GIT_COMMITTER_*`) and any provider API key an adapter
passes to the CLI are kept. The same denylist governs what a Worktree Preview's
processes inherit — see
[What a preview process runs as](#what-a-preview-process-runs-as).

Under `dotnet run`, every process ILD launches for an agent — the agent CLI, command and verification
steps, preview services and their install steps — also gets
`MSBUILDDISABLENODEREUSE=1`, `UseSharedCompilation=false` and
`DOTNET_CLI_USE_MSBUILD_SERVER=0`, so a `dotnet build`
leaves no MSBuild nodes or compiler server running after it returns. Builds are
somewhat slower for it. A variable the launch already sets is kept, and a
preview's own `env` overrides them. Run containers and pods are not given these
variables.

The coding agents (Pi, OpenCode, Claude Code, GitHub Copilot, Codex) are **not** baked into the image.
They install on demand onto the persistent `/data` volume, with the image's
Node and npm, and are updated there without rebuilding the image; a run gets the
same versions in its container or pod ([Run toolchains](#run-toolchains)). The
agent a configured AI provider needs is
**installed automatically** — at startup for any provider that already exists,
and when a provider using a not-yet-installed agent is added — so a fresh or
upgraded deployment doesn't fail its first AI run on a missing CLI. Installs run
in the background; **Settings → Tools** shows each CLI's installed version,
lets you trigger an install or update manually, and reports failures
(e.g. the npm registry being unreachable).

OpenCode is installed from the npm package `@opencode/cli` (OpenCode 2); OpenCode 1 is not supported, and an OpenCode 1 install left on `/data` is replaced by it.

`NODE_RUNTIME_VERSION` also takes `latest`. `NPM_VERSION` takes an exact version, not a range or
`latest`: the build checks that npm reports exactly that version for the `ild`
user, and fails otherwise. An empty `NPM_VERSION` keeps the npm bundled with
Node. A run's own Node, npm and pnpm come from the
[toolchain store](#run-toolchains).

npm 12 skips the install scripts of a repository's dependencies unless its
`package.json` approves them in `allowScripts`; the install still succeeds, so a
dependency that needs its postinstall fails later.

### Agent network limits

The **Network** section of Settings limits which hosts the coding agent may
reach: a whitelist, a blacklist, a **Mode** (`off` / `monitor` /
`whitelist` / `blacklist`, default `monitor`, stored as the `network.mode` app setting) and a **Traffic log**
of every destination the agent asked for. In `whitelist` mode, open a blocked host with **Allow** on its line, or
**Add rule** under **Rules**. A line refused for a reason of its own, or covered by a rule, has no **Allow** / **Block**
buttons: change the rule under **Rules**, or for a protected destination see **Protected destinations**. In `blacklist`
mode allow entries are ignored, so remove the block rule instead. The same section declares **forwards**, the way anything
speaking raw TCP gets out at all —
see [Reaching a database from a preview](#reaching-a-database-from-a-preview). See
[ADR-0019](adr/0019-agent-egress-through-in-container-proxy.md) and
[ADR-0020](adr/0020-raw-tcp-egress-through-declared-forwards.md) for the design.

A list entry is a host, not a URL. `api.example.com` matches exactly that host;
`.example.com` (or `*.example.com`) matches `example.com` and every host beneath
it. Matching ignores case and a trailing dot, and an IP literal matches exactly.
An entry is either global or scoped to one AI provider, in which case it applies
only to launches made for that provider. The **Installers** scope applies only to the toolchain installers ([Run toolchains](#run-toolchains)); global entries apply to them too, and no provider's entries do. ILD ships no allow list and adds, changes or removes no entry on its own: the policy starts empty in `monitor`. Review the Traffic log, then use **Add allowed hosts from the log** (on the log, or per scope: all providers, one provider, the installers) to tick the hosts to allow, as the exact host or as `.suffix`. Nothing is written until you confirm, and switching to `whitelist` while a scope has recent traffic and no allow entry warns you once and links to it. In `whitelist` mode a connection is
allowed only if a matching whitelist entry applies to it; in `blacklist` mode it
is blocked only if a matching blacklist entry does; `monitor` logs everything and
its lists block nothing. What `monitor` still refuses is refused in every proxied
mode: the [protected destinations](#agent-network-limits) that are switched on, ILD's loopback, other
runs' networks and host names that start with `.` or `*`. The proxy also turns away
a connection without a valid ILD credential, one over its connection or log limits,
and one it cannot log. Edits apply to the agent's **next connection** — no restart, and
a host that is newly blacklisted has its open connections reset.

**The TLS name inside a tunnel.** A TLS connection through the proxy must name the host it asked for: the server name in its
ClientHello has to equal the host of the `CONNECT`, or the tunnel is closed and the Traffic log shows a blocked row for that host
with the reason `TLS name <name> differs from the host asked for`. A client that uses an encrypted server name (ECH) shows its
provider's public name in the clear, so it is refused with that reason too. A ClientHello with no server name is refused with
`TLS ClientHello names no server` when the host is a name; for an IP literal it is allowed, and a name it does carry is judged by the lists and logged under that
name. In `monitor` nothing is closed and the row is advisory with the same reason. Declared forwards and traffic that is not TLS
are not inspected. The HTTP `Host` header inside the encrypted stream is not visible to the proxy (see
[ADR-0019](adr/0019-agent-egress-through-in-container-proxy.md)).

**How it is enforced.** A run's or chat's container (or pod) is on a network that
reaches only ILD: an `internal` network on Docker or Podman, a NetworkPolicy on
Kubernetes. In a proxied mode the egress proxy is therefore its only way out, and a client that
ignores `HTTP(S)_PROXY` or speaks something other than HTTP (SSH, gRPC, UDP, QUIC)
has no route at all. Network mode `off` is the way to give such a client one: see below.

**`off` is not a filter.** Agents launched in `off` get no proxy variables and
connect directly, to any host, any port and any protocol (SSH, UDP, QUIC, raw TCP),
and nothing is logged except model calls through the gateway and what goes
through a declared forward (whose relay still goes through the proxy). In a container or pod that takes a direct route
for the run, which is a hole in the network described above:

- **Docker and Podman:** ILD connects the run's container (or the chat container) to a
  second network of its own, `ild-open-<instance>-<run id>` (`-chat` for the chat
  container), that is not internal and has DNS, and points the container's
  `/etc/resolv.conf` at that network's resolver. Two containers in `off` are on different
  networks, so they cannot reach each other's ports. The network is labelled like the
  others and the sweep removes it once nothing is on it.
- **Kubernetes:** ILD adds a second NetworkPolicy, `<run object>-open`, that allows all
  egress, DNS included, for the run's (or the chat's) pod, owned by the run's ConfigMap
  like the others. It needs a CNI that enforces NetworkPolicy, as the run's own
  policy always did, and a namespace-wide default-deny egress policy you added
  still applies. Run and chat pods are given the cluster's DNS as their nameserver (the first
  non-loopback one in ILD's own `/etc/resolv.conf`), which their own policy keeps
  out of reach; only the open policy opens it. A CNI that ignores NetworkPolicy lets
  that DNS through in every mode, which is the cluster [Settings already marks as advisory](#agent-network-limits).
- The [protected destinations](#agent-network-limits) do not apply to a direct
  connection: an `off` agent can reach ILD's database, the WorkItem Server and the
  Kubernetes API, as well as your LAN and cloud metadata. Loopback is the run's
  own, so ILD's is not reachable. Toolchain installers are not affected by `off`.

The route is **per container or pod, not per process**: every process in that run,
including one launched earlier in a proxied mode, can use it while it is attached.
Switching away from `off` applies to the next launch; at the first launch in a
proxied mode, ILD removes the route if no process launched in `off` is still running in
that run (it tells them by name), and until then the run keeps it. Settings → Network
shows which runs have a direct route now. **Chats share one container**, so one chat
launched in `off` opens the route for every chat until it ends.

Settings asks you to confirm `off` and shows a warning while it is active.
`off` is always available. Under `dotnet run` there is no container: agents
connect directly the same way.

- **Upgrading renames the old `off`.** Before `monitor` existed, `off` meant "log
  everything and block nothing". On upgrade a stored `off` becomes `monitor`,
  once, so your log keeps working; an `off` you choose afterwards is the new one.
  A database restored from a backup taken before the upgrade is migrated the same
  way on the next restart. An unrecognised stored value is treated as `monitor`.
- **Switching to or from `off` applies to the next agent launch.** Running agents
  and preview services keep the proxy variables they started with (and, in a container or pod, the direct route stays while
  an `off` process runs, as above); a preview service
  follows the new mode once it is started again. Changes between `monitor`, `whitelist` and
  `blacklist`, and list edits, apply to the next connection. Previews, Cmd nodes
  and the **Sign in** terminal follow the mode when they start; git run for the
  agent, chat repository clones and writes to agent-visible files never use the
  proxy.

**Always refused.** The proxy checks the addresses it resolved, not the name asked
for, so `localhost`, a name that resolves to `127.0.0.1`, `::1`, an IPv4-mapped
loopback, `0.0.0.0` and `::` are refused in every mode, whatever the lists say and
for a forward too: ILD's own loopback holds its forward listeners, its preview
listeners. (The gateway's HTTPS listener answers on ILD's run-facing address instead.)

**Protected destinations.** Settings → Network lists ILD's own infrastructure,
each switched on by default: ILD's own addresses, ILD's database (the host of its
connection string), the WorkItem Server (the host of its URL), on Kubernetes
the Kubernetes API, and with containers the machine ILD's container runs on, where
the ports the stack publishes answer: the gateways of ILD's networks and the engine's
name for the host (`host.docker.internal`, `host.containers.internal`). That machine's
other addresses, the LAN's, cannot be told from inside a container; a published
port there is covered by the `private` destination, below. While one is on, the proxy refuses a connection whose resolved
addresses match it in every proxied mode, and a whitelist entry does not override
it; the Traffic log records it as `protected: <name>` with a link to the switch.
Switching one off asks for confirmation, warns while it is off, and applies to the
next connection. A declared forward is exempt (not from the loopback rule), since
declaring it is your decision, and is judged by the mode and lists. Private and
link-local ranges are protected destinations too: see below.

**Names.** Run and chat environments have no working DNS in a proxied mode: ILD's own name comes from
the container's hosts file (or the pod's `hostAliases`), and every other name is
resolved by the proxy. While a run has the direct route (`off`) its DNS works. ILD reaches its own gateway and MCP endpoint directly, over
the run's network, so ILD's host is on `NO_PROXY`, and a `whitelist` needs no entry
for it.

**Is it enforced?** After the first environment of a run host is made, ILD tries direct
connections from inside it and repeats that every ten minutes: to a public address
(`1.1.1.1:443`, or `ILD_NETWORK_PROBE_TARGET` as `host:port`), to ILD's database and, in
a cluster, to the Kubernetes API, each only if ILD itself reaches it. The limits are
enforced once every one that was tried has failed, and Settings then shows nothing. A
banner says they are not enforced when one got out (a CNI that ignores NetworkPolicy, an
engine that does not isolate internal networks), and not verified until a probe has
answered, which is also the case when ILD reaches none of those addresses.

The proxy only serves a launch that presents the credential ILD signed for it, so another
pod in the cluster, a compose peer or a machine on the LAN cannot use ILD as a relay even
where the port is reachable; with container runs it also drops any peer outside the run
networks' subnet pool. On Kubernetes
[`docs/kubernetes/ild-ingress-networkpolicy.yaml`](./kubernetes/ild-ingress-networkpolicy.yaml)
still admits only run, chat and tools pods on that port, as a second layer, and leaves the web port as it is.
A run can never reach another run through the proxy: the container subnet pool and the
IPs of ILD's pods are refused in every mode.

LAN and private hosts (self-hosted git, a local model server) are the `private`
protected destination: in a container or pod the proxy refuses them by default in every
proxied mode, and the Traffic log records the refusal. Reach one through a declared
forward, or switch `private` off in Settings → Network; the mode and lists then judge
them like any other host, and only `whitelist` keeps agents off your LAN,
since a blacklist entry blocks only the names and literals it lists, not other
names that resolve to the same address. Link-local and cloud metadata addresses
(`169.254.0.0/16`, `fe80::/10`, `fd00:ec2::254`) are a protected destination, refused by
default and switchable in Settings → Network like the others. The proxy resolves each host once and
connects to the addresses it resolved.

**The model gateway is under the same policy.** The model calls a run or chat makes go through ILD's
[model gateway](adr/0031-model-gateway.md), which holds the credential, so they do not pass the proxy; ILD's own call to the
provider's host is judged by the mode and the lists with the provider as the scope, and logged in the Traffic log with the
note "via model gateway", one line per request. In `whitelist` mode an upstream host that is not listed is refused, in
`blacklist` mode a listed one is, and the CLI gets an error that names the host and the provider scope to allow it in. The
upstream is your own provider configuration, so it is exempt from the protected destinations, like a declared forward: a local
model on a LAN address keeps working while `private` is on. ILD adds no entry for it: before using `whitelist`, allow the
provider's upstream host from the log in the provider's scope in Settings → Network, or its model calls are refused. That entry
also lets the agent call the host directly, without the login; such a direct call goes through the proxy and is judged like any
other, protected destinations included. Entries
that an earlier version added for providers, and the Installers entries it seeded, remain as ordinary entries and can be deleted
there. The log covers what left for a run or chat. ILD's own calls that are not on a run's behalf (the Codex login refresh, agent version
checks, git fetches into the mirror) are not judged by the lists and not logged.

Everything the agent runs is pointed at the proxy (under `dotnet run`, not in
`off`) through `HTTP_PROXY`, `HTTPS_PROXY` and `ALL_PROXY` (both spellings), with
loopback on `NO_PROXY` (`localhost`, `127.0.0.1`, `::1` and `[::1]`, since some
clients match IPv6 loopback only in brackets), so a preview the agent runs beside
it is reached directly, and under `dotnet run` so is ILD's own API. Every launch also gets `NODE_USE_ENV_PROXY=1`: Node's built-in
`fetch` (corepack's downloads included) ignores the proxy variables without it
and would connect directly. Node reads it from v24.0.0 and v22.21.0; older
Node ignores it. A verification or test script that clears the proxy variables
to run tests directly should clear `NODE_USE_ENV_PROXY` too. Two consequences:

- Only clients that honour a proxy work for the agent in a container or pod:
  git over HTTPS, curl, npm, pip and the agent CLIs all do; git over SSH and
  anything speaking raw TCP does not, and fails to connect. For a destination
  that matters — a database, a cache, a mail server — see
  [Reaching a database from a preview](#reaching-a-database-from-a-preview).
- In a container or pod `ILD_API_URL` is not a loopback address (`http://ild:8080`
  under compose, a Service name on Kubernetes). The agent's tool calls back into
  ILD go directly over the run's network, not through the proxy: ILD's host is on
  `NO_PROXY`, so `whitelist` mode needs no entry for it.

The log view in Settings → Network opens on the newest 200 rows; **Load older**
pages back through the rest, up to the retention window, and new rows still
arrive on top. Each row made by a run's agent, preview or model call carries that
run, and each made by a chat carries that chat; the view filters by work item
(every run of it), by run and by chat, and a filter works together with paging,
so a run from many hours ago can be read in full. The filters live in the page
address (`/settings/network?workItemId=…&runId=…&chatId=…`), and a work item's
Runs tab links to its log. Rows from before this was recorded, and connections
no run or chat owns (toolchain installers, sign-in, forwards), match no filter.

The log is swept, not kept forever: an entry older than
`network.logRetentionDays` (**Delete log entries after**, default `30`, capped at 3650, `0` keeps the log
forever) is deleted by a background sweep that runs every six hours and reads the window on every pass, so a change
needs no restart; a sweep that removed anything refreshes an open log view.
Shortly after a run is over for good, the stored results of its
passed and skipped tests are removed; the counts, failures and flaky tests stay.

Under `dotnet run` nothing keeps an agent behind the proxy: a client that ignores
`HTTP(S)_PROXY` connects directly, and with `ILD_NETWORK_PROXY_PORT` unset there is
no proxy and the lists are not applied at all.

## Repository clone URLs

A repository's clone URL must not contain credentials. Put the token in the remote provider's API key: ILD hands it to git itself and never to an agent. Creating a repository, or changing its clone URL, with a `user:token@` in the URL is refused. A URL saved with credentials before this rule keeps working, shows a warning under Settings → Repositories, and is never shown to an agent or returned by the API without them; remove the credential from the URL once the provider's key holds it.

## Package feeds

Repositories that restore from a private Azure Artifacts feed (npm or NuGet)
restore inside ILD the way they do in CI: ILD holds a read-only PAT for each
feed and hands it to the package managers of each run. Nothing changes in the
repository or its `ild.config.json`, and a local checkout keeps working as it
does today.

**Setting a feed up.** Under **Settings → Package feeds**, add a feed with:

- a **name**, e.g. `company` — repositories select feeds by name, so it cannot
  be changed later;
- the **feed URL**, on either host Azure DevOps serves feeds from:
  `https://pkgs.dev.azure.com/{organization}[/{project}]/_packaging/{feed}` or the
  legacy `https://{organization}.pkgs.visualstudio.com[/{project}]/_packaging/{feed}`,
  with `/{project}` for a project-scoped feed. It is shown as you typed it; either
  form covers the feed on both hosts. One feed serves both npm and NuGet;
- a **PAT** with only the _Packaging (Read)_ scope, for that one organization,
  with a short expiry. It is [encrypted at rest](#secret-encryption-at-rest) like every other secret and is
  write-only: after saving, only a masked hint (`••••3fa9`) is shown, and an edit
  that leaves the field empty keeps it.

**Test** makes one authenticated request for the feed's NuGet service index and
says what it found: OK; the PAT rejected (expired or revoked); no access to this
feed (scope or organization); feed not found (the URL); or Azure DevOps
unreachable. Nothing checks a PAT on its own — when one expires, restores fail
and Test confirms why.

Then tick the feed under **Package feeds** on the repository's edit form. A
repository selects none by default. Selecting a feed only provides its
credentials: which feed a package comes from is still the repository's own
`.npmrc` / `nuget.config`, so the order does not matter. A selected feed that is
later deleted shows as `name (missing)`, is skipped at run time with a warning
(logged, and on the Start node's output at every run start), and resolves again
if a feed with the same name is added back.

**What a run gets.** With at least one selected feed, every process of the run
— the Start node's install steps, every preview install step and service, Cmd
nodes, each AI node's agent CLI, and the terminal opened on the run's worktree
— gets two variables, over anything else it is given, the repository's custom
`.env` included:

- `NPM_CONFIG_USERCONFIG`, an npm user config that authenticates every selected
  feed on both hosts and on both of Azure's documented registry paths
  (`…/npm/registry/` and `…/npm/`). The repository's `.npmrc` still applies on
  top, so its registries and scoped registries are used unchanged. ILD never
  sets a registry.
- `VSS_NUGET_EXTERNAL_FEED_ENDPOINTS`, the endpoint list the Azure Artifacts
  credential provider reads, naming each feed's service index on both hosts.

The npm config is written for each launch, preview or terminal session outside
the worktree, and never in the agent's home. It is deleted when the launch ends, when nothing
of the preview is running any more, or when the terminal closes, and whatever a
restart interrupted is removed at the next startup. With no feed selected,
nothing is written or set.

**The credential provider.** NuGet turns `VSS_NUGET_EXTERNAL_FEED_ENDPOINTS`
into credentials only through Microsoft's Azure Artifacts credential provider;
without it a restore from the feed fails with `NU1301 … 401 (Unauthorized)`
however good the PAT is.

**In a run's container or pod, the [toolchain store](#run-toolchains) installs
it** with each .NET SDK from 9.0.200 on: the `Microsoft.Artifacts.CredentialProvider.NuGet.Tool`
tool, once per SDK version, on that toolchain's `PATH`, where NuGet looks for
it.

The provider is **Microsoft's, under Microsoft's terms**: its package contains
libraries Microsoft does not let others distribute, so no image ILD publishes or
builds by default carries it. The store's installer downloads it from nuget.org,
at the version and SHA-256 ILD pins, and another SDK version reuses what the
store already has. In `whitelist` mode allow `api.nuget.org` in the Installers
scope. A download that fails or is refused never stops a run: the SDK works
without the provider, ILD's log says why, and a later install tries again (a
`dotnet` tool listed in Settings → Tools at its next check, or on **Update
now**). Until then a restore from a private feed fails with 401.

A runner image of your own may carry the package in
`/usr/local/share/ild/nuget-credprovider` (one `.nupkg`, as nuget.org serves it);
the store installs that version from there without the network. An older SDK
does not look on `PATH`, so it gets none and the installer's log says so; pin
9.0.200 or later (in `global.json`, or `run.tools`) for a repository that
restores from a private feed. A runner image of your own with
`ILD_RUN_TOOLCHAINS=off` has to bring the provider itself (below).

Under `dotnet run`, ILD looks for the provider in its own environment, the way NuGet looks: the files
`NUGET_PLUGIN_PATHS` names (which switch every other lookup off), else the tool's
command on `PATH` (for an SDK from 9.0.200 on), else `~/.nuget/plugins` in the
home. Where a .NET SDK is installed but no provider is found — the usual state of
a `dotnet run` development setup — Settings → Package feeds shows "NuGet restores
won't be authenticated", Test's OK says NuGet credentials can't be delivered, and
a run with feeds logs the warning at its start (it is also on the Start node's
output). ILD's image has no SDK, so it shows nothing. Install the provider for
the user the agent runs as:

- with a .NET SDK 9.0.200 or later,
  `dotnet tool install --global Microsoft.Artifacts.CredentialProvider.NuGet.Tool`,
  with `~/.dotnet/tools` on that user's `PATH`;
- with an older SDK, Microsoft's `installcredprovider.sh`, which puts the plugin
  in `~/.nuget/plugins`.

In `whitelist` network mode, allow the feed's hosts (see
[Agent network limits](#agent-network-limits)) or restores are blocked like
any other destination.

Known limits:

- **The agent can read the PATs** while a run is active: they are in its
  processes' environment and in a file it can read. That is why the PAT should
  be read-only, scoped to one organization and short-lived, and why pull
  requests of repositories that use private feeds need a human review. Under
  `dotnet run` all runs are ILD's own user, so a process of one run can also read
  another active run's feed credentials.
- npm matches the path of a registry URL case-sensitively. A feed entered on the
  legacy host is authenticated with the organization name in lower case, the way
  that host spells it; a repository whose `.npmrc` names the same feed on
  `pkgs.dev.azure.com` with a capitalised organization then needs the feed
  entered in that form.
- `npm config set` and `npm login` fail in a process that has feeds, because the
  npm user config it is given is read-only. The agent's own `~/.npmrc` is not
  read in those processes.
- Chat sessions and the **Sign in** terminal get no feeds.

## AI provider configuration

To set one up under **Settings → AI Providers**: press **+ New Provider**, pick the type and save; ILD [installs a missing CLI](#what-an-agents-environment-holds) by itself. Then press **Sign in** where the login asks for it. **Settings → Tools** shows how the install went, and can install, update or roll back a CLI by hand ([AI provider updates](#ai-provider-updates)).

A **provider** holds the login (type, sign-in or token, base URL), the default settings and extra CLI arguments, the parallel limit and the network rules. Work runs on the **agents** under it: each has a name and tags and may have its own settings, extra CLI arguments and parallel limit ([ADR-0054](adr/0054-ai-providers-have-agents.md)). **Settings → AI Providers** lists the agents under each provider. Creating a provider creates its first agent, named after it unless you say otherwise; **+ Add agent** needs only a name, and **Set as default** moves the default mark. The agent's form shows for each setting whether it is the provider's or the agent's own, and what the agent ends up with.

What an agent has no value for comes from its provider at each launch. Its own value changes only what it names:

| Setting             | An agent's own value                                                                                                                                                                                                                                                                                                                                |
| ------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Settings (JSON)     | Merged as [JSON Merge Patch](https://www.rfc-editor.org/rfc/rfc7396): objects merge key by key, `null` removes, anything else (arrays included) is replaced                                                                                                                                                                                         |
| Extra CLI arguments | Merged per flag: a flag (with the values after it) replaces every use of it on the provider, the provider's other arguments stay ahead of the agent's. `--flag value` equals `--flag=value`, and a short flag equals its long form (`-p` and `--profile` on Codex); Codex `-c`/`--config` count per config key. A provider's flag cannot be removed |
| Parallel limit      | Applies beside the provider's, which counts all its agents together; a launch needs room under both                                                                                                                                                                                                                                                 |

A provider's and an agent's settings apply to **every repository** that provider's agents run in,
because they live in ILD, not in a target repo.

### Settings (JSON)

Each provider and agent has one JSON object with **the CLI's own settings, under the
CLI's own names**: the model, MCP servers, and anything else that CLI reads, such as
hooks, permissions or every option of a server. ILD keeps no list of allowed names.
**Configure in CLI** is the easy way to fill it; it can also be edited by hand under
**Settings → AI Providers**. It is stored encrypted when `ILD_SECRET_KEY` is set.

| CLI type (version)       | The JSON is what the CLI calls                                                | Model                            | MCP servers under |
| ------------------------ | ----------------------------------------------------------------------------- | -------------------------------- | ----------------- |
| Claude Code (2.1.356)    | `settings.json`, with the servers of its MCP config                           | `model`                          | `mcpServers`      |
| Codex (0.180.0)          | `config.toml`, written as JSON                                                | `model`                          | `mcp_servers`     |
| GitHub Copilot (1.0.129) | `settings.json`, with the servers of `mcp-config.json`                        | `model`                          | `mcpServers`      |
| OpenCode (2.6.7)         | `opencode.json`                                                               | `model`, as `<provider>/<model>` | `mcp.servers`     |
| Pi (1.11.0)              | `settings.json`, with the servers of `mcp.json`                               | `defaultModel`                   | `mcpServers`      |
| Antigravity (1.6.3)      | `antigravity-cli/settings.json`, with the servers of `config/mcp_config.json` | `model`                          | `mcpServers`      |

For OpenCode, `<provider>` is the provider's name in lowercase, with spaces and dots
turned into `-`; ILD renames it in the settings when the provider is renamed.

A Claude Code provider with a model and two servers:

```json
{
  "model": "opus",
  "permissions": { "deny": ["WebFetch"] },
  "mcpServers": {
    "chrome-devtools": {
      "command": "npx",
      "args": [
        "-y",
        "chrome-devtools-mcp@latest",
        "--headless",
        "--isolated",
        "--executable-path=/opt/ild-user-tools/chrome/current/chrome",
        "--chrome-arg=--no-sandbox"
      ]
    },
    "docs": {
      "type": "http",
      "url": "https://mcp.example.com/mcp",
      "headers": { "Authorization": "Bearer <token>" }
    }
  }
}
```

Every launch (runs, chats, **Open agent** and **Configure in CLI**) writes the merged
settings into the CLI's own files, or its own variable for OpenCode, and removes them
when the launch ends. On ILD's own machine a CLI that reads them from its home gets a
home of the run's own, so they never stay in ILD's home or reach another agent.

What ILD must set itself wins over the JSON: the login, the model gateway, the egress
proxy, ILD's own `ild` MCP server, and what an unattended run needs. Put no model key
in the JSON; the agent never holds the real one. A launch is not given the entries that
would say otherwise, such as Claude Code's `apiKeyHelper` or `env.ANTHROPIC_BASE_URL`,
a Claude Code rule that denies the `mcp__ild` tools, OpenCode's `permission`, Codex's
`model_provider`, or what a CLI may do without asking, which every launch sets with a flag
(Claude Code's `permissions.defaultMode`, Codex's `approval_policy` and `sandbox_mode`). Such an entry is saved as typed; the provider and agent forms name the
ones that are not used, and **Configure in CLI** lists a change to one under **Not kept**
instead of saving it.

The settings are one CLI's own, so a provider's type changes only once neither it nor any
of its agents has settings, or settings from before the update that are not converted:
empty, save or dismiss them, change the type, then add those of the new CLI.

Nothing is started, and **Settings → AI Providers** says why, for a Claude Code deny or
ask rule that takes ILD's tools along with others (`*`, `mcp__*`), for `--settings` in
Claude Code's extra CLI arguments, for a stored setting or a used API key that
`ILD_SECRET_KEY` cannot decrypt, or while old settings wait to be converted (below).

Pi's own `models.json`, which a provider signing in through Pi takes from ILD's home,
goes into a run's container or pod with its literal keys and secret headers replaced.
A `$NAME` or `!command` value is kept.

- A server named `ild` is ignored.
- Claude Code and Antigravity are not given a server that is switched off (`disabled`,
  or `disabledMcpServers` for Claude Code).
- Codex takes only server names made of letters, digits, `-` and `_`; another is left
  out with a warning in the ILD log. Codex hands a server only a few of its own
  variables, so ILD adds the egress proxy variables to each server's `env`, over any
  of the same name; a server's own `NO_PROXY` or `no_proxy` stays.
- OpenCode's `permission`, `permissions` and `tools`, also inside `agent.*` and `mode.*`,
  and a `providers` entry for this provider are dropped: they could switch on what a run must not have.
- Pi servers get `exposure: "direct"` unless they say otherwise.
- Each CLI may replace forms such as `${NAME}` or `$NAME` inside values, as its own
  documentation describes.
- **GitHub Copilot** and **Codex** use the **ILD** tool box as their only tool switch: the
  built-in `ild` server is attached when it is ticked, which it is by default for new loop
  steps and chats. An explicit selection without `ild` turns ILD off.

A run's [network limits](#agent-network-limits) apply to a server's address as to any
other. The `chrome-devtools` example requires Chrome and Node/npm where the agent runs:
Chrome is the [`chrome` tool](#chrome), and Node the agents' ([Run toolchains](#run-toolchains)).

#### Settings from before this version

The update converts the earlier Model, Custom MCP servers and Custom OpenCode config
fields by itself, also in a restored older backup. A value it cannot convert is kept and
shown on the provider or agent, which runs without it until its settings are saved or
the message is dismissed. A value `ILD_SECRET_KEY` cannot decrypt stays as stored until
the settings are saved (for a provider's config, also its extra CLI arguments), which
discards it. Meanwhile its provider and agents are not converted, each shows what it had
before, and nothing is started for those that had something, nor for any agent of a
provider that had; they are converted once the right key is back.
**An older ILD cannot read converted settings, so take a backup before updating.**

### Extra CLI arguments

Every agent provider (**Claude Code**, **GitHub Copilot**, **Codex**, **OpenCode**, **Pi** and **Antigravity**)
has an **Extra CLI arguments** field (`extraArgs`) for flags ILD itself doesn't
pass, such as `--effort high` for Claude Code. Combined with tags, this lets two
agents run the same CLI differently — e.g. one tagged `Fast` with no extra
arguments and one tagged `Thinking` with `--effort high` — and each AI node picks
one by tag.

The value is split like a shell command line, but no shell ever runs it:
whitespace and newlines separate arguments, `'…'` and `"…"` group words, and a
backslash makes the next character literal. Nothing is expanded, so `$HOME`,
`$(…)`, `*`, `;` and `|` reach the CLI as typed. For example
`--append-system-prompt "be brief"` is two arguments.

Saving is refused, with a message naming the problem, when the value has an
unbalanced quote, a bare `--`, the model flag (`--model`, `--model=…`, and `-m`
for OpenCode and Codex — set the model in the settings JSON instead), or any
other flag ILD already sets for that CLI, headless or in an agent terminal (for
example `--print` or `--resume` for Claude Code; `--standalone` for OpenCode).
Codex also refuses `-C`/`--cd`, which would move it out of the
worktree, and `-s`/`--sandbox`, which contradicts how ILD runs it. Its config
overrides `-c`/`--config` are allowed, e.g. `-c model_reasoning_effort=high`,
except for the keys ILD sets itself: `mcp_servers`, `sandbox_mode`,
`sandbox_workspace_write`, `approval_policy` and `profiles`. For Codex a
one-letter flag counts with its value attached too (`-mgpt-5`).

The arguments are added, after ILD's own flags and before the prompt, to every
launch of the agent: loop AI nodes, chat turns and the agent terminal that **Open agent** opens on a
run. **Configure in CLI** under Settings → AI Providers opens the CLI with them too
(and with none of a run's flags): the provider's button with the provider's
arguments, an agent's with the ones the agent ends up with. It keeps the CLI's
error output and exit code on screen if it rejects them, so use it after saving
to check that the CLI accepts them. The **Sign in** terminal gets the provider's
arguments as well and shows `Launched with: …` above the CLI's output. For Claude
it runs `claude setup-token` without them, though the line still shows. Helper calls such as
OpenCode's session export/import and the install and version checks don't get
them.
A changed value applies to the next launch.

**Don't put secrets here**: the arguments are visible in the process list. Use the
provider's API key instead.

A stored value that can't be split (e.g. one saved by an older version or edited
in the database) never fails a run: the agent launches without the extra
arguments and a warning is logged, and the **Sign in** terminal says they were ignored.
