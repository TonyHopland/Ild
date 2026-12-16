import { useId } from "react";
import type { ActorPermissions, ActorScope, ChatListedItem, WorkItem } from "../../types";
import {
  ACTOR_FIXED_LINES,
  ACTOR_PERMISSIONS,
  ACTOR_SCOPES,
  actorStateLabel,
  type ActorPermissionKey,
} from "../../utils/actorPermissions";
import "../workitem-v2/PermissionsPanel.css";
import { ItemTag, WorkItemPicker } from "./WorkItemPicker";

const STATES = ["off", "ask", "allow"] as const;

interface ActorPermissionsPanelProps {
  value: ActorPermissions;
  onChange: (value: ActorPermissions) => void;
  disabled?: boolean;
  /**
   * A save is in flight: a choice is ignored and marked aria-disabled, but nothing is disabled, so
   * keyboard focus stays where it is.
   */
  busy?: boolean;
  /** The selected list, shown with its picker when the scope is Selected. */
  items?: ChatListedItem[];
  onAddItem?: (item: WorkItem) => void;
  onRemoveItem?: (workItemId: string) => void;
  /** Said under the Selected scope instead of the list, for a holder that has no list of its own. */
  selectedNote?: string;
  /**
   * A chat's operator-set override of work item permissions (ADR-0052): shown, off unless on, only where an
   * `onOverrideChange` is given, so a grant or a schedule never has it.
   */
  overrideItemPermissions?: boolean;
  onOverrideChange?: (value: boolean) => void;
}

/**
 * What a chat, a schedule's chats or a grant may do: one Off/Ask/Allow choice per actor permission with a line saying what
 * the chosen state means, the scope the actions reach, and the two lines no choice changes (ADR-0051).
 */
export default function ActorPermissionsPanel({
  value,
  onChange,
  disabled = false,
  busy = false,
  items = [],
  onAddItem,
  onRemoveItem,
  selectedNote,
  overrideItemPermissions = false,
  onOverrideChange,
}: ActorPermissionsPanelProps) {
  const id = useId();
  const scopeLabelId = `${id}-scope-label`;
  const scopeMeansId = `${id}-scope-means`;
  const listed = new Set(items.map((i) => i.workItemId));
  const change = (next: ActorPermissions) => {
    if (!busy) onChange(next);
  };

  const row = (permission: {
    key: ActorPermissionKey;
    label: string;
    means: Record<string, string>;
  }) => {
    const state = value[permission.key];
    const labelId = `${id}-${permission.key}-label`;
    const meansId = `${id}-${permission.key}-means`;
    return (
      <li key={permission.key} className="permissions-row">
        <div className="permissions-row-head">
          <span id={labelId} className="permissions-label">
            {permission.label}
          </span>
          <div
            className="permissions-toggle"
            role="radiogroup"
            aria-labelledby={labelId}
            aria-describedby={meansId}
          >
            {STATES.map((option) => (
              <label
                key={option}
                className={`permissions-option${state === option ? " is-selected" : ""}`}
              >
                <input
                  type="radio"
                  name={`${id}-${permission.key}`}
                  value={option}
                  checked={state === option}
                  disabled={disabled}
                  aria-disabled={busy || undefined}
                  onChange={() => change({ ...value, [permission.key]: option })}
                />
                {actorStateLabel(option)}
              </label>
            ))}
          </div>
        </div>
        <p id={meansId} className="permissions-means">
          {permission.means[state]}
        </p>
      </li>
    );
  };

  return (
    <div className="permissions-panel">
      <ul className="permissions-list">
        {ACTOR_PERMISSIONS.map(row)}
        <li className="permissions-row">
          <div className="permissions-row-head">
            <span id={scopeLabelId} className="permissions-label">
              Scope
            </span>
            <div
              className="permissions-toggle"
              role="radiogroup"
              aria-labelledby={scopeLabelId}
              aria-describedby={scopeMeansId}
            >
              {ACTOR_SCOPES.map((option) => (
                <label
                  key={option.value}
                  className={`permissions-option${value.scope === option.value ? " is-selected" : ""}`}
                >
                  <input
                    type="radio"
                    name={`${id}-scope`}
                    value={option.value}
                    checked={value.scope === option.value}
                    disabled={disabled}
                    aria-disabled={busy || undefined}
                    onChange={() => change({ ...value, scope: option.value as ActorScope })}
                  />
                  {option.label}
                </label>
              ))}
            </div>
          </div>
          <p id={scopeMeansId} className="permissions-means">
            {ACTOR_SCOPES.find((s) => s.value === value.scope)?.means}
          </p>
        </li>
      </ul>
      {onOverrideChange && (
        <div className="permissions-row">
          <label className="permissions-row-head">
            <span className="permissions-label">Override work item permissions</span>
            <input
              type="checkbox"
              checked={overrideItemPermissions}
              disabled={disabled}
              aria-disabled={busy || undefined}
              aria-describedby={`${id}-override-means`}
              onChange={(e) => !busy && onOverrideChange(e.target.checked)}
            />
          </label>
          <p id={`${id}-override-means`} className="permissions-means">
            {overrideItemPermissions
              ? "On: while Manage runs is Allow, this chat merges the pull request and comments on it and on the issue at once on a work item in its scope, even when the item's own permission says Ask. Merging still needs green CI, no conflict and no requested changes."
              : "Off: a work item whose own permission says Ask turns the chat's merge or comment into a request you decide. Turning this on lets the chat merge and comment without asking."}
          </p>
        </div>
      )}
      <div className="permissions-fixed">
        {ACTOR_FIXED_LINES.map((line) => (
          <p key={line} className="permissions-means">
            {line}
          </p>
        ))}
      </div>
      {value.scope === "selected" &&
        (onAddItem && onRemoveItem ? (
          <>
            <span className="chat-field-label">Selected work items</span>
            <div className="dependency-list chat-listed-list">
              {items.length === 0 && (
                <span className="chat-muted">
                  No items listed, so only the work items it created are in scope.
                </span>
              )}
              {items.map((item) => (
                <ItemTag
                  key={item.workItemId}
                  item={item}
                  disabled={disabled}
                  onRemove={(workItemId) => !busy && onRemoveItem(workItemId)}
                  removeLabel={`Remove ${item.workItemId} from the list`}
                />
              ))}
            </div>
            <WorkItemPicker
              exclude={listed}
              onPick={(item) => !busy && onAddItem(item)}
              disabled={disabled}
            />
          </>
        ) : (
          selectedNote && <span className="chat-muted">{selectedNote}</span>
        ))}
    </div>
  );
}
