# ADR-0059: A claim on a work item belongs to one ILD

Amends [ADR-0025](./0025-workitem-server-contract-is-tracker-mappable.md) (what the contract carries about a claim) and [ADR-0029](./0029-backup-and-restore.md) (claims after a restore). Refines [ADR-0001](./0001-standalone-workitem-server.md).

The WorkItem Server knew that an item was claimed, but not by whom. Any ILD's heartbeat kept any item alive, any ILD could move an item that another was working on, and an ILD that came back after a long absence took its items back even when a person had meanwhile decided otherwise. With one ILD none of that shows. With two, an item can be worked on twice, two agents can push to one branch, and an ILD that is switched off can leave items that nobody may touch.

## Decision

- **Every ILD has an identity.** Its id is made once and kept in a file in its data folder, so a copied or restored database cannot make two ILDs look like one. An ILD that cannot store it does not start. People see its name, such as "Gaming PC"; ids are never shown, and the server gives them to nobody. Two ILDs with one name still count as two, and each warns about it.
- **A claim has one holder and a number.** The number goes up with every new claim, and when a person, a chat or an agent moves an item that nobody holds. A run remembers the number it was started under.
- **Only two things end a claim:** its holder, when the run ends or the item moves on, and 15 minutes without a heartbeat from the holder. No person and no other ILD can break one. The server's clock alone decides, and the timeout holds in every status, so no claim outlives its ILD.
- **Only the holder's heartbeat counts.** The answer tells an ILD which of its items it still holds, which have timed out, and which are lost.
- **After a timeout a running item goes back to Ready** for any ILD, which starts it from scratch. An item that has a pull request, open or merged, goes to Needs you instead with a link to it: starting again would repeat or duplicate work that may already be done.
- **A silent older ILD's item with a pull request goes to Needs you too**, although it has no holder to name.
- **An item that waits for a person stays in Needs you after the timeout**, with what it waited for and the ILD that stopped answering. A person can then send it to the Work queue, the Backlog or Done from any ILD.
- **The previous holder may take the item back in place**, as long as nobody claimed or moved it. That is what the number is for: if it changed, the old run ends without touching the item. A decision made while an ILD was away stands. A Retry of a run that has ended takes the item back the same way, and is refused once the item was moved on.
- **A restored board is taken as it is.** A run whose claim is the same in the backup goes on. One whose claim is not ends, with its work kept: the server does not try to tell from the item's history what the run may still do. From a restore or any other gap in its checks until 2 minutes after it checks again, the server gives no item to an ILD that does not hold it, so that each ILD can report its own first.
- **A run knows which server its item is on.** The server has an id of its own, made once and kept in its database, and gives it with every heartbeat answer. Item numbers overlap between servers, so a request names the server its run is of, and another server answers "elsewhere" and writes nothing. ILD neither continues nor ends such a run. A new address is refused in Settings while runs are live, unless the same server answers there.
- **Stopping needs no answer.** Pause, Halt and Cancel disturb no other ILD, so they work while the server is away. The item catches up once it answers: ILD remembers, also across a restart, that a cancelled run's item has to go to Needs you, and holds its claim until it has moved it.
- **The holder is not refused its own item** because a dependency was reopened.
- **A held item is read-only for everyone else**, whether a person, a chat or an external agent asks. The server enforces it and the refusal names the holder. Exempt is what does not disturb a run: recording a pull request, filling in what an item lacks, and the server's own upkeep of dependencies and board order.
- **The server is asked first, and only then does an ILD act.** Before an answer, a push, a comment, a merge, a clean-up or a deletion, ILD confirms that it still holds the item. A refusal changes nothing, here or at the git provider. Without an answer a run waits and asks again, and a person, a chat or an agent is told "The WorkItem Server did not answer. Nothing was changed."
- **A run is completed only after the server took the move to Done.** While the server does not answer, the run waits. Otherwise the item would time out with nobody left to finish it, and be worked on again.
- **Every write checks the holder and the number inside the write itself**, so two ILDs that act at the same moment cannot both succeed.
- **A run that lost its item keeps its work.** It ends, but its worktree, branch and sessions stay for the retention time, and its reason says where. The answer may be wrong, as from a server on a restored database, and unpushed work exists nowhere else.
- **A question asked while the server is away is not lost.** The run waits for its answer here, and the item moves to Needs you once the server is back.
- **An outage of the server costs no claim.** When the server finds that it has not checked claims for a while, after an outage or a restore, every claim gets a fresh 15 minutes.
- **One claim per custom branch.** Two items of one repository can name the same branch, and two ILDs cannot see each other's worktrees. The server refuses the second claim while the first is held. An ILD says with each heartbeat, and when it takes an item back, which branch its run works on, so a renamed one counts.
- **Older ILDs** send no identity. They work as before until the first ILD with an identity connects. After that the server refuses their claims, heartbeats and moves, because it cannot tell whose they are. A new ILD takes no work from a server that does not know claims. Once a server has answered, a 404 or 405 to a heartbeat from its address is a server that does not answer, not an older one. To every other request, only a 404 the server marks as its own (the `X-WorkItem-Server` header) says that there is no such item; any other is no answer.

## What the contract carries

A heartbeat answer has the server's id. A heartbeat, a resume, a move and a reorder name the server id and the branch of the run they act for. They are facts about a claim, which an adapter keeps beside the tracker's item, as below.

## Considered options

- **Match the holder on the user name.** Rejected: one person runs both ILDs, so both have the same user name. It stays what the history records.
- **A claim that another ILD or a person can break.** Rejected: the server cannot see whether the holder still works. Breaking a claim while an agent runs gives two agents on one item, which is what claims prevent. Fifteen minutes is a bounded wait.
- **Always return the item to Ready after a timeout.** Rejected for items with a pull request, as above, and for items waiting for a person: the question would be lost and the work repeated.
- **Never time out an item that waits for a person.** Rejected: an ILD that is gone for good would hold it for ever.
- **Keep the id in the database.** Rejected: setting up a second ILD from a backup of the first is the likely way to get one, and both would then hold each other's claims.
- **Let a run move to the ILD that takes over.** Rejected for now: its worktree, session and container are on the first machine.

## What a claim does not prevent

- What a command or an AI agent does over the network by itself, such as a push or a call to the git provider from its own shell. ILD asks before it starts a step, not before each thing the step does.
- A claim that is lost between the question and the act. The question is asked right before the act, so the gap is short, but a git provider cannot check a claim.
- Work that went on during a silence of more than 15 minutes. The claim is over by then, and another ILD may have started the item before the first one hears of it.

## How it fits an external tracker

A tracker can hold an assignee, not a holder with a number and a clock. An adapter keeps the claim, the identities and the last check in a side table keyed by the tracker's item id, as it does with the Ild block, and may show the holder's name as the assignee. The checks inside each write are the adapter's to make on that table.

## Consequences

- After an ILD is switched off, others can touch its items only when the 15 minutes are over.
- An ILD whose data folder is lost is a new ILD. It cannot take its old items back, and the runs in a database restored beside it end.
- A work item server that moves keeps its id with its database. One set up empty has a new id, and the runs of the old one stay as they are until a person cancels them, which keeps their work for the retention time.
- A copy of the data folder gives a second ILD the identity of the first. Only the database may be copied to set one up.
- Upgrade and start the first ILD before you start a copy. The runs of an older ILD carry no claim number and no name, so a copy that starts first takes them for its own.
- The full question of a run can be read, and answered, only on the ILD that runs it.
- An action that worked while the WorkItem Server was down, such as answering a run, is now refused until it answers.
