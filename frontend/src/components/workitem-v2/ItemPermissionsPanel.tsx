import { useRef, useState } from "react";
import type { ApiError, WorkItem, WorkItemPermissions } from "../../types";
import { workItemService } from "../../services/auth";
import { holderElsewhere } from "../../utils/claim";
import { errorMessage } from "../../utils/errorMessage";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../../utils/permissions";
import PermissionsPanel from "./PermissionsPanel";
import type { WorkItemDetail } from "./useWorkItemDetail";

/**
 * The item's permissions in the dialog. Each change saves at once, all five
 * values together, and stays possible while a run is going: the run reads them
 * at the moment it acts.
 */
export default function ItemPermissionsPanel({
  workItem,
  detail,
}: {
  workItem: WorkItem;
  detail: Pick<WorkItemDetail, "repositories" | "refetchWorkItem">;
}) {
  // What was chosen while its save is in flight, so the toggles answer at once.
  const [pending, setPending] = useState<WorkItemPermissions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const repository = detail.repositories.find((r) => r.id === workItem.repositoryId);
  const defaults = repository?.defaultWorkItemPermissions ?? DEFAULT_WORK_ITEM_PERMISSIONS;
  const value = pending ?? workItem.permissions ?? defaults;

  // A choice made while a save is in flight waits here and is saved when that one returns; the
  // last one wins, as it holds every value the earlier ones set.
  const saving = useRef(false);
  const queued = useRef<WorkItemPermissions | null>(null);

  const change = async (next: WorkItemPermissions) => {
    setPending(next);
    if (saving.current) {
      queued.current = next;
      return;
    }
    saving.current = true;
    for (let current: WorkItemPermissions | null = next; current; current = queued.current) {
      queued.current = null;
      let saveError: string | null = null;
      try {
        await workItemService.setPermissions(workItem.id, current);
        // A failure stays on screen, through any choice made meanwhile, until a save succeeds.
        setError(null);
      } catch (e) {
        const refused = e as ApiError | null;
        saveError =
          refused?.status === 409 && !refused.claimedBy
            ? "The permissions changed meanwhile. They are read again; make the change again if you still want it."
            : `Could not save the permissions: ${errorMessage(e, "unknown error")}`;
        setError(saveError);
      }
      // Saved or not, what the server holds is what the panel shows next.
      const reread = await detail.refetchWorkItem();
      // Unread, the panel would show the old value as if it were the server's.
      if (!reread) {
        const unread =
          "The permissions could not be read again, so what is shown may be out of date. Reload the item.";
        setError(saveError ? `${saveError} ${unread}` : unread);
      }
      // What was chosen meanwhile builds on the choice that failed, so it is not sent either; the panel shows what the server holds.
      if (saveError) queued.current = null;
    }
    saving.current = false;
    setPending(null);
  };

  return (
    <section aria-labelledby={`wiv2-permissions-${workItem.id}`} className="wiv2-permissions">
      <h3 id={`wiv2-permissions-${workItem.id}`} className="detail-label">
        Permissions
      </h3>
      <PermissionsPanel
        value={value}
        defaults={defaults}
        onChange={(next) => void change(next)}
        readOnly={holderElsewhere(workItem) !== null}
      />
      {error && (
        <p className="permissions-error" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}
