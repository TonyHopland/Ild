# A person can open an agent's own CLI on a parked run

When a run goes off track, an answer or a resume note were the only ways to steer its agent. The Container tab has a shell, but a CLI started there has no model sign-in, no ILD tools and none of the agent's settings, and signing in by hand would leave a real credential in the run's home, which [ADR-0031](./0031-the-model-gateway-holds-the-subscription-credentials.md) exists to prevent. So **Open agent** starts a configured agent's own interactive CLI in the run's worktree and container, set up as a run's agent is.

- **The launch belongs to the adapter.** The adapter says whether its CLI can be opened, and why not; builds the launch from the setup its headless launch uses (merged settings, gateway placeholder or credential by the same rule, ILD tools, permission bypass), with whatever keeps first-run prompts away; and saves the sessions the CLI wrote. Nothing above it names a CLI. Under [ADR-0009](./0009-adapter-feature-parity.md) **every adapter is to provide this launch**. Claude Code has it; Codex, Copilot, OpenCode, Pi and Antigravity follow in the next step, and report themselves as not available until then.
- **A terminal holds its run.** While one is open nothing advances the run, and only one is open per run. A person's answer or resume is refused with 409 and `code: "agent-terminal-open"`, which is not "the run has moved on": the question is still open. Automatic progress waits: a pull request poll leaves what it saw unrecorded, a webhook is replayed after the terminal closes, and an automatic resume comes round again. Cancelling and cleaning up end the terminal first. The open holds a slot under both the agent's and the provider's parallel limit.
- **However it ends, everything it held is given back**: the process, the gateway and agent tokens, the slot and the hold. The hold is in memory, so a restart leaves no run blocked, and startup already revokes every agent token.
- **A new session never becomes the loop's.** Continuing the run's own session continues the conversation an AI node resumes. Sessions started in a terminal are listed for continuing, and never recorded as the run's.

## Consequences

- The session is saved while the terminal is open and as it closes, so a lost connection costs at most the turn in progress.
- Every webhook for a run with a terminal open is held in memory until it closes. If ILD stops unexpectedly meanwhile, those deliveries are lost, and the pull request poll is what finds the change.
- Where runs execute on ILD's own machine there is no run home, so what keeps first-run prompts away (onboarding, the worktree's trust, the permission bypass, an API key placeholder's approval) is added to the ILD user's own `~/.claude.json` and `~/.claude/settings.json`, the home the headless launch already shares. Other keys are kept, and a file that cannot be read refuses the open.
- A merge is refused while a terminal is open, before anything reaches the forge, and a restore of a backup is refused while any is open.
- A person who signs the CLI in by hand inside the terminal still writes their own credential into the run's home. ILD never does.
- There is no reattaching: a page refresh ends the terminal.
