# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- **Agents can ask to delete a work item they did not create, and you decide.**
- **Set the name and email agents commit with in Settings → General, or per remote provider.**
- **Change your password in Settings → User, which signs your other devices out.**
- **ILD warns you while your password is still the one in the server's environment.**
- **The Files tab's Code view highlights changed lines, and the editor now shows line numbers.**
- **Set how ILD updates tools and agents, and when it cleans up, in Settings → Tools, without a restart.**
- **Settings → Tools has clearer sections and says when ILD will remove each version.**
- **A browser tab open on the WorkItem Server shows ILD's icon.**
- **A chat can follow the work items it created at scope Own, and its settings list all of them.**
- **PR details lists the comments waiting for your approval, with a button to each one.**
- **Pick a light or dark theme, or your own colours, in Settings → User; it follows you everywhere.**
- **Step through a work item's images in the full screen preview with arrows or the arrow keys.**
- **Tell agents how your team does common ILD tasks, in Settings → Agent instructions.**
- **A chat can read ILD's own documentation, and knows which Settings section you have open.**
- **Review a co-worker's branch with the new Review loop; an existing install imports `example-loops/Review.json`.**
- **List tools in Settings → Tools for every run and chat, and see there what ILD installs itself.**
- **Free space in the toolchain store with Clean up now in Settings → Tools.**
- **A Ready item says when it waits for a free slot, and how many slots wait for you.**
- **A preview service can have a fixed address: give it a `hostname` in `ild.config.json`.**
- **A linked issue can be on any server, and a repository can name where its issues are when not with the code.**
- **AI providers now hold agents, listed under each provider in Settings → AI Providers, and you pick an agent wherever you choose what to run on.** An agent can be moved to another provider of its type, and agents and providers that have none can be deleted.
- **Configure in CLI opens a provider's or agent's own CLI, where you change its settings in its menus, then review each old and new value and save.**
- **MCP servers can be reached by a web address with headers, and Pi takes MCP servers too.**
- **The Container tab can open any configured agent in the run's worktree, signed in and ready to use, and the run waits until you close it.** It offers the run's sessions, says when continuing one switches agent, and counts what you spend in the run's totals and Analytics where the CLI records it.
- **A run continues its work item's branch when that branch already exists, linking any open pull request; the "Continue an existing branch" checkbox is gone.** The work item form shows Branch name up front, with Base branch under Overrides.
- **Six header tabs, and a username menu for the signed-in user.** The header shows Taskboard, Needs you, Chat, Loop Editor, Analytics and Settings; on a phone Settings is under More. Repositories and AI Providers are now Settings sections, and the old addresses redirect. The username menu holds User settings and Log out. Global variables open from the Loop Editor. A crash in one page or Settings section no longer replaces the whole app, and the Chat button shows a chat icon.
- **The new-item and edit form picks the loop from cards instead of a tag, keeps Tags for filtering, folds the permissions into one sentence, and offers Save to backlog and Create and queue.** A tag that names a second loop is flagged. Linked issue stays in view.
- **A new instance shows a "Set up ILD" checklist in place of the empty taskboard** (repository, AI provider, loop, first work item), which goes for good once set up or dismissed. The scheduler chip reads "Needs setup" until then, and your first AI agent is the default.
- **Large loops are readable in the Loop Editor: frame nodes in named groups that collapse to one box, find a node with Ctrl+F, see a minimap, and lay the graph out with Tidy up.** A header bar holds Save, Versions and Export, a floating toolbar holds the nodes, and Shift+click selects several. In the loops list, Archive, Clone and Versions are in a ••• menu. The Develop example ships with its sections collapsed.
- **The Runs tab opens with a map of the loop showing the path the run took, and Retry appears only on the node a run can go on from.** The network logs and Abandon are in the run's ••• menu.
- **Page back through the whole network log and filter it by work item, run or chat.** Rows from earlier days show the date.
- **The runner image has `python3` and the `dotnet-ef` tool,** so agents can script edits and check migrations in a run.
- **Agents can put screenshots and other visual evidence on their pull request without committing any image.**
- **Agent commits are by `ILD Developer <ild@localhost>` unless you set another git identity.**
- **Work items name their repository by its address, and a card says when this ILD does not have it.**
- **After a repository moves, answer once on a work item and all with its old address follow.**
- **Several ILDs can work on one board: each work item shows which ILD claimed it and is read-only on the others.**
- **Work items of an ILD that is off are free after 15 minutes, unless they wait for you or have a pull request.**
- **Name your ILD in Settings → General or with `ILD_INSTANCE_NAME`, so that other ILDs can show who has an item.**
- **The board updates by itself when another ILD changes a work item.**
- **Needs you lists what waits on another ILD separately and does not count it.**

### Changed

- **The traffic log and run events show the date with the time, and log lines show it on hover.**
- **Agents are installed, updated and rolled back in Settings → Tools, no longer under AI Providers.**
- **An agent update that cannot be installed or does not start keeps your version and says why.**
- **Dragging a card does what the dialog does, shows where it can go and asks before ending a run.**
- **New installs come with an Ask loop in place of Q&A: it answers sooner and changes nothing.**
- **On AI Providers, less used actions are in a ⋯ menu, which says why one cannot be used.**
- **Needs you has the Board's filters and no title, and Back to the list stays in view on a phone.**
- **A work item's Overview always shows its branch, under Base branch, also before its first run.**
- **On a phone, a waiting work item shows more of what you answer, and answers just name the next step.**
- **The chat button can now be dragged on a phone, and dropping it on Remove turns it off on any screen.**
- **Texts and error messages are corrected and much shorter, and use one word for one thing.**
- **An agent's direct calls to its AI provider follow the network mode and lists, and appear in the network log, like any other call.**
- **Needs you is an inbox: pick an item on the left and answer it on the right, with each answer saying where the run goes next.** J/K move through the list and the number keys press the answers, also those of a request.
- **A pull request is called ready to merge only when ILD knows nothing that would stop the merge, and Needs you links to it.**
- **AI providers and agents now hold one JSON of the CLI's own settings in place of the Model, Custom MCP servers and Custom OpenCode config fields.** The forms name the settings ILD sets itself and so does not use, and a provider's type changes only once it and its agents have no settings.
- **The provider button "Open terminal" is now "Sign in", and shows only where signing in has an effect.**
- **The default agent can't be unticked; choose another default instead.**
- **A work item needs a loop to be queued or started.**
- **New and Edit use the Overview's layout, and Edit shows only on the Overview tab,** with the dialog's other actions.
- **A work item's dependencies, blocked items and attachments take one line each, and long lists show the first five.**
- **A work item that is done leaves the selected work items of chats and external agents by itself.**
- **Pick several selected work items in a row from the keyboard: arrows and Enter pick a search result, and the search box stays ready for the next one.**
- **A working chat shows the same pulsing dot in the chat list as in the conversation, and "Needs you" is an amber "!".** Clicking it takes you to the request waiting for your decision.
- **Chat and the Action thread no longer pull you to the bottom while you read earlier messages.** Scrolled up, you stay put and a "↓ New messages" button takes you back down.
- **The clock on chats a schedule started sits with the other icons under the chat's name, in the chat box too.**
- **Finished runs take far less database space, and an open Runs view loads less while checks run.**
- **Opening a work item shows its run's checks faster.**
- **Agents can wait up to 5 minutes per call for a check, instead of being cut off after about 100 s.**
- **Agents can only answer a waiting node with an output that leads somewhere.**
- **A new or changed repository URL must name a host and a path that no other repository has.**
- **Pause, Halt and Cancel work while the WorkItem Server does not answer, and a waiting run says why.**
- **A new WorkItem Server address is refused while runs are live, unless it is the same server moved.**
- **A card shows the loop its work item will run, no longer every tag that matches a loop.**
- **A work item whose loop is missing stays in the Work queue and says so, instead of going to Needs you.**
- **Renaming a loop or an AI agent also renames it on the unfinished work items that use it.**
- **Two work items of a repository with the same custom branch no longer run at the same time.**
- **An answer, merge, retry or clean-up changes nothing when the WorkItem Server refuses it or does not answer.**
- **Saving a work item changes only the fields you edited.**
- **Settings and Analytics no longer show a large title, and count badges centre their number.**
- **Claude Code, Codex and OpenCode take prompts of any size.** Copilot and Antigravity still stop at 128 KB.

### Removed

- **The repository form no longer has Worktrees Path: ILD always makes its own clone of a repository.**
- **ILD no longer mounts your `.gitconfig` into its container, and the `GIT_CONFIG` setting is gone.**
- **Repositories no longer have "New items start in": a new work item always starts in the Backlog.**
- **Webhooks and the Webhook Secret field are gone: ILD finds pull request changes by checking regularly.**

### Fixed

- **A chat title written by Pi no longer disturbs the chat's next reply when chats run in containers.**
- **Pressing Update when an agent's newest version is already installed no longer removes Roll back.**
- **Answer buttons in the Action tab no longer vanish and come back while a run waits for you.**
- **Feedback given when rejecting a pull request now reaches the run whole, however long it is.**
- **Blocks, restores and agent rollbacks now hold under bad timing, and sharing errors stay on screen.**
- **A quick second key press or click in Needs you no longer answers the next item.**
- **An SVG attachment opened in its own tab can no longer read your ILD sign-in.**
- **A line break in a tool folder's name no longer stops the store's clean-up or the list in Settings → Tools.**
- **Refreshing or leaving a page no longer writes errors to ILD's log.**
- **Stopping a check also stops the servers it started, so its next run finds their ports free.**
- **Codex is updated automatically, like the other agents.**
- **Typing stays fast in a long chat and in a work item's Action tab.**
- **Fields fill the room they have, long names and addresses wrap, and failed loads say so.**
- **Open in VS Code is only offered where it can work, and says why when it cannot open.**
- **A run sees the repository's current git tags, so an agent finds the latest release.**
- **A check no longer fails when a temporary file disappears just before it starts.**
- **A request to create a work item shows its base branch also when it names no branch of its own.**
- **The Files tab no longer sometimes shows "Internal Server Error" after a restart on Docker or Podman.**
- **On Kubernetes, an install that worked no longer fails when its installer pod cannot be removed.**
- **A resumed run no longer hangs when the WorkItem Server stops answering just as it starts.**
- **`ILD_PUBLIC_URL` in your `.env` now reaches ILD under Docker Compose.**
- **`DO_NOT_TRACK` now reaches the agents in runs, chats and sign-ins, and blanking it turns it off.**
- **Runs and chats started at the same moment on Podman no longer fail because a subnet is already used.**
- **Agents' screenshots show proportional text, emoji and symbols instead of monospace and boxes.**
- **Selections, follows and requests no longer apply to another WorkItem Server's items.**
- **The first page load on a new instance no longer fails when several requests save a setting at once.**
- **The health check answers 503 and says the database is unhealthy when it cannot be reached.**
- **A step waits for its agent CLI to be installed, and Retry works on a run that started without it.**
- **Changing a repository's remote provider in its form is now saved.**
- **A request to create a work item stays pending when its issue link is refused, so you can approve it again.**
- **A run survives ILD or the WorkItem Server being off for long, unless its work item was moved or claimed.**
- **Rows of the Traffic log in Settings → Network have one straight line, and their text lines up.**
- **A failed action now says so where you pressed it, typed text stays until the server has accepted it, and lost or stale updates are read again instead of being shown as current.**
- **Mark as Done and dropping a card in the Done column work again instead of saying "Transition not allowed".**
- **A lost connection, a killed check or a failed restore no longer counts as a result or loses a run's work, and a preview can be stopped whatever its config file holds.**
- **A pull request's merge or new state is no longer missed after someone else's push or an interruption, a merge is recorded however it was made, and Azure DevOps is not merged when its policies or checks cannot be read or a check result belongs to an earlier push.**
- **Cancel, Pause and Halt hold, and a run no longer gets stuck after a restart, a card moved on the board or running out of memory.**
- **A failed node shows one set of Retry and Resume buttons in the Action tab,** also for a run that ran out of memory, and a refused retry or resume says why.
- **A Check node waits for a result for every check at the current tree, lists only the checks that failed with their logs, and stops for a person instead of sending the same failure round again.** A stopped run can be answered from Needs you and the Action tab.
- **A check that writes temporary files is no longer restarted over and over, and one that keeps changing its own files asks a person at once, naming them.**
- **Check results count every test, including tests that share a name.**
- **A run can test a single component file with `vp test --run`,** and a run that lacks a test tool says how to declare it.
- **A review or answer is no longer lost, and a node no longer fails, when background work wakes an agent after its reply.**
- **A chat turn that is stopped or fails while starting its agent now ends as interrupted or with an error.**
- **Analytics counts the tokens and cost of AI steps and chat turns that did not finish, as far as the agent's CLI reported them.**
- **A step that continues a Claude Code session now counts its sub-agents' tokens and names its models.**
- **A turn on a long session is no longer recorded at the whole session's cost, and the session is still saved.**
- **The Runs tab names a run's AI sessions as the loop does.**
- **A work item's Overview lists the items it blocks.**
- **A work item's description uses the full width of its Overview, and wide tables and images stay inside it.**
- **Editing a work item keeps its loop when the loop's name contains a comma.**
- **The Loop Editor asks before opening something else over unsaved changes, and saves no longer mix loops.**
- **A prompt or PR description template you clear in the Loop Editor now stays cleared when saved.**
- **A new loop stays open in the Loop Editor after its first save.**
- **A node dropped from the palette lands under the pointer.**
- **Saving a provider from a form opened earlier no longer takes the default mark back.**
- **Dialog buttons line up with the content.**
- **On a phone, "+ New Provider" fits on the screen, and a long repository name no longer pushes the Needs you filter off it.**
- **Delete in a text field or dialog no longer removes the connection selected in the Loop Editor.**
- **Saving a loop with a connection to an unknown node is refused instead of dropping it.**
- **A provider form can't be closed while it saves, so a finished save no longer closes another form.**
- **A terminal no longer cuts off the bottom line of a full-screen CLI.**
- **Normal use of the web UI no longer logs errors in the browser console when the live connection drops.**
- **A preview service no longer fails to start now and then because another program took the port ILD had picked for it.**
- **Runs that need an `npm:` tool start again when the toolchain store is on NFS.**
- **A run no longer brings old preview data back after Reset preview data.**
- **A new compose installation reaches its WorkItem Server with several keys in `WORKITEM_API_KEYS`.**
- **Toolchain, chat timeout, shutdown drain and other documented settings in `.env` now reach ILD under Compose.**
- **`.pem` certificates in `certs/` are now trusted, like `.crt` ones.**
- **A forward stopped by a blacklist names the rule to remove, instead of an Allow that did nothing.**
- **A work item with an empty tag no longer breaks the board; empty tags are dropped on save.**
- **A run waiting on its pull request now goes on when a chat or external agent merges it.**

### Security

- **Coding agents are installed and checked only in short-lived containers, never in ILD's own.**
- **A line break in a transcript folder's name no longer stops its clean-up, or that of others.**
- **Changing the log level now needs you to be signed in.**
- **Kubernetes checkpoints now have the size limit and object check of a run's branch.**
- **Signing a session out now also closes its live updates and open terminals.**

### Upgrade notes

- **`ILD_PASSWORD` and `ILD_WORKITEM_SERVER_URL`/`_API_KEY` are now `ILD_INITIAL_…`; the old names are not read.** An installation already in use keeps working without them; a new one needs the new names.
- **Change your password in Settings → User, then remove `ILD_PASSWORD` from `.env`.** It may still be the password in use.
- **A repository that used Worktrees Path is cloned again into ILD's data folder; its old folder is left alone.** Keep that folder until the runs started before the upgrade have ended.
- **A script that sets the log level now needs a signed-in user's token.**
- **Webhooks are gone, so delete any that point to ILD in your git host's settings.**
- **Earlier logs may hold sign-in tokens: if others can read yours, use "Sign out everywhere else" in Settings → User after upgrading, then log out and in again.**
- **What the toolchain store has not been asked for is now removed after 14 days, not 30.** Change it in Settings → Tools; a set `ILD_RUN_TOOLCHAINS_UNUSED_DAYS` stays as it is.
- **The health check now answers 503 when the database is down: use it for readiness, not liveness.**
- **A script that creates items through the API in a Work queue repository must now queue them itself.**
- **`NODE_VERSION` and `DOTNET_VERSION` in your `.env` are now ignored.** To build with another version, use `docker compose build --build-arg`.
- **The `NODE_RUNTIME_VERSION` and `NPM_VERSION` build arguments are gone from ILD's image.** Agents keep their versions, but Antigravity's previous one may be gone, so **Roll back** can fail.
- **Chrome has left the runner image: add it in Settings → Tools with the script in the configuration docs.** Without the toolchain store, install it in your own runner image.
- **A chrome-devtools MCP server now needs `--executable-path=/opt/ild-user-tools/chrome/current/chrome`.**
- **The runner image's `RUNNER_WITH_CHROME` build argument is now `RUNNER_WITH_BROWSER_LIBS`.**
- **The update converts your AI provider settings, and an older ILD cannot read them.** Back up both databases first, keep `ILD_SECRET_KEY`, and check AI Providers afterwards for unconverted values.
- **A tool switched off by top-level `tools` or `permissions` in an OpenCode provider is available again.**
- **Remove `--settings` from Claude Code's extra CLI arguments, or that provider or agent does not start.**
- **A network whitelist has to allow `api.nuget.org`: ILD now downloads Microsoft's NuGet credential provider.**
- **PostgreSQL moves from 17 to 19, and an existing database has to be dumped and restored once.** Follow "Upgrading PostgreSQL 17 to 19" in the deployment guide before you start the new version. Only the compose stack moves; ILD still runs on PostgreSQL 17.
- **Update the WorkItem Server first, then every ILD that uses it.** Once a new ILD has connected, the server refuses an older one.
- **Existing work items do not start until you confirm their repository, once per repository, on the Action tab of one of them.** Their Work queue cards say "Confirm repository".
- **Work items cannot use a repository whose URL is a local path or a `file://` URL.**
- **ILD keeps its identity in its data folder and does not start when it cannot write there.** Keep that folder on a volume.
- **Rebuild or pull the runner image along with ILD** for `python3`, `dotnet-ef`, the added fonts and the fix for `npm:` tools on NFS.
- **A check is now stopped and run again when a file git does not ignore stays changed for 10 to 20 seconds, and can end without a result: put its temporary files in `.gitignore`.**

## [0.32.0] - 2026-12-19

### Added

- **Rename a running run's branch until it is pushed** from the work item's edit form ("Also rename the current run's branch").
- **A chat can send a run back from the open-pull-request ask, or approve it**, as its permissions allow; the Reject confirmation of that ask now says the run continues along OnFailure with your reason.
- **Link an issue from the Overview**, the same way as a pull request.
- **An OpenCode provider can carry extra opencode config.** The new Custom OpenCode config (JSON) field is merged under the config ILD generates, which keeps its model, gateway, permissions and `ild` MCP server.

### Changed

- **A new chat opens like any chat, with an empty transcript, the message box and its settings folded away; sending the first message starts it.**
- **Chats show icons for followed work items, for managing runs and for how far they edit work items they did not create, instead of a text badge.**
- **Chats always have read, write, execute and ILD tools; Repositories is now an Off/Allow permission.**
- **OpenCode 2 replaces OpenCode 1, which is no longer supported.** The OpenCode agent is installed from the `@opencode/cli` npm package, which is OpenCode 2, and an OpenCode 1 install under `/data` is treated as not installed and replaced at startup or from the AI Providers page. OpenCode runs in the worktree as its working directory, with its own per-run server (`--standalone`). The `.devcontainer` OpenCode feature installs the same package.
- **The shipped `Develop` loop's steps say more briefly what to report to the retro, and its retro keeps fixes that concern one repository out of the template.**

### Security

- **A TLS connection through the egress proxy must name the host it asked for.** A client that uses an encrypted server name (ECH) is refused, because the name it shows is its provider's, not the host.
- **OpenCode's Code Mode `execute` tool is denied in every run.** It can run JavaScript with a built-in `fetch`, which would get around the `webfetch` deny of a read-only run.

### Upgrade notes

- **Existing OpenCode chats lose their context once after the upgrade.** The sessions stored by OpenCode 1 cannot be imported into OpenCode 2, so the next message of such a chat starts a new session (a warning is logged).

## [0.31.0] - 2026-12-16

### Added

- **Hovering or selecting a node in the loop editor highlights the lines that enter and leave it and the nodes at their other ends, and dims the rest.**
- **Loop templates can use `{{WorkItem.IssueUrl}}`, `{{WorkItem.IssueNumber}}` and `{{WorkItem.IssueRef}}` for the work item's linked issue.** They render empty when no issue is linked.
- **The Develop loop collects the problems its steps run into for the retro to judge.**
- **A Set Variable step or an agent can add to a loop variable instead of replacing it.**
- **Loop variables and answers to a run have no length limit.**
- **A chat setting, off by default, lets a chat merge and comment on a work item whose own permission says Ask, without a request.**
- **The chat override of work item permissions can be set on the New chat form, and is an Off / Allow switch under Manage runs.**
- **The Preview tab lets you pick which preview profile to start when a repository defines more than one.**
- **A `storybook` preview profile that serves the frontend's components on their own, and a `storybook` check that runs their stories in a real browser.**
- **Link a work item to an issue on its repository's provider, so agents can read it and comment on it.**
- **What an AI may do is a permission, Off, Ask or Allow, instead of the `AutoMerge` and `HIL` tags, a chat's control level and a grant's scope.** Work items carry five (Open PR, Merge PR, Comment on PR, Comment on issue, Create follow-up work items); chats, chat schedules and grants carry three (Create new work items, Edit work items, Manage runs) and a scope of own, selected or all items.
- **Set permissions in one Permissions panel for work items, repositories, chats, schedules and shared grants.**
- **Everything an AI asks you for is one request that you approve or reject, and the AI is told what you decided.**
- **A Needs you page lists every request and every run waiting for you, with a count in the header and a browser notification for each new one.**
- **An AI is told its permissions at the start of every turn, can read them with `get_permissions`, and is offered only the tools its permissions allow.**
- **Merging by hand refuses a draft, red, conflicted or change-requested pull request and says why.**
- **Edit a pull request's title and description before you approve opening it.**
- **An AI can withdraw a request it made.**

### Changed

- **The shipped `Develop` loop's prompts are shorter and no longer repeat the pull request activity.**
- **The Needs you badge and request list fetch far less, so the app sends fewer requests while items change.**
- **With Merge on Allow, ILD merges the pull request itself and never turns on the provider's auto-merge; nothing merges while ILD is down.** The pull request details say why it has not merged yet, such as no CI or a required review. A merge the provider refuses is not tried again on that commit, shows the provider's reason, and is tried once more after a new commit.
- **The shipped `Develop` loop makes sure the developer saved its summary, sends a plan too long to save back to the planner, lets you ask for the pull request description to be written again, and is laid out in two lanes.** An install whose `Develop` loop was changed keeps its own.
- **A work item's Open PR permission set to Ask stops the run before it opens the pull request, so the `Develop` loop no longer needs a `HIL` step.**
- **A request card leads with the work item's number and title (or the new item, variable or template) and shows its type as a small label, and the board column for items waiting on you is called "Waiting for you".**
- **On a phone, Approve and Reject are at least 44 px high, and a shared access's texts take the full width with its buttons below; the permission texts read on their own, the chat list marks only chats with other than the default permissions, and the permission help text is easier to read.**

### Fixed

- **ILD no longer merges a pull request whose rejection or failed check comes after many earlier reviews or checks, or could not be read.**
- **Approving an AI's response to a waiting run sends the response instead of approving the step.**
- **A request card on an item's Action tab names the work item when the request is for another one.**
- **Resume after a missing sign-in runs the step that stopped, instead of continuing an earlier step's conversation.**
- **A chat with a work item open still answers when the WorkItem server does not.**
- **On Forgejo, ILD waits for the required approvals before it merges, instead of trying too early and giving up.**
- **A chat or an AI step on a provider that is not signed in ends at once and says to sign in, instead of showing "Thinking" for minutes and ending with a misleading 502.**
- **A chat shows "Provider error, retrying (3 of 10)" while Claude Code waits to retry a temporary provider fault.**
- **Open in VS Code attaches to the container when VS Code uses Podman.**
- **Requests from chats, grants and other runs, such as Control a run, sit in the Action thread where they were asked, not at the bottom.**
- **A timeout reaching the WorkItem server while you approve a request of any kind leaves it pending so you can decide again, instead of marking it stale.**
- **Rejecting a leftover request to open a pull request no longer answers a different question the run is waiting on.**
- **Needs you no longer shows an old refusal after a later decision went through, and still lists a run waiting for a person while a merge request for its item is pending.**
- **A failed save in an item's Permissions panel keeps its message.**
- **A permission change in a chat is no longer lost when you change another chat's while both are saving, and a failed save shows the saved value and its message, also after you opened another chat on the Chat page.**
- **Approving a create request again after a timeout no longer creates a second work item.**
- **An edit request is no longer counted as applied because someone else made the same change.**
- **Approving a create request while the linked issue's provider is down keeps it pending, and approving again after a timeout finishes it with its dependencies.**
- **Switching Comment on PR to Allow sends only the comments that switch held, not those an AI had to ask you about anyway.**
- **A run whose Open PR asks always has a request for you to approve, however many requests its item has waiting.**
- **The needs-you mark in the chat list updates when a request is made or decided.**
- **An AI can have at most 20 create requests waiting, an answer meant for an earlier run is refused, and a request you approved is no longer shown as stale a moment later.**
- **An edit request approved again after a proxy's gateway error finishes the edit, and the board shows it.**
- **An AI can withdraw a pull-request comment it queued even when its Manage runs is Off.**
- **An answer you approve is recorded as yours, not the run's.**
- **A pending merge request no longer goes stale when the provider leaves the pull request's head out of its answer.**

### Upgrade notes

- **Existing chats, grants, schedules, pending proposals and `AutoMerge` and `HIL` tags are carried over to the new permissions and requests.**
- **Edit is no longer a work item setting, and a run can be set to ask before it creates follow-up work items.**
- **Manage runs joins control, answer and acting for chats, schedules and grants, and takes the strictest of the three old values.**
- **A chat or grant that could change global variables or loop templates directly now asks you every time.**
- **Upgrading from a release, an existing chat, schedule or grant with scope selected or all asks before it edits a work item; set its Edit to Allow to let it edit those items at once.**
- **Update the WorkItem Server before ILD: an older one ignores the key that keeps a create request approved twice from making two work items.**
- **Auto-merge an earlier version turned on at the provider is cancelled once, and you are told if the provider keeps refusing.**
- **Going back to an earlier version is not supported once items hold the new permissions block.**
- **An old Control grant or chat now asks before it merges unless the work item's Merge is Allow, and the `AutoMerge` and `HIL` tags grant nothing on new items.**
- **An unmodified `Develop` loop is updated to the one that no longer asks twice; if you changed yours, delete its "HIL?" and "Approve PR" steps yourself, or a work item with Open PR set to Ask is asked twice.**

## [0.30.0] - 2026-12-12

### Security

- **Updated .NET to 10.0.16 and the image's Node to 26.15.0, which fix security issues in each.**

### Added

- **Work items in different repositories can share a branch name.**
- **A chat following a work item hears when CI on its pull request finishes.**
- **Preview image attachments before downloading them.**
- **Agents run your test suites through ILD, and a suite whose files have not changed returns its last result instead of running again.**
- **A Check node runs a repository's checks inside a loop and warns about flaky tests and changed check definitions before merge.**
- **A test command an agent types itself, such as `dotnet test`, returns the same stored result when the repository lists it as an alias of a check.**
- **Check summaries show how many tests ran, and the Runs tab counts test runs and requests separately.**
- **The Action tab shows each test run as a card with its progress and result, which opens to the failed tests and the log.**

### Changed

- **A proposed loop template change is saved with Approve and save, no longer a second Save beside the Loop Editor's own.**
- **The example Develop loop lets the planner answer agents' questions it can settle before asking you, and retries a step whose agent crashed.**

### Fixed

- **Open chat settings lie over the conversation instead of squeezing it, and close with Escape or a click outside.**
- **A run that continues an existing branch sees the whole branch as its change, not only its own commits.**

## [0.29.1] - 2026-12-10

### Fixed

- **Chats and runs start again when the toolchain store is on NFS.**

## [0.29.0] - 2026-12-09

### Upgrade notes

- **Rebuild or pull the runner image along with ILD.** This version needs the new image for time zones, the .NET SDK and credential provider, and the toolchain store.
- **If several ILDs share one toolchain store, upgrade them all to this version before pruning is on.** Until they are, set `ILD_RUN_TOOLCHAINS_UNUSED_DAYS=off` on each.

### Added

- **A run agent can show you an image.**
- **Agents can search a failing CI log for the error.**

### Changed

- **Run toolchains follow newer versions within their range, and the store clears out what is unused.**

### Fixed

- **A running card no longer gets stuck on a step its run has already left.**
- **The Rights description in New access no longer squeezes into a one-word column.**
- **A run that needs a new .NET SDK starts again.**
- **A new credential provider in the runner image now reaches .NET toolchains already installed.**
- **Time-zone lookups work in runs.**

## [0.28.0] - 2026-12-08

### Added

- **Give a chat control of your work.** Pick how much a chat may control when you start it or later from its settings, and the history shows what it did by name.
- **A chat can follow a work item.** A followed item wakes the chat with a turn when something happens to it.
- **Stop a chat from creating work items.** Untick **Allow creating work items** when starting a chat or in its settings, at any control level.
- **An outside AI session can be given control of work.**
- **Browse repositories from a regular chat.** Tick **Repositories** when starting a chat to let it clone and read your repos.
- **Bring back a lost run pod without messaging the AI.** Files, Preview and Container offer a **Restore pod** button when the pod is gone.

### Security

- **Updated a WebSocket dependency to fix a denial of service.**

### Fixed

- **The Container tab now shows live CPU, memory, network and disk on Podman and Kubernetes.**
- **Starting a preview in a run whose pod is gone now says so instead of staying on starting.**
- **The Files tab and work item dialog make far fewer requests while a run advances.**
- **The diff range list on a work item's Files tab now scrolls instead of squashing when there are many commits.**

### Changed

- **A run reaches the AI step limit unless a person answers.** A chat or an outside AI answering no longer refills the count of AI steps, and the stop is the operator's to continue.
- **ILD no longer ships any allow list.** Use **Add allowed hosts from the log** to build one; entries seeded by earlier versions stay.

## [0.27.0] - 2026-11-25

### Added

- **Run agents on Google Antigravity (`agy`).** Sign in with a Gemini API key or a Google account.
- **A run record shows every turn a visit took, with the model.**
- **Preview tools work for an agent in a loop run without being told the work item id.** A `{{WorkItem.Id}}` placeholder is also available in prompts.
- **A work item can continue a branch that already exists on origin.** Tick **Continue an existing branch** beside the branch name.
- **An outside AI with control of work can reorder work items.**
- **Run pods can be kept off chosen nodes.**

### Changed

- **The .NET libraries and the bundled Node and npm are updated to security releases.**
- **The Action tab no longer jumps or flickers while a run updates.**
- **A run now parks on a node that finishes with no outgoing edge for its result, instead of completing and moving the item to Done.**
- **A node no longer waits for processes the agent left running,** only for background work it registered, which is now listed on the node.
- **Starting one preview service now shows the preview as starting, and Stop ends it.**

### Fixed

- **The file viewer and editor no longer follow a link planted in a container or Kubernetes run's worktree out of it.**
- **An empty answer to a human-input request is accepted and resumes the run,** and an AI prompt that renders empty on a resumed session is sent as "(no answer given)".
- **A run whose pod was lost gets it back with its work when its node is retried,** and its work item still opens meanwhile.
- **A Claude Code or Codex turn that exits cleanly but gives no usable answer still keeps its session,** so the node can be resumed.

## [0.26.0] - 2026-11-15

### Added

- **Give a shared AI control of the work.** A new access level lets an outside AI start work items and answer their human-feedback questions, so it can take an item from Backlog to done without you.
- **Chats can now suggest the answer to a work item waiting at a PR node.** The suggestion is approved or rejected in the Action tab, as for a Human node.
- **Renew a shared AI access with a new token.** An expired, revoked or live access keeps its name and the work items it created.
- **The work item Terminal tab is now a Container tab.** It keeps the terminal and the VS Code button and adds live CPU, memory, network and disk use against the container's limits.
- **The work item Overview now lets you approve or reject proposed edits.** Each pending proposal shows its diff, who proposed it and when, a banner counts what awaits you, and decided or stale ones sit in a collapsed history.

### Changed

- **Global Variables moved from the main menu to Settings → Global variables.** The pending-suggestions count now shows on Settings and on its Global variables section, and the old `/global-variables` address redirects.

### Fixed

- **A run killed for running out of memory says so, and you can Retry or Resume it.** A work item's card also no longer shows in two board columns at once.

## [0.25.1] - 2026-11-14

### Fixed

- **A node no longer shows "Waiting for ILD" when the agent left nothing running.**

## [0.25.0] - 2026-11-14

### Added

- **When an agent ends its turn with a process still running, the node shows "Waiting for ILD" and ILD wakes the agent when it finishes.**
- **Share temporary access with an AI.** Settings → Share access with an AI gives an AI session outside ILD a link and token to use ILD's agent API and MCP until it expires or you revoke it.
- **Ask a chat about a running work item's code.** A chat can list the changed files, read the diff including uncommitted changes, read a file, search and see the commits, read-only.
- **A slow first preview start is no longer reported as a failure.** A preview service now has 300 seconds to become healthy by default, and `healthTimeoutSeconds` sets it per service.
- **Preview services start one at a time and the work item dot follows them live.** Starting a service starts the ones it needs first, and the dot is green only while every service is up.

### Fixed

- **A provider with a base URL and no API key now reaches its model.**

## [0.24.0] - 2026-11-13

### Security

- **BREAKING — a repository clone URL can no longer carry a credential.** Put the token in the remote provider's API key.
- **An agent can no longer act as another run or chat, or reach another run's work item.**
- **Runs can no longer reach ILD's database, the WorkItem Server, the Kubernetes API, or private, link-local and cloud metadata addresses**, unless you switch that protection off in Settings → Network or declare a forward.
- **A run can no longer reach another run over the network.**
- **A run's model calls follow the network mode and lists, and appear in the Network Log as "via model gateway".**
- **Repeated sign-in attempts are slowed down per caller.** Behind a reverse proxy, name it in `ILD_TRUSTED_PROXIES`.
- **A git host's webhook needs no ILD token.** Remove any `?access_token=` from the webhook URL in the git host's settings.
- **The settings list no longer returns the WorkItem Server API key.**
- **A run can no longer exhaust ILD's memory, disk or egress proxy with huge output, huge files or many connections.**
- **A repository can no longer hang ILD or exhaust its memory through a linked, special or oversized config or version file.**
- **A `{{WorkTree.File:...}}` placeholder reads only files inside the worktree.**
- **A preview's health check only reaches the service's own address and never follows a redirect.**
- **A preview service name can no longer name a file outside the preview's log folder.**

### Added

- **Every loop run, chat and provider sign-in runs in a container of its own, or in a pod when ILD runs in Kubernetes**, apart from ILD, its database and its secrets.
- **A run gets the toolchains its repository needs and the coding agents ILD has installed, at the versions Settings shows.**
- **A work item and a chat show "Preparing container" while their container or pod is being made**, and a new chat takes messages meanwhile.
- **The shared chat container or pod is removed after 30 idle minutes** (`ILD_CHAT_IDLE_TIMEOUT_MINUTES`, `0` to keep it).
- **Settings → Network lists ILD's protected destinations and the address ranges each covers.**
- **Toolchain installers have their own Installers scope in Settings → Network.**
- **Forwards answer on their real host name and port inside a run's container**, so TLS host name verification works.
- **Open in VS Code on a work item's Terminal tab opens the run's worktree in VS Code, attached to its Docker or Podman container.**
- **`ILD_CONTAINER_SOCKET_GRANT=1` lets ILD use a socket of the host's root group**, such as rootful Podman's on Linux.
- **On Kubernetes, Settings warns when the run namespace has no default-deny NetworkPolicy.**
- **A failed or interrupted AI step can be resumed, not only retried.** Resume continues the agent's earlier session where it left off; Retry starts the step over.

### Changed

- **BREAKING — Docker Compose now needs your container engine's socket.** Set `ILD_CONTAINER_SOCKET_HOST` in `.env` before you upgrade.
- **BREAKING — `ILD_API_URL` must name ILD by a host name that is not localhost**, such as the compose service; ILD does not start otherwise.
- **BREAKING — on Kubernetes, ILD runs every loop run and chat in a pod.** Set up the RBAC and the shared tools claim from the deployment guide before you upgrade.
- **BREAKING — chats and runs made before the upgrade can no longer be run again.** Reading and deleting them still work.
- **BREAKING — coding agents no longer hold your Claude, Codex, Copilot or API credentials.** Open each Claude subscription provider's terminal once after upgrading.
- **ILD and the WorkItem Server run as uid 10001, as documented.**
- **The ILD image is smaller.**
- **The PR node retries a push or pull-request creation that fails because of a temporary forge error before parking.**

### Fixed

- **A Claude Code "5-hour limit" now parks the run until the limit resets, instead of failing the node.**
- **A preview starts again after ILD was stopped abruptly while it ran.**
- **A preview service started on its own shows as running at once**, instead of only after a refresh.
- **An OpenCode reply no longer includes the text of files the agent wrote.**
- **A work item created through the API keeps the AI provider override it was sent.**
- **A work item whose run was cancelled offers Clean up → Done and → Backlog.**
- **The browser and Java tools in a run or chat reach the network through the egress proxy again.**
- **A work item's terminal reaches the network the way its run does.**

### Removed

- **The agent user and its firewall (`AGENT_USER`, `NET_ADMIN`).**
- **The `WITH_NODE`, `WITH_DOTNET_SDK` and `WITH_CHROME` build arguments.**

## [0.23.0] - 2026-11-04

### Added

- **Coding agents update themselves, a day after a release by default, and an Installed agents menu on AI Providers rolls one back to its previous version or updates it by hand.**
- **New installs come with three loops: Develop, Prototype and Q&A.**
- **A work item's Overview shows the branch its runs start from.**
- **Clear analytics from Settings > Storage**, all of it or only what is older than a number of days.
- **Open the chat that changed a work item from its History tab.**
- **Drag the edge of the chat list to widen or narrow it, in the chat bubble and on the Chat page.**
- **A starting preview shows each service come online live, the install step it is on, and any failing service right away.**
- **Edit a network rule or forward in place instead of removing and re-adding it.**
- **A new Off network mode lets agents connect directly to any host and port, without the proxy.**

### Changed

- **Links to other sites and to previews open in a new tab.**
- **The network mode that logged every connection and blocked nothing is now called Monitor.** An existing Off setting becomes Monitor on upgrade.
- **A work item moved to Done goes to the top of the Done column.**

### Security

- **Under the firewall, coding agents outside Off can no longer look up host names themselves; only connections through the proxy resolve.**
- **The .NET libraries are updated to the 10.0.14 security release.**

### Fixed

- **The Merge button on a PR node continues along the edge that matches what happened to the pull request.** A merge fires the merged edge, a conflict or failed checks fire theirs, a loop without that edge continues along the node's success or failure output instead, and any other refusal keeps the node waiting and shows why.
- **Deleting a work item removes its card from the board right away, in every open tab.**
- **A chat no longer looks finished while its next reply is still running.**
- **Files an agent saves into a worktree, such as screenshots, open in the Files tab instead of failing, and a file that still cannot be read says so.**

## [0.22.0] - 2026-10-27

### Changed

- **A coding agent can no longer make ILD run its commands through a git hook or filter.** Everything git does in a repository's clone or worktree now runs as the agent user, and ILD talks to the remote only through its own copy; the first fetch of each repository after upgrading downloads it again, a `pre-push` hook runs before the push without credentials, and Git LFS is not supported.
- **Delete several chats at once: Select in the chat list lets you check the ones to delete, replacing Delete all.**
- **The image ships Node 26.12.1, which no longer includes corepack, so the image has no pnpm.**

### Added

- **An AI can suggest the answer to a work item waiting for human input, as a card in its Action tab that you approve or reject.**
- **A Set Variable node stores text in loop variables without an AI call.**
- **Back up and restore ILD's data from Settings > Storage.** The ILD data and the work item data are separate, passphrase-encrypted files, and a restore works on a new PostgreSQL version.
- **While the scheduler is paused, Start now in a Ready item's dialog starts that one item; the scheduler stays paused.**
- **Exporting a loop can include the global variables it uses, and importing it creates them or shows what differs before overwriting one.**

### Fixed

- **Testing and cloning a repository works when ILD reaches the network through a proxy.**
- **A person answering a run parked at the PR node while the PR heartbeat is checking it no longer leaves the run stuck.**
- **ILD's auto-merge only merges the commit whose CI it checked.** If the branch moves first, it waits for CI on the new commit.
- **Board cards keep their PR status current.** After a push the card shows no PR badge until the forge reports CI for the new commit, then follows it as CI and reviews change.
- **Dragging a card on the Taskboard shows a steady drop line and a move cursor everywhere over a column, gaps and header included.**
- **Claude Code transcripts of finished runs and deleted chats no longer pile up on the agent's disk until it is full.**

## [0.21.0] - 2026-10-23

### Changed

- **A run's worktree, local branch and AI session data are removed as soon as it ends, and the run itself is kept for 14 days by default.** This replaces 0.19.0's default of 0: installs that never changed the retention setting move from 0 to 14 days.
- **The Taskboard shows Work queue and Ready items together in one Work queue column, each card saying why it waits or that it is Ready.**

### Added

- **Start anyway, in the dialog of a Ready item its repository's limit holds back, starts that one item now; the limit stays as it is.**
- **AutoMerge pull requests merge once CI is green even where the provider has no auto-merge; if Ild cannot merge one, it asks you to merge it by hand.**

### Fixed

- **Node tools an agent runs, corepack among them, reach the network through the egress proxy instead of timing out.**

## [0.20.0] - 2026-10-22

### Changed

- **The image ships npm 12.2.0, Node 24.22.1 and Azure Artifacts credential provider 2.0.5; set NPM_VERSION to pick another npm or leave it empty to keep Node's.** npm 12 skips dependencies' install scripts unless a repository approves them with `allowScripts` in its package.json. The repository now pins pnpm 12.15.0, and the image's frontend build uses that packageManager pin instead of the latest pnpm.

### Added

- **A repository can limit how many of its work items run at once; the rest wait in Ready.**

- **Drag work items to reorder the board; Ild starts the top-most Ready item first.**

### Fixed

- **Agent runs and previews hold fewer database connections and leave no build servers running.**

- **A failed Start or Cleanup step can be retried like any other failed step.**

- **Going Back right after starting a chat shows the start form, not the new chat.**

## [0.19.0] - 2026-10-21

### Changed

- **Finished runs are deleted once their work item is Done, by default.** Breaking: a saved retention of 0 used to keep runs forever and now deletes them at the next cleanup after Done, and untouched installs move from 30 days to 0. Runs of a work item that is not Done are no longer deleted at all. To keep runs, pin them with Retain or set a number of days.

### Added

- **Opening a saved AI session shows it a page at a time, with its size and number of events.**

- **The header shows the ILD logo beside the title.**

- **Agents can propose a small loop template change without resending the whole template.**

- **A work item's History tab shows who changed what on it, when and why.**

### Fixed

- **A new ILD release shows up on a normal reload of the page, without a hard refresh.**

- **The first message of a new OpenCode chat no longer fails when its AI provider is named like one of OpenCode's own, such as "OpenCode".**

- **Previews and agents can send one plain-HTTP request after another through the network proxy, as a tool-calling chat with a local model does.**

- **A step that fails with nowhere to go waits for you to retry it instead of ending the run, and runs that already ended this way can be retried too.**

## [0.18.0] - 2026-10-18

### Added

- **A repository can keep its previews' data between runs and work items, with a reset on the repository and a delete on the Storage page.**

- **Agents can propose a change to a loop template, which a person saves, rejects or reviews in the Loop Editor first.**

- **Chats with no new message for a set number of days can be deleted automatically, starred chats excepted; off by default.**

- **Taskboard cards show the name of the repository their work item is on.**

- **Settings has a Storage page showing how much disk ILD uses, and a button that removes the worktrees of Done work items.**

### Fixed

- **AI cost is no longer over-counted for resumed Claude Code sessions, or under-counted for opencode turns of several steps.** Costs recorded before this version may be too high for resumed Claude Code sessions.

- **The AI provider terminal no longer sometimes leaves out the exit code of a CLI that exits at once.**

## [0.17.0] - 2026-10-15

### Added

- **Codex can be added as an AI provider, signed in with ChatGPT from its terminal, with its own custom MCP servers.**

- **A scheduled chat can have ILD clone or update the repositories its schedule allows into its own folder, private ones included, without ever seeing their credentials.**

- **Global variables hold text every loop prompt can use, and a run waits for you when one it needs is missing.**

- **Agents can suggest changes to global variables, which you approve or reject where they were made or on the Global Variables page.**

- **Analytics count what chats cost, scheduled chats and chat titles included, beside the loop templates.**

- **Agents can read loop analytics, any saved loop template version, and a run's path, feedback and review comments.**

- **Chat schedules start a chat on a timer with a set prompt, to run checks that file work items for what they find.**

- **Agents can add and remove dependencies on the work items they created, and propose dependency changes on any other for you to approve.**

- **A Chat tab shows your chats full screen, with the open chat beside the list and a marker on chats that are still working.**

- **An AI provider can pass extra command-line arguments to its agent, such as `--effort high` for Claude Code.**

- **Chats can be renamed, and an opt-in setting gives each new chat a short title that says what it is about.**

- **A searchable list of your chats sits beside the chat, marks unread ones, lets you star favourites, and replaces the Back button.**

### Changed

- **Remote providers and repositories share one page, with each provider's repositories listed in its card.**

- **A chat named from its first message keeps up to 120 characters of it instead of 60.**

- **Pi 1.0 is supported, and Pi now reaches ILD's tools through its own MCP support.**

- **The separate Loop Runs and run pages are gone; a work item's Runs tab shows and manages everything about its runs.**

- **The Action tab shows the latest run's conversation, and earlier runs' conversations are in Runs.** Conversations from before this release do not carry over.

- **A finished run can no longer be retried from one of its steps; start a new run instead.**

- **Back up both databases before upgrading; this release cannot be rolled back.**

### Fixed

- **Several coding agents can be updated at once, and each shows it is updating until its own update finishes.**

- **An open work item catches up after the device sleeps or goes offline, and feedback sent after the run has moved on says it was not delivered.**

- **Finished runs refuse late conversation replies, and failed escalations no longer appear to have succeeded.**

- **Answering a run that is no longer waiting shows an error instead of leaving the work item stuck.**

## [0.16.0] - 2026-10-04

### Added

- **The Files tab can show the changes of chosen commits, or only the uncommitted ones, instead of the whole branch.**

- **Runs and previews can restore packages from private Azure Artifacts npm and NuGet feeds.** NuGet feeds need an image with a .NET SDK 9.0.200 or later.

- **The chat button and your past chats show a red dot when a reply is waiting that you have not read.**

- **An eye beside each output of a Human or pull request node hides it from the person answering the run; a pull request node's reserved outputs start hidden.**

- **A shield beside each output of a Human or pull request node makes the run ask for confirmation before that answer is taken.**

- **A colour square beside each output of a Human or pull request node sets the colour of its button in the run.**

- **A Default toggle beside each output of a Human or pull request node lets Enter in the feedback box take that answer, for people who turn on Submit default on Enter in Settings.**

- **The file viewer has a Download button that saves the open file as it is on disk.**

- **A pushed branch's name on a work item's Overview opens the branch on its forge.**

### Changed

- **AI and Condition node settings no longer list outputs: they come from the match rules, cases and default.**

- **Node settings show the node's type and icon as their title.**

- **Exported loops use a new file format; older exports still import.**

- **WorkItem Server settings have moved from the top bar to their own page under Settings.**

- **An agent answering the same review comment again replaces its earlier pending answer, and can take back what it queued for the pull request before it is sent.**

### Removed

- **The pull request node's unused comment template setting.**

### Fixed

- **Clicking a dependency on a work item now opens that work item instead of the taskboard.**

- **A loop's proposed edit to another work item is now approved or rejected from the work item whose loop asked for it, and the edited item lists its pending proposals on its Overview.**

- **Every work item is on the taskboard again, new ones appear at the top of their column, and search and filters find items however old.**

- **Changing a work item's repository now saves, and takes effect from its next run while a run already under way stays where it started.**

- **A card moved into a taskboard column no longer hides behind Load more when the column holds less than a page.**

## [0.15.0] - 2026-09-26

### Added

- **Agents can propose edits to any work item, and a proposed edit is applied only when you approve it.**

- **Repositories and remote providers have a Test button that tells you whether the server can't be reached, the API key is missing or wrong, or something else is failing.**

### Changed

- **Cmd nodes now run as the agent user and can no longer read ILD's own secrets.** A command that relied on ILD's environment or on files only ILD can read must now be given its own configuration.

- **AI nodes now pick their provider by tag instead of by a provider selector.** Nodes that previously named a specific provider now run on the default provider until you give them a tag.

- **AI nodes no longer have their own adapter settings.** They never took effect; set them on the AI provider instead.

- **A work item's AI provider override now applies even when no default provider is configured.**

- **Opening a work item now shows its Action tab while it is running, waiting on you or waiting on ILD, and its Overview tab otherwise.**

## [0.14.0] - 2026-09-24

### Changed

- **The work item's Action tab is now one conversation: your and the AI's messages in order, each showing the variables it set, followed by the live run and the pull request.**

### Fixed

- **Status changes and scheduler setting changes are picked up immediately, instead of occasionally waiting for the next poll.**

## [0.13.0] - 2026-09-23

### Added

- **A file's diff in the Files tab now shows line numbers for both the original and the changed file.**

- **GitHub Copilot and Pi agents now get every ILD tool, and a Copilot provider can add its own MCP servers.**

- **An agent can now open the files attached to its work item — a screenshot arrives as a picture it can see.**

- **A Claude Code or GitHub Copilot provider can now pick its model, so one provider runs Opus and another Sonnet. Leave it blank to keep the CLI's own default.**

- **You can now attach images and files to a work item when you create or edit it, and download or remove them from the work item.**

- **A loop now answers the review comments on its pull request by itself, and you can read each answer and drop any of it before it is sent.**

### Changed

- **A round only comments on its pull request when it has something to say, instead of posting a notice every time it passes the PR node.**

- **The form for adding a forward now labels each box, so it is clear which is the name, which is the destination, and which port a client connects to on `127.0.0.1`.**

### Fixed

- **A chat that is working always offers a stop button — including right after you interrupt it with another message, and when you reopen a chat that is still replying.**

- **Shell commands the built-in AI provider runs no longer get ILD's own environment, nor its privileges when agent isolation is on, as it is by default in the container image.**

## [0.12.0] - 2026-09-06

### Added

- **A preview can now reach a database, or anything else outside the container, through a named forward you declare in Settings.**

## [0.11.0] - 2026-09-05

### Added

- **The live view now shows what each tool call is doing.**

- **Clean up a finished run to free the branch it is holding, without losing the run or its history.**

- **Limit which hosts the coding agent may reach, from Settings: a whitelist, a blacklist, and a live log of everywhere it went.**

- **Settings is four linkable pages behind a side menu — Ild, User, Network and Logging — and Logging now shows the backend's own log as it is written.**

- **Run work items against Azure DevOps repositories, the same way you already can against GitHub and Forgejo ones.**

- **Let ILD retry a run the AI provider throttled, instead of waiting for you to resume it, once you turn it on in Settings.**

- **Coding agents that honour the do-not-track convention no longer send usage telemetry home.**

- **The agent traffic log now forgets old destinations instead of growing forever; set how long it keeps them in Settings.**

### Changed

- **A loop that has run the AI too long on its own stops and asks whether to carry on, rather than failing.** How many steps it takes to get there is yours to set, and anything you say to the run starts the count again.

### Fixed

- **Blacklisting a host now also cuts off a connection to it that had only just opened.**

- **The coding agent bell only counts agents you have installed, so a fresh install no longer looks like a pile of pending updates.**

- **Cancelling or timing out a run now stops the command a Cmd node was running, instead of leaving it going.**

- **A Cmd node runs its command exactly as written, including backslashes and quotes.**

- **Make the MCP example work when pasted as-is.**

### Security

- **BREAKING — the database passwords and a session-token secret are yours to set now, and the stack will not start until you do.** Put your own values in `.env` for `POSTGRES_PASSWORD`, `ILD_DB_PASSWORD`, `WORKITEM_DB_PASSWORD` and `ILD_SESSION_TOKEN_PEPPER`. A stack that is already running needs those passwords changed inside its database as well, or its `postgres-data` volume deleted and everything in it lost, and every device is signed out once.

- **BREAKING — PostgreSQL is no longer published on port `5432`.** Both services reach it inside the compose network, and nothing outside needed it. If you point a database client at it from the host, uncomment the `ports` line on the `postgres` service in `docker-compose.yml`.

- **A Cmd node's command no longer inherits the orchestrator's privileges.**

- **Another signed-in user can no longer read your chats as they arrive.**

## [0.10.0] - 2026-08-22

### Added

- **Files in a work item are syntax coloured, and a Markdown file can be read as a rendered document — as can an SVG, shown as the picture it draws.**

- **Edit a text file in a work item while it waits on you, and save it — or cancel and keep what was there.**

### Fixed

- **A pull request hands the next node the reason it moved on, instead of nothing at all.** An agent sent to fix red CI can read the failing check's log rather than working from the summary.

- **The main menu and the work item dialog's tabs scroll sideways on a narrow screen, so the last of them are reachable.**

## [0.9.0] - 2026-08-07

### Added

- **Stay signed in on every device at once.** Logging in on your phone no longer signs your desktop out, **Settings** lists the devices you are signed in on and signs any of them out, and a sign-in you stop using eventually lapses on its own.

- **A throttled AI node parks the run instead of failing it.** When the provider cuts the agent off, the run waits in Human Feedback showing what the provider said, and **Resume** picks the same conversation back up once the limit lifts.

- **Start a work item from a branch other than the default.** A **Base branch** field sets the branch an item's runs start from and open their pull requests against; a branch that is missing fails the run rather than quietly falling back.

- **The repository's custom `.env` is shown to you when you open it, instead of a row of dots.** Editing it is an edit rather than a retype, clearing the field removes the stored value, and coding agents are still refused the plaintext.

- **Name a work item's branch yourself.** A **Branch name** field makes every run of that item use the name you give it instead of a generated one, and a run whose branch is already in use parks for you rather than starting on top of existing work.

### Changed

- **A coding agent reaching for something meant for you is refused rather than crashing the request.**

- **When an ILD tool fails, the agent is told why instead of only that something went wrong.**

- **The repository's preview `.env` now overrides a service's own `env`, instead of losing to it.**

### Fixed

- **The ILD tools work inside a worktree preview of ILD itself, where they were calling the wrong instance.**

- **arm64 images are built on native arm64 runners instead of under QEMU emulation.**

## [0.8.0] - 2026-08-02

### Added

- **Update example loop templates.** Refreshes the Q&A example and adds the DevTeam template to the example templates.

- **ILD has a favicon.** The tab, the bookmark and the pinned window now carry its flame mark, where before they carried the browser's blank default — the page pointed at an icon file that was never shipped.

- **The Files tab draws image files instead of dead-ending on "Binary file — preview not available."** PNG, JPEG, GIF, WebP, BMP, ICO and AVIF render in the viewer, scaled to fit; anything larger than 4 MiB still shows the binary message. SVG keeps rendering as source, because drawing untrusted markup would bring any script in it along.

- **An AI node's session name can now interpolate a loop variable, giving one session per iteration instead of one per loop.** Write `{{Var.current_ticket}}` into the name and each distinct value gets its own session, resumed whenever that value recurs. Only `{{Var.*}}` is accepted; an unset or empty variable fails the node rather than silently collapsing every iteration into one conversation.

## [0.7.0] - 2026-08-01

### Added

- **A stop no longer costs a run its in-flight step.** ILD had no SIGTERM handling at all, so `docker compose stop`, a Kubernetes rollout or a GitOps image bump killed the whole process tree with the agent CLIs mid-step — leaving the run row `Running`, its node `Running`, and no session snapshot (the adapter only writes one on a clean exit), so the next start re-drove that node cold and repeated minutes of agent work in a worktree that already held the half-finished result. A stop is now treated as a halt ILD inflicted on itself rather than as a crash. When the host announces it is stopping, one flag is raised that every component reads at the same moment — `ApplicationStopping` fires once, before any hosted service stops, which the components' own stopping tokens do not — and from that instant no new run driver launches and no new work item is claimed, while heartbeats keep running so live runs hold the claims they already have. The drain then parks each run it is driving on an **AI** node exactly the way the Halt button does — `WaitingHuman`, halted, keeping `CurrentNodeId` and the captured agent session — but stamped as a shutdown halt, with no "human input needed" reason and **no work-item transition at all**: leaving the item `Running` on the server is what lets the next start recognise the run as still ours. A run on a Cmd or Condition node is cancelled and left `Running` for ordinary crash recovery, because that step is cheap to redo and not worth a park somebody may have to clear. The drain then waits for the driving loops to unwind, and the wait is the feature rather than a courtesy: the park is written before the agent process is killed, but the interrupted-node bookkeeping happens as the loop unwinds, so a process that exited first would leave precisely the half-written state this removes. On the next start those runs resume automatically through the halt path against the same agent session with `"Continue where you left off."`, honouring each run's `RecoveryPolicy` — `Cancel` and `NeedsReview` are an operator's statement about restarts, and a tidy restart is still a restart — and its worktree health. Three paths look for them, because one is not enough: startup recovery, the remote work-item startup reconciler (the live path when `ILD_WORKITEM_SERVER_URL` is set), and the stuck-run watchdog as a backstop, since startup reconciliation is skipped wholesale when the work-item server is unreachable — exactly what happens when one deploy rolls both containers — and swallows its own failures, so without it the tidiest possible shutdown could park a run forever. A halt a **human** pressed is never auto-resumed by any of the three: the halt now records _why_ it happened rather than the resume paths guessing from a row shape the two share, and the reason is null for every row written before this, so those read as human halts and are left alone. The drain's budget is `ILD_SHUTDOWN_DRAIN_SECONDS` (default 20s, falling back to the default for anything malformed or non-positive — `0` would silently restore the hard kill), and the host's own shutdown timeout is derived from it at drain + 5s so the host cannot abandon the unwinding it just asked for. One budget lives outside ILD: compose defaults `stop_grace_period` to 10s, which is _shorter_ than the drain, so `docker-compose.yml` now sets 30s on the `ild` service; Kubernetes' 30s pod default already fits. See [ADR-0017](docs/adr/0017-shutdown-halts-the-in-flight-ai-node.md) for why the in-flight node is halted rather than allowed to finish, [Configuration](docs/configuration.md#graceful-shutdown) for the sequence and resume rules, and [Deployment](docs/deployment.md#shutdown-and-run-draining) for the grace-period requirement.

- **Stop a chat reply mid-flight.** The chat bubble shows a red stop square to the left of **Send** for exactly as long as a turn is in progress, cancelling it over the new `POST /api/v1/chat/{id}/interrupt`. The cancel primitive already existed — it was reachable only by sending another message or deleting the chat, so there was no way to just make the agent stop. The endpoint checks ownership before cancelling, exactly as the per-chat delete does, and the button does not clear the busy state itself: the server persists the partial reply and announces it, so an interrupted turn ends through the same hub events as one that finished on its own and the transcript keeps what the agent had produced (flagged `interrupted`). A stop that loses the race to the turn finishing is a no-op rather than an error.

### Changed

- **The loop authoring guide a chat agent is given in the Loop Editor now covers the rules that make a hand-written loop fail.** It described the document shape and little else, so an agent could compose a well-formed loop that the save rejected outright, or one that saved and then ran wrong. The save-time rules are now stated: an edge whose `sourceNodeId` or `targetNodeId` names no node in the same document is dropped **silently**, with no error and no validation failure, so a structural edit has to be read back and checked; every node must be reachable from `Start` or the whole save is rejected, which is the rule a hand-written document fails most often; an AI node's `matchRules` and its Custom edges must correspond both ways; and `useSession` requires a non-empty `sessionPlaceholder`, so a fork-only configuration is refused. Field semantics come with them — `toolAllowlist` has exactly four keys (`read`, `write`, `execute`, `ild`), honoured only by the opencode/pi/claude-code providers, and an empty, omitted or fully-filtered list means the **provider defaults** rather than "no tools", which the field cannot express at all; an unset or non-GUID `aiProviderId` falls back to the default provider, while a GUID that no longer exists fails the run outright, and there is no endpoint an agent can list providers from. Routing is now described against what it actually matches: AI `matchRules` take the **last** match against the entire node output, Condition cases the **first** against that case's own rendered subject, both case-insensitively and with neither `Multiline` nor `Singleline` set — so `^` and `$` bind to the whole string rather than to a line, which is why the form to recommend is `(?m)^TO_REVIEW$` and why a bare `^TO_REVIEW$` never matches an agent that explains itself before the verdict. Only AI `matchRules` are probed at save for zero-width and catastrophically slow patterns; a zero-width Condition case compiles, saves cleanly and then matches everything, and as the first case it wins forever, so no later case or `defaultEdge` is ever reached. Four authoring practices are added, the headline one being that an AI node re-renders and re-sends `config.prompt` on **every** visit, so the brief belongs in an upstream Prompt node rather than inlined where each pass around the loop pays for it again. Nothing about loop execution or the document format changes — this is only what the agent is told about them, and it is the same constant the new `get_loop_authoring_guide` tool below serves. See [ADR-0011](docs/adr/0011-context-aware-chat.md).

### Fixed

- **A preview start that fails partway no longer leaves the services it already launched running, and a service is no longer started while a service it references is down.** Both are the "every surface says healthy while the link between two services is dead" failure, reported as a `${PORT:alias}` cross-reference resolving to the previous run's port: this repository's own profile has `api` reach the WorkItem Server at `http://127.0.0.1:${PORT:workitem-server}`, and an `api` was seen polling a port from an earlier run for its whole lifetime — no scheduling, no claiming, no runs, and nothing wrong in `get_preview`. Resolution itself turned out to be sound; a whole-profile restart re-wires every cross-reference to the new run's ports, ephemeral ones included, and there are now regression tests that force a different port on the second start rather than hoping for one. What produced a process outliving its ports was the **start path**: the runtime a preview's services belong to was published only after the last health probe passed, so a failure anywhere before that — one unlaunchable service, a health check that never came good, a cancelled start — left every service launched ahead of it running and unreachable to every stop path there is. Those orphans kept the ports and the `${PORT:alias}` values that attempt had baked into them, held those ports against the next start, and went on appending to the same per-service log, where their output is indistinguishable from the current run's. A failed start now stops what it started, so a preview is either up or gone. The second half is the case no teardown can reach: starting **one** service whose `${PORT:alias}` names a service that is not running. Every alias in the profile is allocated up front — that is what makes per-service starts wire together at all — so the reference resolves to a real number nothing is listening on, and the service then reports healthy because its health check only asks about itself. That start is now refused, naming both services and which to start first, rather than succeeding into a broken link. A service restarted on its own still keeps its alias's existing allocation, which is what keeps a still-running referrer correct, and `suggestedPort` still pins a port across restarts for a stable URL — it is no longer the thing standing between a profile and a working cross-reference. See [Configuration](docs/configuration.md#ports-across-restarts).

- **A chat held on the Loop Editor page no longer pays for the loop authoring guide on every turn.** The Chat Context preamble — the ~7.7k-char guide included — was prepended to every user message, and a chat turn resumes the provider's agent session rather than replaying ILD's own transcript, so each turn left another verbatim copy in a history the earlier copies had never left. Ten turns meant ten copies; because an input context is re-read on every turn, the cost was quadratic in the turn count rather than linear, and on a measured ten-turn conversation ~90% of what the agent had been sent was duplicated preamble. The preamble is now split by what actually changes. The **per-turn** half is unchanged and still arrives every turn, because it is state: the open work item id, the active run's worktree path and its directory grant, and whether a Loop Editor is open at all. The **constant** half — the loop-editor brief and the authoring guide — is now a **Session Briefing**: delivered once into the agent session that will hold it, recorded against that session rather than as a "sent it once" flag, so a session that is rebound or forked is briefed afresh instead of silently going without; the re-brief lands on the turn after the rebind, since which session a turn binds is only known once the CLI reports it, and a turn that never reached an agent at all does not count as having briefed one. The guide is the only briefing today, but the mechanism is not specific to it, and a per-turn size budget in the tests fails the build if the next constant block is inlined into the preamble instead. Sending it once would be a poor trade on its own — guidance that far back in a long conversation is guidance the model may stop attending to — so the guide is also **pullable** now, by a new `get_loop_authoring_guide` tool (`ild_get_loop_authoring_guide` on the Pi surface, `GET /api/v1/agent/loop-authoring-guide`) that serves the same constant the chat pushes, and the thin per-turn pointer names it. That is what ADR-0011 already said this context should do — heavy content pulled on demand, only a thin pointer pushed — and the guide was the one thing still being pushed. The split does not alter the guide's content (which changed on its own account — see Changed above), and no configuration changes. See [ADR-0011](docs/adr/0011-context-aware-chat.md).

- **Placeholders no longer vanish from chat messages or from anything a prompt quotes.** Template rendering used to sit in the CLI adapter base, below every agent launch, so it ran on two things that are not templates. A chat turn was rendered against an empty run context: the Chat Context preamble teaches the placeholder grammar by quoting it, and a human asking about that grammar had their own question rewritten, so both the guide and the question reached the agent full of holes — and an agent that believes an emptied token can write that emptiness back into a live loop through the loop-edit tools. An AI node's prompt, meanwhile, was rendered twice: once by the node executor with the full run context, then again by the adapter with a weaker one, so a placeholder quoted inside substituted content — a work item description saying which loop variable to write, a variable value, a previous node's output, an earlier agent's explanation of the syntax — was eaten on the second pass. Rendering now belongs to the node executors alone, which is where the run context lives: **each template field is expanded exactly once, by the node that owns it; text a placeholder pulls in is never scanned again; the adapter layer passes the prompt through byte-for-byte.** The eight templated fields (the AI, Prompt, Human and PR prompts, the PR description and comment templates, and the Condition output and case subjects) expand exactly as before, and the placeholder syntax is unchanged. Two behaviour changes fall out of it: a chat message naming a file with a worktree-file placeholder is no longer replaced with that file's contents (an undocumented side channel — the agent already has the scratch directory as its cwd), and a steering note typed at halt→resume now reaches the agent verbatim, like any other message a human writes. See [ADR-0011](docs/adr/0011-context-aware-chat.md).

- **A preview no longer fails to build in a worktree the coding agent has already built in.** `error MSB3021: … Access to the path '…/bin/Debug/net10.0/…' is denied` and `error MSB3374: The last access/last write time on file … cannot be set` came from two users building in one tree: a file created `0755` by one clamps the inherited `g:ild-agents:rwx` ACL to an effective `r-x` for the other, and setting an explicit mtime through `utimensat` requires being the file's **owner**, which no mode or ACL scheme can grant. Any toolchain that rewrites an existing output tree can hit this; .NET just names it precisely. Running the preview as the same user the agent builds under removes the class of failure rather than working around it — a per-uid MSBuild `ArtifactsPath` would have treated the symptom, and only for .NET. A worktree previewed on an older build still holds mixed-ownership output and needs clearing once; [Troubleshooting](docs/troubleshooting.md) has the command.

- **A previewed app that reads ILD's own variables is now cleanly separated from the instance running it.** In practice that means previewing an ILD — this repository's profile does, and it inherited `ILD_AGENT_USER` from the outer instance, concluded uid isolation was on, and routed its own agent launches through `setpriv --reuid` without holding `CAP_SETUID`, dying with `setpriv: setresuid failed: Operation not permitted` when an interactive provider terminal was opened. It also shared the outer instance's private directory and, having inherited its connection strings, its live database — running background services against it for real. The three overrides this repository carried on its `api` service to work around that (`ILD_AGENT_USER: ""`, `ILD_ORCHESTRATOR_PRIVATE_ROOT`, `ILD_AGENT_SCRATCH_ROOT`) are removed, since the behaviour they bought is now how every preview works. Anyone on an older build will find them recorded in [Troubleshooting](docs/troubleshooting.md).

- **A work item that has not started can be moved back to Backlog from the board.** Dragging a card from **Ready** to **Backlog** — or using the keyboard move, or picking Backlog from the status dropdown — answered `400 {"error":"Transition not allowed"}` and snapped the card back. All three surfaces post to `POST /api/v1/workitems/{id}/transition`, whose target switch had arms for every status _except_ Backlog, so the move fell through to the catch-all rejection; the work-item server had been accepting the target all along, so nothing but the API layer was refusing. Backlog is now reachable from **WorkQueue**, **Ready** and **HumanFeedback**, which is the full reset for re-planning this document already describes, and it keeps a run's worktree and branch exactly as before. An item whose run is still alive (Running, or parked at a human gate) deliberately keeps the refusal rather than being quietly relabelled: the active work item set is derived from live runs, so a run left alive under a Backlog card would go on being heartbeated and holding a concurrency slot — the same hazard the move to **Done** guards against by ending the run first. Sending a _started_ item back to Backlog is unchanged and still belongs to **Abandon run** in the work item dialog, which stops the run first. A run that already failed or was cancelled does not block the move.

### Security

- **A Worktree Preview no longer runs as the orchestrator, and no longer inherits its environment.** The commands a preview runs come from the worktree's `ild.config.json` — a file the coding agent writes, and can trigger through the ILD MCP tools whenever it likes — so they now run as the lower-trust `agent` uid, with an environment ILD constructs rather than one .NET hands the child by copying ILD's own. Two categories were leaking into every previewed repository. **Secrets:** both database connection strings, `ILD_SECRET_KEY`, the bootstrap credentials, and the API tokens ILD uses to reach itself and the WorkItem Server all reached preview commands verbatim, so `command: "env > leak.txt"` plus a `start_preview` call read back the exact values the uid split exists to withhold from the agent — with a `"public": true` service on the wildcard preview host as a ready exfiltration channel. Your app never had to read those names to be a problem: your build and start commands ran with them in `env`, so one debug `printenv`, a crash reporter that captures the environment, or a script that forwards it was enough to carry them out. **ILD's own uid topology:** `ILD_AGENT_USER`, `ILD_AGENT_GROUP`, `ILD_AGENT_HOME`, `ILD_AGENT_SCRATCH_ROOT` and `ILD_ORCHESTRATOR_PRIVATE_ROOT` are not secret, but they describe the ILD process and are wrong for anything else — an app that reads them is pointed at ILD's own identity and private directories, including the git askpass helper handed to git as `GIT_ASKPASS` with a repository token in its environment. Stripping happens **before** a step's own environment is applied, so anything a repository sets deliberately — in its encrypted preview `.env` or a service's `env` block — still wins; what is removed is only ever what was inherited. What the preview itself writes — the npm cache, anything under `${STATE_DIR}` — moves to the shared scratch root so the agent uid can write it, while the install and service logs stay in ILD's private root because ILD still writes and reads those; and the npm global prefix follows the agent's home so `npm install -g` lands where the uid running it can write. The capability-drop helper that `ProcessRunner` and Cmd nodes share is deliberately untouched — a Cmd node may legitimately rely on the inherited environment, and folding the scrub in there would have changed both silently. **Upgrade note:** a service that used to come up on configuration nobody wrote down was reading ILD's, and now needs its own — a database connection string, most often. Note also what this does _not_ change, and what 0.5.0's per-repository `.env` entry below overstated: that `.env` is still injected into every preview process by design, and preview commands come from `ild.config.json`, which the coding agent writes — so its values remain readable to an agent-authored command, and belong scoped to the preview's own infrastructure rather than to production. See [Configuration](docs/configuration.md#giving-a-preview-its-own-configuration) and [ADR-0016](docs/adr/0016-preview-runs-as-the-agent.md), which also records what the change costs: preview state is now reachable by every run's agent through the shared group, and the shared credential store behind `$HOME` stays shared on purpose.

- Cleared all 12 Dependabot advisories. `react-router` 7 → 8.3.0 (GHSA-qwww-vcr4-c8h2), replacing the `react-router-dom` dependency: since v7 that package only re-exported `react-router` to ease the v6 upgrade, and v8 drops it, so imports now come from `react-router` directly. This also raises the React floor to 19.2.7, which v8 requires. The rest are build- and test-only: `jsdom` 29 → 30 (moves undici 7 → 8, clearing seven advisories), `vite-plus` 0.1 → 0.2 (lifts postcss to 8.5.25, GHSA-r28c-9q8g-f849), and an explicit `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 reference in `ILD.Tests` (GHSA-2m69-gcr7-jv3q, which has no fix under the old package id).

## [0.6.0] - 2026-07-30

### Added

- **Worktree previews are reachable through ILD's own port, on wildcard subdomains.** A preview binds its services to ports allocated at runtime inside the container, so the `http://<publicHost>:<port>` URL the Preview tab has always produced is unreachable the moment ILD sits behind an ingress or a container boundary — the URL was there, it just resolved to nothing. Setting the new `ILD_PREVIEW_PROXY_BASE` (e.g. `http://ild.localhost:8080`) makes ILD serve previews itself: `wi-<workItemId>.<base>` reaches the profile's `"public": true` service and `wi-<workItemId>-<serviceName>.<base>` reaches any one service by name, hyphens in the name included (the work item id is the digits right after `wi-`, so the split is unambiguous). Mark exactly one service `"public": true`: a profile with several has each advertised as `wi-<workItemId>-<serviceName>` instead, since the bare form names only one. Requests are forwarded with `X-Forwarded-Proto`/`-Host`/`-For`, redirect `Location` headers and `Set-Cookie` domains rewritten onto the preview hostname, and no response buffering, so streaming endpoints, every HTTP method, large bodies and WebSocket upgrades pass through. The base also declares the scheme browsers use — set it to `https://…` behind a TLS-terminating ingress, since ILD listens on plain HTTP and the incoming request cannot tell it how the browser arrived. The `Host` header is rewritten to the loopback target by default — host-checking dev servers reject the preview hostname outright — and a service that would rather see the browser-facing hostname opts out with the new `"rewriteHost": false` in `ild.config.json`. `publicUrl` in the Preview tab now follows an explicit precedence: an authored `publicUrl` template, then the proxy origin, then the historical direct URL; with the variable unset every URL is byte-for-byte what it was. Anything the proxy will not forward — an unknown work item, a preview nobody started, a crashed service — answers with one indistinguishable 404, so the response reveals nothing about ILD's internal state; the reason goes to the log instead. Two things are needed outside this repository before a browser can reach a preview in a cluster: wildcard DNS for `*.<base>` and a wildcard SAN on the ingress certificate. Note that neither is access control — the hostname travels in a client-supplied `Host` header — and **a running proxied preview is unauthenticated**, since the proxy must run ahead of authentication for a foreign app with no ILD session. Network access to ILD's port is the boundary; `ILD_PREVIEW_PROXY_BASE` remains the switch that turns the whole path off. See [ADR-0015](docs/adr/0015-wildcard-subdomain-preview-routing.md) for why subdomains rather than path prefixes, and [Deployment](docs/deployment.md#worktree-preview-proxy) for the security model and the per-framework hot-reload caveat (pages load; live reload needs its own configuration).

### Changed

- **Compose publishes only `8080`, and enables the preview proxy by default.** The `3100:3100` and `5100:5100` mappings existed to make previews reachable, and only ever worked for the two ports this repository's own preview profile happens to suggest — never for a second concurrent run, and never for another repository. Previews now go through `8080` via the preview proxy above, which compose points at `http://ild.localhost:8080` (browsers resolve `*.localhost` to loopback with no `/etc/hosts` entry). The ILD UI is unaffected on `http://localhost:8080`. **This does widen the default unauthenticated surface**, from two published ports that only ever served one repository's profile to every running preview for every repository, on the port operators actually publish. What bounds it is that nothing is served unless someone started that preview — every preview hostname with no running preview behind it is a flat 404 — so the exposure lasts as long as the preview does, and network access to ILD's port is the boundary. Set `ILD_PREVIEW_PROXY_BASE=` in your `.env` to turn it off.

### Fixed

- **The .NET test suite no longer depends on the environment that launched it.** `ILD.Tests` pins the [ADR-0014](docs/adr/0014-agent-uid-isolation.md) uid-isolation variables to their documented unit-test baseline before any test runs, so `dotnet test` behaves the same in CI as it does inside the running container as the `agent` uid — where the entrypoint has already exported them and 77 tests failed for reasons unrelated to the code under test. The ADR states the intent ("routing is a no-op unless `ILD_AGENT_USER` is set, so unit tests keep the pre-isolation behavior unchanged") and the tests are written to it, driving isolation through the explicit-parameter overloads; nothing enforced the "unless" half, so the guarantee only held where the variables happened to be absent. The two roots need opposite treatment: clearing `ILD_AGENT_SCRATCH_ROOT` suffices because its fallback is `TMPDIR`, but `ILD_ORCHESTRATOR_PRIVATE_ROOT` has to be redirected, since its fallback is the fixed `TMPDIR/ild-orchestrator-private` the entrypoint has already created `0700` under the orchestrator's uid. A guard test asserts the baseline, so a regression surfaces as one named failure instead of 77 scattered ones.

- **A PTY session no longer hangs teardown when the child refuses to die.** `PtyWebSocketBridge` drained the PTY→socket pump with an unbounded `await`. That await is only ever unblocked by the `pty.Kill()` immediately above it — the Unix PTY reader stream does not observe the cancellation token, as the surrounding comment already noted — and `Kill()`'s failure is deliberately swallowed. So whenever the kill did not take, teardown waited forever with the child still parked on its pty. The drain is now bounded the same way the socket drain below it already is; the `finally` block kills and disposes regardless, so giving up early costs nothing. Found inside the running container, where `dotnet test` stopped dead at 877/1018 with `InteractiveProviderSessionServiceTests.BridgesBytesBetweenWebSocketAndPty` never completing and a `/bin/cat` child still sleeping on `/dev/pts/1` — the same test passes in 102 ms in isolation, so the race only shows under load, which is why it never surfaced on CI's faster runners. The full suite now completes 1018/1018 in-container, both with the entrypoint's isolation variables ambient and with them stripped.

## [0.5.0] - 2026-07-26

### Added

- **Pull the run branch from origin, for a human and for the AI.** A WorkItem's Worktree could be pushed but never pulled, so commits landing on the run branch after the run started — a human fix, a review commit, another ILD instance — were unreachable: under [ADR-0014](docs/adr/0014-agent-uid-isolation.md) the agent uid can read neither the repository token nor the `GIT_ASKPASS` helper, so `git pull` inside the worktree can never authenticate. Both surfaces now go through one orchestrator-credentialed `PullBranchAsync`: a **Pull branch** button beside **Push branch** in the work item dialog (`POST /api/v1/workitems/{id}/pull-branch`), and a `pull_branch` MCP tool / `ild_pull_branch` Pi tool over `POST /api/v1/agent/workitems/{id}/pull-branch`. It fetches origin with the repository's credentials and rebases the branch onto **its own** remote counterpart (`origin/ild/wi-<id>-run-<runId>`); syncing onto the repository's default branch remains the Start node's job ([ADR-0006](docs/adr/0006-run-isolation-clean-origin-base.md)) and is deliberately not done here. Nothing about the credential crosses the uid boundary — the agent asks the orchestrator to pull, it never pulls itself. The result is a structured outcome the caller can act on rather than a bool: `Updated`, `AlreadyUpToDate`, `NoRemoteBranch` (never pushed — an explicit no-op, not an error), `DirtyWorktree` (refused, naming the uncommitted files; deliberately no auto-stash, which could swallow an agent's in-flight work), `Conflict` (naming the conflicted files) or `RebaseRefused` (git declined outright — nothing to resolve, just a reason). A rebase that cannot complete is now always `git rebase --abort`ed before returning — including when it is killed by cancellation, where the worktree outlives the run that owned it ([ADR-0008](docs/adr/0008-worktree-and-branch-per-run.md)) — so ILD no longer walks away from a half-rebased worktree on any path (the unwind is git's own, so it narrows the window rather than closing it absolutely). This also hardens the Start node's rebase onto the default branch.
- **GitHub Copilot AI provider** — a new `copilot` provider type backed by a `CopilotAdapter` that runs GitHub's `copilot` CLI headlessly (`copilot --allow-all-tools --no-color --add-dir <worktree> -p <prompt>`, the documented programmatic form) inside the run's worktree and captures its plain-text stdout as the node output. Like `claude-code` it is a CLI-auth managed agent: it installs on demand from the `@github/copilot` npm package onto `/data`, authenticates via the CLI's own `/login` (a GitHub Copilot subscription, credentials under `~/.copilot`), and needs no Base URL, API key, or model. The AI Provider page hides those fields and shows a Copilot-specific login note when the type is selected. Two intentional differences from the other CLI adapters: Copilot runs **single-turn** (its `-p` mode does not surface a resumable session id, so ILD cannot persist/restore sessions for it), and it always runs **with all tools allowed** (`--allow-all-tools` is required for headless use), so the per-node read/write/execute/ild allowlist is not applied to Copilot.
- **Smarter work-item tools for AI triage** — the agent listing now returns a compact, relationship-aware projection instead of every full body. `list_workitems` drops the full `description` for a single-line `descriptionPreview` and adds `priority`, `tags`, the dependency ids blocking each item (`blockedBy`/`blockedByCount`), the reverse-edge count of what it blocks (`blocksCount`), and an `actionable` flag (all dependencies Done). It also gains `priority`, `tags[]`, `orderBy` (updatedAt | createdAt | priority), and `actionableOnly` filters/sort. For backward compatibility an `includeDescription` flag re-adds the full body per row (off by default); the `blockedBy` id array is capped (50 ids/row) while `blockedByCount` stays exact. A new `get_backlog_summary` tool/endpoint aggregates counts by status and priority plus blocked-vs-actionable totals with no bodies, so an agent can orient over a large backlog before drilling in. `get_workitem` now also resolves reverse `blocks` edges and gates the (large) `conversation` behind an explicit `includeConversation` flag.
- **Retained chat history** — the chat bubble keeps every chat instead of holding one ephemeral session per user. Past chats are listed under **Start chat**, each auto-named from its first message and date-stamped; clicking one resumes its full transcript, and a chat can be deleted individually or all at once behind a confirmation. A chat now persists until you delete it: the hard-delete-on-end and the idle retention sweeper are gone. See [ADR-0013](docs/adr/0013-retained-chat-history.md).
- **Targeted loop-edit tools, and a review diff before every save.** The chat agent edits an open loop through scoped tools (`get_loop_node`, `edit_loop_node_field`, `set_loop_node_field`, `get_loop_file`, `edit_loop_file`) instead of re-serializing the whole document — which used to corrupt unrelated nodes and gave no acknowledgement. Each edit returns a synchronous `{ applied, matchCount, validationErrors }`, string replaces must match uniquely, and every result is re-validated before it lands: an edit that would produce an invalid template is rejected and the document left exactly as it was. On the human side, **Save** now opens a review modal showing the full JSON diff of everything pending — Save persists precisely the snapshot you reviewed (an AI push arriving mid-review cannot slip into it), Cancel aborts.
- **Word-level highlighting in diffs.** A changed line is no longer painted one solid tone, which on a long line says only "something in here moved". Both the loop editor's save-review diff and a work item's **Files** tab now render a changed line in two tiers: the whole line lightly, the words that actually differ from its counterpart strongly — the difference between unreadable and obvious when the line is a JSON-escaped prompt thousands of characters long. Bounded by per-pair and per-document caps, so a pair that is too large, too lopsided, or too dissimilar to be worth splitting falls back to today's whole-line shading and the view never stalls.
- **Per-repository custom `.env`, injected into preview processes.** A repository can carry a block of `.env` text that is supplied as environment variables to every preview process it runs — the install step and each service — so a preview that needs an API key or a database URL can have one without committing anything. Precedence is base defaults < repo custom `.env` < the per-service `env` in `ild.config`. It is stored encrypted at rest (the same AES-256-GCM path as provider API keys), masked on read like an API key, never written to a file in the worktree, and never returned through the agent API — so a coding agent cannot read it back. Editable from the Repositories page, and from a work item's **Preview** tab with a prominent warning that the value belongs to the repository and applies to every work item using it.
- **Per-provider Custom MCP servers.** An AI provider can carry its own MCP server map as JSON — e.g. an "OpenCode w/chrome" provider carrying `chrome-devtools` — merged into the generated agent config alongside ILD's own `ild` server, for every repository that provider runs in. Wired for `opencode` and `claude-code` (Pi has no MCP by design; Copilot is not MCP-wired in ILD) and edited from the AI Providers form. The reserved `ild` name cannot be clobbered, and malformed JSON is ignored rather than failing the run.
- **Per-work-item AI provider override** — a work item can redirect its AI nodes at a chosen provider in one of two modes: **Override default** swaps only the nodes that fell back to the configured default provider, leaving nodes pinned to a specific provider alone; **Override all** swaps every AI node. Set from the work item dialog's edit panel or when creating the item.
- Adding a repository auto-fills its name and default branch from the remote's advertised `HEAD` (`git ls-remote --symref`, honoring the same credentials as clone) when the clone URL loses focus. Both stay editable, and an unreachable remote degrades quietly to manual entry.
- Pi agents now receive `ild_get_loop_variables` and `ild_set_loop_variable` alongside the MCP tools, so a Pi node can read and write per-run loop variables like the other adapters.
- A **DevTeam** experimental loop template — a 25-node orchestrator/explorer/developer/QA/reviewer loop with an optional HIL-tag gate that inserts human approval before the PR is opened. It lives in `experimental-loops/`, so it is not seeded as a template.

### Changed

- **The Condition node is now an N-case switch.** Instead of one predicate routing to fixed `true`/`false` edges, a Condition node holds an ordered list of cases — each with its own `TextMatches` / `PrExists` / `HasTag` predicate and its own named edge — plus a default edge taken when nothing matches; the first matching case wins. Existing true/false conditions keep routing identically: a legacy config is read at runtime as a single case with a `false` default, and a startup migrator converts persisted ones to the switch shape. A resolved edge name that is blank now fails the node onto `OnFailure` with a reason rather than silently completing the run.
- **An AI node's match rules now route by the _last_ match in the output, not the first.** Agents narrate their reasoning, so a reviewer writing "I found no reason to reject, so: approve" tripped the `reject` rule and took the reject edge — the opposite of its verdict. Each rule now finds its own last occurrence and the rule matching furthest into the output routes, ties breaking on the longer match and then configured order; the closing verdict beats anything mentioned on the way there, and rule order no longer sets priority. Patterns are also checked when the template is saved — one that does not compile, or one that can match zero characters (`x*`, `\b`, `(?=…)`, which would otherwise outrank every genuine verdict) — is rejected while the author can still fix it. At runtime a malformed or catastrophically-backtracking rule is skipped under a 1s timeout instead of failing the node, so an existing config with one bad rule keeps routing as it did.
- The `[Ild: <label>]` marker prefixing each node's first live output is now bold cyan, so node hand-offs stand out from ordinary output in the live view.
- **`WITH_CHROME=1` now installs Chrome on arm64 as well as amd64.** Google [publishes google-chrome-stable for arm64 Linux](https://blog.google/chromium/bringing-chrome-to-arm64-linux-devices/), so the Dockerfile's `dpkg --print-architecture` = `amd64` guard — which silently produced a browser-less arm64 image — is replaced by an arch case that fetches the matching `.deb`. arm64 is a first-class published target (ADR-0012 ships both images amd64 + arm64), so an amd64-only Chrome was an inconsistency. The arm64 package installs the same `/opt/google/chrome/chrome` that Puppeteer's `--channel stable` resolves, so `chrome-devtools-mcp` needs no configuration change. Architectures Google does not publish (e.g. armhf) still skip the install with a message rather than failing the build, and the `.devcontainer` Chrome feature selects its `.deb` the same way. CI's `ild-arm64` job (`image-extra.yml`, linux/arm64 under QEMU with `WITH_CHROME=1`) exercises the new path.
- **The ILD container image is smaller (~2.06 GB → ~1.87 GB) with no change in functionality.** Four independent fixes: (1) with `WITH_DOTNET_SDK=1` the final stage is now based on `mcr.microsoft.com/dotnet/sdk:$DOTNET_VERSION` instead of layering a separately-downloaded SDK on top of `aspnet` — the old arrangement shipped two copies of the shared frameworks, since the SDK bundles its own. The base is selected by a `FROM final-base-${WITH_DOTNET_SDK}` alias, so `WITH_DOTNET_SDK=0` still yields the runtime-only image. (2) The published output is copied with `COPY --chown` rather than a trailing `chown -R /app`, which was rewriting every file into a second layer and shipping the app twice. (3) Chrome's `.deb` is installed with `--no-install-recommends` (plus an explicit `fonts-liberation`), dropping the mesa DRI driver set and the Noto font families that headless Chrome never loads — 941 MB → 746 MB on its own. (4) The `WITH_NODE` block no longer purges `ca-certificates`, which it did not install; that removal broke TLS for every later layer and was being silently repaired by a redundant reinstall further down, now also removed. `Dockerfile.WorkItemServer` gets the same `COPY --chown` fix.
- **CI now builds the container image on every PR** (`image-build`). Previously the Dockerfiles were only ever built by `publish.yml` at release time, so a Dockerfile regression failed the release tag rather than the change that introduced it. Only the shipped batteries-included amd64 image builds per PR — it `COPY`s each `.csproj` by name and runs the workspace `pnpm install`, so it also catches breakage from a new project or a dependency bump. The three targets that can only break when Docker-related inputs change — the `WITH_DOTNET_SDK=0` base that no other build selects, the WorkItem Server image, and arm64 under emulation — run in `image-extra.yml`, gated on a paths filter covering the Dockerfiles, `entrypoint.sh`, `.dockerignore`, `**/*.csproj`, `ILD.sln`, and the lockfiles, plus manual dispatch. Nothing pushes.

### Removed

- **BREAKING — the `DOTNET_SDK_CHANNEL` build arg is gone.** The SDK now comes from the `sdk:$DOTNET_VERSION` base image, so its version tracks `DOTNET_VERSION` and a separate channel knob no longer has anything to select. **Breaking for anyone who set it** — notably `DOTNET_SDK_CHANNEL=latest`, which installed an STS SDK independent of the runtime version; those builds now get the SDK matching `DOTNET_VERSION`. A stale `DOTNET_SDK_CHANNEL` in an existing `.env` is ignored rather than erroring. Dropped from `docker-compose.yml`, `.env.example`, and the configuration docs.

### Fixed

- **A finished run no longer keeps its concurrency slot for the lifetime of the process.** The scheduler's active work-item set was maintained incrementally, and the only release inside a poll pass fired when the server reported the item `Done` — so a run that ended with its item in Backlog, Ready or WorkQueue kept its slot forever. Five of those took effective concurrency to zero with no log line, an item could block itself (its own finished run holding the slot its next run needed), and a restart was the only recovery. The set is now derived once per pass from the runs ILD still considers alive, so a run that ends gives its slot back on the next pass whatever status its item landed in, and no termination path has to remember to say so. The same set is what the server's stale-item reclaimer is heartbeated with, so a leaked id no longer defeated that too. A pass that has Ready work but no room now names the items holding the slots, and stays quiet when the Ready queue is empty.
- **Sending a work item to Done ends its run.** Dragging a card to Done relabelled the item and left the run alone, so a run parked at a human gate stayed alive under a Done card — heartbeated, holding a slot, indefinitely; nothing else would end it, since the watchdog only reads `Running` runs and the retention sweeper only terminal ones. The Done transition now ends the run first, and the poll pass closes the same orphan when someone else finishes the item on a board shared between ILD instances ([ADR-0001](docs/adr/0001-standalone-workitem-server.md)).
- **Cancelling a run no longer leaves it Running.** Ending a run and choosing what its work item should say next are now separate steps — `ILoopEngine.StopRunAsync` ends a run and nothing else. That removes a stale-entity write that reverted a cancel back to `Running`, which left the run undriveable with its slot held and its worktree never reclaimed, and let the watchdog re-drive the very run a human had just cancelled. It also stops the Done, Backlog and delete paths flashing the item through **HumanFeedback** on the way out, with the permanent "Run cancelled" conversation entry and "needs attention" toast that came with it.
- **A run can no longer sit `Running` with a completion timestamp, or with two nodes marked Running at once.** Re-driving a finalized run (retry or resume) could flip it back to `Running` without clearing `CompletedAt`, and a crash left the in-flight node `Running` so the next drive started a second one. The contradiction is now unpersistable at the save boundary, each drive interrupts stale Running nodes once at the single point where a driver takes over, and `StuckRunWatchdog` heals runs already stuck that way — finalizing the run, collapsing its nodes to `Interrupted`, and parking the item for review. A failure while healing one run no longer aborts the whole sweep.
- **A work item overridden onto a different AI provider is no longer stranded or flapping.** The resume capacity check peeked at the AI node's pinned provider and ignored the work item's override, which the executor applies before claiming its slot — so an item overridden onto an idle provider waited behind a saturated provider it would never run against, and one overridden onto a saturated provider resumed, immediately re-parked, and emitted a status transition on every poll. The check and the executor's claim now resolve the provider through one shared rule, so they cannot drift apart again.
- **Pausing the scheduler now pauses only Ready→Running auto-promotion.** It used to short-circuit the entire poll cycle, freezing heartbeats, `WaitingForIld` resumes and Done cleanup along with it. Those keep running while paused, and a human can still promote a Ready item by hand.
- **A work item's file/diff view no longer collapses to "no files differ from the base branch".** The diff base was resolved solely through `origin/HEAD`, which is not set in ILD's worktrees, so a committed, clean worktree showed nothing at all. It now prefers the repository's stored default branch (`origin/<branch>`, then bare `<branch>`) and falls back to `origin/HEAD` only when that is unset or unresolvable — still pinned via `merge-base`, so a later fast-forward on the base branch does not pollute the diff.
- **The Files-tab diff keeps its tint across a horizontal scroll.** A changed line's background painted only as far as the panel's visible width, so the rest of a wide line rendered on the plain panel. Rows now size to their own content, and short changed lines end flush with long ones instead of leaving a ragged right edge.
- **Starting a work item no longer fails at the Start node with `Access to the path '/home/ild/.local/bin' is denied`.** The entrypoint's config-store linking chowned only the immediate parent of a nested link, leaving intermediate directories that `mkdir -p` created root-owned — so the orchestrator could traverse but not write them. The whole chain between `$HOME` and the link's parent is now chowned, to the orchestrator's _private_ group rather than the shared agent group: the agent uid gets no write access to a directory that sits on the orchestrator's `PATH`, which would have been exactly the cross-uid tool shadowing [ADR-0014](docs/adr/0014-agent-uid-isolation.md) exists to prevent.
- **ILD no longer seeds a stub `opencode.json` into every worktree**, where the run's `git add -A` swept it into the commit and the PR — for every repository, whatever adapter the loop actually used. It served no purpose: the OpenCode adapter passes `--dir` explicitly and supplies its config in memory.
- **The taskboard no longer freezes after a transient SignalR reconnect.** A reconnect gets a new connection id and so drops out of the server's work-items group, and nothing re-joined it — the board looked connected and received nothing until a reload. It now re-subscribes on reconnect and re-fetches the board (and the scheduler's paused state) to recover events delivered during the outage. A duplicate handler registration that fired every work-item event twice is gone as well.
- The terminal no longer reports a raw "Connection closed (1006)." on an ordinary idle or proxy timeout: a clean close is silent, a connection dropped after opening says so plainly, and one that never opened shows the caller's connect hint. The server's WebSocket keep-alive is also shortened to 30s, cutting idle-timeout drops at the source.
- A tall human-feedback prompt no longer pushes the Approve/Reject buttons off screen — the card is bounded by its panel and scrolls internally, and the prompt is capped to the space between its top and the bottom of the window.
- The **Preview** tab live-updates when an AI starts or stops a preview through the agent API, instead of staying stale until a manual reload.
- The chat bubble's provider list is no longer empty when you end a chat and return to the start form after a failed initial load.
- Clicking **Delete** on a repository no longer opens the "New Repository" form as an overlay across the Confirm button, which made the delete impossible to complete.
- A Pi custom provider now writes `$ILD_PI_PROVIDER_API_KEY` into the generated `models.json` instead of the bare variable name, which Pi treats as a literal credential — backends such as vLLM rejected it with 401 Unauthorized.
- An edge's **max traversals** cap survives a save and a reload. The loop editor persisted the reviewed export snapshot, which omits the field, so every save silently cleared any cap that had been set.
- PR-merge event-log entries (`PrMerged`, `PrMergeFailed`, `BranchDeleteFailed`) are recorded under their own types instead of being coerced to `Error`, so a successful merge no longer reads as a failure in the run timeline.
- **A work item keeps its pull requests forever, including after it moves to Done.** A work item had no PR field of its own: `WorkItemView.PrUrl` was projected from the item's _current_ run, and a finished run is not current — so the moment a run completed (engine Cleanup, or a human sending the item to Done) the PR link, branch and badges vanished from the taskboard and the detail dialog even though the `LoopRun` row still held the URL, and later the retention sweeper deleted that row and the link was gone for good. An item retried across several runs could never show more than one PR either, though ADR-0008 gives each run its own. Work items now carry **PR History**: a new add-only `pullRequests` collection on the work-item API (url, runId, merged, last known status, createdAt) listing every PR ever opened against the item, newest run first and deduplicated by URL. A PR touches the repository and is part of the work item — unlike the worktree, branch and PR snapshot, which are throwaway ILD-local run state — so it is stored **on the WorkItem server** (ADR-0001's source of truth, a new `PullRequestsJson` column and `POST /workitems/{id}/pull-requests`), not in the ILD database. It therefore also survives the ILD instance being reset or replaced. The PR node reports a PR as it creates it, the webhook path reports the merge, and any PR a live run still carries is re-reported on read, so a link lost to a crash or an unreachable server is one read away from being durable again. Per ADR-0002 `prUrl` is untouched and keeps its narrower "current run's PR" meaning for existing clients. The detail dialog's Overview panel renders the full list instead of a single link, and a board card shows how many PRs the item opened.
- **A PR can be linked to a work item that has no active run.** `POST /api/v1/workitems/{id}/link-pr` wrote the URL onto the item's current run and returned false when there was none, so a finished item — exactly the case where a human is filling in the PR after the fact — could not be linked at all. The link is now recorded against the work item itself, and the current run (when there is one) still gets the URL for the PR heartbeat.
- **Copilot runs no longer crash on persistence with an opaque EF Core error.** The `copilot` provider forwards the CLI's raw terminal stdout verbatim (unlike the JSON-parsing claude-code/opencode/pi adapters), and a raw stream can carry a NUL (U+0000) byte. A NUL cannot be stored in a PostgreSQL `text`/`varchar` column, so persisting the node output threw a `DbUpdateException`, crashing the run into `HumanFeedback` with only the generic "An error occurred while saving the entity changes. See the inner exception for details." `CopilotAdapter` now scrubs NUL from captured stdout/stderr (keeping every visible character), and — as a defense-in-depth backstop for any future raw-forwarding code path — `AppDbContext.SaveChanges` scrubs NUL from every string column being written, so the result persists. Zero-token/zero-cost accounting for the subscription-auth Copilot CLI is recorded as before (provider name stamped, token/cost columns null).
- **Crash reasons now surface the inner exception.** When a run crashes on an unhandled exception (e.g. a failed `SaveChanges`), the engine now flattens the whole inner-exception chain into the run's `HumanFeedbackReason` and the work-item conversation instead of only the outermost message — turning "See the inner exception for details." into the actual constraint/column cause, provider-agnostically. The flattened reason is clamped to the column's 512-char limit (with an ellipsis) so the crash handler's own save can never overflow and leave the run stuck `Running`.
- The WorkItem server's stale-reclaim and work-queue reconcile background services are now registered only when a database connection string is configured. Previously they were registered unconditionally but resolve a `WorkItemServerDbContext` that is registered only when `WORKITEM_DB_CONNECTION_STRING` is set, so a DB-less process crashed both services on every pass ("Unable to resolve service for type 'WorkItemServerDbContext'"). With a connection string set (the standard deployment) they run exactly as before.

### Security

- **The coding agent now runs under its own OS user, separate from the orchestrator** — see [ADR-0014](docs/adr/0014-agent-uid-isolation.md). The agent executes untrusted model output with permissions bypassed, and sharing a uid with the orchestrator meant it could `ptrace` its way to the orchestrator's memory, database handles and repository tokens, and read its private files. Every adapter (Claude Code, OpenCode, Copilot, Pi, and OpenCode's session export/import) now launches through one `AgentUserLauncher` seam that wraps the command in `setpriv --reuid=agent … --inh-caps=-all --ambient-caps=-all`, so the OS is a real boundary; ILD's own process work — git, npm — deliberately stays with the orchestrator. The published image ships the split on: an `agent` uid and a shared `ild-agents` group, shared directories carrying group ownership, setgid and default ACLs so both uids can work in them, `/data` orchestrator-private but traversable, and the credential store symlinked into both homes so one CLI login still serves both. Set `AGENT_USER=` in your `.env` to fall back to the single-uid behavior; local development, the test suite, and any deployment that does not set it are unchanged.
- **Orchestrator secrets are stripped from the agent's environment.** .NET pre-populates a child process's environment from its parent, so the split gave the agent its own uid but still handed it the database connection strings, `ILD_SECRET_KEY`, `ILD_PASSWORD`, and the API tokens the orchestrator uses to reach itself and the WorkItem server — an accepted residual in ADR-0014, now closed. The spawn path removes those names outright and the PTY login path neutralizes them to empty. The list is by exact name rather than pattern, because the adapters set the agent's _own_ credentials on the same environment under different names; a deployment can extend it with `ILD_AGENT_ENV_DENYLIST`. The git commit identity and the per-run MCP callback token are deliberately kept.
- **An untracked `.env` or `.ild.env` can no longer be swept into a run's commit.** A run commits with `git add -A`, so a secret dotenv a repository forgot to `.gitignore` could reach the PR. Both paths are now written into the worktree's git-local `info/exclude` before the add — never pushed, and only affecting untracked paths, so a repository that deliberately tracks its own `.env` still commits its edits.
- **The `ild` and `workitem-server` containers now run with `no-new-privileges`.** `security_opt: ["no-new-privileges:true"]` makes the kernel refuse any privilege gain on `execve` — setuid/setgid bits and file capabilities are ignored — for every process in those containers. It matters most in `ild`, where the lower-trust `agent` uid (see [ADR-0014](docs/adr/0014-agent-uid-isolation.md)) runs alongside the orchestrator; it removes setuid binaries as an escalation route from that uid. Nothing in either image relied on such a gain, so behavior is unchanged: the orchestrator drops privilege with `capsh` while retaining ambient capabilities and spawns the agent through `setpriv` rather than a setuid helper (chosen in ADR-0014 precisely to be compatible with this flag), the WorkItem server drops with `gosu`, and headless Chrome already runs with `--no-sandbox` on every launch path so it never needs the setuid `chrome-sandbox` helper. A missing `security_opt:` line has no runtime symptom, so a new CI test (`.github/scripts/compose-security-opt.test.sh`) asserts the flag per service rather than letting it regress silently in a future compose refactor. `postgres` is left untouched, to avoid coupling to a third-party image's entrypoint across version bumps.
- Pin `Microsoft.OpenApi` to 2.7.5 in the API and WorkItem server, off the vulnerable 2.0.0 pulled transitively by `Microsoft.AspNetCore.OpenApi` (GHSA-v5pm-xwqc-g5wc).

## [0.4.0] - 2026-06-25

### Added

- **AI Providers page** — a redesigned page that lists each managed coding agent (Pi, OpenCode, Claude Code) with its installed and latest version and a single action button: **Install** when nothing is installed, **Update {old} → {new}** when behind, **Up to date** when current, and **Unavailable** when not installed and the npm registry can't be reached.
- **Managed coding agents** — Pi, OpenCode, and Claude Code are installed onto the persistent `/data` volume on demand (npm install into a versioned dir followed by an atomic `current` pointer-file swap) and resolved from there at launch; an explicit config `binaryPath` still wins, and the baked-in/PATH copy remains the offline fallback. New `GET /api/v1/managedagents` and `POST /api/v1/managedagents/{key}/update` endpoints back the page.
- **Automatic agent provisioning** — a `ManagedAgentProvisioner` hosted service installs every agent an existing provider uses at startup, and on demand when a provider for a not-yet-installed agent is added or changed, so a fresh or freshly upgraded deployment no longer fails its first AI run on a missing CLI. Installs run detached and best-effort, never blocking host startup or the HTTP request.
- Chat now shows an in-progress indicator for the whole turn — "Thinking" before any tokens, "Responding" while text streams — with an animated pulsing dot that respects `prefers-reduced-motion`, so an in-flight reply is no longer indistinguishable from a finished one.

### Changed

- **Coding agents are no longer baked into the container image** — the `WITH_OPENCODE` / `WITH_PI` / `WITH_CLAUDE_CODE` build args and their Dockerfile install blocks are removed, and dropped from `docker-compose.yml`, `.env.example`, the publish workflow, and the configuration docs. A fresh deployment installs each agent once from the AI Provider page, and installs persist on `/data` across redeploys. `WITH_NODE` stays — Node/npm is what the runtime installs and version checks use.
- An agent update keeps the previous install alongside the new one (pruning bounded to two installs, current + previous) so an in-flight run that lazily `require()`s files from its version dir isn't pulled out from under it mid-update.
- **Event-log payloads are stored inline in Postgres** instead of being offloaded to a file when over 10 KB. Postgres already TOASTs and compresses large text values out-of-line, so the offload bought nothing while creating split state, a second read path, and a data-loss bug (every redeploy wiped the payload files but kept the rows, so the payload fetch 404'd forever). A startup `EventLogPayloadInliningMigrator` slurps any previously offloaded files back into the row and clears dangling paths, and the now-dead `/events/payload` endpoint, `hasPayload` flag, and payload-file retention/delete paths are removed.
- **Image publishing is release-only** — CI now pushes the GHCR images (`ghcr.io/tonyhopland/ild` and `ghcr.io/tonyhopland/ild-workitem-server`) only on a `vX.Y.Z` release tag, not on every merge to `main`. The moving `main` image tag is dropped. See [ADR-0012](docs/adr/0012-ghcr-image-tagging-strategy.md).

### Fixed

- Stranded WorkQueue items are now reconciled by a new `WorkQueueReconciler` background service: an item that enters the queue with its dependencies already Done, or one left behind by a crash or a lost promotion under concurrent completion, is promoted to Ready instead of waiting forever for a Done transition that will never fire. Deleting a work item also scrubs its id from every other item's dependency list, so dependents are no longer blocked permanently by a dangling dependency.
- A parked human-feedback node resumed via `SignalNodeResultAsync` — from the automated PR/CI poller, webhook PR sync, or an actual human response — now moves the work item out of the HumanFeedback column to Running, mirroring the other resume paths, so the board and the engine no longer diverge while the run executes.
- A human-feedback node no longer renders a stale `{{Var.*}}` value: `GetVariablesAsync` now reads with `AsNoTracking()` so it returns fresh column values after `set_loop_variable` updates a variable from a separate scope, instead of an already-tracked stale instance via EF identity resolution.
- The AI Provider "Open terminal" action now resolves the CLI from the agent's `/data` install (or PATH) the same way the loop adapters do, instead of a bare command name that isn't present on a fresh machine, and sends an actionable "install it from the AI Provider page" message when nothing resolves rather than an opaque PTY spawn error.

## [0.3.0] - 2026-06-23

### Added

- **Context-aware AI chat** — a per-user, draggable and resizable in-app chat bubble that talks to ILD's work-item tools. It can create, edit, and delete work items (editing or deleting only the items its own session created), and is aware of the work item, worktree, and live loop-editor context it is opened from. When a Loop Editor is open it can read the in-flight loop document (`get_current_loop`) and direct-apply a full-document edit to the open canvas (`update_current_loop`) without saving — persistence stays human-only. New chats pre-select the default AI provider. See [ADR-0011](docs/adr/0011-context-aware-chat.md).
- **Condition node** — a new graph node type that evaluates a single predicate against run/work-item state (text match, PR exists, has tag) and routes to a fixed `true`/`false` edge without invoking AI, running a command, or touching the worktree. Includes engine executor, template validation, and loop-editor support.
- **Per-run loop variables** — AI nodes can read and write named variables scoped to a run; the run view renders them as markdown. New `{{Conversation.*}}` placeholders expose run history to prompt templates.
- **Preview services** — start, stop, and configure preview services individually, with a table view showing per-service state, an editable port, a link, and live logs.
- **PR auto-merge and full PR view** — PRs tagged `AutoMerge` are merged automatically once approved and green; the heartbeat poller fires PR-state custom edges and surfaces a full PR view with CI verdict and reviews.
- **Abandon run** — stop a running run, including while it is parked for human feedback, from the work item Runs/Action tab.
- Fork an AI session into a new named session so a later node can reuse it.
- Taskboard cards parked awaiting merge show PR status tags, and the run timeline/event log now records an `EdgeTraversed` entry naming the edge the engine took out of each node — a custom edge's name (e.g. `Respond`, `true`/`false`), or the role (`OnSuccess`/`OnFailure`) for default and fallback edges — so routings are visible as the edge taken rather than only the node's Succeeded/Failed status. Best-effort and attributed to the node the edge left; routing behavior is unchanged.
- Node transitions are now marked in the live output stream.
- The viewed loop template now persists in the URL so it can be linked and survives a reload.
- **Container image publishing** — CI builds and pushes both deployable images (`ghcr.io/tonyhopland/ild` and `ghcr.io/tonyhopland/ild-workitem-server`) to GHCR from a build-gated job, and both report their stamped version on `/health`. See [ADR-0012](docs/adr/0012-ghcr-image-tagging-strategy.md).

### Changed

- **Work item dialog redesign** — the full-screen V2 dialog is now used for work-item creation (the old modal is removed); the live view and human-feedback pane moved into an **Action** tab, which opens automatically when an item is awaiting human feedback, and the Halt/steer control now lives there too.
- The AI node dialog was redesigned.
- Work item **Description** is now unlimited length.
- Git commit identity can be overridden via environment variables without changing the host default.
- **Loop-editor edge rendering** — multiple edges between the same pair of connectors are now allowed and fanned onto readable, individually clickable lanes with staggered labels; edge labels are the click target for selection, and edges highlight on hover.
- The run-details timeline now labels each edge by the actual edge the engine traversed (resolved from the node's persisted `IncomingEdgeId`, now exposed on the run-node API), so a custom routing shows its name (e.g. `Respond`) instead of the generic `custom`. Runs predating edge persistence fall back to the previous inferred-from-status label.
- The taskboard heading is replaced with a filter + toggle toolbar.

### Fixed

- The taskboard no longer gets stuck showing a stale status (e.g. a newly created work item parking for human input still showing "Running") when a burst of work-item-hub events arrives in quick succession. Each event triggered a `getById`, and an earlier fetch the server answered with an older status could resolve _after_ a later one and clobber the fresher state, with nothing to correct it. Each fetch now carries a per-item request ordinal and its result is applied only while it is still the latest request for that item, so a late, stale response is dropped instead of reverting the card.
- The WorkItem Server's Ready→Running claim is now atomic, closing a race that could let two runs claim the same work item.
- A waiting work-queue item is promoted to Ready when the dependency it was waiting on completes.
- `on_merged` is now wired to the Cleanup node, and a PR failure no longer loops back endlessly.
- A PR keeps its approval when a later `COMMENTED` review follows, and the CI verdict is serialized as its string name so the PR panel renders it.
- `HumanFeedbackReason` is cleared when a human signal resumes a run, and halt state is cleared when a node is retried so the steer dialog no longer sticks.
- The `ild.config` tool install on the Start node is best-effort when no config is present, instead of failing the node.
- A work item edit now broadcasts so the board refreshes without a manual reload.

### Security

- Patched Dependabot advisories in dev-tree dependencies (`vite`, `ws`, `react-router`).

## [0.2.0] - 2026-06-15

### Fixed

- A run's worktree and per-run branch now live exactly as long as its run row: only run deletion — manual (`DELETE /api/v1/loopruns/{id}`, work-item delete) or the retention sweeper — destroys them, through a shared `IRunReclaimer` with a fallback that locates the base repo through the run's Repository when the worktree is already gone. Sending a work item to Done/Backlog finishes the run but keeps its worktree and branch inspectable. The run row is only deleted once reclamation is verified (manual delete returns 409 on failure), so a failed worktree/branch delete is retried by a later sweep instead of leaking untracked disk. Spilled event-log payload files are deleted together with the run.
- The engine now reloads the run row before persisting each node outcome, so pausing, cancelling, or pinning (`Retain`) a run during a long node execution is no longer silently reverted by the node's completion write — previously a pinned run could still be deleted by retention and a cancel could be undone.
- Startup reconciliation now includes runs parked at Human/PR nodes (`WaitingHuman`) and re-tracks their work items so server heartbeats resume — previously the stale-item reclaimer would hand the item to a second concurrent run ~15 minutes after a human resumed it. Runs whose work item the server has since finished, reclaimed, or deleted are cancelled instead of being blindly resumed into a duplicate, and recovery honors the template's `RecoveryPolicy` (which is now actually pinned onto each run at start).
- A work item claim whose run fails to start (e.g. broken template) is handed back to HumanFeedback instead of remaining stuck in Running while heartbeated forever, permanently occupying a scheduler slot.
- A PR-merge webhook now books the merge on the run that owns the PR (matched by URL). Merging an old run's still-open PR no longer marks the current run merged or flips the work item to Done while another run is mid-flight, and a merge no longer marks the work item Done before the resumed run has executed its post-merge nodes.
- The worktree retention sweeper re-checks each run's status and `Retain` pin just before reclaiming (a run retried back to Running mid-sweep is left alone), and its first pass now happens 10 minutes after startup instead of 6 hours, so frequently-restarted deployments still reclaim disk.
- A run can no longer get permanently stuck in Running with no task driving it. The engine's launch path is now single-owner — one atomic ownership claim per run, so a launch/relaunch race (e.g. the periodic scheduler's resume colliding with a live loop) can't start a second loop or leave a run un-driven — and `ResumeRecoveredRunAsync` no-ops on an already-driven run instead of clobbering its in-flight node. A new `StuckRunWatchdog` background service is the backstop: every minute it recovers runs that are Running with no live driver (honoring the run's `RecoveryPolicy`), covering crash modes the engine's own exception handler can't see. It keys on absence of a driver, never elapsed time, so a legitimately long-running AI node is never interrupted; runs intentionally parked by the capacity gate (work item `WaitingForIld`) or awaiting a human are left for the scheduler/human to resume.
- The Start node now fails fast when the base-repo fetch fails instead of starting from stale state.
- Work item `Started`/`Completed` timestamps are populated from the latest run.
- The file explorer and Changes view live-refresh; folders collapse by default in the explorer and expand by default in the Changes view.
- Numeric work item status from SignalR events is normalized to the correct `RemoteWorkItemStatus` ordering, fixing mismatched board placement.
- The live view no longer clips the last line of output, and the new work item dialog clears its fields when reopened.

### Security

- Provider API keys and webhook secrets (`RemoteProvider.ApiKey`/`WebhookSecret`, `AiProvider.ApiKey`) are now encrypted at rest with AES-256-GCM when the new `ILD_SECRET_KEY` environment variable is set. Behaviour is backwards-compatible: when the key is unset, secrets are stored as plaintext and a startup warning is logged; legacy plaintext rows remain readable after a key is added. See [docs/configuration.md](docs/configuration.md#secret-encryption-at-rest).
- Webhook secrets are now masked (`***`) in `GET /api/v1/remote-providers` responses, matching the existing treatment of API keys, and a `hasWebhookSecret` flag indicates whether one is set.
- Added [SECURITY.md](SECURITY.md) documenting the trust model and vulnerability reporting process.

### Changed

- AI nodes now use a single `prompt` field regardless of whether they run in a fresh or resumed session; prompt variation across turns is now modeled explicitly with `Prompt` nodes in the graph.
- AI adapters now always receive one prompt from the AI node; session handling only controls binding and resume behavior.
- Opencode managed session import/export now only runs for AI nodes that explicitly enable session usage.
- The seeded templates now insert `Prompt` nodes ahead of session-backed AI nodes wherever the first turn should differ from later follow-up turns.
- Each run now gets its own git branch (`ild/wi-<workItemId>-run-<runId>`) and worktree instead of a shared per-work-item branch — this fixes prior-run commits leaking into a new run via rebase. The Cleanup node no longer destroys the worktree; finished runs keep their worktree so they stay inspectable, and re-running a work item now opens a separate PR per run.
- Loop tags are visually distinguished (purple background) from other tags in the taskboard filter chips.
- The engine enforces at most one active run per work item, closing a race that could start two concurrent runs.

### Added

- A `WorktreeRetentionSweeper` reclaims a finished run's worktree, branch, and record once it has been terminal longer than the configurable `run.retentionDays` setting (default 30; `0` disables; the run a still-active work item points at is preserved). Individual runs can be pinned with **Retain** (`PUT /api/v1/loopruns/{id}/retain`) so retention never deletes them. See [ADR-0008](docs/adr/0008-worktree-and-branch-per-run.md).
- Added a `Prompt` loop node type that renders a prompt template with the same placeholder-aware editor used by AI and PR prompt fields, then emits the rendered text as node output.
- Added a **Push branch** button to the work item overview (`POST /api/v1/workitems/{id}/push-branch`) that commits all uncommitted changes in the current run's worktree and pushes its branch to origin, using the same built-in repository functionality as the PR node — for keeping work produced by a loop that has no PR node.
- The work item overview now shows a **Loop** row while an item is mid run, naming the run's pinned loop template and the node the engine is currently on (e.g. `build-loop · Implement`).
- The work item dialog is now a full-screen, tabbed view (Overview, Conversation, Runs, Files, Terminal) replacing the previous in-dialog switcher. Edit moved to the footer and Delete now lives inside the edit view.
- **Run analytics & AI cost dashboard** — durable usage rollup with per-provider and time-range filters surfacing run counts, throughput, and token/cost trends.
- **Halt & steer** — interrupt a running AI node from the live view, inject guidance, and resume; the Halt/steer control lives on the Overview rather than buried in a node.
- The live view streams complete run output with replay and an xterm-based renderer; interactive terminals support copy/paste (Ctrl/Cmd+C/V), including in insecure-context previews.
- A **Files** tab with a live file explorer and a **Changes** diff view in the work item dialog.
- **Retry from node** on the work item Runs tab, re-entering a run at a chosen node.
- A **Merge** action (with optional delete-branch) on the PR-feedback panel.
- Named **custom edges** generalize node edge routing; AI nodes now route solely via match rules, with editor support for connected custom edges on AI/Human/PR nodes.
- Taskboard search plus repository and tag filters; running cards show the current step and elapsed time, and the Backlog and Done columns paginate. Loop creation and work-item creation now broadcast so the board updates live.
- Work items are deep-linkable via URL, always opening the detail dialog on the Overview tab.
- Opt-in `ild.config` tool install on the Start node, exposed to agents during preview.
- Example loop templates are seeded on a fresh install.
- The PR node renders its prompt template onto the work item, like the Human node.

### Removed

- Backward compatibility for legacy AI node prompt fields and editor shims for loading or saving the old prompt model.
- The **Mark Merged** button on the work item dialog; merge state is now driven by PR-merge webhooks and the explicit Merge action.
- The obsolete AI `RejectPattern` config; AI routing is now expressed solely through named match-rule custom edges (existing `rejectPattern` config is migrated automatically).

## [0.1.0] - 2026-05-12

### Added

- **WorkItem Server** — standalone REST service as authoritative source for work items with atomic claim, heartbeat, and stale reclamation
- **Taskboard UI** — React frontend with columns for Backlog, Work Queue, Ready, Running, Human Feedback, Waiting For Ild, and Done
- **Loop Engine** — graph-based workflow executor with retries, OnFailure routing, MaxTraversals cycle protection, pause/resume, and crash recovery
- **Node executors** — Start, Cmd, AI, Human, PR, and Cleanup node types for configurable workflows
- **Loop Template Editor** — visual graph editor with versioning; every save creates an immutable LoopTemplateVersion
- **Remote Provider system** — configurable git provider connections with WorkItem server URL, poll schedule, grace period, and max concurrency
- **AI Provider management** — adapter-driven AI execution resolved by provider type, with per-provider usage statistics (token/cost tracking)
- **Repository management** — configured repositories for work item execution
- **SignalR real-time updates** — live node state changes, event log entries, and run state transitions pushed to the frontend
- **MCP Server** — Model Context Protocol server for AI agent integration with work item operations
- **Containerized deployment** — Docker Compose setup with ILD API + frontend and WorkItem Server, configurable toolchain (opencode, Node, .NET SDK, Chrome)
- **Tag-based loop template resolution** — work item tags determine which loop template executes, with validation and escalation to HumanFeedback
- **Human feedback workflow** — configurable grace period polling, fast cadence during active feedback, and Approve/Reject UI
- **Startup reconciliation** — on restart, queries remote server for each tracked work item's status and resumes, tracks, or cleans up accordingly
- **Recovery policies** — AutoResume, NeedsReview, or Cancel for in-flight runs after a crash
- **Authentication** — session-token auth with PBKDF2-SHA256 password hashing, bootstrapped via environment variables
- **Webhook integration** — Forgejo/Gitea PR webhook ingress for merge sync
- **AI usage statistics** — token and cost tracking per AI provider

### Fixed

- SignalR live updates not reflecting node state changes in real time
- Work item delete failing with FK constraint due to missing dependent checks
- Container build issues with work item UI view
- MCP server proxy fixes for work item operations
- Ellipsing of input/output textboxes in live loop run view
- Session handling and live view stability during running loops

### Changed

- WorkItemManager is now fully remote-backed; all writes hit the WorkItem Server first, then mirror to local sidecar
- Hard-cut all reads through WorkItem Server; local DB is sidecar only
- Pruned dead code per WorkItemServer-PRD alignment
- Tag-driven loop template resolution with per-tag autocomplete and repositoryId validation
