# ADR-0027: Global variables are human-owned; agents only ask for whole-value changes

> **Amended by [ADR-0051](./0051-three-actor-switches-and-settings-always-ask.md).** a variable change from a chat or grant is always a request; `changeGlobalVariables` and the direct change are gone.

> **Superseded in part by [ADR-0048](./0048-every-ask-is-one-request.md).** Proposals are now requests.

A **Global Variable** feeds every loop prompt on the instance, so an agent that could write one would change what every later run is told, with nobody asked. Agents (loop runs and chat sessions) read them with `get_global_variables`. An actor whose `changeGlobalVariables` permission is `allow` ([ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md)) writes one with `set_global_variable`; under `ask` the same call creates a request of kind `globalVariable` ([ADR-0048](0048-every-ask-is-one-request.md)) that applies nothing until a human approves it, and only the human surface can approve or reject one. `off` refuses the call. This follows [ADR-0022](./0022-agent-edits-are-human-approved-proposals.md), with three differences that come from what a global variable is.

- **A request is the whole new value.** There is no append or patch: the human approves exactly the text they see, diffed against the current value, and cannot edit it first. A request may name a variable that does not exist, which asks to create it; no request can delete one.
- **The snapshot is the variable's `UpdatedAt`**, or "missing" when there was no such variable. Unlike a work item's, a variable's `UpdatedAt` moves only when its value is written, so it is exactly the thing a request must not overwrite. Approving is one compare-and-set: the variable is written only if its `UpdatedAt` still equals the snapshot (or, for "missing", by an insert that does nothing if the name now exists), and every other pending request for it goes **Stale** in the same transaction. A human writing the variable on the page makes its pending requests Stale in the same transaction as the write.
- **Requests live on the ILD instance**, not on the WorkItem Server ([ADR-0025](./0025-workitem-server-contract-is-tracker-mappable.md)), and only reference the run or chat that made them. Deleting that run, its work item or the chat leaves its pending requests pending, to be decided on the Global Variables page, because a request has a place to be decided that does not depend on its source.

## Considered options

- **Let agents write global variables directly.** Rejected as the default: one agent's conclusion would silently become every run's instruction. It is allowed only where the operator set `changeGlobalVariables` to `allow`.
- **Append or patch requests.** Rejected: what is applied would differ from what the human read, and two patches could each look harmless and combine into something nobody approved.
- **Let the human edit a request before approving.** Rejected: the approved text would no longer be the agent's, and the agent would be told its request was approved. The human rejects it and edits the variable on the page instead.

## Consequences

- One source holds at most one pending request per variable: a newer one from the same run or chat supersedes its earlier one, and the database enforces it. A superseded request was never decided, so it is never announced.
- A value longer than the `globalVariables.maxLength` setting is refused when the request is made, with its length and the limit, so the agent can consolidate and try again in the same turn. Approve does not check the limit again.
- A chat learns the decisions on its next turn; a loop run reads them with `list_requests`.
