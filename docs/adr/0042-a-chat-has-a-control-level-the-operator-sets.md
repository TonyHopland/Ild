# ADR-0042: A chat has a control level the operator sets

> **Superseded by [ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md) (2026-12-12):** the control level becomes actor permissions and scope; the controlled list stays as the list of scope `selected`; and the agent is now told its permissions, which reverses the rule that the level stays out of the agent API.


A chat could only create work items and propose edits. The operator wants a built-in chat to be able to follow a work item through its run without a human, with permissions set per chat and changed mid-chat. This record covers the level, its storage and its editing. What a level allows is set out in the amendments below, and wake-ups are [ADR-0043](0043-chats-are-woken-by-the-items-they-follow.md).

## Decision

- **Three levels, stored on the chat.** `ChatSession.ControlLevel`: `CreateAndPropose = 1` (what a chat does today, the default), `OwnAndSelected = 2` (full control of the work items this chat created and the ones on its controlled list) and `All = 3` (every work item). The numbers are stored. Existing chats migrate to level 1 and keep their tool groups. "Own" means created by this chat (`CreatedByChatSessionId`), not by another chat, a run or a grant. Reading is unchanged at every level.
- **The controlled list is rows, not a column.** `ChatControlledWorkItems`: one row per chat and work item, unique on the pair, removed with the chat. "Is this item on this chat's list" is one indexed lookup; the follows of ADR-0043 are recorded the same way. The work item lives on another server, so its id is not a foreign key: an item that is deleted leaves its row, which the operator sees as gone and can remove.
- **Read from the row at every check, never carried in the token.** `IChatControlPolicy.MayControlAsync(AgentCaller, WorkItemView)` beside `IAgentSessionResolver` reads the chat row and the list row afresh, untracked, on each call. Nothing about the level or the list is in the per-turn agent token or its claims, and `AgentToken` gets no column. A change therefore holds from the next check, also for a turn already running: taking control away must not wait for a long turn to end. The policy is false for any caller that is not a chat and for a chat that no longer exists. The control routes call it through `IWorkControlPolicy`.
- **Writes go straight to the row.** A change to the level, the tool groups or the list is written in one transaction with its transcript line: the level and tools by `ExecuteUpdate` on the chat row, removals by `ExecuteDelete` and additions by a plain insert of list rows. None of it goes through a tracked copy of the chat, as a rename does not, so a running turn's tracked copy of the chat cannot save an older value back over it.
- **Tool groups become editable mid-chat.** `ToolAllowlistCsv` is no longer fixed for the chat's life. It is read when each turn starts and the agent process is started with it, so a change applies from the next turn; the settings panel says so.
- **Every change is visible in the transcript.** `ChatSettingChanges` holds one row per changed setting (what, old value, new value, time) and is merged into the transcript by time. It is a table of its own, not a `ChatMessage`: a running turn has already reserved the next message sequence for its reply, so a message written mid-turn would collide with it, and a settings line is neither an unread reply nor something the agent was told.
- **Only the operator changes them.** `PUT /api/v1/chat/{id}/settings` and the level and list on `POST /api/v1/chat` sit on the user-only surface like every chat route, so an agent token is turned away and an agent cannot change, or propose a change to, its own level, list or tool groups. Nothing here lets an agent read or change its own level: the level and list are never in the agent API or MCP (the control tools a level opens are in the amendments).
- **The operator is told at once, in every window.** `SettingsChanged` goes to the owner's inbox like `TitleChanged`. A chat at level 2 or 3 shows a badge in the chat header and in the chat list; a chat at level 1 shows none.
- **A schedule carries no level.** A chat a Chat Schedule starts begins at level 1, and the operator can raise it like any chat's. The schedule itself carries no level, so a timer never raises it.

## Amends

[ADR-0011](0011-context-aware-chat.md) (run lifecycle excluded from chat), [ADR-0037](0037-external-agents-use-expiring-revocable-grants.md) and [ADR-0039](0039-a-grant-can-be-given-control-of-work.md) ("run and chat agents never reach those routes"): a chat at level 2 or 3 now reaches them, as the amendments below say.

## Amendment: following work items (ADR-0043)

"Chat follows work items" is [ADR-0043](0043-chats-are-woken-by-the-items-they-follow.md). `ChatFollowedWorkItems` sits beside the controlled list, and lowering the level or taking an item off the list also ends the follows the chat can no longer hold. The chat's turn at a stop is still bound by the level, which is read at each call.

## Amendment: what a level allows (ADR-0039, ADR-0018)

The level gives a chat the control tools, so "run and chat agents never reach those routes" no longer holds for a chat at level 2 or 3. What each level may do is in the chat amendments of [ADR-0011](0011-context-aware-chat.md), [ADR-0037](0037-external-agents-use-expiring-revocable-grants.md) and [ADR-0039](0039-a-grant-can-be-given-control-of-work.md); what a chat reads and when a change holds are in CONTEXT.md under **Control level**. Whatever the level, a chat may not answer or resume a run parked on the AI step limit ([ADR-0018](0018-global-ai-traversal-cap.md)).

## Amendment: the operator can stop a chat creating work items

Every level lets a chat create work items, and an operator may want a chat that steers existing work without adding to it. `ChatSession.AllowCreateWorkItems` is a setting of its own beside the level, not a fourth level: it can be off at any level, so a chat at `OwnAndSelected` or `All` can control what it covers and still create nothing. It is on by default, and existing chats migrate with it on, so nothing changes until the operator turns it off. A chat a schedule starts has it on.

It follows the rules above for the level. The operator sets it on the start form and changes it in the chat's settings; the change is written straight to the row with its transcript line ("Create work items: Allowed → Not allowed") and announced with `SettingsChanged`. `IChatControlPolicy.MayCreateWorkItemsAsync` reads it from the chat row afresh, untracked, on every create, and it is never carried in the agent token, so turning it off holds at once, also for a turn already running, and turning it on needs no new token. While it is off, `POST /api/v1/agent/workitems` answers a chat 403 ("This chat may not create work items. The operator can allow it in the chat's settings.") and creates nothing, and each turn's prompt tells the agent so it proposes instead of retrying. A chat that no longer exists may not create. It limits chats only: runs, grants and signed-in users create work items as before.
