# Deployment

The supported deployment is the checked-in Docker Compose stack with PostgreSQL plus the two .NET services, on a Docker or Podman engine that also runs ILD's agents. ILD and the WorkItem Server both run EF Core migrations against PostgreSQL when connection strings are configured.

## Docker Compose

```bash
git clone <this repo> ild && cd ild
cp .env.example .env
# fill in the required secrets and ILD_CONTAINER_SOCKET_HOST before continuing
docker compose up -d --build    # or: podman compose up -d --build
```

Compose refuses to start until `.env` supplies every secret it treats as required:
`WORKITEM_API_KEYS`, `ILD_SESSION_TOKEN_PEPPER`, and the three database passwords
`POSTGRES_PASSWORD`, `ILD_DB_PASSWORD`, `WORKITEM_DB_PASSWORD`. Generate each
independently — `openssl rand -hex 32` — and keep them out of version control. There
are deliberately no shipped defaults: a credential that is the same on every install is
a credential every install's attacker already knows.

It also needs `ILD_CONTAINER_SOCKET_HOST`, the socket of the engine compose talks to:
ILD runs every loop run, chat and provider sign-in in a container on that engine, apart
from its own. [Which socket](#which-socket) lists the paths, and
[Container run host](#container-run-host) says what ILD does with it.

`ILD_INITIAL_PASSWORD` is deliberately not one of them. It only creates the bootstrap user on
first login: changing or removing it later leaves the stored password as it is, so requiring it
would stop every already-seeded stack that has since dropped it from starting at all. Set it for a fresh
install: unset, the account is never created and every login is rejected.

The compose stack starts these services:

- `postgres`, reachable only on the compose network
- `workitem-server` on port `8081`
- `ild` on port `8080`
- `runner`, which builds the image runs start from, `localhost/ild-runner:latest`, on
  the same engine (several minutes the first time). Its container, `ild-runner-build`,
  exits at once and stays listed as exited.

Open <http://localhost:8080> and log in with the configured username (`admin` by default, or `ILD_USERNAME`) and the `ILD_INITIAL_PASSWORD` value you supplied. That value is used at the first sign-in only: change the password in Settings → User, and ILD warns you until you do.

Only `8080` and `8081` are published. PostgreSQL is not: both services reach it on the
compose network, and nothing outside needs to. Uncomment the `ports` line on the
`postgres` service to attach a client from the host. Worktree previews are reached
through `8080` on wildcard subdomains rather than on ports of their own — see
[Worktree preview proxy](#worktree-preview-proxy).

### Upgrading an existing stack

[Back up](#backup-and-restore), then pull the release and rebuild:

```bash
git pull
docker compose up -d --build    # or: podman compose up -d --build
```

A stack still on PostgreSQL 17 (release 0.32.0 and earlier) follows [Upgrading PostgreSQL 17 to 19](#upgrading-postgresql-17-to-19) instead. If `.env` sets `ILD_CONTAINER_RUNNER_IMAGE` to a published image, change its tag to the new version too.

Also after 0.32.0:

- Chrome is no longer in the runner image. Add it in **Settings → Tools** with the [Chrome script](configuration.md#chrome), and give a chrome-devtools MCP server `--executable-path=/opt/ild-user-tools/chrome/current/chrome`.
- `NODE_VERSION` and `DOTNET_VERSION` in `.env` are ignored; see [Build-time container options](configuration.md#build-time-container-options). `RUNNER_WITH_CHROME` is now `RUNNER_WITH_BROWSER_LIBS`.
- ILD's image has no Node or npm, and the `NODE_RUNTIME_VERSION` and `NPM_VERSION` build arguments are gone. Only the toolchain store installs the coding agents. Each agent's selected, previous and held version is kept without you doing anything, and ILD's own copies under `/data/agents` are deleted. The exception is a rollback of Antigravity: the store has often dropped its previous version already, and the release server offers only the newest build, so **Roll back** then fails with a message and the selected version stays.
- ILD no longer reads your `.gitconfig`; set the commit identity [in Settings or `.env`](#volumes).
- AI provider settings are converted, and an older ILD cannot read them. Keep `ILD_SECRET_KEY`.
- Top-level `tools` and `permissions` in a provider's Custom OpenCode config are now ignored, so a tool switched off there is available to agents again.
- The variables for the password and for the WorkItem Server's URL and API key are now `ILD_INITIAL_PASSWORD`, `ILD_INITIAL_WORKITEM_SERVER_URL` and `ILD_INITIAL_WORKITEM_SERVER_API_KEY`, and the names without `INITIAL_` are not read. An installation that has been started and signed in to keeps working without them; a new one needs the new names. `ILD_PASSWORD` may still be the password in use: change it in **Settings → User**, then remove it from `.env`.

The database passwords are written into the `ild_core` and `ild_workitems` roles the
first time the `postgres-data` volume is initialised, so a stack created before these
variables existed still has the old shipped values, and putting new ones in `.env` does
not reach them — the containers start and then fail to authenticate. Before upgrading,
either `ALTER ROLE ild_core WITH PASSWORD '<new>';` and the same for `ild_workitems`,
matching the values you put in `.env`, or discard the volume and let the init script
recreate the roles. `POSTGRES_PASSWORD` needs no such step: the image only reads it when
it creates the cluster, and nothing connects as the superuser afterwards.

Setting `ILD_SESSION_TOKEN_PEPPER` for the first time signs every device out once; that
is expected and costs a re-login.

A stack from before agents always ran in containers needs `ILD_CONTAINER_SOCKET_HOST`
in `.env` (and `ILD_CONTAINER_SOCKET_GRANT=1` for a socket of the host's `root` group),
and is started with `docker-compose.yml`. On its first start ILD's entrypoint gives ILD
back the files the old agent user left in `/data` and `/worktrees`, which can take a
while on a large volume. `ILD_API_URL`, where it is set, must name ILD by a host name the
runs can reach (the compose service, or ILD's Service on Kubernetes) and not localhost;
ILD does not start otherwise. After that upgrade:

- Runs and chats made before it can be read and deleted but not run again: a new turn,
  a resume, a retry or a terminal on one is refused. Start a new one.
- Use **Sign in** on each Claude subscription provider once.
- The old `ild-tools` volume is never mounted again and can be deleted; the
  [toolchain store](configuration.md#run-toolchains) installs into new volumes.
- On Kubernetes, apply the RBAC and create the tools claim from
  [Kubernetes run host](#kubernetes-run-host) before starting the new version.

The release after 0.32.0 lets several ILDs work one board, which changes what a work item stores: the
address of its repository ([ADR-0057](adr/0057-a-work-item-names-its-repository-by-address.md)),
the name of its loop ([ADR-0058](adr/0058-a-work-item-stores-the-name-of-its-loop.md)) and the
ILD that has claimed it ([ADR-0059](adr/0059-a-claim-on-a-work-item-belongs-to-one-ild.md)).
Upgrade in this order:

1. Back up both databases ([Backup and restore](#backup-and-restore)). An older ILD cannot read
   a newer backup or database, so going back means restoring these.
2. Update the WorkItem Server first, then ILD. The old ILD keeps working in between, except that an
   item set to continue an existing branch stops in **Needs you** instead of starting; start it again
   after ILD is updated. The new ILD takes over the runs it finds. A new ILD takes no work from an
   older server. Once a new ILD has connected, the server refuses an older one, so update every ILD
   that uses it. To set up a second ILD from a copy of the first one's database, upgrade and start the
   first ILD before you start the copy: otherwise the copy takes over the runs of the first.
3. Open a work item whose card says **Confirm repository** and confirm on its **Action** tab which
   repository it belongs to, once per repository. Existing items have no address and do not start
   without one.

Repositories that already share a clone URL keep working on this ILD: each item uses the entry it
was made for. A new repository with an address another one has is refused. A repository whose URL is
a local path or a `file://` URL has no address, so work items cannot use it.

ILDs that share a board must reach a repository by the same host name; HTTPS and SSH URLs give the
same address. After a repository is renamed or moved, give each ILD the new URL. A work item with
the old address then asks on its **Action** tab which repository it belongs to.

About that question:

- One answer counts for every work item made for the same repository, Backlog and Done included. It
  never overwrites an address.
- The preselected repository is a suggestion: it has the id that the item stores, and on another ILD
  that id can be another repository. Answer it on the ILD the items were made on where you can, as
  the answer also names the loop and the AI agent of the items from that ILD's own.
- A card that then says **No loop set** or **Several loops match** has tags that do not name one
  loop. Edit the item and pick its loop.
- Items are asked about again after you restore them from a backup made before, or when an older ILD
  on the same board makes or moves them.

Other ILDs on the board show this one by name. Set `ILD_INSTANCE_NAME`, or change the name under
**Settings → General**. ILD keeps the id behind the name in the file `instance-id` in its data folder
(`/data`), and does not start when it cannot write it there. Keep that folder on a volume: an
ILD that loses the file is a new ILD to the server and cannot take its old items back.

The release that stores saved AI sessions in compressed chunks converts the existing
ones in the background after startup, one at a time; the app is usable meanwhile, and a
session previewed before its turn says it is still being converted. When
the log shows `Session snapshot conversion finished: … none left`, give the space the
old transcripts held back to the disk, since Postgres keeps it otherwise:

```sh
docker compose exec postgres psql -U ild_core -d IldCore -c 'VACUUM FULL "AdapterSessionSnapshots";'
```

`VACUUM FULL` locks the table while it runs, so saving and opening sessions waits for it;
`pg_repack` does the same without the lock if you have it installed. If the line reports
snapshots left unconverted, the warnings before it name them and the next start retries
them; vacuum after a start that leaves none. A later release drops the old column once
every installation has converted.

Do not roll back to a release from before the conversion once it has run: the old column
is emptied as each session converts, and older releases read only that column.

### Migration B: dropping the old session column

Once every installation has logged `Session snapshot conversion finished: … none left`, a
later release adds an EF migration that drops `AdapterSessionSnapshots.SessionJson` and
removes the code that only exists for unconverted rows. `grep -rn "Legacy (remove with migration B)"`
lists it.

## Worktree preview proxy

A [Worktree Preview](../CONTEXT.md) binds each of its services to a port picked at
runtime inside the container. Those ports are not published, so
`http://<host>:<port>` is a URL that resolves to nothing the moment ILD is behind
an ingress or a container boundary. Setting `ILD_PREVIEW_PROXY_BASE` makes ILD
serve previews on wildcard subdomains of that origin instead, through its own
port — see [ADR-0015](./adr/0015-wildcard-subdomain-preview-routing.md) for why
subdomains rather than path prefixes.

| Hostname                               | Reaches                                                |
| -------------------------------------- | ------------------------------------------------------ |
| `wi-<workItemId>.<base>`               | The profile's service marked `"public": true`          |
| `wi-<workItemId>-<serviceName>.<base>` | That one service, whatever its name (hyphens included) |

The work item id in the hostname is the numeric id shown in the UI. With the
variable set, the `publicUrl` in the work item's Preview tab is the proxy URL; an
explicit `publicUrl` in `ild.config.json` still wins over it.

The bare `wi-<workItemId>` form names a single service, so it is only advertised
when the profile has exactly one service marked `"public": true`. A profile with
several is advertised — and must be addressed — as `wi-<workItemId>-<serviceName>`
for each; the bare form then 404s rather than picking one, and the reason is logged.
A service whose name is not a legal DNS label cannot appear in a hostname at all,
and keeps its direct URL.

**Anything the proxy will not forward is a flat 404.** A hostname that isn't a
preview address, a work item that doesn't exist, one with no worktree, a preview
nobody started, a service that is stopped or has crashed — all answer with the same
page, so the response says nothing about what does or doesn't exist inside ILD. Why
a particular request wasn't served is written to ILD's log instead, at `Debug` for
the routine cases and `Warning` for a misconfiguration.

`ILD_PREVIEW_PROXY_BASE` also declares the scheme browsers use. Set it to
`https://…` when an ingress terminates TLS in front of ILD: ILD itself listens on
plain HTTP, so it is the configured base — not the incoming request — that decides
the scheme in rewritten redirects, in the `X-Forwarded-Proto` handed to the
preview, and whether a preview's `Secure` cookies are left intact.

Compose defaults it to `http://ild.localhost:8080`, which works with no setup —
browsers resolve `*.localhost` to loopback themselves. The UI itself stays on
`http://localhost:8080`; only `<label>.ild.localhost` hostnames are proxied, and
the apex `ild.localhost` is not one of them.

### Fixed addresses

A `wi-<workItemId>` address differs for every work item. Another application that uses a preview, a login callback or a list of allowed origins needs one that does not. Give the service a `hostname` in `ild.config.json`, and while its preview runs it also answers at:

| Address                          | For                                                              |
| -------------------------------- | ---------------------------------------------------------------- |
| `http://<hostname>.<base>`       | A browser; scheme and port are those of `ILD_PREVIEW_PROXY_BASE` |
| `http://<hostname>.preview.ild/` | Agents and previews in other runs                                |

The name is first come, first served across all repositories of the ILD: the first service to start with it has it until that service stops, fails or its run is cleaned up. A service started while the name is taken runs at its usual address, the Preview tab and `get_preview` say which work item has the name, and it can get it at its next start. An address whose name nobody has is the same 404 as any other. ILD does not start the other preview, wait for it or fall back to another server.

For example, the backend's repository names its service:

```json
{
  "name": "api",
  "hostname": "backend",
  "port": "api",
  "command": "npm start",
  "healthUrl": "http://127.0.0.1:${PORT}/health"
}
```

and the frontend, in another repository, points at that name, here for calls its dev server passes on:

```json
{
  "name": "app",
  "port": "app",
  "command": "npm run dev",
  "healthUrl": "http://127.0.0.1:${PORT}/",
  "public": true,
  "env": { "API_URL": "http://backend.preview.ild" }
}
```

- Calls the **browser** makes go to `http://backend.<base>`, another origin than the frontend's, so the backend needs CORS.
- A **server** that passes calls on uses `http://backend.preview.ild`, which only resolves through the proxy in `HTTP_PROXY`. Many Node programs do not use it by themselves; give their HTTP client an explicit proxy agent.

### Previews for agents

An agent does not get an address under `<base>`. In a chat's or run's container (or pod) `*.localhost` is that container, not ILD, and a `*.kube`-style name may not resolve there. `get_preview` gives an agent:

- **In the work item's own run:** the service's own address, `http://127.0.0.1:<port>`, since the preview runs beside it.
- **Anywhere else** (a chat, another work item's run): `http://wi-<workItemId>.preview.ild/`, or `http://<hostname>.preview.ild/` for a service that has its [fixed address](#fixed-addresses) and sets no `publicUrl`. Every agent is launched with ILD's egress proxy in `HTTP_PROXY`, and the proxy hands any `*.preview.ild` request to ILD's own web port, where it is served as the preview it names. It needs no DNS where the agent runs and works the same with every run host. The network policy does not apply to it, since it never leaves ILD; it is served only when `ILD_PREVIEW_PROXY_BASE` is set, and only over plain `http://`.

It works for clients that leave the name to the proxy: browsers (the chrome-devtools MCP server's Chrome included), curl, git, Python. Node's built-in `fetch` with `NODE_USE_ENV_PROXY` looks the name up itself first and fails on it, as on any name that does not resolve where it runs; use the Chrome tools, curl, or Node with an explicit proxy agent there. The egress proxy needs to know ILD's web port: the first `http://` address in `ASPNETCORE_URLS`, else `ASPNETCORE_HTTP_PORTS`.

### Security

**A running proxied preview is unauthenticated.** The proxy runs ahead of ILD's
authentication because a preview is a foreign application that knows nothing about
ILD sessions and cannot present a token. Anyone who reaches a running preview can
use it — including any secrets a repository's preview `.env`
(`Repository.PreviewEnv`) injected into it, and any data the previewed branch's
code touches.

Be clear about what "reaches" means: the preview hostname is carried in the `Host`
header, which the client chooses. **Wildcard DNS is a convenience for browsers, not
a control** — anyone who can open a connection to ILD's port can send
`Host: wi-12.<base>` by hand, with no DNS involved. The boundary is therefore
network access to ILD's port, nothing more. Put ILD behind an authenticating
ingress or keep it on a trusted network.

What the boundary protects is narrower than it looks, because nothing is served
unless someone has started that preview: with no preview running, every preview
hostname is a 404 that reveals nothing. The exposure lasts as long as the preview
does.

`ILD_PREVIEW_PROXY_BASE` remains the switch. Leave it unset — or set it to an empty
value, which is why compose uses `${ILD_PREVIEW_PROXY_BASE-…}` rather than `:-` —
and no request is ever proxied; previews keep their direct
`http://<publicHost>:<port>` URLs, reachable only by whoever can already reach that
port.

A proxied response also does not inherit the response headers ILD sets for its own
UI — the `Content-Security-Policy`, `X-Frame-Options` and friends. Those are tuned
for ILD (`default-src 'self'`) and would break an application that loads a font or
a script from anywhere else. A preview's own headers are passed through as the
previewed application sent them.

### Cluster prerequisites

Two things must exist outside this repository before a browser can reach a preview
in a cluster, and neither can be created from here:

1. **Wildcard DNS** for `*.<base host>` pointing at the ingress.
2. **A wildcard SAN** (`*.<base host>`) on the certificate the ingress serves, if
   previews are on HTTPS.

The Ingress needs the wildcard host and ILD `ILD_PREVIEW_PROXY_BASE`. This is about
usability, not access control — see [Security](#security).

### Hot module reload

A proxied preview **loads**, but a dev server's live-reload channel generally does
not reconnect: the client is told to connect to the origin the server thinks it is
on, which is the loopback port the browser cannot reach. Edits are picked up on a
manual refresh. This is documented rather than solved — each framework needs its
own hint, set in the service's `env` or command:

| Dev server         | Hint                                                                             |
| ------------------ | -------------------------------------------------------------------------------- |
| Vite               | `server.hmr.clientPort` / `server.hmr.protocol` in `vite.config.ts`, or `--host` |
| webpack-dev-server | `client.webSocketURL` in the devServer config                                    |
| Next.js            | Works over the same origin; set `assetPrefix` only if you also change the path   |
| Angular CLI        | `--live-reload-client <preview URL>`                                             |

Services that need the browser-facing hostname to build those URLs themselves can
set `"rewriteHost": false` (see [Configuration](./configuration.md#service-fields))
and add the preview wildcard to their own allowed-hosts list.

## Where runs execute

ILD's image always runs agents apart from ILD: every loop run, chat and provider sign-in in a container on the engine whose socket it is given, or in pods when the image runs in a Kubernetes cluster. This is not a setting ([ADR-0036](adr/0036-runs-always-in-containers.md)). ILD started with `dotnet run` runs agents as its own processes, which is for development only ([Configuration](configuration.md#where-runs-execute)).

|                               | Containers                                                                                                                        | Kubernetes                                                                                   |
| ----------------------------- | --------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- |
| A run is                      | A container, a volume and a network on the engine, through the Docker-compatible API ([ADR-0034](adr/0034-container-run-host.md)) | A pod and a volume claim, spread across nodes ([ADR-0033](adr/0033-kubernetes-run-host.md))  |
| Needs                         | A Docker or Podman socket (rootless Podman preferred) and the runner image                                                        | A cluster, RBAC, a CNI that enforces NetworkPolicy, and a ReadWriteMany claim for toolchains |
| Isolates the agent from ILD   | By container: its own filesystem, process and network namespaces, no capabilities, no route but to ILD                            | The same, by pod and network policy                                                          |
| Isolates runs from each other | Yes: a volume, a container and a network each                                                                                     | Yes                                                                                          |
| Spreads load                  | No: one machine                                                                                                                   | Yes                                                                                          |
| Trust you hand over           | Whoever holds the socket controls every container on the engine                                                                   | The service account's Role in the run namespace                                              |

## Kubernetes run host

When ILD's image runs in a Kubernetes cluster, it runs each loop run in a pod of its own, so runs are isolated from ILD and from each other and the scheduler spreads them across nodes. Chats share one pod. ILD only uses pods when it runs in the cluster itself: an ILD outside it runs its agents in containers on its own engine. It makes no assumption about the cluster's CNI or storage backend. Every setting is in [Configuration](configuration.md#kubernetes-run-host); the decisions are in [ADR-0033](adr/0033-kubernetes-run-host.md).

### Prerequisites

- Kubernetes 1.30 or later, and a CNI that enforces NetworkPolicy. Without enforcement the pods start and work, but nothing keeps them off the rest of the cluster.
- A StorageClass that can provision `ReadWriteOnce` volumes: the cluster's default class, or the one you name in `ILD_K8S_STORAGE_CLASS`. Prefer a class with `reclaimPolicy: Delete`; ILD warns at startup if it is not.
- ILD's pods reachable from the run namespace at the Service in `ILD_API_URL`, on its HTTP port, on the egress proxy port (`ILD_NETWORK_PROXY_PORT`) and, for Copilot, on the gateway's HTTPS port (`ILD_GATEWAY_TLS_PORT`, default `8442`), so the Service must expose that port too. Each Service port must be the same number as the port ILD's pods listen on (`8080` → `8080`, not `80` → `8080`): a run's NetworkPolicy allows the port in `ILD_API_URL`, and a policy is applied to the pod's port. If the namespace ILD runs in denies ingress by default, allow the run pods (label `app.kubernetes.io/managed-by=ild`, in the run namespace) to those ports.

### Setup

1. Pick a namespace for the run objects. The examples use `ild-runs`, and ILD in `ild`.
2. Apply the manifests in [`docs/kubernetes`](kubernetes/): the ServiceAccount, the Role with its RoleBinding (pods, pods/exec, volume claims, ConfigMaps and network policies in the run namespace, and nothing else), the run namespace's `pod-security.kubernetes.io/enforce: restricted` label (in `role.yaml`), the [default-deny policy](#default-deny-in-the-run-namespace), and optionally the two `*-reader-optional.yaml` files (StorageClasses for the reclaim-policy warning, and the API server's addresses for the egress proxy to refuse).
3. Set `serviceAccountName: ild` on the ILD Deployment, and:

   ```yaml
   env:
     - { name: ILD_API_URL, value: "http://ild.ild.svc:8080" }
     - { name: ILD_K8S_NAMESPACE, value: ild-runs }
     - { name: ILD_K8S_RUNNER_IMAGE, value: "ghcr.io/tonyhopland/ild-runner:X.Y.Z" }
     - { name: ILD_K8S_TOOLS_CLAIM, value: ild-tools }
   ```

   The runner image is published with the same tags as the ILD image: replace `X.Y.Z` with the version of the ILD image you run, and change both together when you upgrade. ILD's pods need the label `app.kubernetes.io/name=ild`, or set `ILD_K8S_ILD_POD_SELECTOR` to the labels they have (ILD refuses to start on an empty or malformed selector, since an empty one selects every pod). The runs' policies admit ILD's pods only from ILD's own namespace: ILD reads it from its service account, and `ILD_K8S_ILD_NAMESPACE` sets it (required with `ILD_K8S_KUBECONFIG`).

   `ild-tools` is a **ReadWriteMany** claim you create in the run namespace (NFS, CephFS, Longhorn's RWX volumes, a cloud file share). It holds the [toolchain store](configuration.md#run-toolchains); pods mount folders of it as `subPath`s, never its root. ILD fills it from short-lived pods labelled `ild/role=tools`, which need egress only to ILD's egress proxy port, and ILD gives each a NetworkPolicy for that. The sign-in terminal's pod (`ild/role=signin`) needs the internet for the OAuth flow, and ILD's policy for it allows that. Without a ReadWriteMany class, build a runner image of your own `FROM ghcr.io/tonyhopland/ild-runner` with the toolchains and agent CLIs your runs need, and set `ILD_RUN_TOOLCHAINS=off`.

4. The preview proxy forwards to the pod's address, so ILD must be able to reach pod IPs, as any pod in the cluster can.

`/api/v1/health` suits a readiness probe on ILD's pods, not a liveness probe, as a restart of ILD does not repair a database and interrupts runs.

A ReadWriteMany backend that exports without client authentication (Longhorn's share-manager, an NFS server) is reachable by every pod that can route to it, and the run pods can route to it: the egress proxy refuses private addresses by default, but a pod with a network path of its own does not need it. Add a NetworkPolicy that admits only the nodes to the export's pods; `docs/kubernetes/longhorn-share-manager-networkpolicy.yaml` is an example for Longhorn.

### Storage

`ILD_K8S_STORAGE_CLASS` and `ILD_K8S_STORAGE_SIZE` decide the volume of each run; unset, the cluster's default class is used. For run scratch, a class that keeps one copy next to the pod is enough, since a run's code is also on the remote. On Longhorn, [`storageclass-longhorn-example.yaml`](kubernetes/storageclass-longhorn-example.yaml) is such a class (`numberOfReplicas: 1`, `dataLocality: best-effort`). It is an operator's choice; ILD has no Longhorn-specific behaviour.

### Default deny in the run namespace

[`default-deny-networkpolicy.yaml`](kubernetes/default-deny-networkpolicy.yaml) denies all ingress and egress for pods labelled `app.kubernetes.io/managed-by=ild` in the run namespace. ILD's per-pod policies open what each pod needs on top of it. Without it a pod that has no policy (one started before the network plugin has applied its policy, or after it is deleted) is fully open. ILD warns in **Settings > General** when no such policy is in the namespace. ILD also deletes a pod before its policies, so a pod that is slow to stop keeps its restrictions; one still there after `ILD_K8S_READY_TIMEOUT_SECONDS` is deleted with a grace period of 0.

The `ild-runs` namespace in `role.yaml` carries `pod-security.kubernetes.io/enforce: restricted`, which every pod ILD makes meets. Keep the label on a namespace of your own: ILD's Role can create pods, and without it a compromised ILD could make a privileged one.

### Who may reach ILD's proxy

Nothing restricts ingress to ILD's pod by default, so any pod in the cluster could use its egress proxy as a relay. [`ild-ingress-networkpolicy.yaml`](kubernetes/ild-ingress-networkpolicy.yaml) admits only the pods ILD makes (runs, chats, tools) on the proxy port and leaves the web and gateway port open to its usual callers; adjust its namespaces and ports first.

### Cleanup

ILD deletes a run's pod, waits until it is gone, and only then deletes its owner ConfigMap, whose deletion removes the volume claim and network policies through their owner references. A sweeper runs at startup and every `ILD_K8S_SWEEP_INTERVAL_MINUTES`, and deletes the labelled objects of runs that are finished or no longer exist; it only touches objects whose `ild/instance` is its own. An ILD that is killed mid-run therefore leaves nothing behind after its next start.

## Container run host

ILD's image, outside Kubernetes, gives each loop run a container of its own on the engine whose socket is mounted into it, runs chats in one shared container, and runs the provider sign-in terminal in a short-lived container that keeps the login when it closes. It talks to Docker or Podman through the Docker-compatible REST API on a unix socket, so one implementation covers both. It does not spread load, but it isolates a run from ILD and from other runs the way a pod does. Every setting is in [Configuration](configuration.md#container-run-host); the decisions are in [ADR-0034](adr/0034-container-run-host.md); the live check is [`run-hosts/container-verification.md`](run-hosts/container-verification.md).

### Socket trust

Whoever holds the socket controls every container on the host: it can start a privileged container that mounts the host's root. So **the socket you give ILD is a trust decision, and ILD never looks for one**; `ILD_CONTAINER_SOCKET_HOST` has no default.

- **Rootless Podman is the supported setup.** Its socket is your user account's: a container it starts has no more reach than the account that runs it. Enable it with `systemctl --user enable --now podman.socket`; the socket is `$XDG_RUNTIME_DIR/podman/podman.sock`.
- **A rootful Docker or Podman socket is root-equivalent on the host**, and so is ILD, and so is anything that gets code execution in ILD. Use it only on a machine you would give ILD root on. ILD asks the engine whether it is rootless (Podman's `/libpod/info`, else Docker's `/info`) and shows a warning in **Settings > General** and in its log when it is not. If the engine does not say, ILD shows nothing rather than guess; this paragraph is then the warning.
- **When ILD cannot reach the socket at all** (not mounted, no permission, the engine stopped), the same card and the log say so, with the reason: no run can start until it can. The warning goes by itself once the socket answers.

### What a run gets

- A named volume for its files, an `internal` network of its own, and a container from the runner image started with `sleep infinity` as uid 10001, all capabilities dropped, `no-new-privileges`, the engine's default seccomp profile, and the CPU and memory limits of `ILD_RUN_CPU_LIMIT` / `ILD_RUN_MEMORY_LIMIT` and the process limit of `ILD_RUN_PIDS_LIMIT`. The three are made at Start and deleted at Cleanup; the container stays up while a Human node waits, so previews keep working.
- The network is `internal`, so the container cannot reach the internet or the host's other networks. ILD connects its own container (`ILD_CONTAINER_ILD_CONTAINER`) to the network, so the run reaches ILD there: the model gateway, the MCP endpoint and the egress proxy. On a rootful engine the network's gateway is the host, so a run may also reach services of the host that listen on all addresses; the host's firewall is what limits that. Rootless Podman is not affected: its gateway is not the host itself. Anything else the agent connects to goes through the egress proxy and its [limits](configuration.md#agent-network-limits).
- The container is given the host name in `ILD_API_URL` as ILD's address on its own network. The code goes in and out as bundles over exec, so the container never holds the git credential or the mirror.
- The toolchains its repository needs, the agents ILD has installed and the [tools listed in Settings](configuration.md#tools), mounted read-only from the [toolchain store](configuration.md#run-toolchains)'s `ild-tools-…` volumes.
- When ILD stops, the container is stopped, and started again when the run next needs it ([What happens to the containers and pods ILD made](#what-happens-to-the-containers-and-pods-ild-made)).
- Every object is labelled `app.kubernetes.io/managed-by=ild`, `ild/instance=<ILD_CONTAINER_INSTANCE>` and `ild/run=<run id>`. There are no owner references on a single host, so Cleanup deletes the container, the volume and the network explicitly, and the sweeper (once at startup, then every `ILD_CONTAINER_SWEEP_INTERVAL_MINUTES`) deletes the labelled objects of runs that are finished or gone. It only touches its own instance. An ILD that is killed mid-run leaves nothing behind after its next start.

### The engine socket

Compose mounts the socket named by `ILD_CONTAINER_SOCKET_HOST` in `.env` at `/run/container.sock` in ILD's container (and refuses to start without it), tells ILD its own container's name (`ild`), and builds the runner image as `localhost/ild-runner:latest` on the same engine. ILD connects itself to each run's network and the run reaches it at its address there; nothing is needed from the host's network. To run from the published runner image instead, set `ILD_CONTAINER_RUNNER_IMAGE` to `ghcr.io/tonyhopland/ild-runner:<the version ILD runs>` in `.env`. The runner image must be on the engine the socket belongs to; ILD does not pull it and says so when it is missing.

ILD's entrypoint gives ILD's user a group that can open the mounted socket, before it drops from root. `group_add` does not work for this, since the drop rebuilds the user's groups. What it does depends on the socket:

- **Rootless Podman or Docker.** Inside ILD's container the socket shows as `root:root`. The entrypoint gives it a group of its own, `ild-engine`, which only ILD's user is in. On the host the socket stays yours; only its group changes. Restarting the engine's socket (`systemctl --user restart podman.socket`) makes a new one with the old group; restart ILD after it.
- **A socket with a group of its own,** such as rootful Docker's `docker` group, or a Podman machine's rootful socket (`root:wheel`): ILD's user joins that group. Nothing outside the container changes.
- **A socket of the host's `root` group** (rootful Podman on Linux): the entrypoint leaves it alone and says so, and ILD cannot open it, unless you set `ILD_CONTAINER_SOCKET_GRANT=1`. Then the entrypoint gives the socket a dedicated group of gid `ILD_CONTAINER_SOCKET_GID` (default 10099, never ILD's own 10001; the host sees the same number, so choose one nothing else there uses) every time ILD's container starts, so a socket the engine makes anew after a restart of the engine or the machine is covered as soon as ILD starts again. That makes ILD root-equivalent on that machine, which is why it is your choice and off by default.

No run or chat container is ever given the socket.

Once ILD is up, its log says `Container engine socket /run/container.sock: ild can open it through group …` (after `ILD_CONTAINER_SOCKET_GRANT=1: gave /run/container.sock … to group ild-engine-host` when that setting applied), and **Settings > General** shows no "cannot reach" warning (on a rootful engine it warns that the engine is not rootless).

**User-namespace remap (`userns-remap`).** If the socket's group has no mapping in the container's user namespace it shows as the overflow gid (65534, `nogroup`), and no group ILD joins can open it. The entrypoint warns of it in ILD's log; run the container with `--userns=host` or use another socket.

Keep ILD's port the same outside its container as inside (`8080:8080` and the default `ILD_PREVIEW_PROXY_BASE=http://ild.localhost:8080`). A preview URL is used by your browser outside the container and by a chat's browser inside it, where `*.localhost` is ILD's container itself; mapped to another port outside (`8090:8080`), one of the two cannot load it. To move ILD to another port, move it inside too: `ASPNETCORE_URLS=http://+:8090`, `ILD_API_URL=http://ild:8090`, `8090:8090` and the proxy base on `8090`.

The first run of a repository installs its toolchains into the store before it starts, which takes from seconds to a few minutes; later runs reuse them. With a local model (LM Studio, Ollama) behind the provider, the agent nodes take as long as the model does.

### Which socket

`ILD_CONTAINER_SOCKET_HOST` is the socket's path on the machine the engine runs on:

| Engine                                    | `ILD_CONTAINER_SOCKET_HOST`                                                  | Notes                                                                                                     |
| ----------------------------------------- | ---------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------- |
| Rootless Podman on Linux                  | `/run/user/<uid>/podman/podman.sock` (`$XDG_RUNTIME_DIR/podman/podman.sock`) | The supported setup. Needs `systemctl --user enable --now podman.socket`                                  |
| Podman machine (Windows, macOS), rootless | `/run/user/1000/podman/podman.sock`                                          | The path inside the machine's VM, where the containers run                                                |
| Podman machine, rootful                   | `/run/podman/podman.sock`                                                    | The machine makes it `root:wheel` on every start, and ILD's user joins a group of that gid: nothing to do |
| Rootful Podman on Linux                   | `/run/podman/podman.sock`                                                    | Belongs to the host's `root` group: also set `ILD_CONTAINER_SOCKET_GRANT=1` (below)                       |
| Rootful Docker                            | `/var/run/docker.sock`                                                       | ILD's user joins its `docker` group                                                                       |

On a Podman machine, compose talks to whichever of the two engines the machine forwards its API to: the rootful one when the machine is rootful (`podman machine inspect --format '{{.Rootful}}'`), the rootless one otherwise. The stack, its volumes and the runner image all live on that engine, and the socket you mount must be that engine's. `podman machine set --rootful=false` switches a stopped machine to rootless; containers and volumes made on the rootful side stay there.

**Rootful Podman.** A Podman machine needs nothing: its image ships a `podman.socket` drop-in (`SocketGroup=wheel`), so `podman machine ssh stat -c %G /run/podman/podman.sock` prints `wheel`, and the entrypoint joins a group of that gid inside ILD's container. That is root-equivalent on the machine all the same, and Settings warns about it. Rootful Podman on Linux, or any engine whose socket prints `root` there, belongs to the host's `root` group, which the entrypoint does not join. To use it anyway, accepting that ILD is then root-equivalent on that machine (Settings warns about it), set `ILD_CONTAINER_SOCKET_GRANT=1` in `.env`. The entrypoint then gives the socket the group of gid `ILD_CONTAINER_SOCKET_GID` (default 10099) on each start. Systemd makes the socket anew each time the host or `podman.socket` starts, so a change made by hand (`chgrp`) would not last; after a restart, start ILD again (`podman compose … up -d`) if it is not already restarting, and it fixes the new socket itself.

**Limits on a rootless engine.** When the user's cgroup controllers are not delegated (a Podman machine, or a Linux host without systemd's `Delegate=`), a run's container fails to start with `crun: open 'memory.max' … No such file or directory`. Set `ILD_RUN_CPU_LIMIT=0`, `ILD_RUN_MEMORY_LIMIT=0` and `ILD_RUN_PIDS_LIMIT=0` in `.env`, which compose passes on; runs then start without limits.

## Volumes

| Volume          | Purpose                                                                                                                                                                          |
| --------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `postgres-data` | PostgreSQL data for both ILD and the WorkItem Server. The role passwords are baked in when it is first created — see [Upgrading an existing stack](#upgrading-an-existing-stack) |
| `ild-data`      | ILD runtime files under `/data`, with the file that says which ILD this is on a shared board (`instance-id`)                                                                     |
| `ild-worktrees` | Per-run git worktrees                                                                                                                                                            |
| `ild-config`    | The provider logins, ILD's alone                                                                                                                                                 |
| `workitem-data` | Additional WorkItem Server runtime files under `/data`                                                                                                                           |
| `ild-tools-*`   | The [toolchain store](configuration.md#run-toolchains), made by ILD rather than compose; what it holds can be downloaded again                                                   |

Agents commit in the run's container as `ILD Developer <ild@localhost>`. To use another identity, set a [commit identity](settings.md#general) in **Settings → General**, or on a remote provider. Where neither is set, and in chats, ILD uses `GIT_AUTHOR_NAME`/`GIT_AUTHOR_EMAIL` from your `.env`; change the `GIT_COMMITTER_*` lines too, or remove them so the committer follows the author.

For host bind mounts instead of named volumes:

```yaml
volumes:
  - ./.local/ild-data:/data # ild
  - ./.local/ild-worktrees:/worktrees # ild
  - ./.local/workitem-data:/data # workitem-server
```

## Backup and restore

**Settings > Storage > Backup and restore** takes and restores a backup of ILD's data, for any signed-in user (the agent cannot). It is two separate flows, each with its own file and its own passphrase ([ADR-0029](./adr/0029-backup-and-restore.md)):

- **ILD data** (`IldCore`): templates, runs, chats, providers, settings, users.
- **Work item data** (`IldWorkitems`): the built-in WorkItem Server's work items, history and attachments. With an external tracker this reads "This tracker does not support backup" and has no controls.

A backup is one encrypted file. Its passphrase (at least 12 characters) is never stored: without it the file cannot be read, and ILD cannot recover it. Files on disk that are not in a database (run worktrees, repository clones, preview data, the ILD's `instance-id`, the provider logins in `ild-config`) are not included.

**Keep `.env` safe, separately.** A backup never contains `ILD_SECRET_KEY`, `ILD_SESSION_TOKEN_PEPPER` or the database passwords. A restore of ILD data needs the same `ILD_SECRET_KEY` the backup was made with, or the credentials it holds could not be read: a restore with a different key (or a key onto an instance without one) is refused before anything changes. A backup made without a key stores those credentials in plain text inside the encrypted file, and the UI asks you to acknowledge that before it creates one. A different `ILD_SESSION_TOKEN_PEPPER` only signs everyone out. ILD's saved WorkItem Server connection, API key included, comes back with the ILD data, so `WORKITEM_API_KEYS` in the new `.env` has to hold that key. The database passwords are those of the new cluster, set by its init script from `.env`.

**Taking a backup.** Pause the scheduler (the **Scheduler** chip in the header) and let the runs finish, then back up the work items and the ILD data. The browser holds the whole file in memory while it downloads and uploads it, so a backup of many gigabytes (mostly attachments) can fail in the browser; there is no command-line alternative.

**Restoring.** A restore replaces all current data in that database, and restoring one database without the other can leave them inconsistent. Restore both, in this order, with the scheduler paused:

1. Restore the **work items** first.
2. Restore the **ILD data**, within 15 minutes.

The order is not a convention: when ILD starts it ends every run whose work item is gone or Done, so the work items must be there first. The worktree and branch of a run ended that way stay for the retention time, and the run's reason says where. The WorkItem Server ends a claim after 15 minutes without a heartbeat. Its import gives every claim a fresh 15 minutes, and ILD takes the heartbeats over once the ILD data is restored and ILD has restarted. After those 15 minutes ILD takes its items back, unless another ILD on the same WorkItem Server claimed them or a person moved them, which is why the second step has 15 minutes.

When you restore only the work items, a run whose claim is the same in the backup goes on. A run whose item was claimed, or moved by somebody, after the backup was made ends, and its worktree and branch stay for the retention time. For the first 2 minutes after the restore the server gives no item to another ILD, so that the one that was working on it reports first.

ILD knows its claims by the file `instance-id` in its data folder. When you restore on a new machine and want the unfinished runs to go on, copy that file into the new data folder before ILD's first start, and never start the old ILD again. Without it this is a new ILD: the restored runs end, and their items are free after the 15 minutes.

Work items from a backup made before they stored the address of their repository do not start until you confirm their repository again; see [Upgrading an existing stack](#upgrading-an-existing-stack).

A restore needs the typed word `RESTORE`, and is refused with a 409 while a loop run is executing, a worktree preview is running, a chat is answering, or an agent terminal or a provider sign-in terminal is open. Before it replaces anything it stores the data it is about to replace as an encrypted backup (same passphrase), which stays on the Storage page to download until the next restore of that database replaces it. A backup from a newer ILD is refused; one from an older ILD restores and is migrated forward. After the ILD data is restored ILD restarts itself, so the container needs `restart: unless-stopped` (the shipped compose file has it); sign in again after a minute.

### Upgrading PostgreSQL 17 to 19

The compose stack runs `postgres:19-alpine`. PostgreSQL 19 cannot open the files of a 17 cluster, so a stack on 17 moves its data with a dump and a restore. The `postgres-data` volume keeps its name: it is emptied, 19 creates a new cluster in it, and the dump is loaded back. Afterwards the volume holds only the 19 cluster, and the dump is the only copy of the old data until you delete it.

**If you start the release without these steps**, nothing is lost, but the stack does not come up. Postgres 19 finds the 17 files in the volume and exits with `Error: in 18+, these Docker images are configured to store database data in a format which is compatible with "pg_ctlcluster"`. Compose keeps restarting it, and ILD and the WorkItem Server never start, since they wait for it to be healthy. The 17 data is untouched: `git checkout <previous release tag>`, `docker compose up -d --build`, then follow the steps below, running `git checkout main` in step 5 before the pull.

What changed in the image, already handled by the compose file:

- **The data directory moved.** From 18 on, the image keeps `PGDATA` in a version subdirectory (`/var/lib/postgresql/19/docker`), and the volume is mounted at `/var/lib/postgresql` instead of `/var/lib/postgresql/data`. Mounting at the old path puts the cluster outside the volume, where it is lost with the container.
- **Data page checksums are on** in a new cluster (since 18). There is nothing to do.

Dump with the **19** tools: 19 does not load some dumps written by older `pg_dump`, and its release notes ask for the new tools. The same dump restores into 17 if you roll back. ILD needs no code change: Npgsql works with 19 and the EF migrations run as before. The roles use SCRAM passwords, so 19's warning about md5 passwords does not appear.

It takes a few minutes for a few hundred megabytes, and ILD and the WorkItem Server are down from step 2 to step 7. Run the commands from the directory with `docker-compose.yml` and `.env`, with `docker compose` or `podman compose` (on Podman, `podman` wherever a command says `docker`). Set `B` to a new, empty directory outside the repository for the dumps, for example `B=$HOME/ild-pg17-backup`. `ild` below is the compose project name, which is the name of the checkout's directory unless you set it.

1. **Before you pull the release**, pause the scheduler (the chip in the header) and let running runs finish. Pausing is optional, since stopping ILD parks runs and they resume, but a quiet stack is easier to check afterwards.

2. Stop the two services that write. Postgres keeps running on 17:

   ```sh
   docker compose stop ild workitem-server
   ```

3. Check that the only roles are the three the init script creates, `postgres`, `ild_core` and `ild_workitems`. The new cluster gets only those, made again from `.env`. Create any other role in the new cluster before step 6.

   ```sh
   docker compose exec postgres psql -U postgres -Atc "select rolname from pg_roles where rolname !~ '^pg_';"
   ```

4. Count every table's rows so you can check the restore against them. Save this as `$B/rowcounts.sql`:

   ```sql
   CREATE OR REPLACE FUNCTION pg_temp.c(s text, t text) RETURNS bigint LANGUAGE plpgsql AS
   $$DECLARE n bigint; BEGIN EXECUTE format('SELECT count(*) FROM %I.%I', s, t) INTO n; RETURN n; END$$;
   SELECT schemaname || '.' || relname || '|' || pg_temp.c(schemaname, relname)
   FROM pg_stat_user_tables ORDER BY 1;
   ```

   Then count, and dump each database with the 19 client from a one-off container on the stack's network (`ild_default`). The superuser password is `POSTGRES_PASSWORD` from `.env`. The parentheses run the commands in a subshell, so the values of `.env` do not stay in your shell, where they would win over later edits of the file:

   ```sh
   (
     set -a; . ./.env; set +a
     for db in IldCore IldWorkitems; do
       docker compose exec -T postgres psql -U postgres -d $db -Atq < "$B/rowcounts.sql" > "$B/before-$db.txt"
     done
     docker run --rm --network ild_default -v "$B:/backup" -e PGPASSWORD="$POSTGRES_PASSWORD" postgres:19-alpine sh -c '
       set -e; for db in IldCore IldWorkitems; do pg_dump -h postgres -U postgres -Fc -f /backup/$db.dump $db; done'
     ls -l "$B"
   )
   ```

   Check that both dumps are there and not empty before you go on. From the next step on, they are the only copy of the data.

5. Remove the 17 cluster: the container, then the volume. Then switch to the release, for example with `git pull`:

   ```sh
   docker compose rm -sf postgres
   docker volume rm ild_postgres-data
   git pull
   ```

6. Start **only** Postgres, so that ILD and the WorkItem Server do not create an empty schema first. The new cluster runs `init-databases.sh`, which creates both roles with the passwords in `.env` and both databases, empty. Use the same `.env` as before. Wait until `docker compose ps postgres` says `healthy`, then restore and compare the counts:

   ```sh
   docker compose up -d --no-deps postgres
   for db in IldCore IldWorkitems; do
     docker compose exec -T postgres pg_restore -U postgres -d $db --exit-on-error < "$B/$db.dump"
     docker compose exec -T postgres psql -U postgres -d $db -Atqc 'ANALYZE;'
     docker compose exec -T postgres psql -U postgres -d $db -Atq < "$B/rowcounts.sql" > "$B/after-$db.txt"
     diff "$B/before-$db.txt" "$B/after-$db.txt" && echo "$db matches"
   done
   ```

   The tables keep their owners (`ild_core`, `ild_workitems`) because the roles have the same names. A restore carries no planner statistics, and `ANALYZE` puts them back. Without it, queries are slow until autovacuum gets to them. If a restore fails, fix the cause, then start this step again from an empty volume: `docker compose rm -sf postgres` and `docker volume rm ild_postgres-data`.

7. If `.env` sets `ILD_CONTAINER_RUNNER_IMAGE` to a published image, change its tag to the new version. Then start the rest and check:

   ```sh
   docker compose up -d --build
   docker compose exec postgres psql -U postgres -Atc "select usename, datname, count(*) from pg_stat_activity where usename like 'ild_%' group by 1, 2;"
   ```

   Both roles should hold connections, and `/api/v1/health` on ILD (`8080`) and `/health` on the WorkItem Server (`8081`) should return 200. Sign in, open a work item and a run, test a repository's connection, and unpause the scheduler.

8. When you are satisfied, delete `$B`. It holds the old data, and it is no use once the new data has moved on.

**Rolling back**, while you still have `$B`: stop everything, empty the volume and check out the previous release, then start 17 and restore the same dumps as in step 6:

```sh
docker compose down
docker volume rm ild_postgres-data
git checkout <previous release tag>
docker compose up -d --no-deps postgres
for db in IldCore IldWorkitems; do
  docker compose exec -T postgres pg_restore -U postgres -d $db --exit-on-error < "$B/$db.dump"
  docker compose exec -T postgres psql -U postgres -d $db -Atqc 'ANALYZE;'
done
docker compose up -d --build
```

You get the data as it was at step 2. Anything written on 19 since then is not in it. Run `git checkout main` before you try the upgrade again.

**Without a shell on the host**, the **Backup and restore** page above can do steps 4 and 6 instead. On 17, back up the work items and the ILD data. Finish or cancel every run that has not ended: ILD starts on an empty database and removes the containers and volumes of runs it does not find there. Make sure `.env` sets `ILD_INITIAL_PASSWORD`, to sign in to it. Then remove the volume and start every service on 19 (`docker compose up -d --build`). Then restore the work items, then the ILD data. It is slower, there are no counts to compare, and the browser holds each file in memory, so use the commands when you can.

## Images

The main `Dockerfile` builds the frontend and publishes the .NET host into a slim runtime image with git, and its `runner` target builds the image runs start from (see [Configuration](./configuration.md#build-time-container-options)). `Dockerfile.WorkItemServer` builds the separate WorkItem Server image.

### Published images

CI also builds and pushes these images to GHCR (see [ADR-0012](./adr/0012-ghcr-image-tagging-strategy.md)):

- `ghcr.io/tonyhopland/ild` — ILD plus the bundled MCP server
- `ghcr.io/tonyhopland/ild-workitem-server` — the WorkItem Server
- `ghcr.io/tonyhopland/ild-runner` — the slim image of a run's container or pod: an OS, the tools every project uses, the libraries a browser needs and mise, with no toolchain, agent or browser ([ADR-0035](./adr/0035-run-toolchains.md))

A project that needs system packages beyond the slim runner (a database client, system libraries a native module links against) builds its own runner image `FROM ghcr.io/tonyhopland/ild-runner` and points `ILD_CONTAINER_RUNNER_IMAGE` or `ILD_K8S_RUNNER_IMAGE` at it. A runner image that carries its own toolchains and agent CLIs, for a cluster without a ReadWriteMany claim, also sets `ILD_RUN_TOOLCHAINS=off`.

A `vX.Y.Z` git tag publishes `X.Y.Z`, `X.Y`, and `latest` for all of them (amd64 + arm64, each built on a native runner and joined into one multi-arch manifest); pushes to `main` build and test but publish nothing. The compose stack still builds ILD and the runner image locally with `--build` — it does not pull these images.

**One-time setup:** the first push lands each package **private**. Flip each to **public** once in its GHCR package settings (Package → Settings → Change visibility).

## Moving the WorkItem Server

Item numbers are only unique on one server, so ILD remembers which server each run's item is on. While
runs are live, **Settings → WorkItem Server** refuses a new address unless the same server, with the
same database, answers there: finish or cancel the runs first, or move the server before you enter its
new address. A new address is used at once, without a restart.

## Shutdown and run draining

On SIGTERM, ILD stops claiming work and parks the runs it is driving — in-flight
AI nodes are halted at a known point, keeping their agent session, and resumed
automatically on the next start. The mechanics and the resume rules are in
[Configuration](./configuration.md#graceful-shutdown); what matters here is the
one budget that lives outside ILD, the supervisor's grace period. The nesting is
`ILD_SHUTDOWN_DRAIN_SECONDS` (20s) < host shutdown timeout (drain + 5s, derived)
< supervisor grace period. If the outermost is too small the supervisor SIGKILLs
mid-park and you are back to the hard kill draining exists to replace.

- **docker-compose:** the default `stop_grace_period` is **10s** — shorter than
  the drain. This repository's `docker-compose.yml` sets `stop_grace_period: 30s`
  on the `ild` service. Any compose file of your own must do the same. When you
  raise `ILD_SHUTDOWN_DRAIN_SECONDS`, set `stop_grace_period` above the drain
  plus 5s.
- **Kubernetes:** the default `terminationGracePeriodSeconds` is **30s**, which
  already clears the 25s host timeout. No manifest change is needed unless you
  raise `ILD_SHUTDOWN_DRAIN_SECONDS`; if you do, raise this to match.

A run also survives a long stop. After 15 minutes without a heartbeat the WorkItem
Server ends ILD's claim: a running item returns to Ready, one with a pull request
goes to Needs you, and one that waits for you stays there. ILD takes the item back
when it starts again and goes on with the run. The run ends only if another ILD
claimed the item meanwhile, or somebody moved or deleted it. Its worktree and branch then
stay as long as finished runs are kept (`run.retentionDays`), so unpushed work is not lost.

### What happens to the containers and pods ILD made

After the drain, ILD puts away what it made, within a few seconds of the grace
period:

|                                 | Docker or Podman                                                                                                                                                                                            | Kubernetes                                                                        |
| ------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------- |
| A run's container or pod        | **Stopped**, with its volume and network kept: nothing runs while ILD is down, a preview included. ILD starts it again when the run next needs it, which also covers a restart of the engine or the machine | **Kept running**: a pod cannot be stopped, and it is what a parked run resumes in |
| The chat container or pod       | **Removed**. The chats' folders are in its volume or claim; the next chat makes it again from the runner image as it is then                                                                                | **Deleted**, the same way                                                         |
| The chat container or pod, idle | **Removed** after `ILD_CHAT_IDLE_TIMEOUT_MINUTES` (default 30) without chat work; volume and network kept                                                                                                   | **Deleted** the same way; claim and network policy kept                           |
| A run's container or pod, idle  | **Never touched**: a run waiting for a human, parked, or with a preview keeps its container                                                                                                                 | **Never touched**                                                                 |
| A sign-in container or pod      | **Removed**                                                                                                                                                                                                 | **Deleted**                                                                       |

Idle removal happens on the sweep, so a chat container or pod that has been idle for the timeout goes at some point between the timeout and the timeout plus the sweep interval (`ILD_CONTAINER_SWEEP_INTERVAL_MINUTES` or `ILD_K8S_SWEEP_INTERVAL_MINUTES`, 10 by default). Idle means no chat command or agent turn is running, no chat preview, preview service or clone is in progress, and none has been for the whole timeout. This keeps orphaned dev servers and test hosts from piling up in the shared container; the chats' folders are in the volume or claim, so the next chat makes the container again. Set `0` to turn it off.

The chat container or pod is long-lived, so ILD also replaces one that was made
from another runner image or with other settings: at startup, and before a chat
uses it. A `docker compose up --build` that rebuilds the runner image therefore
reaches the chats too. A run keeps the image it started with to its end; the next
run gets the new one.

A run's objects are removed when the run is cleaned up, and the sweep (at startup
and every 10 minutes) removes those of runs that finished or that ILD no longer
knows, such as after `docker compose down -v`. A container left running by an
ILD that was killed outright is stopped or replaced the next time ILD needs it.

### Removing ILD for good

`docker compose down -v` removes ILD's own containers and volumes, but not what
ILD made through the engine, since compose did not make it, and an ILD that never
starts again never sweeps it. Remove it by its label, on the engine ILD used:

```sh
docker rm -f $(docker ps -aq --filter label=app.kubernetes.io/managed-by=ild)
docker volume rm $(docker volume ls -q --filter label=app.kubernetes.io/managed-by=ild)
docker network rm $(docker network ls -q --filter label=app.kubernetes.io/managed-by=ild)
```

The volumes include the toolchain store. (`podman` takes the same commands.) On Kubernetes, run
`kubectl -n <run namespace> delete pods,pvc,configmaps,networkpolicies -l app.kubernetes.io/managed-by=ild`,
then delete the `ILD_K8S_TOOLS_CLAIM` claim if you made one.

## First-startup behavior

On first successful ILD startup:

1. EF Core migrations are applied when a database connection string is configured.
2. The bootstrap user is created on first login from `ILD_USERNAME` (default `admin`) and `ILD_INITIAL_PASSWORD`. The password is changed in **Settings → User** afterwards; ILD warns a user who signs in with the environment's value until they change it, or until the variable is removed and ILD restarted. Without the variable the account cannot be created again automatically if its row is deleted.
3. Seed loop templates are created: `Develop`, `Prototype`, `Ask`, and `Review`.
4. The global WorkItem Server connection is auto-seeded when `ILD_INITIAL_WORKITEM_SERVER_URL` and `ILD_INITIAL_WORKITEM_SERVER_API_KEY` (or, without it, `WORKITEM_API_KEYS`, whose first key is used) are present and no URL is configured yet.
5. Recoverable runs are inspected and recovery is attempted according to each run's policy. Two shapes count as recoverable: a run left `Running` by a crash, which is re-driven from its current node, and a run the shutdown drain parked on the way out, which is resumed against the agent session it was parked on rather than re-run cold (see [Shutdown and run draining](#shutdown-and-run-draining)). A halt a **human** pressed is neither, and is left exactly where they left it.
