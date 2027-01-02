# ILD — In-Loop Development

> ⚠️ **Heads up:** ILD is a vibecoded app, built to make experimenting with different AI workflows easy. There are no guarantees that it works, and things may break without warning. Use it at your own risk.

ILD runs coding agents on your work items, in loops you design. You put work on a taskboard; ILD picks it up, runs it through a loop template in its own git worktree, stops wherever the loop wants a human, and usually ends in a pull request. A standalone WorkItem Server holds the board, so several ILD instances can share one.

A loop is a versioned, visual template made of `Start`, `Cmd`, `AI`, `Human`, `Prompt`, `Set Variable`, `Check`, `PR`, `Condition` and `Cleanup` nodes. AI nodes run an agent CLI — `opencode`, `pi`, `claude-code`, `copilot`, `codex` or `agy` (Google Antigravity) — inside the worktree.

## What ILD does

- **A shared board.** Work items from Backlog to Done, with dependencies, tags and linked pull requests, on a WorkItem Server that lets several ILD instances claim work without stepping on each other. A card says when another ILD has the item.
- **Loops you design.** Versioned templates with retries, failure routing, human gates and pull request handling, built by hand or with the AI chat. A run survives a crash or restart.
- **The agents you choose.** Each AI node picks its agent by tag, so one loop can plan with one model and review with another.
- **A container per run.** Every run gets its own container (a pod on Kubernetes) and its own branch against a GitHub, Forgejo or Azure DevOps repository, and a live preview of the project's own services to test before merging.
- **An AI chat on every page**, which knows the work item you have open, plus scheduled chats for retros and recurring checks.
- **Guardrails and numbers.** Agents reach the network through a Whitelist or Blacklist, with a traffic log; analytics show what each agent, loop and chat costs.
- **Hands off or hands on.** Items start themselves from the Work queue or by hand, the UI updates live, and it works on a phone.

## Quickstart

The supported deployment path is the checked-in Docker Compose stack, on Docker or Podman. ILD runs every agent in a container of its own on that engine, so it needs the engine's socket:

```bash
git clone <this repo> ild && cd ild
cp .env.example .env
# fill in the required secrets and ILD_CONTAINER_SOCKET_HOST before continuing
docker compose up -d --build    # or: podman compose up -d --build
```

Compose refuses to start until `.env` supplies the five secrets it treats as required: `WORKITEM_API_KEYS`, `ILD_SESSION_TOKEN_PEPPER`, and the three database passwords. Generate each with `openssl rand -hex 32`. Set `ILD_INITIAL_PASSWORD` as well — compose does not enforce that one, but without it the first login has no account to create. `ILD_SECRET_KEY` is optional but strongly recommended: without it, provider API keys and repository `.env` files are stored in the database in plain text.

It also needs `ILD_CONTAINER_SOCKET_HOST`, the path of your Docker or Podman socket on the machine the engine runs on; `.env.example` leaves it empty and lists the usual paths in a comment (rootless Podman is the recommended engine). A socket of the host's `root` group, as rootful Podman on Linux has, also needs `ILD_CONTAINER_SOCKET_GRANT=1` (the socket goes to the gid `ILD_CONTAINER_SOCKET_GID`, default 10099), which makes ILD root-equivalent on that host. See [Which socket](docs/deployment.md#which-socket).

This starts `postgres` (compose network only), `workitem-server` (8081), and `ild` (8080), and builds the runner image agents run in. Keep ILD on port 8080 outside its container too. Open <http://localhost:8080> and log in with `admin` (or your `ILD_USERNAME`) and the `ILD_INITIAL_PASSWORD` you supplied. That value is used at the first sign-in only: change the password in Settings → User, and ILD warns you until you do.

See [docs/deployment.md](docs/deployment.md) for volumes, bind mounts, and first-startup behavior, and [docs/development.md](docs/development.md) to run from source.

## Screenshots

### Getting started

On a new install the empty taskboard shows a **Set up ILD** checklist: a code host and repository, an AI provider, a loop and a first work item.

**1. Add a provider and its agents** — under **Settings → AI Providers**, pick the coding agent CLI to run (`opencode`, `pi`, `claude-code`, `copilot`, `codex` or `agy`) and optionally its settings (the model, MCP servers and anything else, as that CLI writes them). The provider gets its first agent; add more with their own settings, and give them tags. An AI node whose tag matches runs on that agent; the rest run on the default one. CLIs that sign in with a subscription, like Claude Code, are logged in once with the provider's **Sign in** button. **Configure in CLI** opens that CLI to change its settings in its own menus, and saves what you approve.

![Add an agent](docs/screenshots/AddAgent.png)

**2. Add a repository** — **Settings → Repositories** groups repositories under the remote provider that hosts them (GitHub, Forgejo or Azure DevOps). A repository needs a name, a clone URL and a default branch; a custom `.env` is handed to its previews without ever being written into the worktree, so secrets stay out of the repository. Issues may live on another server than the code.

![Add a repository](docs/screenshots/AddRepository.png)

**3. Create a work item** — **New work item** on the Taskboard takes a title, a Markdown description, attachments, the repository and tags, and you pick the loop that runs it from cards. **Create and queue** puts it in the Work queue, where the scheduler starts it; **Save to backlog** keeps it for later.

![Create a work item](docs/screenshots/NewWorkItem.png)

### Features

**Taskboard** — every work item, from backlog to done, in one view. Each card in the Work queue says why it waits or that it is ready; ILD starts the top-most item that can start, so a waiting one doesn't hold up those below it. A running card carries the node it is on and how long it has been running; a parked one says why it stopped, down to the PR's CI and review verdicts. Each card names the loop it will run. Drag a card, or press Left and Right on it, to move it: that does what the work item dialog does, columns that cannot take it step back, and abandoning a live run asks first.

![Taskboard](docs/screenshots/TaskboardOverview.png)

**AI chat** — a chat bubble on every page, wired to the same work-item tools the loops use. Ask it what is on the board and it reads the real one; tell it to file something and the card is there when you close the panel. It knows which work item you have open, so you can ask about that one directly — what its run is doing, why a step failed, what its branch changes.

![AI chat](docs/screenshots/ChatWorkItems.png)

**Scheduled chats** — a chat can start itself on a timer with a prompt you set. Run a weekly retro: the agent reads the loop analytics, the paths runs took, the feedback you gave and the review comments they got, and proposes changes to loop templates and global variables for you to approve, so the loops get better at your work week by week. Or run a nightly check that files a work item for whatever it finds. On the Chat page, chats a schedule started carry a clock mark, and starred ones stay at the top.

![Scheduled weekly retro](docs/screenshots/ScheduledChatRetro.png)

**Loop Editor** — build loop templates visually by wiring together `Start`, `Cmd`, `AI`, `Human`, `Prompt`, `Set Variable`, `Check`, `PR`, `Condition` and `Cleanup` nodes; named groups, a minimap and **Tidy up** keep a large one readable. New installs come with four loops. `Develop` takes a work item from plan to pull request: it develops, runs the repository's checks and reviews, then runs a retro. It stops when an agent needs your answer, or before the pull request if Open PR is set to Ask. `Prototype` builds a prototype and refines it with you in a live preview. It is the one in the picture. `Ask` is where you ask an agent about the code and talk it through; nothing is changed. `Review` reviews a co-worker's branch and posts the findings on their pull request when you say so ([how to set it up](docs/domain-model.md#reviewing-a-co-workers-branch)). `Develop`, `Prototype` and `Review` use the agent tags `Planner`, `Developer` and `Reviewer`; with no agent holding a tag, the node runs on the default agent, so the loops work without setup. You don't have to wire by hand: the AI chat on the Loop Editor builds or changes the loop on the canvas with you, and saving stays with you.

![Loop Editor](docs/screenshots/LoopEditorExample.png)

**Run timeline** — the Runs tab draws the path a run took on a map of its loop, whose node groups open and close there too, with what it cost in dollars and tokens, and lists it node by node: open one to see what it was given and what it produced. A failed node can be retried or resumed, with a note to the agent.

![Run timeline](docs/screenshots/RunTimeline.png)

**Needs you** — one inbox for every item waiting for you: a question, a failed node or a pull request. Pick one on the left and answer it on the right; each answer says where the run goes next. When the next item opens by itself, its answers wait about a second, so a double press does not answer it unread.

![Needs you](docs/screenshots/NeedsYou.png)

**Human gates** — when a loop reaches a `Human` or `PR` node it parks and waits. The work item's Action tab shows why, with the pull request's state and review thread and one button per way out — here **Merge**, **send_back** and **Reject**. When the agent has to ask before it comments on the pull request, **PR details** lists what waits for your approval, with a button that scrolls to the card where you approve or reject it.

![Human gates](docs/screenshots/HumanFeedbackPr.png)

**Auto-merge** — not every change needs you at the end. Give a work item the Merge permission and ILD merges its pull request once its CI checks are green and no reviewer has requested changes. If the merge can't go through, the item says why and asks you to merge it by hand. Set Merge back to Ask before then and nothing merges. Nothing merges while ILD is down.

**Files diff** — the Files tab shows the exact git diff produced by the AI agent inside its isolated worktree, so you can review every addition and deletion before the branch is pushed or a PR is opened. The Code view shows the whole file with the added and changed lines highlighted and a mark where lines were removed, and the editor numbers its lines.

![Files diff](docs/screenshots/FilesDiffView.png)

**Preview** — the Preview tab boots the project's own services inside the run's worktree, on ports allocated for that run, and gives you a link to open and test the AI's changes live before they are merged. Which services, and how they start, comes from [`ild.config.json`](docs/configuration.md#ildconfigjson) in the repository root.

![Preview](docs/screenshots/PreviewRunning.png)

**Network** — agents reach the outside world through one proxy, and every attempt is on the record: a Whitelist or a Blacklist, a live log of what was tried and what happened to it, and an **Allow** button on a blocked row that no rule covers yet. Forwards relay a named destination on loopback for the clients that cannot be pointed at a proxy — databases, caches, mail.

![Network](docs/screenshots/SettingsNetwork.png)

**Run analytics** — what the loops and chats actually cost. Totals and per-day spend, broken down by agent, by loop template and by chat, so an expensive template is visible before the bill is.

![Run analytics](docs/screenshots/AnalyticsCost.png)

**On your phone** — on a small screen the board shows one column at a time behind a row of status tabs, with a tab bar along the bottom that counts what needs you. A work item's Action tab keeps the review thread and the answer buttons within reach, so a pull request can be merged from the sofa, and chats open full screen.

<p>
  <img src="docs/screenshots/MobileTaskboard.png" alt="Taskboard on a phone" width="260">
  <img src="docs/screenshots/MobileAction.png" alt="Answering a pull request gate on a phone" width="260">
  <img src="docs/screenshots/MobileChat.png" alt="AI chat on a phone" width="260">
</p>

## Documentation

| Doc                                        | Contents                                                    |
| ------------------------------------------ | ----------------------------------------------------------- |
| [Architecture](docs/architecture.md)       | Service split, module boundaries, realtime channel          |
| [Domain model](docs/domain-model.md)       | Core concepts, node types, and the AI execution model       |
| [Configuration](docs/configuration.md)     | Environment variables and build-time container options      |
| [Settings](docs/settings.md)               | What each Settings page is for and how to use it            |
| [API surface](docs/api.md)                 | ILD and WorkItem Server endpoints, SignalR hubs, versioning |
| [Deployment](docs/deployment.md)           | Compose stack, volumes, images, first-startup behavior      |
| [Development](docs/development.md)         | Running from source, validation, migrations, Preview        |
| [Troubleshooting](docs/troubleshooting.md) | Common operational issues                                   |
| [CONTEXT.md](CONTEXT.md)                   | Deep engineering reference and domain glossary              |
| [PRD.md](docs/PRD.md)                      | Product requirements and scope                              |

## License

See [LICENSE](LICENSE).
