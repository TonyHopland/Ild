using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.Stores.Interfaces;

public interface ILoopRunStore
{
    Task<LoopRun?> GetByIdAsync(Guid id);

    /// <summary>
    /// Records what the sessions of one agent terminal have used since it opened. What earlier days hold of a session is
    /// taken off, so the rest is that of the day of <paramref name="now"/>.
    /// </summary>
    Task RecordAgentTerminalUsageAsync(
        Guid runId, Guid terminalId, string agentName, IReadOnlyList<(string SessionId, TokenUsage Used)> sessions,
        DateTime now, CancellationToken ct = default);

    /// <summary>Records that the agent ran these sessions in one agent terminal, whether or not anything is known to be used.</summary>
    Task RecordAgentTerminalSessionsAsync(
        Guid runId, Guid terminalId, string agentName, IReadOnlyList<string> sessionIds, DateTime now, CancellationToken ct = default);

    /// <summary>What the agent terminals of the run used, one row per terminal, session and day.</summary>
    Task<IReadOnlyList<AgentTerminalUsage>> GetAgentTerminalUsageAsync(Guid runId);

    /// <summary>Every session row of the run's agent terminals, those with nothing used included.</summary>
    Task<IReadOnlyList<AgentTerminalUsage>> GetAgentTerminalSessionsAsync(Guid runId);
    Task<IReadOnlyList<LoopRun>> GetAllByPrUrlAsync(string prUrl);

    /// <summary>
    /// The most recent run whose isolated worktree is at <paramref name="worktreePath"/>.
    /// Each run gets its own worktree (ADR-0008), so this resolves a worktree path
    /// back to the run — and through it the work item and repository — for callers
    /// that only hold the path (e.g. the agent tool surface). Null when no run owns
    /// that path.
    /// </summary>
    Task<LoopRun?> GetByWorktreePathAsync(string worktreePath);

    /// <summary>
    /// The most recent run in <paramref name="repositoryId"/> (null matches only
    /// runs without a repository) holding <paramref name="branchName"/>, whatever its
    /// status and whatever work item it belongs to. A run's branch lives as long
    /// as its row (ADR-0008), so a terminal-but-unreclaimed run still owns its
    /// branch — which is exactly what makes this the check a custom branch name
    /// has to pass before a new run can claim the same name. Null when free.
    /// </summary>
    Task<LoopRun?> GetByBranchNameAsync(string branchName, Guid? repositoryId);

    Task<LoopRun?> GetByWorkItemAsync(string workItemId);
    Task<IReadOnlyList<LoopRun>> GetAllByWorkItemAsync(string workItemId);

    /// <summary>
    /// Every run of each of <paramref name="workItemIds"/>, newest first, as
    /// <see cref="GetAllByWorkItemAsync"/> returns them for one work item.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetAllByWorkItemsAsync(IReadOnlyCollection<string> workItemIds);
    Task<IReadOnlyList<LoopRun>> GetByWorkItemPagedAsync(string workItemId, int skip, int take);

    /// <summary>
    /// Every run, ended ones included, with a pull request whose auto-merge is in one of
    /// <paramref name="states"/>, read fresh from the database.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetWithPrAutoMergeAsync(IReadOnlyCollection<PrAutoMerge> states);

    /// <summary>
    /// The work item's single active run, if any: the most recent run whose
    /// status the engine considers alive (<c>Running</c> or <c>WaitingHuman</c>).
    /// Used to enforce the at-most-one-active-run-per-work-item invariant, and by
    /// everything that drives, resumes, signals or queues work on a run.
    /// </summary>
    Task<LoopRun?> GetActiveByWorkItemAsync(string workItemId);

    /// <summary>
    /// The work item's newest run in any state, ordered by when it started (or
    /// was created, if it never started). What reading, displaying and closing
    /// out the item works on; never a run to drive — that is
    /// <see cref="GetActiveByWorkItemAsync"/>.
    /// </summary>
    Task<LoopRun?> GetLatestByWorkItemAsync(string workItemId);

    Task<IReadOnlyList<LoopRun>> GetAllAsync(int skip = 0, int take = 100);
    Task<IReadOnlyList<LoopRun>> GetRunningRunsAsync();

    /// <summary>
    /// Runs the engine considers alive: <c>Running</c> plus <c>WaitingHuman</c>
    /// (parked at a Human/PR node awaiting a signal).
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetActiveRunsAsync();

    /// <summary>Puts the server on the runs that name none: those given, or all of them and every other record kept by item number.</summary>
    Task SetRunsServerAsync(Guid serverId, IReadOnlyCollection<Guid>? runIds = null);

    /// <summary>The cancelled runs whose item is still to be moved (<see cref="LoopRun.ItemToMove"/>).</summary>
    Task<IReadOnlyList<LoopRun>> GetRunsWithItemToMoveAsync();

    Task SetItemToMoveAsync(Guid runId, bool toMove);

    Task SetServerWaitAsync(Guid runId, string? waitsFor);

    /// <summary>
    /// Runs that need a driver again and nobody else is coming for
    /// (<see cref="LoopRun.Recoverable"/>): a crash left them Running, or the
    /// shutdown drain parked them. Backs the stuck-run watchdog, which asks
    /// every minute and only reads — hence untracked and filtered in SQL rather
    /// than <see cref="GetActiveRunsAsync"/> sifted in memory, which would drag
    /// every parked run into the change tracker each pass. A run it goes on to
    /// heal is written through <see cref="TryChangeRunAsync"/>, which attaches.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetRecoverableRunsAsync();

    /// <summary>
    /// Runs parked by a Provider Interruption and eligible for the opt-in
    /// automatic retry (<see cref="LoopRun.ThrottleParked"/>). Backs the throttle
    /// resume sweeper — same untracked, ask-for-what-you-need reasoning as
    /// <see cref="GetRecoverableRunsAsync"/>; the sweeper only reads these and
    /// resumes by id.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetThrottleParkedRunsAsync();

    /// <summary>
    /// The Active Work Item Set: the work items this instance is currently
    /// working on, one per run <see cref="GetActiveRunsAsync"/> considers alive.
    /// The scheduler derives it fresh on every poll pass rather than maintaining
    /// it incrementally, so a run that ended releases its work item here
    /// whatever status the item itself landed in, and no terminal path has to
    /// remember to say so. That one set is both the concurrency gate and the
    /// heartbeat the work-item server's stale reclaimer keys off: an item whose
    /// run died locally stops being heartbeated, so the server can reclaim it,
    /// and its slot comes back on the very next pass.
    ///
    /// Projected on purpose, not filtered from <see cref="GetActiveRunsAsync"/>.
    /// The caller wants one string column, not the run graphs — and materialising
    /// those every pass would put them in the scope's change tracker, so a later
    /// re-read of the same run inside the pass would resolve to the top-of-pass
    /// snapshot instead of the database.
    /// </summary>
    Task<IReadOnlyList<string>> GetActiveWorkItemIdsAsync();

    /// <summary>The repository each live run is pinned to, by work item id. A run that pinned none is left out.</summary>
    Task<IReadOnlyDictionary<string, Guid>> GetActiveRunRepositoriesAsync();

    /// <summary>
    /// Terminal runs (Completed/Failed/Cancelled) that completed before
    /// <paramref name="cutoff"/> and are not pinned (<c>Retain == false</c>).
    /// Candidates for the worktree retention sweeper, oldest first in a stable
    /// order; the caller still applies the "work item is Done" rule and pages
    /// past the candidates it keeps with <paramref name="skip"/>.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetReclaimableRunsAsync(DateTime cutoff, int skip = 0, int take = 200);

    /// <summary>
    /// Finished runs (Completed/Failed/Cancelled), not pinned, that still name a
    /// worktree or local branch or own a session snapshot: what the retention
    /// sweeper's backstop removes. Untracked, oldest first in a stable order; the
    /// caller still applies its rule for Failed runs and pages past the
    /// candidates it keeps with <paramref name="skip"/>.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetRunsWithLeftoverLocalStateAsync(int skip = 0, int take = 200);

    /// <summary>
    /// Every run that still names a worktree, in any state, untracked: what
    /// Settings &gt; Storage measures.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetRunsWithWorktreeAsync();

    /// <summary>
    /// Runs parked at a PR node awaiting merge: <c>WaitingHuman</c> with a
    /// <c>PrUrl</c> set and <c>HumanFeedbackReason</c> =
    /// <see cref="ILD.Data.Enums.HumanFeedbackReasons.PrAwaitingMerge"/>. Backs
    /// the PR heartbeat poller.
    /// </summary>
    Task<IReadOnlyList<LoopRun>> GetPrAwaitingMergeRunsAsync();

    Task<IReadOnlyList<LoopRunNode>> GetRunNodesAsync(Guid runId);
    /// <summary>Run nodes for a run with their <c>LoopNode</c> eager-loaded (left join — may be null if the template node was since removed).</summary>
    Task<IReadOnlyList<LoopRunNode>> GetRunNodesWithNodeAsync(Guid runId);
    Task<IReadOnlyList<LoopRunSessionBinding>> GetSessionBindingsAsync(Guid runId);
    Task<LoopRunSessionBinding?> GetSessionBindingAsync(Guid runId, string adapterName, string placeholderId);
    Task UpsertSessionBindingAsync(Guid runId, string adapterName, string placeholderId, string sessionId);

    /// <summary>
    /// All loop variables for a run, ordered by name, one per name ignoring case
    /// (the most recently updated, should older rows differ only in case).
    /// Returns an empty list when the run has none. Backs <c>{{Var.&lt;name&gt;}}</c> placeholder rendering and
    /// the agent variable-listing endpoint.
    /// </summary>
    Task<IReadOnlyList<LoopRunVariable>> GetVariablesAsync(Guid runId);

    /// <summary>
    /// Create or overwrite a single loop variable by run and name (matched ignoring
    /// case), touching only that row so concurrent writes to other variables /
    /// control-plane columns are never clobbered. Also appends the write to the run's variable history,
    /// attributed to whichever node execution is running at the time. Reports
    /// whether the write created the variable, changed it, or stored the value it
    /// already had.
    /// </summary>
    Task<VariableWriteEffect> SetVariableAsync(Guid runId, string name, string value);

    /// <summary>
    /// Adds <paramref name="text"/> on a new line after what the variable holds, or creates the variable holding it. The addition is
    /// one statement in the database, so appends made at the same moment all end up in the value. The history keeps only the added
    /// text, marked as an append. Returns the variable's length in characters afterwards.
    /// </summary>
    Task<int> AppendVariableAsync(Guid runId, string name, string text);

    /// <summary>
    /// <see cref="SetVariableAsync"/> for several variables at once, in order and
    /// in one transaction: either every variable and its history row is written,
    /// or, when any write fails, none is. A name matches an existing variable
    /// ignoring case and overwrites it. Returns what each write did, in order.
    /// </summary>
    Task<IReadOnlyList<VariableWriteEffect>> SetVariablesAsync(Guid runId, IReadOnlyList<VariableAssignment> assignments);

    /// <summary>
    /// The node execution of the run that is running now, the most recently
    /// started when several are. Null when none is.
    /// </summary>
    Task<Guid?> GetRunningNodeIdAsync(Guid runId);

    /// <summary>
    /// The loop node that execution <paramref name="runNodeId"/> of the run is
    /// of, while that execution waits on a person and is that node's latest; null
    /// otherwise. Read from the database, not from an instance this context
    /// already tracks.
    /// </summary>
    Task<Guid?> GetWaitingHumanLoopNodeIdAsync(Guid runId, Guid runNodeId);

    /// <summary>
    /// What each node execution of the work item's runs did to each variable it
    /// wrote: one entry per execution and variable, not per write.
    /// </summary>
    Task<IReadOnlyList<TurnVariableChange>> GetTurnVariableChangesForWorkItemAsync(string workItemId);
    Task<LoopRunNode?> GetRunNodeAsync(Guid runId, Guid nodeId);
    Task<LoopRunNode?> GetRunNodeByIdAsync(Guid runNodeId);
    /// <summary>A run that does not name its server gets the one in use.</summary>
    Task CreateRunAsync(LoopRun run);
    Task UpdateRunAsync(LoopRun run);

    /// <summary>
    /// Atomically persist the live AI session id captured mid-stream, touching
    /// only that column. Used by the AI node executor's <c>OnSessionId</c>
    /// callback, which runs on the adapter's stream task in its own DI scope —
    /// a single-column write avoids clobbering concurrent control-plane writes
    /// (halt, pause, cancel) on the same run. Null clears it, when a node starts
    /// a conversation of its own.
    /// </summary>
    Task SetCurrentAiSessionIdAsync(Guid runId, string? sessionId);

    /// <summary>
    /// Record the session id on the AI node visit now executing (the newest Running
    /// visit of <paramref name="loopNodeId"/> in the run), touching only that column,
    /// so a failed attempt keeps the session Resume continues from.
    /// </summary>
    Task SetRunNodeAiSessionIdAsync(Guid runId, Guid loopNodeId, string sessionId);

    /// <summary>
    /// Atomically clear the one-shot steering note after the AI node has
    /// consumed it, touching only that column so a concurrent control-plane
    /// write is not lost.
    /// </summary>
    Task ClearSteeringNoteAsync(Guid runId);

    /// <summary>
    /// Set the run's human-feedback reason, touching only that column (and
    /// UpdatedAt), so a status or answer another writer committed since the
    /// caller read the run is not written back over. A copy of the run this
    /// store already tracks is brought in step, so saving it later keeps the
    /// new reason.
    /// </summary>
    Task SetHumanFeedbackReasonAsync(Guid runId, string? reason);

    /// <summary>
    /// End the run, touching only its status, completion time, human-feedback
    /// reason and UpdatedAt, so a pointer or pin another writer changed since the
    /// caller read the run is not written back over. A copy of the run this store
    /// already tracks is brought in step.
    /// </summary>
    Task MarkEndedAsync(Guid runId, LoopRunStatus status, DateTime completedAt, string? humanFeedbackReason);

    /// <summary>
    /// Pin or unpin the run, touching only <c>Retain</c> (and UpdatedAt), so the
    /// pointers an end-of-run cleanup cleared, or a status another writer set, are
    /// not written back. A copy of the run this store already tracks is brought in
    /// step. False when there is no such run.
    /// </summary>
    Task<bool> SetRetainAsync(Guid runId, bool retain);

    /// <summary>
    /// Clear the run's <c>WorktreePath</c> and <c>BranchName</c> once the state
    /// they name is gone, touching only those columns (and UpdatedAt): a reclaim
    /// takes seconds, and a pin or status another writer committed meanwhile must
    /// not be written back over. A copy of the run this store already tracks is
    /// brought in step. False when there is no such run.
    /// </summary>
    Task<bool> ClearLocalGitStateAsync(Guid runId);

    /// <summary>
    /// Save <paramref name="branchName"/> as the rename the run is waiting to have applied
    /// (<see cref="LoopRun.PendingBranchName"/>), or clear it with null. Touches only that column: the run is
    /// being driven meanwhile and its other columns must not be written back. A tracked copy is brought in step.
    /// </summary>
    Task SetPendingBranchNameAsync(Guid runId, string? branchName);

    /// <summary>
    /// End a rename request: clear <see cref="LoopRun.PendingBranchName"/>, record <paramref name="note"/> as its outcome
    /// and, when <paramref name="newBranchName"/> is given, move <see cref="LoopRun.BranchName"/> to it, all in one
    /// statement. Touches only those columns (and UpdatedAt); a tracked copy is brought in step.
    /// </summary>
    Task RecordBranchRenameAsync(Guid runId, string? newBranchName, string note);

    /// <summary>
    /// Run <paramref name="body"/> in one transaction holding the run's row
    /// lock, the lock event appends and human answers take, so what it reads
    /// cannot change under it before it commits. False, with nothing run, when
    /// there is no such run.
    /// </summary>
    Task<bool> UnderRunLockAsync(Guid runId, Func<Task> body);

    /// <summary>
    /// Change a run only while it is still as the caller expects: under the
    /// run's lock, <paramref name="run"/> is reloaded, asked of
    /// <paramref name="stillValid"/>, changed and saved. Only the columns
    /// <paramref name="change"/> alters are written, so whatever another writer
    /// set meanwhile survives. False, with nothing written, when the run is
    /// gone or no longer qualifies. Not for use inside
    /// <see cref="UnderRunLockAsync"/>.
    /// </summary>
    Task<bool> TryChangeRunAsync(LoopRun run, Func<LoopRun, bool> stillValid, Action<LoopRun> change);

    /// <summary>
    /// Overwrite what the run has been handed of its PR's review, touching only
    /// that column and without checking what was there. Every real writer goes
    /// through <see cref="TrySetPrCommentLedgerAsync"/> instead; this remains
    /// for setting the column outright, where there is nothing to lose a race to.
    /// </summary>
    Task SetPrCommentLedgerAsync(Guid runId, string? json);

    /// <summary>
    /// The ledger as the row holds it now, bypassing the change tracker — what a
    /// compare-and-set has to start from.
    /// </summary>
    Task<string?> GetPrCommentLedgerAsync(Guid runId);

    /// <summary>
    /// Replace the ledger only if it still holds <paramref name="expected"/>.
    /// Four writers share this column and every one of them is a
    /// read-modify-write: the heartbeat's delivery and seed, a read consuming
    /// what it returned, the PR node recording what it posted, and a dropped or
    /// refused answer putting its finding back. The heartbeat decides from a
    /// copy loaded before a forge fetch that takes seconds, so a blind write at
    /// the end of its tick reverts anything recorded in between — a drop landing
    /// there was silently undone and the finding stayed suppressed.
    /// <see cref="UpdateRunAsync"/> leaves the column out for the same reason.
    /// </summary>
    Task<bool> TrySetPrCommentLedgerAsync(Guid runId, string? expected, string? json);

    /// <summary>
    /// The queue as the row holds it right now, bypassing the change tracker —
    /// what a compare-and-set has to start from.
    /// </summary>
    Task<string?> GetPrCommentQueueAsync(Guid runId);

    /// <summary>
    /// Replace the queue only if it still holds <paramref name="expected"/>,
    /// reporting whether it did. This is the ONLY way this column changes: an
    /// agent queues, a person drops and the PR node claims the lot before it
    /// posts, all against a row the others are moving. An unconditional write
    /// anywhere on that path puts back the item another writer just removed —
    /// which then goes out on the pull request after a human had stopped it —
    /// so no such write exists, and <see cref="UpdateRunAsync"/> is careful to
    /// leave this one column alone.
    /// </summary>
    Task<bool> TrySetPrCommentQueueAsync(Guid runId, string? expected, string? json);

    /// <summary>
    /// Move the run's AutoMerge state to <paramref name="next"/>, recording
    /// <paramref name="error"/> beside it, only if it still holds
    /// <paramref name="expected"/>; reports whether it did. The heartbeat claims
    /// its one merge attempt through this before calling the provider, so a
    /// second pass, a restart or a stale full-row write can never make it twice.
    /// That claim (<paramref name="next"/> <see cref="PrAutoMerge.IldMerging"/>)
    /// also lands only while the run is still parked awaiting the merge: a run
    /// stopped or moved on since the heartbeat loaded it is not merged. A non-null
    /// <paramref name="attemptHead"/> is recorded as the head the attempt is for.
    /// </summary>
    Task<bool> TrySetPrAutoMergeAsync(Guid runId, PrAutoMerge? expected, PrAutoMerge? next, string? error = null, string? attemptHead = null);

    /// <summary>
    /// After the PR node pushed to a pull request that already exists: drops the
    /// stored snapshot (it describes the previous commit) and records
    /// <paramref name="pushedCommit"/>, the commit the heartbeat waits to see as the
    /// pull request's head before it stores anything of an open one again. One update.
    /// </summary>
    Task RecordPrPushAsync(Guid runId, string? pushedCommit);

    /// <summary>
    /// The PR heartbeat's write: sets <c>PrSnapshot</c>, <c>PrPolledEdgeStates</c> and
    /// <c>UpdatedAt</c> and nothing else, and only while the run is still parked at the
    /// pull-request node (<paramref name="prNodeId"/>) awaiting the merge. The heartbeat
    /// works on a row it loaded before a slow forge fetch; writing that whole row back
    /// would undo a person answering the node meanwhile. Reports whether a row was
    /// written; false means the run has moved on and the pass must stop.
    /// </summary>
    Task<bool> TryRecordPrPollAsync(Guid runId, Guid prNodeId, string? prSnapshot, string? prPolledEdgeStates);

    /// <summary>
    /// Marks the run's pull request merged (<c>IsPrMerged</c>, <c>UpdatedAt</c>) without
    /// touching any other column, so a webhook holding a row loaded earlier cannot revert
    /// the engine's position.
    /// </summary>
    Task SetPrMergedAsync(Guid runId);

    /// <summary>
    /// Forgets the recorded pushed commit once the heartbeat has read it, or one past
    /// it, as the head. Only if the column still holds <paramref name="expected"/>, so a newer
    /// push's record is never cleared by an older poll.
    /// </summary>
    Task ClearPrPushedCommitAsync(Guid runId, string expected);

    /// <summary>
    /// Refresh a tracked <see cref="LoopRun"/> instance with the row's current
    /// column values, discarding unsaved in-memory changes. Used by the engine
    /// before persisting so a stale instance held across a long node execution
    /// cannot clobber concurrent control-plane writes (pause, cancel, pin).
    /// </summary>
    Task ReloadAsync(LoopRun run);
    Task CreateRunNodeAsync(LoopRunNode runNode);
    Task UpdateRunNodeAsync(LoopRunNode runNode);
    Task DeleteRunNodeAsync(Guid runNodeId);

    /// <summary>
    /// Transition every <see cref="LoopRunNodeStatus.Running"/> node of a run to
    /// <see cref="LoopRunNodeStatus.Interrupted"/>, stamping <c>CompletedAt</c>,
    /// and return the nodes that were changed. Enforces the "at most one Running
    /// node per run" invariant at the two points a run's driver changes hands:
    /// when a new driver (re)enters the loop and when the reconciler finalizes an
    /// orphaned run. A run stopped cleanly has no Running node, so this is a no-op
    /// on the happy path (see issue #39).
    /// </summary>
    Task<IReadOnlyList<LoopRunNode>> InterruptRunningNodesAsync(Guid runId);
    Task<LoopNode?> GetStartNodeAsync(Guid versionId);
    Task<IReadOnlyList<LoopNode>> GetNodesForVersionAsync(Guid versionId);
    Task<IReadOnlyList<LoopNodeEdge>> GetEdgesForNodeIdsAsync(IReadOnlyList<Guid> nodeIds);
    Task<bool> HasFailureEdgeAsync(Guid nodeId);
    Task<LoopNodeEdge?> GetEdgeAsync(Guid edgeId);
    Task<IReadOnlyList<Guid>> GetFailedRunIdsAsync();

    /// <summary>
    /// The work item's status reason: why it waits on a person when no run is
    /// there to say so (see <see cref="WorkItemStatusReason"/>). Null when it has none.
    /// </summary>
    Task<WorkItemStatusReason?> GetWorkItemStatusReasonAsync(string workItemId);

    /// <summary>The status reasons of those of <paramref name="workItemIds"/> that have one, by work item id.</summary>
    Task<IReadOnlyDictionary<string, WorkItemStatusReason>> GetWorkItemStatusReasonsAsync(IReadOnlyCollection<string> workItemIds);

    /// <summary>Set the work item's status reason to <paramref name="text"/>, stamped now (UTC).</summary>
    Task SetWorkItemStatusReasonAsync(string workItemId, string text);

    Task ClearWorkItemStatusReasonAsync(string workItemId);

    /// <summary>
    /// Hard-deletes a loop run and all of its dependent rows (run nodes,
    /// edge traversals, event log entries). Returns false if the run does
    /// not exist or is still Running.
    /// </summary>
    Task<bool> DeleteAsync(Guid runId);
}
