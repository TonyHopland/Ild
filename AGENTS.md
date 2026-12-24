<!--VITE PLUS START-->

# Using Vite+, the Unified Toolchain for the Web

This project is using Vite+, a unified toolchain built on top of Vite, Rolldown, Vitest, tsdown, Oxlint, Oxfmt, and Vite Task. Vite+ wraps runtime management, package management, and frontend tooling in a single global CLI called `vp`. Vite+ is distinct from Vite, and it invokes Vite through `vp dev` and `vp build`. Run `vp help` to print a list of commands and `vp <command> --help` for information about a specific command.

Docs are local at `node_modules/vite-plus/docs` or online at https://viteplus.dev/guide/.

## Built-in Commands vs Scripts

`vp <name>` runs a built-in command. `vp run <name>` runs a `package.json` script or a `vite.config.ts` task. Scripts cannot overwrite built-ins, so `vp dev` and `vp run dev` may do different things. Check `package.json` and `vite.config.ts` first, and run `vp run <name>` when the project defines a script or task with that name.

## Running Scripts

Run TypeScript and JavaScript files with `vpx <file>`, for example `vpx ./scripts/seed.ts --dry-run`. It handles enums, decorators, JSX, and tsconfig `paths`, so do not add `tsx` or `ts-node` to run scripts. `vpx --watch <file>` reruns the file when a file it uses changes, in place of `tsx watch`. `vp node <file>` runs plain Node.js.

## Tool Versions

Run `vp toolchain` to show versions and relationships in the active Vite+
release. Add a tool name to select part of the graph. For example, run
`vp toolchain vite`. Use `--global` to ignore the local `vite-plus` package. Use
`vp why <package>` to show the package-manager dependency graph.

## Review Checklist

- [ ] Run `vp install` after pulling remote changes and before getting started.
- [ ] Run `vp check` and `vp test` to format, lint, type check and test changes.
- [ ] Check if there are `vite.config.ts` tasks or `package.json` scripts necessary for validation, run via `vp run <script>`.
- [ ] If setup, runtime, or package-manager behavior looks wrong, run `vp env doctor` and include its output when asking for help.

<!--VITE PLUS END-->

## Running the frontend tests

Call `vp` directly, not through `node_modules` paths, `pnpm vite-plus`, `npm test` or `npx vitest`. In an ILD run,
use the `frontend`, `e2e`, `lint` and `dotnet` checks (`run_checks`), which install what they need; `lint` is `vp check`.

In a run, install dependencies first (`vp install`): until then `vp` comes from `run.tools` in `ild.config.json`
(change its version together with `vite-plus` in `pnpm-workspace.yaml`). In `frontend`, plain `vp test` and
`vp check` answer from the cached check; with file paths or `--fix` the real `vp` runs.

```bash
cd frontend && vp test                 # watch mode (in a run: the `frontend` check)
cd frontend && vp test --run           # one-shot (CI / agents)
cd frontend && vp test --run src/components/permissions/WorkItemPicker.test.tsx   # single file
cd frontend && vp check                # format + lint + type-check
```

## Storybook

Components are built and checked on their own in Storybook, without the API, the WorkItem Server or seeded data. Each story is also a test that runs in headless Chrome.

```bash
cd frontend && vp run storybook            # dev server on http://localhost:6006
cd frontend && vp run build-storybook      # static build into frontend/storybook-static
cd frontend && vp test --run --project storybook   # the story tests (the `storybook` check)
```

- **Where:** `Component.stories.tsx` next to the component, CSF3 with typed `Meta`/`StoryObj`. `.storybook/preview.tsx` loads the app's CSS and wraps every story in a `MemoryRouter`, the auth context, `WorkItemHubProvider` and, inside it, `ChatInboxProvider` (`src/AppProviders.tsx`, as the app nests them). SignalR is replaced by a stub that is always connected and hears nothing (`.storybook/main.ts`).
- **Mocking:** stub a service in the story's `beforeEach` with `spyOn` from `storybook/test` (for example `spyOn(workItemService, "getPage").mockResolvedValue(...)`), the way the jsdom tests use `vi.spyOn`. The spy is restored after the story.
- **When:** write a story for any new or changed visual component, with one story per state that matters (empty, loading, error, long content, many items, narrow width). Put what must hold, such as "the list scrolls and stays in the viewport", in a `play` function: layout and overflow cannot be checked in jsdom.
- **Browser:** the story tests use the system Chrome (`/usr/bin/google-chrome`; set `CHROME_PATH` where it is elsewhere) and never download one. Do not run `playwright install`; installs set `PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1`.
- **Plain `vp test --run` runs all three Vitest projects**, browser one included. The `frontend` check runs only `jsdom` and `node`, and the `storybook` check runs the stories, so the slow browser start stays off the quick check.
- **Looking at it:** start the `storybook` preview profile and open a story with the chrome-devtools MCP, for example `/iframe.html?id=chat-chatsettings--open-over-transcript&viewMode=story`.

## End-to-end tests

The built app in headless Chrome, at 1440×900, with the API and the SignalR hubs mocked in the browser. They check what neither jsdom nor a story can: pages and dialogs as the operator sees them.

```bash
cd frontend && vp run e2e   # build, then Playwright (the `e2e` check)
```

- **Where:** `frontend/e2e/*.spec.ts`. `e2e/support/app.ts` is the mocked server: set its state before opening a page. A request it does not answer fails the test. Share plain data with stories and tests through `frontend/src/test-fixtures/`.
- **What:** assert geometry and visibility, not only that an element exists. Logic stays in unit tests. A test tagged `@phone` also runs at 390×844.
- **Timing:** wait for UI state, never for time. The whole suite stays under 60 seconds.
- **A fix for a bug visible in the UI** adds an e2e test that fails without the fix, or switches on the `fixme` test that covers it.
- **A new page, dialog or main flow** adds at least one e2e test.

A frontend lint warning fails `vp check` and `vp lint` just as an error does, so fix it rather than suppress it.

.NET tests: `dotnet test ILD.Tests/ILD.Tests.csproj` (or `dotnet test --project ILD.Tests/ILD.Tests.csproj`, the form CI uses). To run a single test class, build first, then run `dotnet ILD.Tests/bin/Debug/net10.0/ILD.Tests.dll -class "*.MyTests"`. A compiler or analyzer warning fails the build in every configuration, so fix it rather than suppress it. The suite ignores ambient `ILD_*`, `AGENT_*` and proxy variables (`ILD.Tests/TestEnvironmentBaseline.cs` clears them); a test that needs one must set it itself and restore it.

## When to add a test

Every test costs time on each check round and in CI, so add one only when it can fail for a reason no other test would.

- **Worth it:** a behaviour that would otherwise break unnoticed (a rule's branches and limits, a permission or approval, a secret, a migration, recovery after a restart) and a fixed bug. Not the framework, a mock, or how the code is written.
- **Cheapest level that proves it, once:** a pure function or a service first; HTTP or a rendered page only for what exists there (routing, authorization, wiring, layout), with one success and one refusal rather than every case of the rule again.
- **Cases:** one per branch and limit, not one per value that takes the same path.
- **Keep it light:** share a web host per class (`IClassFixture`, stubs reset per test) unless a test changes host-wide state, use the smallest data that proves the point, and drive time with a fake clock instead of waiting.

## Changelog Entries

`CHANGELOG.md` follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). An entry is for someone
skimming to find out what changed. It is not a review artifact, a post-mortem, or a record of the work you
just did.

**Write the absolute minimum: one bold sentence saying what is different now. Usually nothing else.** A
second sentence has to earn its place and rarely does — if the change does not land without it, the first
sentence is worded badly rather than pitched too short.

- Present tense, and only what a user would notice.
- Omit changes that are not user-visible. Refactors, test scaffolding and internal renames get no entry.
- No mechanism: no jobs, matrices, endpoints, schemas, file paths or symbol names. Not even a summary of
  it. This is the most tempting material because it is the freshest in your mind, and the least useful to
  a reader who cannot act on any of it.
- No links — not to ADRs, docs, or issues. Anyone who wants more has the commit history and the PR.
- No justification: not what you rejected, not why it was hard.
- The size of the change is not the size of the entry. A large change usually earns a _shorter_ one,
  because there is more mechanism to leave out.

Good:

```markdown
- **Stop a chat reply mid-flight.** A red stop square sits beside **Send** while a turn is running and
  cancels it.
```

Bad — the same change, written as a post-mortem:

```markdown
- **Stop a chat reply mid-flight.** The chat bubble shows a red stop square to the left of **Send** for
  exactly as long as a turn is in progress, cancelling it over the new `POST /api/v1/chat/{id}/interrupt`.
  The endpoint checks ownership before cancelling, exactly as the per-chat delete does, and the button does
  not clear the busy state itself: the server persists the partial reply and announces it, so an
  interrupted turn ends through the same hub events as one that finished on its own and the transcript
  keeps what the agent had produced (flagged `interrupted`). A stop that loses the race to the turn
  finishing is a no-op rather than an error.
```

Every clause in the bad version is true. None of it belongs in a changelog.

## Database Migrations

NEVER manually write or edit EF Core migration files. Always use the EF Core CLI tools to scaffold migrations from model changes:

```bash
dotnet ef migrations add <MigrationName> --project <project-with-dbcontext>
dotnet ef database update --project <project-with-dbcontext>
```

Manually editing migration files is error-prone and will cause schema drift. The migration files are generated artifacts, not source of truth.

## Databases: PostgreSQL in production, SQLite only in tests

ILD runs on PostgreSQL only. Every deployment and every migration targets it.
The test suite runs on in-memory SQLite instead, on purpose: it needs no
Docker or database server, so the same `dotnet test` works in CI, on a
developer machine and in the ILD verification gate (which has no Docker), and
it keeps the suite fast. Moving the tests to PostgreSQL has been considered
and rejected for those reasons; do not propose it.

Production code must not be shaped around SQLite. When a query does not work
on SQLite, first prove it with a failing test, then fix it on the test side
(the test model, the test connection, the test data). Only if that is
impossible may production code work around it, with a one-line comment naming
SQLite and the test that needs it. A SQLite quirk is never a production data
problem: do not add migrations, data rewrites or schema changes to fix it.

Test-side fixes that make SQLite behave like Postgres for every test context
live in `ILD.Tests/SqlitePostgresSemantics.cs` (unique and primary key
violations reported as Postgres reports them, a Unicode `lower()`); the
central test factories (`TestDb`, `ApiFactory`, `ChatScheduleTestHost`) apply
them.

## Code style

Code is the explanation. No comments narrating what a change does or why.
Comments only for non-obvious invariants or workarounds (with a link).
No summary paragraphs in the diff. Prefer better names over comments.

Keep code, tests, docs and examples generic. NEVER reference the infrastructure
of the deployment you are running in: its hostnames, domains, IP addresses or
accounts. Use reserved example names instead (`example.com`, `*.example`,
`*.test`, `*.invalid`).

## WorkItem Server contract

The WorkItem Server API is a contract that may be implemented over external trackers (GitHub Issues, Azure DevOps). The rule is a split by kind of fact. **Item facts** that are Ild's own (today the work item permissions) belong in the versioned **Ild block** of the work item; an adapter maps the block or keeps it in its own side table. Adding a field to the Ild block is allowed and is not a reason to refuse a change; keep it additive (readers ignore unknown keys, writers keep keys they do not know) and bump the block's `version`. **Session facts** (runs, chats, follows, requests, attachment records) stay on the Ild instance, keyed by work item ID: do not add them to the contract. Do not add other fields, columns or endpoints for Ild-specific data outside the block. Only a human sets permissions: no agent route or tool writes them. The contract also carries each item's change history, with every mutation naming its actor in `X-ILD-Actor`; history reads return the actor's kind, detail and work item only as optional attribution, and a transition's reason is optional. See [ADR-0025](docs/adr/0025-workitem-server-contract-is-tracker-mappable.md) and [ADR-0049](docs/adr/0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md).
