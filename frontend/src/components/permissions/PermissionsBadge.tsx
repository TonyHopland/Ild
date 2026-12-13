import type { ActorPermissions } from "../../types";
import { actorDetails, actorSummary } from "../../utils/actorPermissions";

/** In a few words what a chat may do, for its header, its row in the list and the bubble; every permission is in the title. */
export default function PermissionsBadge({
  permissions,
}: {
  permissions: ActorPermissions | undefined | null;
}) {
  if (!permissions) return null;
  return (
    <span
      className="chat-control-badge"
      title={actorDetails(permissions)}
      data-scope={permissions.scope}
    >
      {actorSummary(permissions)}
    </span>
  );
}
