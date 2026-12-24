# A provider's settings can be made in its CLI's own menus

Setting up a provider meant looking up a model's exact name and writing MCP servers as JSON by hand, while each CLI has menus for this and its agent can set up a server itself. The provider's terminal opened the CLI, but kept only the sign-in. **Configure in CLI** opens the CLI with a provider's or agent's settings loaded and, when it closes, offers what changed to be saved into its settings JSON (ADR-0054).

- **A throwaway home, not a run.** The CLI gets an empty home holding only what is written from the settings, in the CLI's own files, and the same credential rules as a run's agent. It shares the disposable container of the sign-in terminal, not the chats' home, so nothing it installs or writes outlives it.
- **Settings go in files, not flags**, so the CLI's menus show and change them. ILD's own MCP server and gateway entries are not listed as settings.
- **What changed is the difference between two reads**: the home as written, and as left. Every setting is read, under the CLI's own names; what the CLI writes for itself (trusted folders, notices shown, version markers) is neither saved nor listed. It is saved as a merge patch, never as a copy of a file, so inheritance and editing by hand keep working, and an agent saves only what differs from its provider. The review shows each setting's old and new value. What is not a setting (installed files, another provider's models) is listed as not kept, with why.
- **A person saves it.** An agent in the terminal can write these files, and an MCP server runs in every later run. The review is held in memory for a short while, the browser sends back only its id, values that may be secret are masked, and a setting changed in ILD meanwhile refuses the save.
- **The files are read as untrusted input**: a fixed list, never through a link, with a size limit. One that cannot be read means nothing can be saved.
- **A model can be left blank** where a CLI needs one (OpenCode, Pi), so that it can be picked there. Its agents say what is missing instead of launching.

## Consequences

- Where each CLI keeps a picked model and its MCP servers is not a public contract, so an update of a CLI can stop a change from being noticed. A session-only pick counts where the CLI records it.
- The home is not a run's: a server installed while configuring is not there in a run. The review warns when a server's command is not found.
- An ILD that restarts loses the reviews waiting to be saved.
