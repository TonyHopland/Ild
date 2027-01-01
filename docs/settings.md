# Settings

The **Settings** page has one section per subject. These sections are documented elsewhere: [AI Providers](configuration.md#ai-provider-configuration), [Network](configuration.md#agent-network-limits), [Package feeds](configuration.md#package-feeds), [Agent instructions](configuration.md#agent-instructions), [Tools](configuration.md#tools) and [Share with an AI](configuration.md#external-agents).

## General

**Settings → General** says how this ILD schedules work and how long it keeps things.

- **This ILD**: the **Name** other ILDs on the same WorkItem Server see. Empty means `<username>'s ILD`. `ILD_INSTANCE_NAME` fixes it.
- **Commit identity**: the **Commit name** and **Commit email** that agents' commits have as author and committer. Fill in both or neither. A [remote provider](#repositories) can set its own, which comes first. With both empty, ILD uses the identity shown in grey: [the `GIT_*` variables](configuration.md#environment-variables), else `ILD Developer <ild@localhost>`. A change applies to run containers and pods made from then on; those already running keep theirs. Chats use the `GIT_*` variables.
- **Scheduler**: **Scheduler running** is the same switch as the scheduler chip in the header. Off, nothing new starts and schedules do not fire; runs already going continue. **Max concurrent running work items** defaults to 5.
- **Autonomy**: **Max AI steps without a person answering** (default 25) stops a run to ask whether to carry on. **Poll PR state every** (default 60 seconds) is how often ILD reads CI, reviews and merge status of pull requests.
- **Provider interruptions**: **Resume throttled runs automatically** (off by default) resumes a step the AI provider stopped, such as on a usage limit. Set **Wait between attempts** (default 60 minutes) and **Attempts before asking you** (default 6).
- **Chat titles**: **Smart chat titles** (off by default) has a model name each chat, on the agent tag chosen there. **Stop trying after (messages)** defaults to 3.
- **Chat history**: **Delete inactive chats** (off by default) and **Delete chats inactive for** (default 14 days). See [Chat history](configuration.md#chat-history).
- **Global variables**: **Longest global variable value** (default 4000 characters).
- **Retention**: **Keep finished runs for** (default 14 days, 0 means the next cleanup). A run's worktree and AI session data go when it completes or is cancelled; a failed run keeps them, so it can be retried. Its history is deleted after this time, once its work item is Done or deleted. Pin a run to keep it.

**About** shows the running version.

## Repositories

**Settings → Repositories** lists remote providers (GitHub, Forgejo or Azure DevOps) and the repositories under each.

1. **+ New provider**: give it a name, type, base URL and API key. **Test** checks the connection. **Commit name** and **Commit email** are optional: what runs in this provider's repositories commit under, for a Git host that links commits to accounts by email. Empty means the [commit identity](#general) from Settings.
2. **+ Add repository** under the provider: name, clone URL and default branch.

A repository's form also sets:

- **Issues**: shown when there is a remote provider besides the one chosen for the code. **With the code**, or another provider and its **Issue project**. See [Where a repository's issues are](configuration.md#where-a-repositorys-issues-are).
- **Custom .env**: secrets given to preview processes, stored encrypted and never written into the worktree. See [Giving a preview its own configuration](configuration.md#giving-a-preview-its-own-configuration).
- **Keep preview data between runs** and **Reset preview data**. See [Preview volumes](configuration.md#preview-volumes).
- **Parallelism**: how many of its work items run at once; 0 is unlimited.
- **Package feeds**: the [feeds](configuration.md#package-feeds) its runs get.
- **Default permissions for new work items**: what an AI may do on a new work item. Existing items keep theirs.

What runs and previews do in a repository comes from its [ild.config.json](configuration.md#ildconfigjson).

## User

**Settings → User** is about your account. The preferences follow you to every device.

- **Browser notifications**: tells you when a run needs you. Each browser also has to allow it.
- **AI chat bubble**: shows or hides the floating chat.
- **Submit default on Enter**: in a run's feedback box, Enter takes the default output and Shift+Enter adds a line.
- **Appearance**: pick a theme: Default, a dark preset or Light. **Customize colours** starts from a preset and changes its main colours, with the whole app as preview until you **Save** or **Cancel**, and warns when text would be hard to read. A browser remembers the theme, so its login page shows it too.
- **Signed-in devices**: **Sign out** one device, or **Sign out everywhere else**. A signed-out device's live updates and terminals close at once, and its browser shows the login page.
- **Sign-in expiry**: **Sign out after inactivity** (default 30 days) and **Sign out after, however active** (default 90 days). 0 turns a limit off. See [Session expiry](configuration.md#session-expiry).

## Logging

**Settings → Logging** shows the API's recent log lines.

- **Log level override**: Debug, Information, Warning or Error. It lasts until ILD restarts; **Reset** goes back to `ILD_LOG_LEVEL`.
- **Log**: filter by message, source or minimum level, and hover a line's time, or select the line, for its date. **Follow live** adds new lines as they come.

The lines are held in memory, so a restart clears them. The lines of ASP.NET itself and of the proxy that forwards requests show only from Warning up, because they can contain sign-in tokens.

## Global variables

**Settings → Global variables** holds text that every loop prompt can read as `{{Global.<name>}}`, such as a shared house style.

- **New variable**: a name (a letter, then letters, digits or underscores) and a value. The name cannot be changed later, and edits keep no history.
- A run stops before a node that uses a missing or empty variable.
- An AI can only suggest a change. You approve it on this page.

The longest value is set under **Settings → General**. Do not put secrets here: the values go into prompts.

## WorkItem Server

**Settings → WorkItem Server** is the one connection ILD takes work items from.

- **WorkItem Server URL** and **WorkItem API Key** (one of the server's `WORKITEM_API_KEYS`), then **Save**.
- **Check for new work every (seconds)** defaults to 60.
- **Check while waiting for you every (seconds)** defaults to 5 and is used while an item waits for you.

The page says why nothing new starts when the server refuses the API key, answers with a server error or is older than this ILD. It says nothing when the URL is wrong or the server cannot be reached: check the URL and the log. See [Troubleshooting](troubleshooting.md).

## Storage

**Settings → Storage** shows the disk space ILD's data and databases take. **Refresh** measures again.

- **Preview data** can be deleted per repository.
- **Clear all analytics** or **Clear older than…** removes stored cost and usage history. It cannot be undone.
- **Backup and restore** makes one encrypted file per database, protected by a passphrase. See [Backup and restore](deployment.md#backup-and-restore).
