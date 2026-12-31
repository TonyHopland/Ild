import type { ActorPermissions, ChatListedItem, WorkItem } from "../types";
import { ChatCreatedItems } from "./ChatCreatedItems";
import ActorPermissionsPanel from "./permissions/ActorPermissionsPanel";
import { ItemTag, WorkItemPicker } from "./permissions/WorkItemPicker";

/**
 * The chat's settings: the permissions panel (with Repositories, and the selected list at the Selected scope) and, in an open chat,
 * the work items it follows and those it created. Shown on the start form and, with the changes applied one by one, in the open chat.
 */
export default function ChatSettings({
  chatSessionId,
  permissions,
  items,
  disabled = false,
  midChat,
  onPermissions,
  overrideItemPermissions,
  onOverrideChange,
  repositories,
  onRepositoriesChange,
  onAdd,
  onRemove,
  followed = [],
  onFollow,
  onStopFollowing,
}: {
  /** The open chat, whose created work items are listed. */
  chatSessionId?: string;
  permissions: ActorPermissions;
  items: ChatListedItem[];
  disabled?: boolean;
  /** An open chat: a permission or list change holds at once. */
  midChat: boolean;
  onPermissions: (permissions: ActorPermissions) => void;
  /** The chat's operator-set override of work item permissions (ADR-0052), on the start form and in an open chat. */
  overrideItemPermissions?: boolean;
  onOverrideChange?: (value: boolean) => void;
  /** The chat's Repositories permission (the repositories tool), on the start form and in an open chat. */
  repositories?: boolean;
  onRepositoriesChange?: (value: boolean) => void;
  onAdd: (item: WorkItem) => void;
  onRemove: (workItemId: string) => void;
  /** The work items this chat follows (an open chat only). */
  followed?: ChatListedItem[];
  onFollow?: (item: WorkItem) => void;
  onStopFollowing?: (workItemId: string) => void;
}) {
  return (
    <div className="chat-settings-body">
      <span className="chat-field-label">Permissions</span>
      <ActorPermissionsPanel
        value={permissions}
        onChange={onPermissions}
        overrideItemPermissions={overrideItemPermissions}
        onOverrideChange={onOverrideChange}
        repositories={repositories}
        onRepositoriesChange={onRepositoriesChange}
        busy={disabled && !midChat}
        items={items}
        onAddItem={onAdd}
        onRemoveItem={onRemove}
      />
      {midChat && <span className="chat-muted">Permission and list changes apply at once.</span>}

      {midChat && onFollow && onStopFollowing && (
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
            label="Search work items to follow"
          />
        </>
      )}

      {midChat && chatSessionId && <ChatCreatedItems chatSessionId={chatSessionId} />}
    </div>
  );
}
