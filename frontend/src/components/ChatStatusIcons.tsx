import type { ActorPermissions } from "../types";
import { actorDetails, highestActorState } from "../utils/actorPermissions";
import Icon from "./Icon";

/**
 * What a chat may do and whether it follows work items, as small icons for its header, its row in the
 * list and the bubble: a speech bubble when its highest permission is Ask, a pencil when it is Allow
 * (neither when all are Off), and an eye when it follows at least one work item.
 */
export default function ChatStatusIcons({
  permissions,
  followedCount,
}: {
  permissions: ActorPermissions | undefined | null;
  followedCount: number;
}) {
  const highest = permissions ? highestActorState(permissions) : "off";
  const permissionLabel = permissions ? actorDetails(permissions) : "";
  const followLabel = `Following ${followedCount} work ${followedCount === 1 ? "item" : "items"}`;
  if (highest === "off" && followedCount <= 0) return null;
  return (
    <span className="chat-status-icons">
      {highest !== "off" && (
        <span
          className="chat-status-icon"
          role="img"
          aria-label={permissionLabel}
          title={permissionLabel}
          data-highest={highest}
        >
          <Icon name={highest === "allow" ? "pencil" : "chat"} size={13} />
        </span>
      )}
      {followedCount > 0 && (
        <span
          className="chat-status-icon chat-status-icon--follow"
          role="img"
          aria-label={followLabel}
          title={followLabel}
        >
          <Icon name="eye" size={13} />
        </span>
      )}
    </span>
  );
}
