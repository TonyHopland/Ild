import { useState, useEffect, useCallback, useRef, useMemo } from "react";
import {
  WorkItem,
  WorkItemStatus,
  Repository,
  LoopTemplate,
  LoopRun,
  LoopNode,
  LoopNodeEdge,
  WorktreePreview,
  AiProvider,
  RunBackgroundTask,
} from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import {
  workItemService,
  repositoryService,
  loopTemplateService,
  loopRunService,
  aiProviderService,
} from "../../services/auth";
import { isPodLost, useRestoreNote } from "./RestorePodButton";
import { useSignalR } from "../../hooks/useSignalR";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import { useAttachmentLimits, useAttachmentStaging } from "./useAttachmentStaging";
import { sameData } from "../../utils/sameData";
import { useRunActionLock } from "./useRunActionLock";
import {
  outputColorOf,
  defaultOutputOf,
  outputConfirmationOf,
  outputVisibilityOf,
  readFixedOutputs,
  type FixedOutputs,
} from "../../utils/nodeOutputs";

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
    };

const FEEDBACK_OUTPUTS_LOADING: FeedbackOutputs = { status: "loading" };

/** A person's answer to one run: what they typed, whether it is on its way, and why it was refused. */
export interface Reply {
  forRun: string | null;
  input: string;
  loading: boolean;
  error: string | null;
}

const idleReply = (forRun: string | null): Reply => ({
  forRun,
  input: "",
  loading: false,
  error: null,
});

/** One template version's nodes and the edges between them. */
export interface VersionGraph {
  nodes: LoopNode[];
  edges: LoopNodeEdge[];
}

/** The nodes of one template version, and the fixed outputs their types hold. */
interface VersionOutputs {
  nodes: LoopNode[];
  fixed: FixedOutputs;
}

// One shared empty list, so clearing an already empty list is not a state change.
const NO_BACKGROUND_TASKS: RunBackgroundTask[] = [];

/**
 * Shared data + actions for the V2 work item dialog. Loads the runs, repositories,
 * loop templates, preview and live run state a work item's detail view needs, and
 * exposes the feedback/PR/cleanup actions that act on it. Accepts a null work item
 * (the creation form), where it loads only the repositories and templates the form
 * offers and leaves the item-specific state empty.
 */
export function useWorkItemDetail(workItem: WorkItem | null, onSave: (wi: WorkItem) => void) {
  const [runs, setRuns] = useState<LoopRun[]>([]);
  const [currentRun, setCurrentRun] = useState<LoopRun | null>(null);
  // Kept with the work item object it was read for: the item's actions are only
  // ever filtered with the node read for that same state of the item.
  const [parkedOutputs, setParkedOutputs] = useState<{
    forWorkItem: WorkItem;
    outputs: FeedbackOutputs;
  } | null>(null);
  // A template version never changes, and neither do the fixed outputs, so each
  // version is read once. A failed read is forgotten, and the next one asks again.
  const versionGraphs = useRef(new Map<string, Promise<VersionGraph>>());
  const runLock = useRunActionLock();
  const versionOutputs = useRef(new Map<string, Promise<VersionOutputs>>());
  const [dependencies, setDependencies] = useState<WorkItem[]>([]);
  const [allWorkItems, setAllWorkItems] = useState<WorkItem[]>([]);
  const [repositories, setRepositories] = useState<Repository[]>([]);
  // Whether the list has been read, so a repository missing from it is known missing.
  const [repositoriesLoaded, setRepositoriesLoaded] = useState(false);
  const [templates, setTemplates] = useState<LoopTemplate[]>([]);
  const [aiProviders, setAiProviders] = useState<AiProvider[]>([]);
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
  const [preview, setPreview] = useState<WorktreePreview | null>(null);
  const [previewLoading, setPreviewLoading] = useState(false);
  // The user's own start request: its own flag so the quiet re-reads that follow
  // its progress never touch previewLoading.
  const [previewStarting, setPreviewStarting] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [previewPodLost, setPreviewPodLost] = useState(false);
  const previewRestore = useRestoreNote();
  const [pushBranchLoading, setPushBranchLoading] = useState(false);
  const [pushBranchError, setPushBranchError] = useState<string | null>(null);
  const [pushBranchMessage, setPushBranchMessage] = useState<string | null>(null);
  const [pullBranchLoading, setPullBranchLoading] = useState(false);
  const [pullBranchError, setPullBranchError] = useState<string | null>(null);
  const [pullBranchMessage, setPullBranchMessage] = useState<string | null>(null);
  const [mergeLoading, setMergeLoading] = useState(false);
  const [mergeError, setMergeError] = useState<string | null>(null);
  const [mergeMessage, setMergeMessage] = useState<string | null>(null);
  // An edge the refused merge proposes instead; nothing fired until it is chosen.
  const [mergeSuggestedEdge, setMergeSuggestedEdge] = useState<string | null>(null);
  // A reply belongs to the run it answers: its draft, wait and error are kept
  // with that run's id and shown for no other. A new latest run starts afresh.
  const [reply, setReply] = useState<Reply>(() => idleReply(workItem?.latestLoopRunId ?? null));
  // The answer buttons render disabled while one is in flight, but only once
  // this render has happened. The guard is a ref because "each answer is sent
  // once" must not depend on how soon React gets to re-render.
  const responding = useRef(new Set<string>());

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
      .then(setTemplates)
      .catch(() => {});
    aiProviderService
      .getAll()
      .then(setAiProviders)
      .catch(() => {});
  }, [reloadRepositories]);

  const refreshRuns = useCallback(() => {
    if (!workItem) return;
    workItemService
      .getRuns(workItem.id)
      .then((r) => setRuns(Array.isArray(r) ? r : []))
      .catch(() => {});
  }, [workItem?.id]);

  useEffect(() => {
    if (!workItem) return;
    refreshRuns();
    workItemService
      .getDependencies(workItem.id)
      .then((d) => setDependencies(Array.isArray(d) ? d : []))
      .catch(() => {});
    workItemService
      .getEvery()
      .then((w) => setAllWorkItems(Array.isArray(w) ? w : []))
      .catch(() => {});
  }, [workItem?.id, refreshRuns]);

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
    const settle = (outputs: FeedbackOutputs) => {
      if (workItem && parked && !cancelled) setParkedOutputs({ forWorkItem: workItem, outputs });
    };
    const readVersionOutputs = (run: LoopRun) => {
      const reads = versionOutputs.current;
      const version = `${run.loopTemplateId}:${run.templateVersion}`;
      const known = reads.get(version);
      if (known) return known;
      const read = Promise.all([
        readVersionGraph(run.loopTemplateId, run.templateVersion),
        loopTemplateService.getNodeOutputs(),
      ]).then(([graph, fixed]) => ({ nodes: graph.nodes, fixed: readFixedOutputs(fixed) }));
      reads.set(version, read);
      read.catch(() => {
        if (reads.get(version) === read) reads.delete(version);
      });
      return read;
    };
    const readParkedOutputs = async (run: LoopRun): Promise<FeedbackOutputs> => {
      if (!run.currentNodeId) return { status: "error" };
      const { nodes, fixed } = await readVersionOutputs(run);
      const node = nodes.find((candidate) => candidate.id === run.currentNodeId);
      return node
        ? {
            status: "ready",
            isVisible: outputVisibilityOf(node.type, node.config, fixed),
            needsConfirm: outputConfirmationOf(node.config),
            colorOf: outputColorOf(node.config),
            defaultOutput: defaultOutputOf(node.config),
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
          if (parked) return readParkedOutputs(r).then(settle);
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

  const latestRunId = workItem?.latestLoopRunId ?? null;
  useEffect(() => {
    setReply((r) => (r.forRun === latestRunId ? { ...r, input: "" } : idleReply(latestRunId)));
  }, [workItem?.id, workItem?.status, latestRunId]);

  const replyFor = (runId: string | null): Reply =>
    reply.forRun === runId ? reply : idleReply(runId);

  const updateReply = (runId: string, change: Partial<Reply>) =>
    setReply((r) => (r.forRun === runId ? { ...r, ...change } : r));

  const setReplyInput = (runId: string, input: string) => updateReply(runId, { input });

  // An answer the server refused because the run had moved on. It belongs to
  // the work item, not to a run: the refusal usually comes with a newer run.
  const [movedOn, setMovedOn] = useState<{ text: string } | null>(null);
  const dismissMovedOn = () => setMovedOn(null);

  // Reads are tagged when they start: one applies only if it is still the latest read
  // and no write has settled since, so neither an older read nor one that began before
  // a start/stop answered can overwrite a newer snapshot. A write's answer can itself be
  // older than a change pushed while it ran (a start answers with its first progress),
  // so a read begun during a write is taken again once the write settles.
  const readGen = useRef(0);
  const writeGen = useRef(0);
  const writesInFlight = useRef(0);
  const readDuringWrite = useRef(false);

  // A quiet read serves PreviewStateChanged and a failed write: it shows no loading
  // state, and a failure keeps what is on screen — unless the read follows a failed
  // write, whose stale snapshot would otherwise stay on screen with its controls locked.
  const readPreview = useCallback(
    async (quiet: boolean, clearOnFailure = false) => {
      previewRestore.readStarted();
      if (!workItem?.id || !workItem.worktreePath) {
        if (!quiet) {
          setPreview(null);
          setPreviewError(null);
          setPreviewPodLost(false);
        }
        return;
      }
      if (writesInFlight.current > 0) readDuringWrite.current = true;
      const read = ++readGen.current;
      const write = writeGen.current;
      const isCurrent = () => read === readGen.current && write === writeGen.current;
      if (!quiet) {
        setPreviewLoading(true);
        setPreviewError(null);
        setPreviewPodLost(false);
      }
      try {
        const result = await workItemService.getPreview(workItem.id);
        if (isCurrent()) setPreview(result);
      } catch (error) {
        if (!isCurrent() || (quiet && !clearOnFailure)) return;
        if (!quiet) {
          const message =
            (error as { message?: string })?.message ?? "Failed to load preview status.";
          setPreviewError(message);
          setPreviewPodLost(isPodLost(error));
        }
        setPreview(null);
      } finally {
        if (!quiet) setPreviewLoading(false);
      }
    },
    [workItem?.id, workItem?.worktreePath, previewRestore.readStarted],
  );

  const refreshPreview = useCallback(() => readPreview(false), [readPreview]);

  useEffect(() => {
    void refreshPreview();
  }, [refreshPreview]);

  // A refused write carries no snapshot, and the preview may have moved on while it
  // ran (a start that failed), so a failure is followed by a read of what the server holds.
  const writePreview = useCallback(
    async (
      request: () => Promise<WorktreePreview>,
      failure: string,
      setBusy: (busy: boolean) => void,
    ) => {
      setBusy(true);
      setPreviewError(null);
      setPreviewPodLost(false);
      writesInFlight.current++;
      let failed = false;
      try {
        const result = await request();
        writeGen.current++;
        setPreview(result);
      } catch (error) {
        writeGen.current++;
        failed = true;
        setPreviewError((error as { message?: string })?.message ?? failure);
        setPreviewPodLost(isPodLost(error));
      } finally {
        writesInFlight.current--;
        setBusy(false);
      }
      const missed = readDuringWrite.current && writesInFlight.current === 0;
      if (missed) readDuringWrite.current = false;
      if (failed || missed) void readPreview(true, failed);
    },
    [readPreview],
  );

  // Port overrides are keyed by the service's port alias and map onto the
  // start request's portOverrides; an empty map starts with the suggested ports.
  // The start runs on in the background: its progress, and a failure, arrive as
  // PreviewStateChanged pushes rather than on a request held open for minutes.
  const handleStartPreview = useCallback(
    async (portOverrides?: Record<string, number>) => {
      if (!workItem) return;
      const hasOverrides = portOverrides && Object.keys(portOverrides).length > 0;
      await writePreview(
        () =>
          workItemService.startPreview(
            workItem.id,
            hasOverrides ? { portOverrides, wait: false } : { wait: false },
          ),
        "Failed to start preview.",
        setPreviewStarting,
      );
    },
    [workItem?.id, writePreview],
  );

  // Start a single preview service, leaving the others as they are. Any port the
  // user typed into that row's input is passed through as an override so the new
  // runtime (if this is the first service started) honours it.
  const handleStartService = useCallback(
    async (
      service: string,
      portOverrides?: Record<string, number>,
      startDependencies?: boolean,
    ) => {
      if (!workItem) return;
      const hasOverrides = portOverrides && Object.keys(portOverrides).length > 0;
      await writePreview(
        () =>
          workItemService.startPreviewService(workItem.id, service, {
            ...(hasOverrides ? { portOverrides } : {}),
            ...(startDependencies ? { startDependencies } : {}),
          }),
        "Failed to start service.",
        setPreviewLoading,
      );
    },
    [workItem?.id, writePreview],
  );

  const handleStopService = useCallback(
    async (service: string) => {
      if (!workItem) return;
      await writePreview(
        () => workItemService.stopPreviewService(workItem.id, service),
        "Failed to stop service.",
        setPreviewLoading,
      );
    },
    [workItem?.id, writePreview],
  );

  // Load one service's ild.config.json entry for the Config editor row.
  const fetchServiceConfig = useCallback(
    async (service: string): Promise<string> => {
      if (!workItem) return "";
      const result = await workItemService.getPreviewServiceConfig(workItem.id, service);
      return result.config ?? "";
    },
    [workItem?.id],
  );

  // Persist an edited service config. Errors propagate so the editor can surface a
  // validation message; on success the preview status is refreshed to reflect any
  // config-driven change (e.g. a new suggested port).
  const saveServiceConfig = useCallback(
    async (service: string, config: string): Promise<void> => {
      if (!workItem) return;
      await workItemService.updatePreviewServiceConfig(workItem.id, service, config);
      await refreshPreview();
    },
    [workItem?.id, refreshPreview],
  );

  // Fetch the tail of one service's captured log so the user can inspect what a
  // service printed — most useful for a service that exited with an error.
  const fetchPreviewLogs = useCallback(
    async (service: string): Promise<string> => {
      if (!workItem) return "";
      const result = await workItemService.getPreviewLogs(workItem.id, service);
      return result.content ?? "";
    },
    [workItem?.id],
  );

  const handleStopPreview = useCallback(async () => {
    if (!workItem) return;
    await writePreview(
      () => workItemService.stopPreview(workItem.id),
      "Failed to stop preview.",
      setPreviewLoading,
    );
  }, [workItem?.id, writePreview]);

  // The branch's forge link is computed only by the single work item read, and
  // the item the dialog shows usually comes from a board list, so the dialog
  // reads it itself. A read applies only while it is the latest one started,
  // and the link shows only for the item and branch name that read answered.
  // A latest read that fails drops the link rather than keep an unconfirmed one.
  const [branchLink, setBranchLink] = useState<{
    workItemId: string;
    branchName: string | null | undefined;
    url: string | null;
    problem: string | null;
  } | null>(null);
  const branchLinkGeneration = useRef(0);
  const [pushCount, setPushCount] = useState(0);

  useEffect(() => {
    const generation = ++branchLinkGeneration.current;
    const workItemId = workItem?.id;
    if (!workItemId || !workItem?.branchName) return;
    workItemService
      .getById(workItemId)
      .then((read) => {
        if (generation !== branchLinkGeneration.current) return;
        setBranchLink({
          workItemId,
          branchName: read.branchName,
          url: read.branchUrl ?? null,
          problem: read.worktreeProblem ?? null,
        });
      })
      .catch(() => {
        if (generation === branchLinkGeneration.current) setBranchLink(null);
      });
  }, [
    workItem?.id,
    workItem?.branchName,
    workItem?.worktreePath,
    workItem?.currentLoopRunId,
    workItem?.currentNodeLabel,
    workItem?.status,
    pushCount,
  ]);

  const branchUrl =
    workItem?.branchName &&
    branchLink?.workItemId === workItem.id &&
    branchLink.branchName === workItem.branchName &&
    branchLink.url &&
    (branchLink.url.startsWith("https://") || branchLink.url.startsWith("http://"))
      ? branchLink.url
      : null;

  const worktreeProblem =
    branchLink?.workItemId === workItem?.id ? (branchLink?.problem ?? null) : null;

  // Commit all changes and push the branch to origin — for keeping work from
  // a loop that has no PR node. Mirrors the preview action shape.
  const handlePushBranch = useCallback(async () => {
    if (!workItem) return;
    setPushBranchLoading(true);
    setPushBranchError(null);
    setPushBranchMessage(null);
    try {
      const result = await workItemService.pushBranch(workItem.id);
      setPushBranchMessage(`Pushed ${result.branch} to origin.`);
      setPushCount((count) => count + 1);
    } catch (error) {
      setPushBranchError((error as { message?: string })?.message ?? "Failed to push branch.");
    } finally {
      setPushBranchLoading(false);
    }
  }, [workItem?.id]);

  // Pick up commits pushed to this run's branch after the run started — the
  // inverse of Push branch, and the only way to get them: git inside the
  // worktree has no credentials of its own.
  const handlePullBranch = useCallback(async () => {
    if (!workItem) return;
    setPullBranchLoading(true);
    setPullBranchError(null);
    setPullBranchMessage(null);
    try {
      const result = await workItemService.pullBranch(workItem.id);
      // A dirty worktree or a conflict comes back as a successful response
      // carrying success: false — it is an outcome to act on, not a transport
      // failure — so the outcome, not the HTTP status, decides how it reads.
      if (result.success) {
        setPullBranchMessage(result.message);
      } else {
        setPullBranchError(result.message);
      }
    } catch (error) {
      setPullBranchError((error as { message?: string })?.message ?? "Failed to pull branch.");
    } finally {
      setPullBranchLoading(false);
    }
  }, [workItem?.id]);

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

  // The work-item hub carries PreviewStateChanged, broadcast whenever a preview
  // is started or stopped out-of-band — most importantly by an AI agent driving
  // the preview through the agent API — and by a start from this dialog, which
  // answers with its first progress and reports the rest here. A push missed while
  // the hub was not connected is made up for by a read each time it becomes connected.
  const { on: wiOn, off: wiOff, connectionState: wiConnectionState } = useSharedWorkItemHub();
  const previewHubState = useRef(wiConnectionState);

  useEffect(() => {
    const was = previewHubState.current;
    previewHubState.current = wiConnectionState;
    if (wiConnectionState === "connected" && was !== "connected") void readPreview(true);
  }, [wiConnectionState, readPreview]);

  useEffect(() => {
    if (!workItem?.id || wiConnectionState !== "connected") return;

    const onPreviewStateChanged = (message: TypedSignalRMessage<"PreviewStateChanged">) => {
      if (message.payload.workItemId !== workItem.id) return;
      void readPreview(true);
    };

    wiOn("PreviewStateChanged", onPreviewStateChanged);
    return () => {
      wiOff("PreviewStateChanged", onPreviewStateChanged);
    };
  }, [workItem?.id, wiConnectionState, wiOn, wiOff, readPreview]);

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

  // The PR/feedback/cleanup actions all share the same shape: invoke a service
  // call, refetch the work item, and hand it to onSave (logging on failure).
  const runAction = useCallback(
    async (action: (id: string) => Promise<unknown>, errorLabel: string) => {
      if (!workItem) return;
      try {
        await action(workItem.id);
        const updated = await workItemService.getById(workItem.id);
        onSave(updated);
      } catch (error) {
        console.error(`Failed to ${errorLabel}:`, error);
      }
    },
    [workItem?.id, onSave],
  );

  // Not runAction: a refused answer is shown beside the buttons for a retry,
  // where runAction's failure would reach no further than the console. Its
  // outcome settles only the reply of the run it was sent to.
  const submitAnswer = async (
    runId: string,
    submit: (id: string, runId: string, input: string) => Promise<unknown>,
  ) => {
    if (!workItem || responding.current.has(runId)) return;
    const { input } = replyFor(runId);
    responding.current.add(runId);
    updateReply(runId, { loading: true, error: null });
    // Set when the server has settled the answer (taken or refused) but the
    // dialog could not be brought up to date: the controls stay held rather than
    // offering again a question this view can no longer vouch for.
    let heldUntilReload = false;
    try {
      await whileBusy(async () => {
        try {
          await submit(workItem.id, runId, input);
        } catch (error) {
          if ((error as { status?: number })?.status !== 409) {
            updateReply(runId, {
              error: (error as { message?: string })?.message ?? "Failed to submit the answer.",
            });
            return;
          }
          // Nothing was waiting for this answer. The text is set aside with a
          // notice rather than left in a box that may outlive the refusal, and
          // the controls stay held until the dialog shows where the run is now.
          setMovedOn({ text: input });
          updateReply(runId, { input: "" });
          if (!(await refetchWorkItem())) {
            heldUntilReload = true;
            updateReply(runId, {
              error:
                "Your feedback was not sent, and this view could not be refreshed — reload the page to see where the run is now.",
            });
          }
          return;
        }
        // The answer is in, and the run has moved on: the controls stay held
        // until the dialog is showing that, so a second press cannot answer a
        // question that has already been answered. If the item cannot be read
        // back, this view is still showing the run as waiting, and the only
        // honest thing it can do is say so and stay held.
        if (!(await refetchWorkItem())) {
          heldUntilReload = true;
          updateReply(runId, {
            error:
              "Your answer was accepted, but this view could not be refreshed — reload the page to see where the run is now.",
          });
        }
      });
    } finally {
      if (!heldUntilReload) {
        responding.current.delete(runId);
        updateReply(runId, { loading: false });
      }
    }
  };

  const handleApprove = (runId: string) =>
    submitAnswer(runId, (id, run, input) => workItemService.humanFeedbackInput(id, run, input));

  // Pass any typed feedback through to the OnFailure successor as {{Node.Input}}.
  const handleReject = (runId: string) =>
    submitAnswer(runId, (id, run, input) =>
      workItemService.humanFeedbackReject(id, run, input || undefined),
    );

  // Route the parked node to one of its named outputs (a Human/PR button).
  const handleEdge = (runId: string, name: string) =>
    submitAnswer(runId, (id, run, input) =>
      workItemService.humanFeedbackEdge(id, run, name, input),
    );

  // Merge the linked PR on the remote (and optionally delete the branch), then
  // continue along on_merged. A refusal fires the edge the pull request's state
  // names (on_merge_conflict, on_ci_failed) or leaves the item parked with the
  // error, so the error is surfaced rather than swallowed like the other actions.
  const handleMerge = useCallback(
    async (deleteBranch: boolean) => {
      if (!workItem) return;
      setMergeLoading(true);
      setMergeError(null);
      setMergeMessage(null);
      setMergeSuggestedEdge(null);
      try {
        const result = await workItemService.mergePr(workItem.id, deleteBranch);
        setMergeMessage(
          result.edge
            ? result.output && result.output !== result.edge
              ? `The PR was not merged; ${result.edge} isn't wired, so the run continued along ${result.output}.`
              : `The PR was not merged; the run continued along ${result.edge}.`
            : (result.warning ?? (deleteBranch ? "PR merged and branch deleted." : "PR merged.")),
        );
        const updated = await workItemService.getById(workItem.id);
        onSave(updated);
      } catch (error) {
        setMergeError((error as { message?: string })?.message ?? "Failed to merge PR.");
        const details = (error as { details?: { suggestedEdge?: string | null } })?.details;
        setMergeSuggestedEdge(details?.suggestedEdge ?? null);
      } finally {
        setMergeLoading(false);
      }
    },
    [workItem?.id, onSave],
  );

  // Halt/steer act on the run they name, not the work item itself, but reuse
  // runAction's refetch-and-save so the dialog reflects the new state.
  const handleHalt = (runId: string | null) => {
    if (!runId) return Promise.resolve();
    return runAction(() => loopRunService.halt(runId), "halt run");
  };

  const handleResumeSteer = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return runAction(() => loopRunService.resumeSteer(runId, note), "resume run");
  };

  const handleRetryFailed = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return runAction(() => loopRunService.retryFailedNode(runId, note), "retry node");
  };

  const handleResumeFailed = (runId: string | null, note?: string) => {
    if (!runId) return Promise.resolve();
    return runAction(() => loopRunService.resumeFailedNode(runId, note), "resume node");
  };

  const handleCleanupDone = () =>
    runAction((id) => workItemService.cleanupToDone(id), "cleanup to done");

  const handleCleanupBacklog = () =>
    runAction((id) => workItemService.cleanupToBacklog(id), "cleanup to backlog");

  // Reclaims a finished run's worktree and branch. Unlike the actions above it
  // lets the failure through: reclaiming can legitimately be refused (409), and
  // the panel that offered the action is where that has to be read.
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

  const handleLinkPr = async (prUrl: string) =>
    runAction((id) => workItemService.linkPr(id, prUrl), "link PR");

  const handleAddDependency = async (depId: string) => {
    if (!workItem || !depId) return;
    try {
      await workItemService.addDependency(workItem.id, depId);
      const deps = await workItemService.getDependencies(workItem.id);
      setDependencies(deps);
    } catch (error) {
      console.error("Failed to add dependency:", error);
    }
  };

  const handleRemoveDependency = async (depId: string) => {
    if (!workItem) return;
    try {
      await workItemService.removeDependency(workItem.id, depId);
      setDependencies((prev) => prev.filter((d) => d.id !== depId));
    } catch (error) {
      console.error("Failed to remove dependency:", error);
    }
  };

  // While the same item is read again, the outputs read for it stay on offer (a
  // re-read of an unchanged item is not a new node), so the answers do not vanish
  // and come back; an item that changed has none until its own read lands. The
  // comparison covers the item's updatedAt and current node label, so a node
  // change that leaves both untouched (a loop returning to a node of the same
  // label) would keep the old buttons on offer until the re-read lands. That is
  // acceptable: the server refuses an output the node does not offer, and the
  // re-read replaces them within a request.
  const feedbackOutputs = useMemo(
    () =>
      workItem &&
      parkedOutputs &&
      (parkedOutputs.forWorkItem === workItem ||
        (parkedOutputs.outputs.status === "ready" && sameData(parkedOutputs.forWorkItem, workItem)))
        ? parkedOutputs.outputs
        : FEEDBACK_OUTPUTS_LOADING,
    [workItem, parkedOutputs],
  );

  return {
    runs,
    currentRun,
    feedbackOutputs,
    refreshRuns,
    refreshCurrentRun,
    dependencies,
    allWorkItems,
    repositories,
    repositoriesLoaded,
    reloadRepositories,
    templates,
    aiProviders,
    replyFor,
    setReplyInput,
    movedOn,
    dismissMovedOn,
    progressText,
    backgroundTasks,
    shouldStream,
    preview,
    previewLoading,
    previewStarting,
    previewError,
    previewPodLost,
    previewRestore,
    refreshPreview,
    handleStartPreview,
    handleStopPreview,
    handleStartService,
    handleStopService,
    fetchServiceConfig,
    saveServiceConfig,
    fetchPreviewLogs,
    pushBranchLoading,
    pushBranchError,
    pushBranchMessage,
    handlePushBranch,
    branchUrl,
    worktreeProblem,
    pullBranchLoading,
    pullBranchError,
    pullBranchMessage,
    handlePullBranch,
    handleApprove,
    handleReject,
    handleEdge,
    busy,
    whileBusy,
    editAttachments,
    refetchWorkItem,
    mergeLoading,
    mergeError,
    mergeMessage,
    mergeSuggestedEdge,
    handleMerge,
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
    handleAddDependency,
    handleRemoveDependency,
  };
}

export type WorkItemDetail = ReturnType<typeof useWorkItemDetail>;
