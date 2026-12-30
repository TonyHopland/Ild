# ADR-0030: A human answers a parked Human node; an agent's answer is a request unless the actor may answer

> **Amended by [ADR-0051](./0051-three-actor-switches-and-settings-always-ask.md).** answering a stop is part of Manage runs; `answerRuns` is gone.

> **Superseded in part by [ADR-0048](./0048-every-ask-is-one-request.md).** Proposals are now requests.

A work item parked at a **Human** node waits for a person to take one of the node's outputs, with optional input or context for the next node. Taking one moves the run on, so an agent that could take it would answer the question for the person. A loop run's answer through the `human_feedback_*` tools therefore never lands by itself: it is a request of kind `answerRun` ([ADR-0048](0048-every-ask-is-one-request.md)) that delivers nothing until a human approves it in the work item's Action tab, and only the human surface can. A chat or grant answers directly only with `answerRuns = allow` inside its scope ([ADR-0050](0050-chats-and-grants-share-one-actor-model-and-the-agent-is-told-its-permissions.md)); under `ask`, or outside its scope, its answer is a request too. This follows [ADR-0022](./0022-agent-edits-are-human-approved-proposals.md), [ADR-0027](./0027-agents-suggest-global-variable-changes.md) and [ADR-0028](./0028-agents-propose-loop-template-changes.md), with these differences.

- **A request answers one visit, not the work item.** It records the run and the parked visit (`LoopRunNode`) of the Human node when it was made, and its output must be one the node offers, computed as the work item's `humanFeedbackActions` are: a custom edge by its name, otherwise OnSuccess or OnFailure. Only a run parked for "Human Input Needed" at a Human node or "PR Awaiting Merge" at a PR node takes one (the PR node offers its wired outputs, not Merge); a failure park, a halted run and a work item with no active run are refused (409). A visit that comes round again, even of the same node, is a different question, so an approval for the earlier one finds it closed.
- **Approving is the Action tab button.** OnSuccess is delivered as Approve is, OnFailure as Reject, any other output as that named output's button, each with the requested text, through the same human feedback path. That path, pinned to the requested visit, is the one place that decides whether the answer lands; the run's event log records the same `HumanFeedbackReceived` event a button press writes.
- **Claim first, then deliver.** Approving is a compare-and-set from Pending to Approved, so of two approvals only one delivers; if the delivery is then refused, or fails for any other reason, the claim is given back as **Stale** (and the failure is raised to the caller) so nothing reads Approved that was not sent. Deciding after delivering could mark an answer that did land as Stale when two approvals race. The one gap is a process crash between the claim and the answer, which leaves the request Approved with nothing sent; the run is still parked and is answered normally. A failure that comes after the answer committed also reads Stale, though the answer landed; the event log is the record of what was delivered.
- **A question that closes takes its pending requests with it.** Once an answer is delivered to a visit, by a button or an approval, every other pending request for it goes Stale. So does every pending request of a run that is cancelled, retried from a node or deleted, since it leaves its question unanswered. The Action tab also offers Approve and Reject only on a request whose visit is the one the server reports the run waits on now (`waitingRunNodeId` of the run detail), so a request that is still pending for a question the run has left (the window below) shows without them.
- **One service decides, and takes who decided as a name.** The controller passes the signed-in username, and the service holds the rules for requesting, approving and rejecting.
- **Requests live on the ILD instance** ([ADR-0025](./0025-workitem-server-contract-is-tracker-mappable.md)) and only reference the run or chat that made them.

## Considered options

- **A field on the work item edit request.** Rejected: that request edits the item's own fields, and an answer has its own lifecycle (a visit, a delivery, Stale when answered).
- **Deliver, then record the decision.** Rejected: see claim first, above.
- **Edit the text before approving.** Not offered: the human approves exactly what they read, as for the other request kinds.

## Consequences

- A source holds at most one pending request per work item: a newer one supersedes the earlier, and the database enforces it.
- A request made in the instant a button answers the same visit can land after the visit's other requests were staled; it stays Pending until someone approves it, and that approval finds the visit closed and marks it Stale.
- A refused request's error names the outputs the node offers.
