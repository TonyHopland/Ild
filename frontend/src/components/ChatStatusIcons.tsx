import type { ActorPermissions } from "../types";
import {
  actorDetails,
  CHAT_REACH_LINES,
  CHAT_RUNS_LINES,
  chatReach,
  chatRuns,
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
 * list and the bubble, in this order: an eye when it follows work items, the ILD flame when it manages
 * runs on its own (in colour when it also overrides work item permissions, see `chatRuns`), and how far
 * it reaches into work items it did not create (see `chatReach`). With `slots`, as in the list, an icon a
 * chat does not have still keeps its place, so each kind lines up from row to row.
 */
export default function ChatStatusIcons({
  permissions,
  followedCount,
  overrideWorkItemPermissions = false,
  slots = false,
}: {
  permissions: ActorPermissions | undefined | null;
  followedCount: number;
  overrideWorkItemPermissions?: boolean;
  slots?: boolean;
}) {
  const reach = permissions ? chatReach(permissions) : "none";
  const runs = permissions ? chatRuns(permissions, overrideWorkItemPermissions) : "none";
  if (reach === "none" && runs === "none" && followedCount <= 0) return null;
  const details = permissions ? actorDetails(permissions) : "";
  const followLabel = `Following ${followedCount} work ${followedCount === 1 ? "item" : "items"}`;
  const empty = (kind: string) =>
    slots ? (
      <span className={`chat-status-icon chat-status-slot--${kind}`} aria-hidden="true" />
    ) : null;
  return (
    <span className={`chat-status-icons${slots ? " chat-status-icons--slots" : ""}`}>
      {followedCount > 0 ? (
        <span
          className="chat-status-icon chat-status-icon--follow"
          role="img"
          aria-label={followLabel}
          title={followLabel}
        >
          <Icon name="eye" size={13} />
        </span>
      ) : (
        empty("follow")
      )}
      {runs !== "none" ? (
        <span
          className="chat-status-icon chat-status-icon--runs"
          role="img"
          aria-label={CHAT_RUNS_LINES[runs]}
          title={CHAT_RUNS_LINES[runs]}
          data-runs={runs}
        >
          <span className="chat-status-flame" />
        </span>
      ) : (
        empty("runs")
      )}
      {reach !== "none" ? (
        <span
          className="chat-status-icon"
          role="img"
          aria-label={`${CHAT_REACH_LINES[reach]}\n${details}`}
          title={`${CHAT_REACH_LINES[reach]}\n${details}`}
          data-reach={reach}
        >
          <Icon name={REACH_ICON[reach]} size={13} />
        </span>
      ) : (
        empty("reach")
      )}
    </span>
  );
}
