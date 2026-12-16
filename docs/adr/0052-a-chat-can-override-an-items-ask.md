# ADR-0052: A chat can override an item's Ask

Amends [ADR-0047](0047-work-item-and-actor-permissions-are-ask-or-allow.md) and [ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md); builds on [ADR-0051](0051-three-actor-switches-and-settings-always-ask.md).

ADR-0047 and ADR-0050 made the item's own permission always win: a chat with Manage runs on Allow and the item in scope still asked when the item's Merge, Comment on PR or Comment on issue said Ask. An operator who trusts one chat to ship, say a release chat, had to approve every merge by hand or change the item.

## Decision

- **A chat setting, `overrideWorkItemPermissions`**: off by default, a column on the chat next to its actor permissions, read afresh at every check and written straight to the row, so a change holds from the chat's very next call.
- **The rule.** Off and Ask on Manage runs, and an item outside the scope, are decided as before. Otherwise the chat acts when the item's own permission allows it **or** the override is on. Only merge, comment on the pull request and comment on the issue have an item permission to override.
- **A comment on the pull request is queued, not posted.** The write is marked as cleared by the actor, so neither the queue (when it is placed) nor the PR node (when it drains the queue) holds it for the item's Comment on PR switch. A write the item's switch holds, or one an actor must ask first for, is held as before. Turning the override off later does not recall a write already queued: the setting applies to the chat's next call, and the queued write was cleared by the call that placed it.
- **What stays.** The act is still recorded as actor kind `Chat`, named "<chat title> (chat)". A merge still goes through the green-CI, no-conflict, no-changes-requested gate. The pull request heartbeat's automatic merge is driven by the item's Merge permission alone: the override never turns it on.
- **Chat only.** A grant never has it, and a schedule does not carry it, so a scheduled chat starts with it off. A run's `createWorkItems` = Ask is not covered: it concerns runs, not chats.
- **Operator only.** It is set on the New chat form (sent with `POST /chat` and stored when the chat is created, so it holds from the first message) and changed with the chat's settings route, outside the permissions patch so a grant cannot take it. No agent route or tool changes it or asks to change it. Each change is written into the chat as a visible line (old value, new value, time).
- **The agent is told.** The permissions block of the prompt, `get_permissions` and the agent API text say when the override is on, and each action's outcome in `get_permissions` follows from the same policy.
- **The operator sees it as an Off / Allow switch** directly under Manage runs, red on Allow, in the New chat form and the open chat's settings (never in a grant or schedule panel); with Manage runs on Off or Ask it says it has no effect, and the choice is kept.
