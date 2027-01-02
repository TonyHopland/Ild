# Development

Local development uses the same split architecture as production: the ILD API, the WorkItem Server, and a PostgreSQL database. The easiest way to satisfy infrastructure locally is to run the database and WorkItem Server from compose, then run the app and frontend from the host.

```bash
cp .env.example .env   # then fill in the required secrets
docker compose up postgres workitem-server
```

Compose refuses to start until `.env` sets `POSTGRES_PASSWORD`, `ILD_DB_PASSWORD`,
`WORKITEM_DB_PASSWORD`, `WORKITEM_API_KEYS`, `ILD_SESSION_TOKEN_PEPPER` and
`ILD_CONTAINER_SOCKET_HOST` (compose checks it even when the `ild` service is not
started; any path does while ILD runs from the host). The two
database passwords are written into the `ild_core` and `ild_workitems` roles the first
time the `postgres-data` volume is created, so the commands below reuse them rather
than naming a constant. Compose reads `.env` on its own, but your shell does not, so
each block below sources it first.

Postgres publishes no host port by default. **Uncomment the `ports` line on the
`postgres` service in `docker-compose.yml`** to run the backend from the host as
below, or to attach a psql/GUI client.

## Backend

```bash
set -a; . ./.env; set +a   # compose reads .env itself; your shell does not
export ILD_INITIAL_PASSWORD=letmein
export ILD_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=IldCore;Username=ild_core;Password=$ILD_DB_PASSWORD"
export ILD_INITIAL_WORKITEM_SERVER_URL=http://localhost:8081 ILD_INITIAL_WORKITEM_SERVER_API_KEY="${WORKITEM_API_KEYS%%,*}"
dotnet run --project ILD.Api
```

Sourcing `.env` also brings `ILD_SESSION_TOKEN_PEPPER` across, which is what makes a
sign-in survive switching between the direct run and compose. It is the one variable
here that is optional: `unset ILD_SESSION_TOKEN_PEPPER` and session tokens are hashed
unkeyed as they were before the pepper existed, which startup reports as a warning.

For the standalone WorkItem Server outside compose (it listens on 5001, so point ILD at
`http://localhost:5001`; an ILD that has a saved connection changes it in Settings):

```bash
set -a; . ./.env; set +a
export WORKITEM_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=IldWorkitems;Username=ild_workitems;Password=$WORKITEM_DB_PASSWORD"
dotnet run --project ILD.WorkItemServer
```

`WORKITEM_API_KEYS` comes from `.env` too — the sourcing line above already exported it.

## Frontend

This repo uses **Vite+** (the `vp` CLI). Do not use raw `pnpm`/`npm` installs.

```bash
cd frontend
vp install
vp dev
```

The frontend dev server runs on <http://localhost:3000> and proxies `/api` and `/hubs` to `http://localhost:5000` by default (override with `ILD_API_PROXY_TARGET`).

## Validation

A compiler, analyzer or lint warning fails the build, so fix it rather than suppress it.

```bash
dotnet build ILD.sln
dotnet test --project ILD.Tests/ILD.Tests.csproj
dotnet ILD.Tests/bin/Debug/net10.0/ILD.Tests.dll -class "*.MyTests"   # one class, after a build

cd frontend
vp check                                          # format + lint + type-check
vp test --run                                     # every Vitest project: jsdom, node and the stories
vp test --run src/components/Sheet.test.tsx       # one file
vp run e2e                                        # build, then Playwright
```

In an ILD run, use the `dotnet`, `docs`, `frontend`, `lint`, `storybook` and `e2e` checks (`run_checks`), which install what they need.
There a command equal to a check's alias in `ild.config.json` answers from that check, so `vp test --run` is then `frontend`: jsdom
and node without the stories, which are in `storybook`. With file paths or `--fix` the real `vp` runs, after `vp install`.

The backend tests run on in-memory SQLite, on purpose: they need no Docker or database server, so they run in CI, on a
developer machine and in a run alike. Moving them to PostgreSQL was considered and rejected. What makes SQLite answer as
Postgres does is in `ILD.Tests/SqlitePostgresSemantics.cs`. The suite ignores ambient `ILD_*`, `AGENT_*` and proxy variables; a
test that needs one sets and restores it.

### Storybook

```bash
cd frontend
vp run storybook                          # http://localhost:6006
vp test --run --project storybook         # the story tests
```

A story sits next to its component as `Component.stories.tsx` and is also a test in headless Chrome, with no API or seeded
data. Stub a service in `beforeEach` with `spyOn` from `storybook/test`, and put what must hold, such as "the list scrolls
and stays in the viewport", in a `play` function. `.storybook/preview.tsx` gives every story the app's providers.

The browser tests use the system Chrome: `CHROME_PATH`, else `google-chrome` on `PATH`, else `/usr/bin/google-chrome`. In a run it is
the [`chrome` tool](configuration.md#chrome) of Settings → Tools. Do not run
`playwright install`. In a run, start the `storybook` preview profile and open
`/iframe.html?id=chat-chatsettings--open-over-transcript&viewMode=story` to look at one story.

### End-to-end tests

`frontend/e2e/*.spec.ts` runs the built app at 1440×900, and at 390×844 for a test tagged `@phone`. `e2e/support/app.ts` is the
mocked server: set its state before opening a page; a request it does not answer fails the test. Assert geometry and
visibility, and leave logic to unit tests. The whole suite stays under 60 seconds.

No trace is recorded by default, as it slows every test. To get one of a failing test, run that test alone with tracing on:

```bash
vp run e2e e2e/<file>.spec.ts -g "<test title>" --trace on
vp exec playwright show-trace e2e-artifacts/<test>/trace.zip   # needs a desktop
```

### Random exploration

The `explore` check lets [Bombadil](https://github.com/antithesishq/bombadil) click and type at random through a
throwaway, seeded Ild for 10 minutes. It is on demand, not a gate, and is run only when a person asks for it, for example
in a work item; agents do not run it on their own. Run it by name, `run_checks` with `checks: ["explore"]`. Like the
browser tests it needs Chrome: `CHROME_PATH`, else `google-chrome` on `PATH`. It needs no `.env` and no running
database, and leaves a preview running beside it alone.

`explore/spec.ts` holds what is explored (the taskboard, the work item dialog and the loop editor) and the properties:
Bombadil's defaults (no uncaught exception, unhandled rejection, console error or HTTP error page), and that the error
boundary never shows, the page never scrolls sideways, a saved work item or loop is the same after a reload, the board
agrees with the API once it settles, and the API answers the reads those last properties compare with.

#### The `seeded` preview

The check runs against a copy of the `seeded` profile of `ild.config.json`. To have it yourself, pick **seeded** in a work
item's Preview panel, or call `start_preview` with `profileName: "seeded"`, and sign in as `admin` / `letmein`. It brings a
PostgreSQL of its own (the binaries come from npm, pinned in `explore/package.json`), which is new and empty at every full
start, and `explore/seed.mjs` fills it through the API with a repository, three loops and a few work items. The scheduler
is paused, so nothing starts by itself, and there is no AI provider, so no agent can start.

#### Reading a trace

The check's log prints each violated property as it happens, with the actions around it, and names the trace file in
`explore/traces/`, which git ignores. With `explore/install.sh` run:

```bash
explore/node_modules/.bin/bombadil browser inspect explore/traces/<name>.trace     # actions, screenshots and violations
explore/node_modules/.bin/bombadil trace explore/traces/<name>.trace --json         # one object per state
```

To replay it, start `seeded` anew (the trace began on fresh data) and pass the trace to `--reproduce`, with the port of its
`app` service:

```bash
explore/node_modules/.bin/bombadil browser test --headless --no-sandbox --reproduce explore/traces/<name>.trace \
  --output-path explore/traces/replay.trace http://127.0.0.1:3100 explore/spec.ts
```

Do not count on a replay: it stops with `reproduction and original test diverged!` as soon as the page does not offer the
recorded action, often within seconds. Write the screenshots out with
`bombadil trace <trace> --state 40..50 --screenshots <directory>` and reproduce by hand. A violation says that a property
failed, not that Ild is wrong; check the property against the screenshots first.

## Database migrations

Migrations are scaffolded from model changes, which `MigrationRuleTests` checks:

```bash
dotnet tool install --global dotnet-ef   # once
dotnet ef migrations add <MigrationName> --project ILD.Data   # or ILD.WorkItemServer
dotnet ef database update --project ILD.Data                  # needs that database's connection string, as above
```

## Preview

If a repository defines `preview.profiles` in `ild.config.json`, ILD can start and manage long-running QA services inside a worktree. The work item dialog exposes preview controls, and the same API surface is available to AI tools. `POST /api/v1/workitems/{id}/preview/start` accepts optional `profileName`, `skipInstall`, `publicHost`, `portOverrides`, and `wait` values.
