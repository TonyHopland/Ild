# Troubleshooting

**Login returns 401 even with the configured password**

`ILD_PASSWORD` is only used when the bootstrap user is first created. After that, auth uses the stored PBKDF2 hash and a persisted session token. Changing `ILD_PASSWORD` after the user exists has no effect.

**The poller is not claiming work**

Confirm the WorkItem Server is configured (under Settings → WorkItem Server) with a URL, a valid WorkItem API key, and poll settings. The poller remains effectively disabled until that configuration exists.

If the log says "The WorkItem Server is older than this ILD. Update it first.", ILD takes no new work until the server is updated. If it says "This ILD is too old for this WorkItem Server. Update it.", a newer ILD already uses the server, and this one has to be updated too.

**A work item stays in the Work queue and its card says why it cannot start here**

ILD finds an item's repository by address, and its loop and AI agent by name, and does not guess. Another ILD on the board that has them can still start the item. What the card says decides what to do:

- **Missing repository**: no repository of this ILD has the item's address. Add the repository or correct its URL under Settings → Repositories, or choose one on the item's **Action** tab, which replaces the address on every item that names it. After a repository was renamed or moved, give each ILD the new URL. ILDs that share a board must reach a repository by the same host name; HTTPS and SSH URLs give the same address.
- **Confirm repository**: the item is from before items stored the address of their repository, or an older ILD made or moved it. Say on its **Action** tab which repository it belongs to. One answer counts for every item made for that repository; see [Upgrading an existing stack](deployment.md#upgrading-an-existing-stack).
- **Several repositories match**: more than one repository of this ILD has the address, and the item was made for none of them. Edit the item and choose one, or leave the address on one of them.
- **No repository set**: every loop needs a repository. Edit the item and choose one.
- **Missing loop**: this ILD has no loop of that name, or it is archived. Create, import or unarchive it under that name, or pick another loop on the item. A loop renamed on one ILD has to be renamed on the others too, and an item that another ILD held during the rename keeps the old name.
- **No loop set**: the item was queued before items stored their loop, or an older ILD changed its tags. Edit the item and pick its loop.
- **Several loops match**: the item's tags name more than one loop, or two loops here have the same name. Leave one loop on the item, or rename one of the two.
- **Missing AI agent**: the item is pinned to an AI agent this ILD does not have. Add an agent of that name, or pick another one on the item. If the card names no agent, the item was pinned before items stored the name: pick the agent on it again.
- **Several AI agents match**: two AI agents here have the name the item is pinned to. Rename one.

**A work item says "Claimed by" another ILD, and nothing can be changed**

That ILD is working on the item, or has a question about it waiting. Only it can change or answer the item. Open that ILD, by the link when it has `ILD_PUBLIC_URL` set. If it is switched off, wait: its claim ends 15 minutes after it was last heard from, and the item shows when. Nobody can end a claim sooner.

**A work item in Needs you says that an ILD stopped answering**

The ILD that had the item was not heard from for 15 minutes, so its claim ended. Start that ILD again to go on where it was; it takes the item back as long as nobody moved it. To go on without it, look at the pull request if the item has one, then send the item to the Work queue, the Backlog or Done. A new run starts from scratch, and the old one ends when its ILD returns.

**A run ended with "Claimed by" or "The work item was moved while this ILD was away"**

This ILD was off, asleep or cut off from the WorkItem Server for more than 15 minutes, and meanwhile another ILD claimed the item or somebody moved it. That decision stands, so the old run ends. Its history stays. **Retry** of a run that ended is refused for the same reason once its item was moved on: send the item to the Work queue for a new run.

**A card in the Work queue waits for a branch**

Another work item with the same custom branch is claimed, here or on another ILD. The item starts once that one is finished or its claim has ended. Start does not get past it.

**A run says that it is waiting**

It waits for the WorkItem Server and goes on by itself once that answers. If it says that the server refused the API key, or answers with an error, put that right under Settings → WorkItem Server or in the server's log. Pause, Halt and Cancel work meanwhile, and the item catches up afterwards.

**A new WorkItem Server address is refused, or a run says its item is on another WorkItem Server**

Item numbers overlap between servers, so a run stays with the server it began on. Finish or cancel the live runs before you change the address, or, if you moved that server, enter its new address once it answers there. A run of a server ILD no longer uses can only be cancelled; its work stays for the retention time. Selected and followed items, wake-ups and requests recorded for the earlier server do not count meanwhile, so another item with the same number gets none of them; they count again once ILD uses that server.

**"The WorkItem Server did not answer. Nothing was changed."**

ILD asks the server whether it still has the item before it acts on it. Check that the WorkItem Server runs and that its URL and key under Settings → WorkItem Server are right, then try again. A run that is under way waits and goes on by itself once the server answers.

**ILD does not start: it cannot read or store its instance id**

ILD keeps the id it has on the board in `instance-id` in its data folder. Make sure the folder (`ILD_DATA_PATH`, `/data` in the image) is writable and on a volume. If the file is damaged, restore it from a copy of the folder. Deleting it lets ILD start too, but as a new ILD: it gives up the work items it holds, and its unfinished runs end.

**A work item is stuck in `Running` remotely**

A claim ends when its ILD is not heard from for 15 minutes, so an item stays `Running` only while the ILD that claimed it answers. The card names it. An ILD that still has a live run for an item whose claim ended takes it back when it starts, or when it reaches the server again, also while the scheduler is paused. Check on that ILD whether the run is still going, and stop it there if not.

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

The button on a work item's **Container** tab (which also holds the terminal and shows the container's live CPU, memory, network and disk use) opens VS Code attached to the run's container, with the worktree open. It is there only when runs execute in Docker or Podman containers. When it cannot open, such as while the run is executing, the reason appears under it. The browser hands the link to VS Code on the machine you browse from, so that machine must run the container engine ILD uses and have VS Code with the Dev Containers extension. With Podman, set `dev.containers.dockerPath` to `podman` in VS Code's settings. A stopped container is started again when you press the button.

**A chat or an AI step says a provider "isn't signed in"**

ILD holds no login for that provider, so it did not start the agent. Use the provider's **Sign in** button under Settings → AI Providers (Claude, Codex, Copilot), or add its API key (Antigravity, OpenCode, Pi), then send the message again or press Resume on the parked step. If the login goes while an agent runs, the gateway answers 403 with the same message and the step parks the same way.
