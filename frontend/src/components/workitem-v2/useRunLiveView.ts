import { useState, useEffect, useCallback, useRef } from "react";
import { WorkItemStatus } from "../../types";
import type { WorkItem, RunBackgroundTask } from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import { useSignalR } from "../../hooks/useSignalR";

// One shared empty list, so clearing an already empty list is not a state change.
const NO_BACKGROUND_TASKS: RunBackgroundTask[] = [];

/**
 * What the run hub says about a work item's current run while the dialog is open: the running node's output and
 * background tasks, and the hints that the item or the run's pull request state should be read again.
 */
export function useRunLiveView(
  workItem: WorkItem | null,
  refetchWorkItem: () => Promise<boolean>,
  refreshCurrentRun: () => Promise<void>,
) {
  const [progressText, setProgressText] = useState("");
  // What the running node's agent CLI is waiting for, replaced whenever the server says it changed.
  const [backgroundTasks, setBackgroundTasks] = useState<RunBackgroundTask[]>(NO_BACKGROUND_TASKS);
  // Replaces the list, keeping the one already shown when the new one says the same (a replay repeats what a live event sent).
  const showBackgroundTasks = useCallback((next: RunBackgroundTask[] | null | undefined) => {
    const incoming = next?.length ? next : NO_BACKGROUND_TASKS;
    setBackgroundTasks((prev) =>
      JSON.stringify(prev) === JSON.stringify(incoming) ? prev : incoming,
    );
  }, []);

  // Live stream + state sync for running work items.
  const shouldStream = !!(
    workItem &&
    workItem.status === WorkItemStatus.Running &&
    workItem.currentLoopRunId
  );

  const {
    on: runOn,
    off: runOff,
    invoke: runInvoke,
    connectionState: runConnectionState,
  } = useSignalR("/hubs/loop-run");

  // Backlog→live handoff state. `seeded` flips true once the replayed backlog
  // has been written; until then live chunks are queued. `seededSeq` is the
  // last sequence number already reflected in `progressText`, so a chunk is
  // applied only once even if it appears in both the backlog and the live feed.
  const seededRef = useRef(false);
  const seededSeqRef = useRef(0);
  const pendingRef = useRef<{ seq: number; line: string }[]>([]);

  useEffect(() => {
    if (!shouldStream || !workItem?.currentLoopRunId) {
      setProgressText("");
      showBackgroundTasks(null);
      return;
    }
    // Wait for the connection before subscribing; the effect re-runs (and
    // re-seeds from the buffer) when the state flips to "connected".
    if (runConnectionState !== "connected") return;

    const runId = workItem.currentLoopRunId;
    const delayedTimers: number[] = [];
    let cancelled = false;

    seededRef.current = false;
    seededSeqRef.current = 0;
    pendingRef.current = [];
    setProgressText("");
    showBackgroundTasks(null);

    const applyChunk = (seq: number, line: string) => {
      if (seq <= seededSeqRef.current) return; // already in the backlog/applied
      seededSeqRef.current = seq;
      setProgressText((prev) => prev + line);
    };

    const flushPending = () => {
      const queued = pendingRef.current.sort((a, b) => a.seq - b.seq);
      pendingRef.current = [];
      for (const c of queued) applyChunk(c.seq, c.line);
    };

    const onNodeProgress = (message: TypedSignalRMessage<"NodeProgress">) => {
      if (message.payload.runId !== runId) return;
      const { seq, line } = message.payload;
      if (!seededRef.current) {
        pendingRef.current.push({ seq, line });
        return;
      }
      applyChunk(seq, line);
    };

    const onBackgroundTasksChanged = (message: TypedSignalRMessage<"BackgroundTasksChanged">) => {
      if (message.payload.runId !== runId) return;
      showBackgroundTasks(message.payload.tasks);
    };

    const refetchSoon = () => {
      void refetchWorkItem();
      delayedTimers.push(setTimeout(refetchWorkItem, 500));
    };

    const onLoopRunStateChanged = (message: TypedSignalRMessage<"LoopRunStateChanged">) => {
      if (message.payload.runId !== runId) return;
      refetchSoon();
    };

    const onNodeStateChanged = (message: TypedSignalRMessage<"NodeStateChanged">) => {
      if (message.payload.runId !== runId) return;
      refetchSoon();
    };

    // A halt parks the run mid-AI-node; refetch so the work item flips to
    // HumanFeedback and the Runs tab swaps the live view for the steer window.
    const onRunHalted = (message: TypedSignalRMessage<"RunHalted">) => {
      if (message.payload.runId !== runId) return;
      refetchSoon();
    };

    // Attach the live listener BEFORE subscribing so no chunk is lost in the
    // window between joining the group and seeding from the backlog.
    runOn("NodeProgress", onNodeProgress);
    runOn("BackgroundTasksChanged", onBackgroundTasksChanged);
    runOn("LoopRunStateChanged", onLoopRunStateChanged);
    runOn("NodeStateChanged", onNodeStateChanged);
    runOn("RunHalted", onRunHalted);

    void Promise.resolve(runInvoke?.("SubscribeToRun", runId))
      .then((snapshot) => {
        if (cancelled) return;
        const snap = (snapshot ?? {}) as {
          text?: string;
          lastSeq?: number;
          backgroundTasks?: RunBackgroundTask[] | null;
        };
        setProgressText(snap.text ?? "");
        showBackgroundTasks(snap.backgroundTasks);
        seededSeqRef.current = snap.lastSeq ?? 0;
        seededRef.current = true;
        flushPending();
      })
      .catch(() => {
        // Replay unavailable — fall back to a pure-live view from here on.
        if (cancelled) return;
        seededRef.current = true;
        flushPending();
      });

    return () => {
      cancelled = true;
      runOff("NodeProgress", onNodeProgress);
      runOff("BackgroundTasksChanged", onBackgroundTasksChanged);
      runOff("LoopRunStateChanged", onLoopRunStateChanged);
      runOff("NodeStateChanged", onNodeStateChanged);
      runOff("RunHalted", onRunHalted);
      for (const t of delayedTimers) clearTimeout(t);
    };
  }, [
    shouldStream,
    runOn,
    runOff,
    runInvoke,
    runConnectionState,
    workItem?.currentLoopRunId,
    refetchWorkItem,
    showBackgroundTasks,
  ]);

  // Live PR state for the current run: the heartbeat's snapshot, and what the
  // round intends to write on the pull request. This attaches to the run hub on
  // its own because a parked run isn't "streaming" (status is HumanFeedback,
  // not Running), and refetches the current run on either signal.
  //
  // Attached for ANY current run, not only a parked one. An agent queues its
  // answers while the round is mid-flight and the item is still Running, and
  // that is the whole window in which a person can read them and drop one — a
  // subscription that waits for the PR park opens after the PR node has already
  // sent them.
  const hasCurrentRun = !!workItem?.currentLoopRunId;

  useEffect(() => {
    const runId = workItem?.currentLoopRunId;
    if (!hasCurrentRun || !runId || runConnectionState !== "connected") return;

    // Keeping the view fresh: a failed re-read here is not worth reporting, so
    // it is swallowed at the call site rather than inside refreshCurrentRun,
    // which callers acting on what it returns need to see fail.
    const reread = () => void refreshCurrentRun().catch(() => {});

    const onPrSnapshotChanged = (message: TypedSignalRMessage<"PrSnapshotChanged">) => {
      if (message.payload.runId !== runId) return;
      reread();
    };
    const onPrQueueChanged = (message: TypedSignalRMessage<"PrQueueChanged">) => {
      if (message.payload.runId !== runId) return;
      reread();
    };

    runOn("PrSnapshotChanged", onPrSnapshotChanged);
    runOn("PrQueueChanged", onPrQueueChanged);
    void Promise.resolve(runInvoke?.("SubscribeToRun", runId)).catch(() => {});
    // Pull the latest once on attach so the view is current even if nothing
    // fires while the dialog is open.
    reread();

    return () => {
      runOff("PrSnapshotChanged", onPrSnapshotChanged);
      runOff("PrQueueChanged", onPrQueueChanged);
      void Promise.resolve(runInvoke?.("UnsubscribeFromRun", runId)).catch(() => {});
    };
  }, [
    hasCurrentRun,
    runConnectionState,
    workItem?.currentLoopRunId,
    runOn,
    runOff,
    runInvoke,
    refreshCurrentRun,
  ]);

  return { progressText, backgroundTasks, shouldStream };
}

export type RunLiveView = ReturnType<typeof useRunLiveView>;
