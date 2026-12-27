# AI providers have two tiers: a provider with its login, and agents under it

An AI provider held both the login and the settings, so one Claude Code entry for Opus and one for Sonnet meant setting everything up twice. Like remote providers and repositories, they are now two tiers: a **provider** holds the type, sign-in or token, base URL and binary path, one JSON of the CLI's own settings, extra CLI arguments, the parallel limit counting all its agents together, and the network rules. An **agent** needs only a name; it holds tags (one holder per tag across all agents), its own values for any default setting, and an optional parallel limit of its own. Exactly one agent is the default. An agent cannot change what the login depends on: another token means another provider.

A setting an agent has no value for is read from the provider at each launch, so a change there reaches its agents at once. An agent's own value changes only what it names:

- **Settings** are merged as JSON Merge Patch (RFC 7396): objects merge key by key, `null` removes what the provider has, anything else, arrays included, is replaced. An agent stores only what differs, and can change one server's `env` or remove a server and keep the others.
- **Extra CLI arguments** merge per flag. A flag with the values after it is one unit, `--flag value` and `--flag=value` are the same flag, and a flag the agent sets replaces every use of it on the provider; the provider's other arguments stay, ahead of the agent's. Codex `-c`/`--config` overrides count per config key. The short and long form of a flag are the same flag, by pairs each adapter declares from its own CLI's help, since a letter means different things in different CLIs. There is no way to remove a provider's flag: it belongs on the agents that need it.

The merged result is validated as well as each value, and a provider save that would break one of its agents is refused and names it.

A launch needs room under both limits; the two slots are claimed and released together. The merge happens in one place (`AiAgentSettings`), which hands adapters a provider with the finished settings, so no adapter knows about the tiers. The sign-in terminal, model gateway, network rules and network log stay with the provider; everything that picks what to run on (node tags, the default, work item overrides, chats, schedules, chat titles) picks an agent, and usage is recorded under the agent's name.

An agent can move to another provider of its type, keeping its id and so everything that picks it. Its own values are worked out again: the merge patch and flags that give what it ran with before, nothing where that equals the new provider's value. What the merge rules cannot keep (the login, base URL, binary path, a flag only the new provider has, the shared limit, the provider's network rules) is listed by the server before the move.

An agent is deleted unless it is the default or a launch uses it; what named its tags falls back to the default, and a chat of it waits for another agent where its type can resume a session, and otherwise can only be read. A provider is deleted only without agents and without a launch still on its login, and never takes a CLI's own login with it, which every provider of the type shares.

## One JSON of the CLI's own settings

The model, the MCP servers and OpenCode's config were three fields, and MCP servers were written in a format of ILD's own that it translated for each CLI. Anything else a CLI can be told (hooks, permissions, a server's `cwd` or `timeout`) had no field and was lost. Now there is one JSON per provider and per agent, under the CLI's own names, with no list of allowed names. ILD knows only where the model and the servers are, and which entries it sets itself; those win at launch. Codex's TOML is converted both ways. Where a CLI keeps servers in a file apart from its settings, ILD splits the JSON at launch. The JSON is encrypted at rest.

- Each launch writes it where the CLI reads it. A CLI that reads from its home gets one of the run's own on ILD's machine (`CODEX_HOME`, `COPILOT_HOME`, Pi's agent directory, and for agy a `HOME` that links the rest of the user's), so settings never stay in ILD's home or reach another agent. Settings put into ILD's own home by hand no longer reach Copilot or agy runs, and their session files live in the run's home.
- Codex's `config.toml`, with any server secrets, sits in that `CODEX_HOME`. The agent can write it, so it is rewritten at every launch and deleted after it.
- Stored values are converted at startup, which also covers a restored backup. An older ILD cannot read the result.

## Consequences

- Each provider that existed got one agent with its name, tags and default mark and no settings, **under the provider's id**. Work item overrides are stored by id in the WorkItem Server's database, which the migration cannot reach, so the old ids had to keep resolving. The API's names keep "provider" where they carry that id (`aiProviderId`, `aiProviderOverrideId`, `aiProviderTag`).
- Since a provider and an agent can share an id, the two limits are counted apart.
- `/api/v1/aiproviders` is about the provider alone: its `name` is its own, and `tags` and the default mark are read on `/api/v1/aiagents`. Creating a provider still creates its first agent, under the provider's id, and takes that agent's name (`agentName`), tags and default mark; saving a provider afterwards changes no agent.
- The app shows an agent's merged settings by asking the server (`POST /api/v1/aiagents/preview`), which runs the launch's own merge, so the frontend holds no copy of the rules.
