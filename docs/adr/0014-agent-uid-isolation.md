# ADR-0014: The coding agent runs under a separate OS user from the orchestrator

> **Status: superseded by [ADR-0036](./0036-runs-always-in-containers.md).** Agents no longer run in ILD's container, so there is no second user.

The orchestrator (`dotnet ILD.Api.dll`, PID 1) and the coding-agent CLI it spawns
(claude / opencode / pi / copilot) now run as **two distinct, non-root Linux
users** — `ild` (uid 10001) for the orchestrator and `agent` (uid 10002) for the
CLI — instead of sharing the single `ild` uid. Same-uid processes share a trust
boundary: with `ptrace` they can read each other's memory, and they can read each
other's files. Because the agent runs with `--permission-mode bypassPermissions`
(and equivalents) it is effectively an unsandboxed executor of untrusted model
output, so its only real containment is the OS. Sharing the orchestrator's uid
let it read the orchestrator's DB handles, run-scoped tokens and secrets, or hijack
the orchestrator via `ptrace`. Splitting the uid removes that direct access.

It does **not** make the agent fully contained — see _What this does not close_
below. The claim is narrower: the agent can no longer read the orchestrator's
memory or its private files by virtue of being the same user.

## How the boundary is enforced

- **Two users, one shared group.** `ild` owns `/app` and `/data` (the private data
  root: secrets, config, the repo store's parent). `agent` owns `/home/agent`. A
  shared group `ild-agents` (gid 10003), with both users as members, gates the
  paths both must touch. They come in two flavours:
  - **read/write** — `/worktrees` (agent writes its worktree, orchestrator reads
    results), `/data/repos` (git worktrees commit through the base repo's object
    store), `/data/chat-sessions`, and the credential store
    `/home/ild/.agent-config`: group-owned by `ild-agents`, `setgid` (new entries
    inherit the group), plus a default POSIX ACL granting `g:ild-agents:rwx` so a
    file created by either uid stays read/write for the other. A file an agent tool
    writes owner-only (mode 0600 clamps that ACL to nothing) is given back to the group,
    as the agent, after each AI and Cmd node (files git can see: changed since the fork
    point or untracked, plus their directories; ignored files are left alone) and, for
    that one file, when a Files-tab read or download is refused.
  - **read-only** — `/data/agents` and the npm-installed CLIs. The agent execs the CLIs
    but must not rewrite them, because the orchestrator runs those same binaries
    as `ild` (version checks, the provider terminal); a writable install would be
    a way straight back across the boundary. Mode `2750` with a `g:ild-agents:r-x`
    default ACL; the orchestrator still installs/updates them as the owner. These
    CLIs are installed onto `/data` at **runtime**, so the boot-time pass has to
    strip group-write that an install introduced (npm writes group-writable under
    the `umask 002` below) — its tripwire checks for excess permission here, not
    just missing permission as the read/write one does. During the install itself
    the version directory is closed to the agent outright (owner-only) and only
    reopened once the tree is complete and write has been stripped: npm builds
    `node_modules` as the orchestrator under `umask 002` with the shared group
    inherited from the setgid parent, so it is agent-writable while it is being
    assembled — and it is published before the `current` pointer flips to it, so
    the tree the pointer names is never one the agent could still edit.

  Reach is granted **through the group, never through the "other" bits**. `/data`
  is `0710` group `ild-agents`: `agent` can traverse it to reach the shared
  subtrees by exact path but cannot list it or read private sibling files — and a
  process outside the two uids gets nothing. It is deliberately not setgid, so
  state the orchestrator writes directly there keeps its own private group. The
  shared roots are likewise `2770`/`2750` rather than `2775`/`2755`: reaching
  anything inside requires traversing the root, so closing "other" there makes the
  whole subtree group-only whatever the modes on individual entries say.
  `/home/ild` is `0710` group `ild-agents` — the agent's dotdirs are symlinks into
  the store beneath it, so it must traverse (never list) that home, and `useradd`'s
  Debian default (`HOME_MODE 0750`, group `ild`) would break both the shared
  credentials and the git identity.

  The one deliberate exception is `/app`, which stays world-readable: the agent
  reads the MCP-server assemblies from there, and group-owning it would mean a
  recursive chown over the published output — an extra image layer shipping the
  build twice — to protect read-only code that is in the image anyway. It also
  holds `appsettings.json`, which ships empty (`App:Username`/`Password` are `""`
  and secrets come from the environment), so nothing leaks today — but a deployer
  who bakes credentials into it would be handing them to the agent uid, so
  configuration secrets belong in the environment, not that file.

- **Cross-user spawn via retained capability, not setuid.** .NET has no native
  cross-user spawn on Linux, and an unprivileged process cannot switch uid. The
  entrypoint therefore drops the orchestrator to `ild` while retaining **ambient**
  `CAP_SETUID`/`CAP_SETGID`/`CAP_KILL` (via `capsh --keep=1 --user ... --addamb=...`),
  so the orchestrator — and only the orchestrator — can drop a child to `agent`.
  `CAP_KILL` is not optional: `setpriv` gives the agent a different real _and_
  saved uid, so without it `kill(2)` returns `EPERM` and both Halt and the
  per-node timeouts would leave an orphaned agent writing the worktree while the
  engine moved on to commit/cleanup. Each
  agent launch is wrapped as `setpriv --reuid=agent --regid=agent --init-groups
--inh-caps=-all --ambient-caps=-all -- <cmd>`, which switches uid/gid, loads the
  shared group, and clears the inheritable + ambient capability sets — enough that
  the agent binary's post-exec permitted set (`(inheritable & file-caps) |
ambient`) is empty (a non-root→non-root setuid does not auto-clear caps, so this
  is explicit; the bounding set is left alone because dropping it would need
  `CAP_SETPCAP`, which the orchestrator deliberately does not hold). This
  is chosen over a setuid-root `sudo`/`gosu` helper so that it survives
  `no_new_privs` — a setuid bit or file capability is ignored under
  `no_new_privs`, whereas a capability the orchestrator already holds is not.
  **That is what made `no_new_privs` free to adopt**:
  `security_opt: ["no-new-privileges:true"]` is now set on the `ild` and
  `workitem-server` compose services, and this design needed no rework to take it
  (a regression test guards the flag, since its absence has no runtime symptom).
  The other half once anticipated here, `kernel.yama.ptrace_scope`, is **not** set
  and is deliberately not pursued rather than deferred: it is not namespaced, so
  it can only be set on the Docker host's kernel, which is outside anything this
  repo provisions. No `sysctls` entry belongs here.

- **The group is the one thing a launch chooses, and Off uses it.** `--regid` is the
  agent's primary group, except for a launch in network mode Off
  ([ADR-0019](./0019-agent-egress-through-in-container-proxy.md)), which gets the
  open group `ild-net-open` that the egress firewall accepts. The agent cannot
  escalate into it: it has no capabilities (no `CAP_SETGID`), is not a member of
  the group, the group has no password, and `setpriv` is not setuid. Only the
  orchestrator, which holds the ambient capability, picks `--regid`. A process in
  that group can create a setgid `ild-net-open` file outside the setgid shared
  directories; `no_new_privs`, inherited by every descendant and impossible to
  clear, makes the kernel ignore that bit on exec, so the entrypoint enables Off
  only when it is set. The residual: an Off-launched process, a preview's dev server
  included, keeps direct egress until it exits, and other agent-uid processes can
  drive it through loopback or the files they share. `ptrace` is not one of those
  ways: the kernel refuses it across the differing gids even without `ptrace_scope`.

- **One code seam.** Every CLI agent launch goes through
  `CliAgentAdapterBase.StartAgentProcess`, which applies
  `AgentIsolation.Route(ProcessStartInfo)` and starts the process — so "a CLI
  launch crosses to the agent uid" is owned in one place rather than remembered at
  each of the adapters' call sites. The Cmd node executor is not a CLI launch and
  calls `Route` directly, through `CmdNodeExecutor.IsolateCommand`.
  `Route` itself is a no-op unless `ILD_AGENT_USER` is set, so CLI launches in
  local development, unit tests and single-uid deployments keep the pre-isolation
  behavior; the container image sets the variable. A Cmd node's command still has
  the orchestrator environment stripped in single-uid mode (see the capability
  paragraph below).
  `ProcessRunner` (npm, version checks) is deliberately **not** routed — those are
  orchestrator operations and keep running as `ild`, always with the secrets
  `SecretEnvironmentKeys` names removed from what they inherit (there is no way
  to keep them). Git is the exception that is split by where it runs; see the next
  paragraph.

- **git in a clone or worktree runs as the agent; the orchestrator runs git only in
  its own mirror.** The base clones under `/data/repos` and every run worktree have
  an agent-writable `.git/config`, `.git/hooks` and `.gitattributes`, so anything git
  executes there — a hook, `core.fsmonitor`, a `filter=`/`diff=` driver named by a
  `.gitattributes` and defined in the config — runs with the privileges of whoever
  ran git. `RepositoryManager` therefore runs every git command in a clone or
  worktree (worktree add/remove, add, commit, diff, rebase, reset, status, log, …)
  as the agent through `ProcessRunner`'s `AsAgent` option, from `/` and addressing the
  repository with `-C`, with the orchestrator's secrets, topology and git credentials
  stripped from its environment (`GIT_AUTHOR_*`/`GIT_COMMITTER_*` are kept, so
  authorship is unchanged). The repository's own hooks keep running — as the agent.
  What reaches a remote goes through a persistent bare **mirror** per remote
  (`{DataPath}/git-mirrors/<hash of the clone URL without credentials>`), owned by the
  orchestrator: a fetch brings the remote's branches and tags into the mirror, and the code then
  enters the run as a `git bundle` the orchestrator writes from the mirror (`git bundle
  create`, as the orchestrator) and streams to the agent's stdin; the agent writes it to a
  scratch file of its own and clones or fetches from that, without credentials. A fetch
  into an existing clone sends only what the clone says it lacks, falling back to a full
  bundle, and sets the remote-tracking refs and tags from the mirror's lists rather than
  with `--prune`. The agent never reads the mirror and no path crosses between the two.
  A push is the agent writing a `git bundle` of the branch
  to its stdout, the orchestrator holding that stream in an owner-only file and
  indexing it into the mirror with its objects checked (`index-pack --fsck-objects`;
  git before 2.46 does not apply `transfer.fsckObjects` to a bundle), and the orchestrator
  pushing `<sha>:refs/heads/<branch>` from the mirror to the clone URL the caller
  passed — never a URL read from a clone's config. The orchestrator's git there, and
  its `ls-remote` probes, run with an environment built from scratch (`PATH`, an
  empty owner-only `HOME`, `GIT_TERMINAL_PROMPT=0`, `GIT_CONFIG_NOSYSTEM`,
  `GIT_CONFIG_GLOBAL=/dev/null`, the orchestrator's own proxy variables when set, and
  the askpass credential only when there is one)
  and `GIT_CONFIG_*` entries that switch off `core.hooksPath`, `core.fsmonitor`, the
  credential helper, `core.sshCommand` and the `ext` transport. A mirror keeps no
  remote, URL or credential and is owner-only (`0700`, the store root too, re-applied on
  every open so a store an earlier version shared is closed on upgrade): the agent has no
  access to it, which is what lets a run sit on another host.
  Operations on one mirror are serialized. The price is a second
  copy of every repository and a first fetch per repository after upgrading; the
  worktree's `pre-push` hook is run by ILD as the agent, with git's own arguments and stdin, before
  the mirror push and without credentials, and a failing hook stops the push. A hook that needs the
  repository token, such as Git LFS's (not installed in the image), fails. Before any
  git command is started in a worktree, its `.git` must be a regular file naming
  `<repo>/.git/worktrees/<name>` with a real `<repo>/.git` directory and a
  back-pointer to that file (or a real `.git` directory, for a base clone); a link or
  a redirected pointer is refused. The exclude file the secrets are listed in is
  written by a shell running as the agent, which never writes through a link.
- **The login terminal runs as the agent too, because file modes decide.** The
  agent CLIs' login state (`~/.claude`, `~/.opencode`, …) lives in the
  `/home/ild/.agent-config` volume, symlinked into **both** home directories. But
  the group and the default ACL are not enough on their own: these CLIs write
  their credentials owner-only (`~/.claude/.credentials.json` is `0600`,
  opencode's `auth.json` likewise), and a `0600` create clamps the ACL mask to
  nothing, so no group grant can widen it after the fact. The interactive provider
  terminal therefore runs its CLI as `agent` as well — the uid that later has to
  read those files creates them — instead of being a second, unrouted CLI launch
  as `ild`. Files the CLIs do _not_ explicitly restrict (e.g. the
  `.claude/projects` session transcripts the orchestrator snapshots) are created
  under the container's `umask 002`, so they stay group-readable.
  `agent` still cannot read `/data`'s private secrets or the orchestrator's memory.

- **git needs `safe.directory` set system-wide.** The worktree, its `.git` file and
  the gitdir under `/data/repos/<repo>/.git/worktrees/<name>` can be owned by `ild`
  (clones made before git ran as the agent, and the mirror the agent reads) — and
  since 2.35.2
  git refuses to operate on a repository whose owner's uid differs from
  `geteuid()`, regardless of group and mode. Without `git config --system --add
safe.directory '*'` in the image, every git command the agent runs (the review
  prompts use `git log`/`diff`/`status`, and it commits its own work) dies with
  "detected dubious ownership". It has to be system-level — git ignores the
  setting from repository config, and the agent's `.gitconfig` is a symlink onto
  the read-only host mount. This gives nothing away: the check guards against
  picking up a repo owned by some _other_ user, whereas both uids are ours and the
  sharing is deliberate.

- **The agent's environment is scrubbed of orchestrator secrets.** .NET
  pre-populates a child process's environment from the current process, so a
  spawned agent would otherwise inherit the DB connection strings, the
  encryption-at-rest key (`ILD_SECRET_KEY`), the session-token pepper
  (`ILD_SESSION_TOKEN_PEPPER`, which is what makes a sessions row unforgeable by a
  party that can only write the database), the bootstrap password, and the API
  tokens the orchestrator uses to reach itself and the WorkItem server. The launch
  seam removes those before the agent runs (for the PTY login terminal, which only
  merges overrides over the inherited environment, it neutralizes them to empty
  instead). The list is exact names, not a pattern, because the adapters set the
  agent's _own_ secrets on the same environment (e.g. a provider API key) under
  different names and a pattern would strip those too; a deployment can extend it
  with `ILD_AGENT_ENV_DENYLIST`. The git commit identity (`GIT_AUTHOR_*`/
  `GIT_COMMITTER_*`) and the agent's per-run MCP callback token (delivered through
  the MCP config file, not the environment) are deliberately not on the list.

- **Orchestrator-private state lives under a root the entrypoint pre-creates.** A
  predictable path in world-writable `/tmp` is harmless while everything is one
  uid, and a privilege-escalation route once it is not: the agent can create the
  path first, and orchestrator code that guards on "does it already exist?" then
  trusts the agent's version. The git askpass helper is the sharp case — it is
  executed by the orchestrator with the repository token in its environment. The
  entrypoint therefore creates `ORCHESTRATOR_PRIVATE_DIR` owner-only (`0700`)
  before anything else runs and exports it as `ILD_ORCHESTRATOR_PRIVATE_ROOT`,
  exactly as it does for the shared scratch root. What closes the attack is that
  mode plus the root existing first — not the location and not path
  unpredictability — so this state stays on `/tmp`, where it was before and where
  it is discarded with the container rather than accumulating forever on the data
  volume. The app resolves the path to an absolute one unconditionally: it is
  handed to git as `GIT_ASKPASS`, and git runs with the worktree as its cwd, so a
  relative root would resolve inside the worktree and break every authenticated
  fetch and push.

- **Shared scratch is a setgid tree, not a per-directory grant.** Pi's agent and
  session directories are seeded for the agent and then written by it for the rest
  of the turn — a restored session transcript is appended to by pi. Granting the
  directory cannot express that: create/unlink/rename are governed by the
  directory, but writing an existing file is governed by that file's own mode. So
  this scratch is rooted at `AGENT_SCRATCH_DIR` (`/tmp/ild-agent-scratch`, set up
  like the other shared trees). It sits under `/tmp` so it is discarded with the
  container instead of growing on a volume.

- **The orchestrator touches agent-writable paths only as the agent.** Anything in
  shared scratch, and the Claude session transcripts ILD saves and restores in the
  shared credential store, may be a link or a directory the agent planted, and a check
  before a write or delete by path can never be atomic with it. So the
  orchestrator does not open, write, list or delete there itself: those operations
  run as a short shell command crossed to the agent uid (`AgentWritableFiles`), and
  a planted link then only leads where the agent could already go. A planted
  read-only folder is the agent's own, so that command can always clear it, and
  nothing the agent leaves there can fail a run or block a cleanup.

- **Files the agent reads but must not change live in a root it cannot write.**
  Pi's ILD extension and the MCP configs handed to the agent CLIs carry the ILD API
  token. The entrypoint creates `AGENT_READ_DIR` (`/tmp/ild-agent-read`) before any
  agent-uid process runs, owned by the orchestrator with the shared group and no
  group write (`2750`), and exports it as `ILD_AGENT_READ_ROOT`, along with the
  app's fixed folders inside it; the entrypoint refuses to start if any of the three
  is a symlink. The app refuses a root that is not a directory, and one with a
  folder above it that anyone but root or the orchestrator can write, unless that
  folder is sticky like `/tmp`. Every directory below it is `0750`, created in one
  step and refused if it is a link or otherwise not the orchestrator's alone, and
  every file `0640`, so the agent can read them but cannot
  create, rename or delete anything there, and the orchestrator writes and deletes
  there by path with nothing to defend against. With uid isolation on,
  `ILD_AGENT_READ_ROOT` is required and the app refuses to start unless the root is
  a real directory it owns that no one else can write; a predictable default in
  `/tmp` would be one the agent could create first. Run reclaim and chat delete
  remove a run's extension and configs; at startup, before any run can resume, the
  configs a killed process left, the extensions of runs and chats no longer open,
  and the extensions older builds wrote into pi's agent directories are swept.

## What this does not close

The uid split removes the agent's _direct_ read of orchestrator memory and private
files. It does not make the agent a contained tenant: several shared paths are
inputs to code the trusted side later executes as `ild`, so a hostile agent still
has indirect routes across the boundary. These are known and accepted for now
rather than overlooked:

- **`/data/repos` is writable by the agent** and has to be — a git worktree commits
  into the base repo's object store. That puts each base repo's `.git/config`,
  `.git/hooks` and `.gitattributes` in the agent's reach, which is why git runs there
  as the agent (see above) rather than as `ild`. What stays is narrower: the
  orchestrator still reads and writes agent-controlled paths without git in
  `CreateWorktreeAsync` (creating the worktrees root), `ReadWorktreeFileAsync` and
  `WriteWorktreeFileAsync`; the mirror's push input is a bundle the agent wrote
  (checked object by object, but an agent can still push whatever it likes to the
  branch it was given); and the orchestrator's git resolves `PATH` from its own
  environment.
- **The shared credential store is writable by the agent**, so it can write e.g.
  `.claude/settings.json` hooks, which then execute as `ild` when a human opens
  the provider login terminal. ILD's own handling of the session transcripts kept
  there does not add to this: it runs as the agent uid and never follows a link.
- **All runs share the `ild-agents` group**, so one run's agent can reach another
  run's worktree and any repo in the store.
- **All runs share one agent user and one ILD API token**, so run-to-run isolation
  does not exist: any run can read another run's config files — including the pi
  extension and MCP configs this ADR's read root holds — and act as that run
  against the ILD API. The read root keeps those files out of the agent's _write_
  reach, which is what it is for; it does not separate one run from another, and
  the files added for it fall under this same limit rather than adding a new one.

Narrowing these is follow-up work: per-run uids/groups, and treating the shared
credential state as attacker-controlled input on the orchestrator side.
Per-run user ids are the real fix for the shared-user limit — file modes would
then enforce run-to-run separation the way they now enforce the agent/orchestrator
split — and they are deliberately not planned now.

The agent uid's _network_ reach is a separate matter and is now constrained:
[ADR-0019](./0019-agent-egress-through-in-container-proxy.md) funnels it through
an in-container proxy keyed on this same uid. The residuals above still apply to
it — anything that has crossed to `ild` through them is not subject to those
rules.

## Consequences

- The orchestrator holds `CAP_SETUID`/`CAP_SETGID`/`CAP_KILL`. It is the trusted
  component; the untrusted agent holds **no** capabilities (the wrap strips them).
  This mirrors how service managers (nginx master, etc.) retain just enough
  privilege to fork and signal workers.
- **Ambient capabilities are stripped from every child that touches
  agent-authored input, not just from the agent.** Ambient capabilities are
  inherited by _all_ descendants, in the permitted and effective sets. That would
  be harmless for children whose input the orchestrator controls, but some
  orchestrator-side commands exist to execute agent-authored input — the preview
  service runs the worktree's `ild.config.json` command, and npm/git run against
  agent-writable `package.json` and `.git/config`/`hooks`. A process with
  effective `CAP_SETUID` can `setuid(0)`, and an exec with euid 0 is treated as if
  the file's capability sets were all ones, so its permitted set becomes the full
  bounding set: without this, hijacking one of those commands would have escalated
  from "runs as the orchestrator" to "runs as container root" — the uid split
  would have _raised_ the ceiling of a successful escape while lowering its
  everyday reach. Every orchestrator-side spawn that can reach agent-authored
  input therefore goes through `AgentIsolation.DropInheritedCapabilities` —
  `ProcessRunner` (the orchestrator's git in its mirror, npm) — which wraps it in
  `setpriv --inh-caps=-all --ambient-caps=-all` (no uid change, needs no
  privilege). A Cmd node's command runs in a worktree the agent has just written —
  its builds, test suites and scripts — so it goes further. It always loses the
  orchestrator's secrets and topology (`StripOrchestratorEnvironment`), and it
  runs as the agent via `AgentIsolation.Route`, with the agent's `HOME` and egress
  rules. There is deliberately no switch to run a Cmd node as the orchestrator:
  work that needs orchestrator-only access belongs in a dedicated executor, not
  a shell. In single-uid mode the strip is not a full boundary: the same uid can
  still read the orchestrator's `/proc/<pid>/environ`, and only uid isolation
  closes that.
  `AgentIsolationSpawnSiteTests` scans ILD.Core for `Process` spawn sites this
  list has missed — the Cmd node executor was one from the drop landing in 0.5.0
  until 0.10.0. It does not cover the PTY `RouteCommand` sites, or the other
  projects.
- **The preview service was the one place where dropping capabilities was not
  enough, and it now runs as the agent outright.** Its command comes from the
  worktree's `ild.config.json`, which the agent writes and can trigger itself
  through the ILD MCP tools, so stripping capabilities left the ceiling at `ild`
  rather than root but left the route open — and, because .NET pre-populates a
  child's environment from the current process, handed that command the
  orchestrator's DB connection strings and encryption key as well. Both preview
  spawn sites now cross to the agent uid and receive an environment ILD
  constructs rather than one they inherit. This was originally recorded below as
  an accepted residual; [ADR-0016](./0016-preview-runs-as-the-agent.md) closes it,
  and states what moving the preview to the agent uid costs in return.
- Splitting `$HOME` means any CLI state **not** listed in
  `AGENT_CONFIG_DIRS`/`AGENT_CONFIG_FILES` is no longer shared between the login
  terminal and the agent run — it would silently read as logged-out on the agent
  side. The list therefore has to name XDG locations explicitly (e.g. opencode's
  `.config/opencode` and `.local/share/opencode`, which is where it keeps auth),
  and adding an adapter means checking where its CLI stores credentials.
- The residual cross-boundary routes above (the credential store, the shared
  group, the paths `/data/repos` still has the orchestrator read) are the follow-up backlog; changes there should keep the
  group/ACL scheme rather than re-hardcoding single-owner ownership.
- `WorkItemServer` keeps its original single-uid `gosu` drop — it spawns no agent
  and needs no split (the entrypoint's split path only activates when `AGENT_USER`
  is set).

## Addendum: a chat can opt in to repository access

A regular chat may clone repositories (`clone_repository`) when it was started with the `repositories` tool, kept in its tool allowlist only together with `ild` and fixed for the chat. It may then clone any repository; the clone is still made by ILD with its own credentials, which never reach the chat. A scheduled chat keeps its schedule's allowlist.
