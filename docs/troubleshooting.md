# Troubleshooting

**Login returns 401 even with the configured password**

`ILD_PASSWORD` is only used when the bootstrap user is first created. After that, auth uses the stored PBKDF2 hash and a persisted session token. Changing `ILD_PASSWORD` after the user exists has no effect.

**The poller is not claiming work**

Confirm the WorkItem Server is configured (under Settings → WorkItem Server) with a URL, a valid WorkItem API key, and poll settings. The poller remains effectively disabled until that configuration exists.

**A work item stays Ready and its card names a repository problem**

ILD finds an item's repository by address and does not guess. What the card says decides what to do:

- **No repository address**: the item is from before items had one, or an older ILD made or moved it. Fill in the addresses under Settings → Repositories, on the ILD the item was made on; see [Upgrading an existing stack](deployment.md#upgrading-an-existing-stack).
- **Missing repository**: no repository of this ILD has the item's address. Add the repository, or, if it was renamed or moved, add the old address to its other addresses.
- **Several repositories match**: more than one repository of this ILD has the address. Leave it on one of them.

**A work item is stuck in `Running` remotely**

The WorkItem Server returns a running item to Ready when heartbeats stop arriving for 15 minutes. An ILD that still has a live run for the item claims it back when it starts, or when it reaches the server again, also while the scheduler is paused. Check that ILD is still tracking the item and that the poller is reaching the remote server.

**Webhook updates are not reaching ILD**

The webhook routes take no ILD token: the git host proves itself with the provider's webhook secret alone, and a missing or mismatched secret is a 401. Set the same secret on the remote provider in ILD and in the git host's webhook settings, and remove any `?access_token=` from the webhook URL.

**Preview URLs are not reachable from the host**

Only ports published by compose are reachable from the host browser. An internal preview may still be valid for AI-driven checks even when it is not externally reachable.

**A preview service starts, but the app behaves as if it has no configuration**

A preview gets an environment ILD constructs, not one it inherits, so a service that used to come up on values nobody wrote down was reading ILD's own — and no longer does. Put what your app needs in the repository's preview `.env` (Settings → Repositories, or a work item's **Preview** tab) or the service's `env` block; see [Configuration](configuration.md#giving-a-preview-its-own-configuration). A database connection string is the usual one.

**A preview build fails with `MSB3021` or `MSB3374`**

```
error MSB3021: Unable to copy file ".../obj/Debug/net10.0/apphost" to "bin/Debug/net10.0/YourApp".
Access to the path '.../YourApp/bin/Debug/net10.0/YourApp' is denied.

error MSB3374: The last access/last write time on file
"obj/Debug/net10.0/YourApp.AssemblyInfo.cache" cannot be set.
Access to the path '...' is denied.
```

Two different users have built in the same worktree. A file created `0755` by one of them is read-only for the other (`MSB3021`), and setting an explicit mtime through `utimensat` requires being the file's **owner** — group write is irrelevant and no mode or ACL scheme can grant it (`MSB3374`). Other toolchains that rewrite an existing output tree can hit the same wall; .NET just names it precisely.

Previews and Cmd nodes run in the run's container as the same user the coding agent builds under, so this cannot arise on a run started since. A worktree built by two users on an older build still holds mixed-ownership output and needs clearing **once**:

```sh
find /worktrees/<worktree> -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
```

Adjust the directory names for your toolchain (`target`, `build`, `node_modules/.cache`, …), then start the preview or rerun the Cmd node. If it recurs on a fresh worktree, something else is building as another user, and that is what to look at, not the file modes.

**No run or chat can start: ILD cannot open the container engine's socket**

ILD's log says why at startup, and **Settings > General** shows the reason. Check that `ILD_CONTAINER_SOCKET_HOST` in `.env` is the socket of the engine compose talks to ([Which socket](deployment.md#which-socket)). A socket of the host's `root` group (rootful Podman on Linux) needs `ILD_CONTAINER_SOCKET_GRANT=1`. A log warning that the socket's group is unmapped (`userns-remap`) means the container needs `--userns=host`, or another socket. On a rootless engine, restart ILD after restarting the engine's socket. See [The engine socket](deployment.md#the-engine-socket).

**A run's container fails to start with `crun: open 'memory.max'`**

The rootless engine's cgroup controllers are not delegated. Set `ILD_RUN_CPU_LIMIT=0`, `ILD_RUN_MEMORY_LIMIT=0` and `ILD_RUN_PIDS_LIMIT=0` in `.env`; see [Deployment](deployment.md#which-socket).

**Open in VS Code does nothing, or VS Code cannot find the container**

The button on a work item's **Container** tab (which also holds the terminal and shows the container's live CPU, memory, network and disk use) opens VS Code attached to the run's container, with the worktree open. It is there only when runs execute in Docker or Podman containers, and not while the run is executing. The browser hands the link to VS Code on the machine you browse from, so that machine must run the container engine ILD uses and have VS Code with the Dev Containers extension. With Podman, set `dev.containers.dockerPath` to `podman` in VS Code's settings. A stopped container is started again when you press the button.

**A chat or an AI step says a provider "isn't signed in"**

ILD holds no login for that provider, so it did not start the agent. Use the provider's **Sign in** button under Settings → AI Providers (Claude, Codex, Copilot), or add its API key (Antigravity, OpenCode, Pi), then send the message again or press Resume on the parked step. If the login goes while an agent runs, the gateway answers 403 with the same message and the step parks the same way.
