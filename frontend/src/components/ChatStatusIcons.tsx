import type { ActorPermissions } from "../types";
import {
  actorDetails,
  CHAT_REACH_LINES,
  chatReach,
  type ChatReach,
} from "../utils/actorPermissions";
import Icon from "./Icon";

const REACH_ICON = {
  asks: "chat",
  create: "filePlus",
  "edit-selected": "pencil",
  "edit-all": "pencil",
} as const satisfies Record<Exclude<ChatReach, "none">, string>;

/**
 * What a chat may do and whether it follows work items, as small icons for its header, its row in the
 * list and the bubble. The permission icon says how far the chat reaches into work items it did not
 * create (see `chatReach`) and comes last, so it lines up from row to row; the eye for followed work
 * items sits before it.
 */
export default function ChatStatusIcons({
  permissions,
  followedCount,
}: {
  permissions: ActorPermissions | undefined | null;
  followedCount: number;
}) {
  const reach = permissions ? chatReach(permissions) : "none";
  const followLabel = `Following ${followedCount} work ${followedCount === 1 ? "item" : "items"}`;
  if (reach === "none" && followedCount <= 0) return null;
  const permissionLabel =
    permissions && reach !== "none"
      ? `${CHAT_REACH_LINES[reach]}\n${actorDetails(permissions)}`
      : "";
  return (
    <span className="chat-status-icons">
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
      {reach !== "none" && (
        <span
          className="chat-status-icon"
          role="img"
          aria-label={permissionLabel}
          title={permissionLabel}
          data-reach={reach}
        >
          <Icon name={REACH_ICON[reach]} size={13} />
        </span>
      )}
    </span>
  );
}
