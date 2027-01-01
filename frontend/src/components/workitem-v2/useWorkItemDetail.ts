import { useState, useEffect, useCallback, useRef, useMemo } from "react";
import {
  WorkItem,
  WorkItemStatus,
  Repository,
  LoopTemplate,
  LoopRun,
  LoopNode,
  LoopNodeEdge,
  AiAgent,
  WorkItemDependent,
} from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import {
  workItemService,
  repositoryService,
  loopTemplateService,
  loopRunService,
  aiAgentService,
} from "../../services/auth";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import { useWorktreePreview } from "./useWorktreePreview";
import { useBranchSync } from "./useBranchSync";
import { usePullRequestMerge } from "./usePullRequestMerge";
import { useRunAnswer } from "./useRunAnswer";
import type { AnswerDrafts } from "./answerDrafts";
import { useRunLiveView } from "./useRunLiveView";
import { useAttachmentLimits, useAttachmentStaging } from "./useAttachmentStaging";
import { sameData } from "../../utils/sameData";
import { useRunActionLock } from "./useRunActionLock";
import {
  outputColorOf,
  defaultOutputOf,
  destinationOf,
  outputConfirmationOf,
  outputVisibilityOf,
  readFixedOutputs,
  type FixedOutputs,
} from "../../utils/nodeOutputs";
import { errorMessage } from "../../utils/errorMessage";

/**
 * Which outputs of the node a work item is parked on are offered to the person
 * answering, which of those ask them to confirm, the colour of each one's
 * button, and which one is the node's default. Never guessed: nothing is known
 * while the node is being read, and a node that cannot be read is an error.
 */
export type FeedbackOutputs =
  | { status: "loading" }
  | { status: "error" }
  | {
      status: "ready";
      isVisible: (name: string) => boolean;
      needsConfirm: (name: string) => boolean;
      colorOf: (name: string) => string | null;
      defaultOutput: string | null;
      /** A line saying where the run goes when the output of that name is taken. */
      destinationOf: (name: string) => string;
    };

const FEEDBACK_OUTPUTS_LOADING: FeedbackOutputs = { status: "loading" };

const NO_RUNS: LoopRun[] = [];

/** Whether two reads of a work item wait at the same question, as far as the item tells. */
const sameQuestion = (a: WorkItem, b: WorkItem) =>
  a.id === b.id &&
  a.status === b.status &&
  a.currentLoopRunId === b.currentLoopRunId &&
  a.currentNodeLabel === b.currentNodeLabel &&
  a.humanFeedbackReason === b.humanFeedbackReason &&
  a.humanFeedbackActions === b.humanFeedbackActions;

export type { Reply } from "./useRunAnswer";

/** One template version's nodes and the edges between them. */
export interface VersionGraph {
  nodes: LoopNode[];
  edges: LoopNodeEdge[];
}

/** The nodes of one template version, and the fixed outputs their types hold. */
interface VersionOutputs {
  nodes: LoopNode[];
  edges: LoopNodeEdge[];
  fixed: FixedOutputs;
}

/**
 * Shared data + actions for the V2 work item dialog. Loads the runs, repositories,
 * loop templates, preview and live run state a work item's detail view needs, and
 * exposes the feedback/PR/cleanup actions that act on it. Accepts a null work item
 * (the creation form), where it loads only the repositories and templates the form
 * offers and leaves the item-specific state empty.
 */
export function useWorkItemDetail(
  workItem: WorkItem | null,
  onSave: (wi: WorkItem) => void,
  /** Keeps half-typed answers beyond this view's life. */
  drafts?: AnswerDrafts,
  /** Brings the view up to date after an answer, where `onSave` does not. */
  refreshAfterAnswer?: () => Promise<boolean>,
) {
  // What the latest read of the runs found, kept with the id it was read for.
  const [readRuns, setReadRuns] = useState<{
    of: string;
    items: LoopRun[];
    /** Why that read failed; the items are then those of an earlier one. */
    error: string | null;
  } | null>(null);
  const runReads = useRef(0);
  const [currentRun, setCurrentRun] = useState<LoopRun | null>(null);
  // Kept with the work item object it was read for: the item's actions are only
  // ever filtered with the node read for that same state of the item.
  const [parkedOutputs, setParkedOutputs] = useState<{
    forWorkItem: WorkItem;
    /** The visit the run waited at when they were read. */
    runNodeId: string | null | undefined;
    outputs: FeedbackOutputs;
  } | null>(null);
  // A template version never changes, and neither do the fixed outputs, so each
  // version is read once. A failed read is forgotten, and the next one asks again.
  const versionGraphs = useRef(new Map<string, Promise<VersionGraph>>());
  const runLock = useRunActionLock();
  const versionOutputs = useRef(new Map<string, Promise<VersionOutputs>>());
  const [dependencies, setDependencies] = useState<WorkItem[]>([]);
  // Kept with the id it was read for, so another item never shows it.
  const [readDependents, setReadDependents] = useState<{
    of: string;
    items: WorkItemDependent[];
  } | null>(null);
  const [allWorkItems, setAllWorkItems] = useState<WorkItem[]>([]);
  const [repositories, setRepositories] = useState<Repository[]>([]);
  // Whether the list has been read, so a repository missing from it is known missing.
  const [repositoriesLoaded, setRepositoriesLoaded] = useState(false);
  const [templates, setTemplates] = useState<LoopTemplate[]>([]);
  const [templatesLoaded, setTemplatesLoaded] = useState(false);
  const [templatesFailed, setTemplatesFailed] = useState(false);
  const [aiAgents, setAiAgents] = useState<AiAgent[]>([]);

  // Everything the dialog does that writes — creating or saving an edit and the
  // uploads inside it, and answering the run — runs through whileBusy, so
  // the dialog has one thing to ask about whether it is in the middle of
  // something. Asking the individual acts instead means every new act has to be
  // remembered in every place that cares, and the close guard was already three
  // flags behind.
  const [actsInFlight, setActsInFlight] = useState(0);
  const whileBusy = useCallback(async <T>(act: () => Promise<T>): Promise<T> => {
    setActsInFlight((count) => count + 1);
    try {
      return await act();
    } finally {
      setActsInFlight((count) => count - 1);
    }
  }, []);
  const busy = actsInFlight > 0;

  const attachmentLimits = useAttachmentLimits();
  const editAttachments = useAttachmentStaging(workItem?.id, attachmentLimits);

  const reloadRepositories = useCallback(async () => {
    try {
      setRepositories(await repositoryService.getEvery());
      setRepositoriesLoaded(true);
    } catch {
      /* best effort — leave the last-known list in place */
    }
  }, []);

  useEffect(() => {
    void reloadRepositories();
    loopTemplateService
      .getEvery()
      .then((found) => {
        setTemplates(found);
        setTemplatesLoaded(true);
      })
      .catch(() => setTemplatesFailed(true));
    aiAgentService
      .getAll()
      .then(setAiAgents)
      .catch(() => {});
  }, [reloadRepositories]);

  const refreshRuns = useCallback(() => {
    const id = workItem?.id;
    if (!id) return;
    const mine = ++runReads.current;
    const show = (next: NonNullable<typeof readRuns>) =>
      setReadRuns((prev) => (sameData(prev, next) ? prev : next));
    workItemService.getRuns(id).then(
      (r) => {
        if (mine === runReads.current)
          show({ of: id, items: Array.isArray(r) ? r : [], error: null });
      },
      (error: unknown) => {
        if (mine !== runReads.current) return;
        const reason = errorMessage(error, "Could not load the runs.");
        setReadRuns((prev) => ({
          of: id,
          items: prev?.of === id ? prev.items : [],
          error: reason,
        }));
      },
    );
  }, [workItem?.id]);
  const shownRuns = readRuns && readRuns.of === workItem?.id ? readRuns : null;
  const runs = shownRuns?.items ?? NO_RUNS;
  /** What to say instead of "no runs" while that is not known. */
  const runsUnknown = shownRuns ? shownRuns.error : "Loading runs...";

  // A run may have started since the last read: read again whenever the item changes.
  useEffect(() => {
    refreshRuns();
  }, [workItem, refreshRuns]);

  useEffect(() => {
    if (!workItem) return;
    workItemService
      .getDependencies(workItem.id)
      .then((d) => setDependencies(Array.isArray(d) ? d : []))
      .catch(() => {});
    workItemService
      .getEvery()
      .then((w) => setAllWorkItems(Array.isArray(w) ? w : []))
      .catch(() => {});
  }, [workItem?.id]);

  const readVersionGraph = useCallback(
    (loopTemplateId: string, templateVersion: number): Promise<VersionGraph> => {
      const reads = versionGraphs.current;
      const version = `${loopTemplateId}:${templateVersion}`;
      const known = reads.get(version);
      if (known) return known;
      const read = loopTemplateService.getVersionGraph(loopTemplateId, templateVersion);
      reads.set(version, read);
      read.catch(() => {
        if (reads.get(version) === read) reads.delete(version);
      });
      return read;
    },
    [],
  );

  // Detail for the work item's current run — its pinned template, the node the
  // engine is on, and the persisted PR snapshot. The run list endpoint omits
  // these, so the detail is fetched separately and refreshed live.
  // Rejects when the run cannot be re-read. A caller that only wants the view
  // kept fresh can ignore that, but one acting on what it reads back — the
  // queued-writes panel, which tells a person whether their drop took — cannot
  // tell "nothing changed" from "the read failed" if the failure is swallowed
  // here. Each caller says which it is, at its own call site.
  const refreshCurrentRun = useCallback(() => {
    const runId = workItem?.currentLoopRunId;
    if (!runId) {
      setCurrentRun(null);
      return Promise.resolve();
    }
    return loopRunService.getById(runId).then((r) => setCurrentRun(r));
  }, [workItem?.currentLoopRunId]);

  // The parent refetches the work item on every node state change, so depending
  // on workItem identity keeps the current node fresh as the run advances.
  // The parked node's outputs come from the run this effect read itself, never
  // from `currentRun`, which refreshCurrentRun also writes in no set order.
  useEffect(() => {
    let cancelled = false;
    const runId = workItem?.currentLoopRunId;
    const parked = workItem?.status === WorkItemStatus.HumanFeedback;
    const settle = (outputs: FeedbackOutputs, run?: LoopRun) => {
      if (workItem && parked && !cancelled)
        setParkedOutputs({ forWorkItem: workItem, runNodeId: run?.waitingRunNodeId, outputs });
    };
    // A run that has moved on may come back to the same node with other outputs on offer.
    if (!parked) setParkedOutputs(null);
    const readVersionOutputs = (run: LoopRun) => {
      const reads = versionOutputs.current;
      const version = `${run.loopTemplateId}:${run.templateVersion}`;
      const known = reads.get(version);
      if (known) return known;
      const read = Promise.all([
        readVersionGraph(run.loopTemplateId, run.templateVersion),
        loopTemplateService.getNodeOutputs(),
      ]).then(([graph, fixed]) => ({
        nodes: graph.nodes,
        edges: graph.edges,
        fixed: readFixedOutputs(fixed),
      }));
      reads.set(version, read);
      read.catch(() => {
        if (reads.get(version) === read) reads.delete(version);
      });
      return read;
    };
    const readParkedOutputs = async (run: LoopRun): Promise<FeedbackOutputs> => {
      if (!run.currentNodeId) return { status: "error" };
      const { nodes, edges, fixed } = await readVersionOutputs(run);
      const node = nodes.find((candidate) => candidate.id === run.currentNodeId);
      return node
        ? {
            status: "ready",
            isVisible: outputVisibilityOf(node.type, node.config, fixed),
            needsConfirm: outputConfirmationOf(node.config),
            colorOf: outputColorOf(node.config),
            defaultOutput: defaultOutputOf(node.config),
            destinationOf: destinationOf({ nodes, edges }, node.id),
          }
        : { status: "error" };
    };
    if (!runId) {
      setCurrentRun(null);
      settle({ status: "error" });
      return;
    }
    loopRunService
      .getById(runId)
      .then(
        (r) => {
          if (cancelled) return;
          setCurrentRun(r);
          if (parked) return readParkedOutputs(r).then((outputs) => settle(outputs, r));
        },
        () => {
          if (cancelled) return;
          setCurrentRun(null);
          settle({ status: "error" });
        },
      )
      .catch(() => settle({ status: "error" }));
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workItem, readVersionGraph]);

  // Reports whether the dialog is now showing the item as the server has it, so
  // a caller that has just changed it can tell "refreshed" from "still showing
  // what it showed before". A read that fails leaves the last-known copy in
  // place, as it always has; callers that only want the refresh ignore the
  // answer.
  const refetchWorkItem = useCallback((): Promise<boolean> => {
    if (!workItem) return Promise.resolve(false);
    return workItemService
      .getById(workItem.id)
      .then((updated) => {
        onSave(updated);
        return true;
      })
      .catch(() => false);
  }, [workItem?.id, onSave]);

  const { keepNote, ...answer } = useRunAnswer(
    workItem,
    whileBusy,
    refreshAfterAnswer ?? refetchWorkItem,
    drafts,
  );
  const preview = useWorktreePreview(workItem);
  const branch = useBranchSync(workItem);
  const merge = usePullRequestMerge(workItem, onSave);

  const { on: wiOn, off: wiOff, connectionState: wiConnectionState } = useSharedWorkItemHub();

  // The run host reports when it starts and finishes making the run's container;
  // the "Preparing container" state is derived on the server, so re-read it.
  useEffect(() => {
    if (!workItem?.id || wiConnectionState !== "connected") return;

    const onRunProgressed = (message: TypedSignalRMessage<"WorkItemRunProgressed">) => {
      if (message.payload.workItemId !== workItem.id) return;
      void refetchWorkItem();
    };

    wiOn("WorkItemRunProgressed", onRunProgressed);
    return () => {
      wiOff("WorkItemRunProgressed", onRunProgressed);
    };
  }, [workItem?.id, wiConnectionState, wiOn, wiOff, refetchWorkItem]);

  // Read apart from the item, which is re-read far more often than these change.
  useEffect(() => {
    const id = workItem?.id;
    if (!id) return;
    let newest = 0;
    const read = () => {
      const mine = ++newest;
      workItemService
        .getDependents(id)
        .then((items) => {
          if (mine === newest && Array.isArray(items)) setReadDependents({ of: id, items });
        })
        .catch(() => {});
    };
    read();

    const onDependentsChanged = (message: TypedSignalRMessage<"DependentsChanged">) => {
      if (message.payload.workItemId === id) read();
    };
    const onWorkItemDeleted = (message: TypedSignalRMessage<"WorkItemDeleted">) => {
      if (message.payload.affectedIds.includes(id)) read();
    };
    // Connecting reads again: a hint sent while disconnected is lost.
    if (wiConnectionState === "connected") {
      wiOn("DependentsChanged", onDependentsChanged);
      wiOn("WorkItemDeleted", onWorkItemDeleted);
    }
    return () => {
      newest++;
      wiOff("DependentsChanged", onDependentsChanged);
      wiOff("WorkItemDeleted", onWorkItemDeleted);
    };
  }, [workItem?.id, wiConnectionState, wiOn, wiOff]);
  const dependents =
    readDependents && readDependents.of === workItem?.id ? readDependents.items : [];

  const live = useRunLiveView(workItem, refetchWorkItem, refreshCurrentRun);

  // The PR/halt/cleanup actions share this shape: act, then bring the item up to
  // date. A failed action is for the control that asked to show; the re-read
  // afterwards never fails the call.
  const runAction = useCallback(
    async (action: (id: string) => Promise<unknown>) => {
      if (!workItem) return;
      await action(workItem.id);
      await refetchWorkItem();
    },
    [workItem?.id, refetchWorkItem],
  );

  // Halt/steer act on the run they name, not the work item itself, but reuse
  // runAction's refetch-and-save so the dialog reflects the new state.
  const handleHalt = (runId: string | null) => {
    if (!runId) return Promise.resolve();
    return runAction(() => loopRunService.halt(runId));
  };

  const handleCleanupDone = () => runAction((id) => workItemService.cleanupToDone(id));

  const handleCleanupBacklog = () => runAction((id) => workItemService.cleanupToBacklog(id));

  // Reclaims a finished run's worktree and branch. It can legitimately be refused
  // (409), and the panel that offered the action is where that has to be read.
  const handleReclaimRun = useCallback(
    async (runId: string) => {
      await loopRunService.cleanup(runId);
      void refetchWorkItem();
      refreshRuns();
    },
    [refetchWorkItem, refreshRuns],
  );

  // The Runs tab's other actions on one run let the failure through the same
  // way. The panel refreshes the run list after them.
  const settleRunAction = useCallback(
    async (action: Promise<void>) => {
      await action;
      void refetchWorkItem();
    },
    [refetchWorkItem],
  );

  const handlePauseRun = useCallback(
    (runId: string) => settleRunAction(loopRunService.pause(runId)),
    [settleRunAction],
  );

  const handleResumeRun = useCallback(
    (runId: string) => settleRunAction(loopRunService.resume(runId)),
    [settleRunAction],
  );

  const handleCancelRun = useCallback(
    (runId: string) => settleRunAction(loopRunService.cancel(runId)),
    [settleRunAction],
  );

  const handleDeleteRun = useCallback(
    (runId: string) => settleRunAction(loopRunService.delete(runId)),
    [settleRunAction],
  );

  // A refused retry or resume is for the control that asked to show.
  const handleRetryFailed = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return settleRunAction(loopRunService.retryFailedNode(runId, note)).catch(keepNote(note));
  };

  const handleResumeFailed = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return settleRunAction(loopRunService.resumeFailedNode(runId, note)).catch(keepNote(note));
  };

  const handleResumeSteer = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return settleRunAction(loopRunService.resumeSteer(runId, note)).catch(keepNote(note));
  };

  const handleLinkPr = async (prUrl: string) =>
    runAction((id) => workItemService.linkPr(id, prUrl));

  // A refusal (say, an issue on another provider) is for the form that asked to
  // show. The refetch after a saved link never fails the call.
  const handleLinkIssue = async (issueUrl: string) => {
    if (!workItem) return;
    await workItemService.linkIssue(workItem.id, issueUrl);
    await refetchWorkItem();
  };

  const handleAddDependency = async (depId: string) => {
    if (!workItem || !depId) return;
    await workItemService.addDependency(workItem.id, depId);
    await workItemService
      .getDependencies(workItem.id)
      .then(setDependencies)
      .catch(() => {});
  };

  const handleRemoveDependency = async (depId: string) => {
    if (!workItem) return;
    await workItemService.removeDependency(workItem.id, depId);
    setDependencies((prev) => prev.filter((d) => d.id !== depId));
  };

  const outputsAreCurrent =
    !!parkedOutputs &&
    (parkedOutputs.forWorkItem === workItem || sameData(parkedOutputs.forWorkItem, workItem));
  // While the run waits at the same question, its outputs stay on offer however the item changes, so
  // the answers do not vanish and come back. A new visit the run has not been read at yet still shows
  // the old ones: the answer names its visit, and the server refuses a stale one.
  const feedbackOutputs = useMemo(
    () =>
      workItem &&
      parkedOutputs &&
      (parkedOutputs.forWorkItem === workItem ||
        (parkedOutputs.outputs.status === "ready" &&
          sameQuestion(parkedOutputs.forWorkItem, workItem) &&
          parkedOutputs.runNodeId === currentRun?.waitingRunNodeId))
        ? parkedOutputs.outputs
        : FEEDBACK_OUTPUTS_LOADING,
    [workItem, parkedOutputs, currentRun?.waitingRunNodeId],
  );

  return {
    runs,
    runsUnknown,
    currentRun,
    feedbackOutputs,
    /** Whether they were read for the item as it is now, not kept from an earlier read of it. */
    outputsAreCurrent,
    refreshRuns,
    refreshCurrentRun,
    dependencies,
    dependents,
    allWorkItems,
    repositories,
    repositoriesLoaded,
    reloadRepositories,
    templates,
    templatesLoaded,
    templatesFailed,
    aiAgents,
    ...answer,
    ...live,
    ...preview,
    ...branch,
    ...merge,
    busy,
    whileBusy,
    editAttachments,
    refetchWorkItem,
    handleHalt,
    handleResumeSteer,
    handleRetryFailed,
    handleResumeFailed,
    handleCleanupDone,
    handleCleanupBacklog,
    readVersionGraph,
    runLock,
    handleReclaimRun,
    handlePauseRun,
    handleResumeRun,
    handleCancelRun,
    handleDeleteRun,
    handleLinkPr,
    handleLinkIssue,
    handleAddDependency,
    handleRemoveDependency,
  };
}

export type WorkItemDetail = ReturnType<typeof useWorkItemDetail>;
