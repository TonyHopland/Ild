# Permissions test plan

Manual checks to run on the `feature/permissions` branch before it is merged to main. The model is in [ADR-0047](adr/0047-work-item-and-actor-permissions-are-ask-or-allow.md), [ADR-0048](adr/0048-every-ask-is-one-request.md), [ADR-0049](adr/0049-the-ild-block-carries-item-facts-in-the-workitem-server-contract.md) and [ADR-0050](adr/0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md); the words are in [CONTEXT.md](../CONTEXT.md) under **Permission**, **Request**, **Scope** and **Chat permissions**.

The automated suites run on SQLite. Nothing in them has run the migrations on PostgreSQL, so part 4 is the only check of them and must be done first, on a copy of a main database.

How to read a check: **Do** is the action, **Expect** is what must happen. "Request" means a row on the **Needs you** page that you can approve or reject; the agent is told the outcome.

## 1. Work item permissions (a run)

Use a repository with a remote provider, a work item with a linked issue, and a loop with an AI node and a PR node (the `Develop` loop). Open the item's **Permissions** panel and set one permission at a time; leave the others at their defaults (Open PR and PR comments Allow, Merge, Issue comments and Edit Ask).

| Permission | State | Do | Expect |
| --- | --- | --- | --- |
| Open PR | Allow | Run the item to the PR node. | The pull request is opened without a stop. |
| Open PR | Ask | Run the item to the PR node. | The run stops before it pushes and shows branch, target, title and description in Needs you. **Approve** opens the PR; on a second run, **Reject** with a reason follows `on_rejected` and the agent sees the reason. |
| Merge PR | Allow | With CI green, let the run reach `PrAwaitingMerge`. | The pull request merges without you. |
| Comment on PR | Allow | Leave a review comment, let the agent answer. | Replies and resolves are queued and sent at the PR node's next visit; `withdraw_pr_write` removes one before that. |
| Comment on PR | Ask | Same. | Each reply, resolve or comment is a request. PR details lists it under **Waiting for your approval**, counted in "n pending", and its **Show** button scrolls to the card. Approving releases it to the queue, its line moves to **Waiting to go out on the pull request**, and it is sent at the next visit; a rejected one is never sent. Switching the permission to Allow with writes queued sends what is queued. |
| Comment on issue | Allow | The agent calls `comment_on_issue` on the linked issue. | The comment is posted at once. |
| Comment on issue | Ask | Same. | An `issueComment` request; nothing posted. Approve posts it. Change the linked issue first: the request goes Stale. |
| Create follow-up work items | Allow | The run creates a work item. | It lands in the Backlog; the run edits items it created at once. |
| Create follow-up work items | Ask | Same. | A `createWorkItem` request with the run as requester, and a `workItemEdit` request for each edit of an item it created. The run keeps going. |

Also check: an item created after the permissions arrived gets its repository's defaults; the `AutoMerge` and `HIL` tags on it grant nothing; the agent's prompt at the start of the run lists the five item permissions and `get_permissions` agrees with the panel.

## 2. Actor permissions (a chat and a grant)

Run each row for a **chat** (start it with the permissions under its settings) and for a **grant** (Settings → Share with an AI, then call the MCP tool or the agent route with its token). For each row set the permission, then make the call on an item **inside** the scope, then **outside** it.

| Permission | Off | Ask | Allow |
| --- | --- | --- | --- |
| Create new work items | Refused (403). | A `createWorkItem` request. Approve creates it in the Backlog. | Created at once. |
| Edit work items (title, description, tags, dependencies, delete an item it created) | Refused, no request. | Every such call is a request. | Inside scope done; outside scope a request. |
| Manage runs (start, queue, reorder, pause, resume, stop, answer, merge, PR comment, issue comment) | Refused, no request. | Every such call is a request. | Inside scope done, and merge and the two comments then follow the item's own permission; outside scope a request. |
| Pull branch, preview and services, preview config, taking back a queued PR write | Refused, taking back your own queued write included. | A chat does them inside its scope; a grant does them inside its scope. | A chat does them on any item; a grant inside its scope only. |
| Change global variables, change loop templates | Always a request, whatever the switches say (even all Off). | Always a request. | Always a request. |

Scope, for a chat and a grant, with the permission set to Allow:

- **own**: items it created follow their own permissions; any other item is a request. A chat cannot follow items. A grant reads only the items it created and the backlog.
- **selected**: add an item to the selected list (search by id or title). Items on the list behave like its own; one not on it is a request. Remove it and the next call of a turn already running is a request. A grant also reads the conversation, review, CI log and worktree of selected items.
- **all**: every item follows its own permissions. A chat can follow any item and is woken when its run parks, completes or fails; deleting the item ends the follow.

Further checks:

- A new chat has scope own, create and edit Allow, manage runs Ask. A new grant has scope own and every permission Off: it writes nothing, and a settings change is still a request. A schedule's chat holds the schedule's permissions.
- Change a permission mid-chat: the transcript shows one line with old value, new value and time, and a turn already running obeys it at its next call. A chat cannot change its own permissions (no route or tool does).
- A grant: revoke it or let it expire; its pending requests stay pending and are decided on **Needs you**, not from the grant's page, which lists them. Renew it: the permissions chosen again apply.
- **Merge = Ask** (the item's permission, with a chat or grant acting inside its scope): a `merge` request appears and nothing merges. **Approve** merges; a red, draft or conflicted pull request is refused with the reason and the request stays pending. Merge = Allow merges once CI is green, also a pull request opened before the permission changed; the provider's auto-merge stays off. A pull request without CI, or one the provider blocks, is not merged and its PR details say why. Merge set to Ask before CI turns green merges nothing. A merge the provider refuses shows its reason and is not tried again; push a new commit and, once CI is green, ILD tries once more.
- A request: only a person decides; a withdrawn request disappears from Needs you; the requester is told approved, rejected or stale on its next turn or through `list_requests`.

## 3. Repository defaults

In **Settings → Repositories**, open a repository's default permissions.

- Change the defaults, create a work item: its panel shows the new defaults. An existing item keeps its own values.
- Switch the panel between repositories without saving: it shows the other repository's defaults and nothing is saved by the switch.
- Save defaults with a failed network (stop the API): the error is shown and the panel keeps what you typed.

## 4. Data migration checks (operator)

### 4.1 Restore a main database

```bash
# a dump of both databases taken from a main install
createdb -h localhost -U postgres IldCore_copy
createdb -h localhost -U postgres IldWorkitems_copy
pg_restore -h localhost -U postgres -d IldCore_copy ild_core.dump
pg_restore -h localhost -U postgres -d IldWorkitems_copy ild_workitems.dump
```

Note the row counts before migrating:

```sql
-- IldCore_copy
SELECT 'ChatSessions' t, count(*) FROM "ChatSessions"
UNION ALL SELECT 'ChatControlledWorkItems', count(*) FROM "ChatControlledWorkItems"
UNION ALL SELECT 'ExternalAgentGrants', count(*) FROM "ExternalAgentGrants"
UNION ALL SELECT 'ChatSchedules', count(*) FROM "ChatSchedules"
UNION ALL SELECT 'IssueCommentProposals', count(*) FROM "IssueCommentProposals"
UNION ALL SELECT 'GlobalVariableProposals', count(*) FROM "GlobalVariableProposals"
UNION ALL SELECT 'HumanInputProposals', count(*) FROM "HumanInputProposals"
UNION ALL SELECT 'LoopTemplateProposals', count(*) FROM "LoopTemplateProposals";
-- IldWorkitems_copy
SELECT count(*) FROM "WorkItemEditProposals";
SELECT count(*) FROM "WorkItems" WHERE "TagsJson" ILIKE '%AutoMerge%' OR "TagsJson" ILIKE '%HIL%';
```

### 4.2 Apply the migrations, in order

```bash
dotnet tool install --global dotnet-ef   # once
export ILD_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=IldCore_copy;Username=postgres;Password=..."
dotnet ef database update --project ILD.Data
export WORKITEM_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=IldWorkitems_copy;Username=postgres;Password=..."
dotnet ef database update --project ILD.WorkItemServer
```

Expect both to finish without an error. To read the SQL first: `dotnet ef migrations script 20261212145101_AddIssueCommentProposals --project ILD.Data` and `dotnet ef migrations script 20261212143334_AddWorkItemLinkedIssueUrl --project ILD.WorkItemServer` (every copy runs before the drop it depends on). Alternatively start the branch against the copies; it migrates on start.

### 4.3 Check the data

Start ILD and the WorkItem Server on the copies (`ILD_DB_CONNECTION_STRING`, `WORKITEM_DB_CONNECTION_STRING`), sign in, then compare with the counts from 4.1.

1. **Tags to permissions.** Open an item that had `AutoMerge` and one that had `HIL`, both created before the branch: Merge is Allow on the first, Open PR is Ask on the second, every other permission the repository default. An item created after the branch started gets the defaults and its tags grant nothing. `SELECT "Id", "IldJson" FROM "WorkItems"` (WorkItem Server) shows the block once the item was read.
2. **Proposals to requests.** `SELECT "Kind", "State", count(*) FROM "Requests" GROUP BY 1, 2` on IldCore: `issueComment` equals the old `IssueCommentProposals`, `globalVariable` the old `GlobalVariableProposals`, `answerRun` the old `HumanInputProposals`, `loopTemplate` the old `LoopTemplateProposals`; pending ones are `pending` and appear on **Needs you**, approved and rejected ones keep their decider, a superseded one is `stale`. Sample one of each kind and compare its payload and requester with the old row (the old tables are gone; use the dump).
3. **Edit proposals to requests.** `"WorkItemEditProposals"` is gone from the WorkItem Server and `"EditRequestHandover"` holds one row per old proposal until ILD imports them. After ILD has started once, `workItemEdit` rows on IldCore equal the old count (each under its old id), and `EditRequestHandover` is empty. Restart ILD: no duplicates.
4. **Chats.** `SELECT "Id", "Permissions_Scope", "Permissions_CreateWorkItems", "Permissions_EditWorkItems", "Permissions_ManageRuns" FROM "ChatSessions"`: edit is the old act; manage runs is the strictest of the old act, control and answer; create is unchanged. The old variable and template switches are gone.
5. **Grants.** A Read only grant has every permission `off`, scope `own`; a Full grant has create `allow`, edit `allow`, manage runs `ask`; a Control grant has manage runs `allow`, scope `all`. A grant's expiry and token still work.
6. **Schedules.** A row that held act `allow`, control and answer `off` now has manage runs `ask`; the others keep the strictest of the three old values.
7. **Controlled list.** `ActorSelectedWorkItems` rows with a `ChatSessionId` equal the old `ChatControlledWorkItems` rows (same ids, same work item ids); the chat's settings list the same items.
8. **Old columns gone.** `ChatControlledWorkItems`, `ChatSessions.ControlLevel`, `ChatSessions.AllowCreateWorkItems` and `ExternalAgentGrants.Scope` no longer exist, and `__EFMigrationsHistory` lists every migration of the branch.
9. **Auto-merge at the provider.** A pull request that the old version had armed with the provider's auto-merge (`PrAutoMerge` `Native` on its run) has it turned off at the provider within one heartbeat, and the run reads `Disarmed`; one already merged or closed reads `Disarmed` with nothing in its event log, and one whose auto-merge you already turned off at the provider reads `Disarmed` too.
10. **The `Develop` loop.** If it was unmodified it was replaced by the version without the "HIL?" and "Approve PR" steps; a changed one is left alone.

### 4.4 Result

Run on a PostgreSQL copy of a main database: 18 chats, 2 grants, 1 selected item, 9 old proposals and 3 edit proposals all arrived as the plan describes.
