import type { ActorPermissions, ChatListedItem, WorkItem } from "../types";
import ActorPermissionsPanel from "./permissions/ActorPermissionsPanel";
import { ItemTag, WorkItemPicker } from "./permissions/WorkItemPicker";

// The tool catalog (read/write/execute/ild/repositories). `ild` is the only default-on
// entry; the backend re-normalizes the selection against the provider type.
const TOOL_OPTIONS: { key: string; label: string; defaultOn: boolean }[] = [
  { key: "ild", label: "ILD features", defaultOn: true },
  { key: "read", label: "Read", defaultOn: false },
  { key: "write", label: "Write", defaultOn: false },
  { key: "execute", label: "Execute", defaultOn: false },
  // Chat-only; works through the ild tool, so it needs "ILD features".
  { key: "repositories", label: "Repositories", defaultOn: false },
];

export const DEFAULT_TOOLS = (): Set<string> =>
  new Set(TOOL_OPTIONS.filter((t) => t.defaultOn).map((t) => t.key));

/** `tools` with `key` switched, dropping Repositories along with ILD features, which it works through. */
export function toggledTools(tools: ReadonlySet<string>, key: string): Set<string> {
  const next = new Set(tools);
  if (next.has(key)) next.delete(key);
  else next.add(key);
  if (key === "ild" && !next.has("ild")) next.delete("repositories");
  return next;
}

/**
 * The chat's settings: tool groups, the permissions panel (with the selected list at the Selected scope) and, in an open chat,
 * the work items it follows. Shown on the start form and, with the changes applied one by one, in the open chat.
 */
export default function ChatSettings({
  tools,
  permissions,
  items,
  disabled = false,
  midChat,
  onToggleTool,
  onPermissions,
  overrideItemPermissions,
  onOverrideChange,
  onAdd,
  onRemove,
  followed = [],
  onFollow,
  onStopFollowing,
}: {
  tools: ReadonlySet<string>;
  permissions: ActorPermissions;
  items: ChatListedItem[];
  disabled?: boolean;
  /** An open chat: a permission or list change holds at once, a tool change from the next message. */
  midChat: boolean;
  onToggleTool: (key: string) => void;
  onPermissions: (permissions: ActorPermissions) => void;
  /** The chat's operator-set override of work item permissions (ADR-0052), on the start form and in an open chat. */
  overrideItemPermissions?: boolean;
  onOverrideChange?: (value: boolean) => void;
  onAdd: (item: WorkItem) => void;
  onRemove: (workItemId: string) => void;
  /** The work items this chat follows (an open chat only). */
  followed?: ChatListedItem[];
  onFollow?: (item: WorkItem) => void;
  onStopFollowing?: (workItemId: string) => void;
}) {
  return (
    <div className="chat-settings-body">
      <span className="chat-field-label">Tools</span>
      <div className="chat-tools">
        {TOOL_OPTIONS.map((t) => (
          <label key={t.key} className="chat-tool">
            <input
              type="checkbox"
              checked={tools.has(t.key)}
              disabled={disabled || (t.key === "repositories" && !tools.has("ild"))}
              onChange={() => onToggleTool(t.key)}
            />
            {t.label}
          </label>
        ))}
      </div>
      {midChat && (
        <span className="chat-muted">Tool changes apply from the following message.</span>
      )}

      <span className="chat-field-label">Permissions</span>
      <ActorPermissionsPanel
        value={permissions}
        onChange={onPermissions}
        overrideItemPermissions={overrideItemPermissions}
        onOverrideChange={onOverrideChange}
        busy={disabled && !midChat}
        items={items}
        onAddItem={onAdd}
        onRemoveItem={onRemove}
      />
      {midChat && <span className="chat-muted">Permission and list changes apply at once.</span>}

      {midChat && permissions.scope !== "own" && onFollow && onStopFollowing && (
        <>
          <span className="chat-field-label">Following</span>
          <span className="chat-muted">
            The chat gets a message when a work item it follows needs attention, finishes, fails,
            changes status or is deleted. If a run stops because it reached the AI step limit, only
            you can continue it.
          </span>
          <div className="dependency-list chat-followed-list">
            {followed.length === 0 && <span className="chat-muted">Nothing followed.</span>}
            {followed.map((item) => (
              <ItemTag
                key={item.workItemId}
                item={item}
                disabled={disabled}
                onRemove={onStopFollowing}
                removeLabel={`Stop following ${item.workItemId}`}
              />
            ))}
          </div>
          <WorkItemPicker
            exclude={new Set(followed.map((i) => i.workItemId))}
            onPick={onFollow}
            disabled={disabled}
            label="Search work items to follow"
          />
        </>
      )}
    </div>
  );
}
