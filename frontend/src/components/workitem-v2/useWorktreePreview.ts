import { useState, useEffect, useCallback, useRef } from "react";
import type { WorkItem, WorktreePreview } from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import { workItemService } from "../../services/auth";
import { isPodLost, useRestoreNote } from "./RestorePodButton";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";

/**
 * The Worktree Preview of one work item: what the server says it is, kept current over the work-item hub, and the
 * starts, stops and config edits a person makes to it. Its busy flags, errors and read ordering are its own.
 */
export function useWorktreePreview(workItem: WorkItem | null) {
  const [preview, setPreview] = useState<WorktreePreview | null>(null);
  const [previewLoading, setPreviewLoading] = useState(false);
  // The user's own start request: its own flag so the quiet re-reads that follow
  // its progress never touch previewLoading.
  const [previewStarting, setPreviewStarting] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [previewPodLost, setPreviewPodLost] = useState(false);
  const previewRestore = useRestoreNote();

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
        const result = await previewRestore.read(() => workItemService.getPreview(workItem.id));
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
    [workItem?.id, workItem?.worktreePath, previewRestore.read],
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
    async (portOverrides?: Record<string, number>, profileName?: string) => {
      if (!workItem) return;
      const hasOverrides = portOverrides && Object.keys(portOverrides).length > 0;
      await writePreview(
        () =>
          workItemService.startPreview(workItem.id, {
            wait: false,
            ...(hasOverrides ? { portOverrides } : {}),
            ...(profileName ? { profileName } : {}),
          }),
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
      profileName?: string,
    ) => {
      if (!workItem) return;
      const hasOverrides = portOverrides && Object.keys(portOverrides).length > 0;
      await writePreview(
        () =>
          workItemService.startPreviewService(workItem.id, service, {
            ...(profileName ? { profileName } : {}),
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

  return {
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
  };
}

export type WorktreePreviewAct = ReturnType<typeof useWorktreePreview>;
