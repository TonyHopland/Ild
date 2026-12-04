import { useCallback, useEffect, useRef, useState } from "react";
import { workItemService } from "../../services/auth";
import type { ApiError } from "../../types";

/** The error code the server answers with when a call needs the run's pod and it is gone. */
export const RUN_POD_LOST = "run-pod-lost";

export function isPodLost(error: unknown): boolean {
  return (error as ApiError | null | undefined)?.code === RUN_POD_LOST;
}

/**
 * What a restore said, kept after the button is gone (the tab has read again and no longer needs the pod). It lasts until the
 * read after that one starts, and is dropped when the pod is lost again, so a stale note never comes back.
 */
export function useRestoreNote() {
  const [note, setNote] = useState<string | null>(null);
  // The read a restore starts is the one that shows its note; the next read ends it.
  const ownRead = useRef(false);

  const noted = useCallback((message: string) => {
    ownRead.current = true;
    setNote(message);
  }, []);
  const clear = useCallback(() => {
    ownRead.current = false;
    setNote(null);
  }, []);
  // Every read of a tab goes through this, so none can forget to end the note: the first one after a restore keeps it, the next drops it.
  const read = useCallback(<T,>(fetch: () => Promise<T>): Promise<T> => {
    if (ownRead.current) ownRead.current = false;
    else setNote(null);
    return fetch();
  }, []);

  return { note, noted, clear, read };
}

export type RestoreNote = ReturnType<typeof useRestoreNote>;

/**
 * Where a tab needs the run's pod: the Restore pod button while it is `lost`, then what came back. `reload` makes the tab read again;
 * run each of its reads through `restore.read`, which ends the note.
 */
export function RestorePod({
  workItemId,
  lost,
  restore,
  reload,
}: {
  workItemId: string;
  lost: boolean;
  restore: RestoreNote;
  reload: () => void;
}) {
  const { clear } = restore;
  useEffect(() => {
    if (lost) clear();
  }, [lost, clear]);

  if (lost) {
    return (
      <RestorePodButton
        workItemId={workItemId}
        onRestored={(message) => {
          restore.noted(message);
          reload();
        }}
      />
    );
  }
  return restore.note ? (
    <div className="preview-message" role="status">
      {restore.note}
    </div>
  ) : null;
}

/** Makes the run's lost pod again, without running a node or messaging the AI. Shows progress and a failure; a success goes to `onRestored`. */
export default function RestorePodButton({
  workItemId,
  onRestored,
}: {
  workItemId: string;
  onRestored: (message: string) => void;
}) {
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  const restore = async () => {
    setBusy(true);
    setFailure(null);
    try {
      const done = await workItemService.restorePod(workItemId);
      onRestored(done.message);
    } catch (e) {
      setFailure((e as { message?: string })?.message ?? "The pod could not be restored.");
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="wiv2-restore-pod">
      <button
        type="button"
        className="btn btn-primary"
        disabled={busy}
        onClick={() => void restore()}
      >
        {busy ? "Restoring pod…" : "Restore pod"}
      </button>
      {failure && (
        <p className="preview-message preview-error" role="alert">
          {failure}
        </p>
      )}
    </div>
  );
}
