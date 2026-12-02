import { useState } from "react";
import { workItemService } from "../../services/auth";
import type { ApiError } from "../../types";

/** The error code the server answers with when a call needs the run's pod and it is gone. */
export const RUN_POD_LOST = "run-pod-lost";

export function isPodLost(error: unknown): boolean {
  return (error as ApiError | null | undefined)?.code === RUN_POD_LOST;
}

/**
 * Offered where the run's pod is needed and gone: makes it again with the work it kept, without running a node or messaging the AI.
 * Shows progress and a failure; on success calls `onRestored` with what came back, which the tab shows once it has read again
 * (the button itself is gone by then).
 */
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
