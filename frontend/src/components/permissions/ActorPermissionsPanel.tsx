import { useId } from "react";
import type {
  ActorPermissions,
  ActorPermissionState,
  ActorScope,
  ChatListedItem,
  WorkItem,
} from "../../types";
import {
  ACTOR_CLOSING_LINE,
  ACTOR_PERMISSIONS,
  ACTOR_SCOPE_LINE,
  ACTOR_SCOPES,
  actorStateLabel,
  MANAGE_RUNS_ALLOW_OVERRIDDEN,
  OVERRIDE_MEANS,
  OVERRIDE_MEANS_NEEDS_ALLOW,
  OVERRIDE_OPTIONS,
  REPOSITORIES_MEANS,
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
  /** A chat's Repositories permission: shown, off unless on, only where an `onRepositoriesChange` is given, so a grant or a schedule never has it. */
  repositories?: boolean;
  onRepositoriesChange?: (value: boolean) => void;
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
  repositories = false,
  onRepositoriesChange,
}: ActorPermissionsPanelProps) {
  const id = useId();
  const scopeLabelId = `${id}-scope-label`;
  const scopeMeansId = `${id}-scope-means`;
  const listed = new Set(items.map((i) => i.workItemId));
  const change = (next: ActorPermissions) => {
    if (!busy) onChange(next);
  };

  /** One labelled switch with a line saying what the choice means; `danger` marks the option that turns red when chosen. */
  const choiceRow = (r: {
    rowKey: string;
    label: string;
    means: string;
    selected: string;
    options: readonly { value: string; label: string }[];
    onSelect: (value: string) => void;
    danger?: string;
    sub?: boolean;
  }) => {
    const labelId = `${id}-${r.rowKey}-label`;
    const meansId = `${id}-${r.rowKey}-means`;
    return (
      <li key={r.rowKey} className={`permissions-row${r.sub ? " is-sub" : ""}`}>
        <div className="permissions-row-head">
          <span id={labelId} className="permissions-label">
            {r.label}
          </span>
          <div
            className="permissions-toggle"
            role="radiogroup"
            aria-labelledby={labelId}
            aria-describedby={meansId}
          >
            {r.options.map((option) => {
              const chosen = r.selected === option.value;
              return (
                <label
                  key={option.value}
                  className={`permissions-option${chosen ? " is-selected" : ""}${option.value === r.danger ? " is-danger" : ""}`}
                >
                  <input
                    type="radio"
                    name={`${id}-${r.rowKey}`}
                    value={option.value}
                    checked={chosen}
                    disabled={disabled}
                    aria-disabled={busy || undefined}
                    onChange={() => r.onSelect(option.value)}
                  />
                  {option.label}
                </label>
              );
            })}
          </div>
        </div>
        <p id={meansId} className="permissions-means">
          {r.means}
        </p>
      </li>
    );
  };

  const permissionRow = (permission: {
    key: ActorPermissionKey;
    label: string;
    means: Record<string, string>;
  }) => {
    const state = value[permission.key];
    const overridden =
      permission.key === "manageRuns" &&
      state === "allow" &&
      !!onOverrideChange &&
      overrideItemPermissions;
    return choiceRow({
      rowKey: permission.key,
      label: permission.label,
      means: overridden ? MANAGE_RUNS_ALLOW_OVERRIDDEN : permission.means[state],
      selected: state,
      options: STATES.map((option) => ({ value: option, label: actorStateLabel(option) })),
      onSelect: (option) => change({ ...value, [permission.key]: option as ActorPermissionState }),
    });
  };

  const overrideRow = () =>
    choiceRow({
      rowKey: "override",
      label: "Override work item permissions",
      sub: true,
      means:
        value.manageRuns !== "allow"
          ? OVERRIDE_MEANS_NEEDS_ALLOW
          : overrideItemPermissions
            ? OVERRIDE_MEANS.on
            : OVERRIDE_MEANS.off,
      selected: overrideItemPermissions ? "allow" : "off",
      options: OVERRIDE_OPTIONS,
      danger: "allow",
      onSelect: (option) => !busy && onOverrideChange?.(option === "allow"),
    });

  const repositoriesRow = () =>
    choiceRow({
      rowKey: "repositories",
      label: "Repositories",
      means: repositories ? REPOSITORIES_MEANS.on : REPOSITORIES_MEANS.off,
      selected: repositories ? "allow" : "off",
      options: OVERRIDE_OPTIONS,
      danger: "allow",
      onSelect: (option) => !busy && onRepositoriesChange?.(option === "allow"),
    });

  return (
    <div className="permissions-panel">
      <ul className="permissions-list">
        {ACTOR_PERMISSIONS.flatMap((permission) => [
          permissionRow(permission),
          ...(permission.key === "manageRuns" && onOverrideChange ? [overrideRow()] : []),
        ])}
        {onRepositoriesChange && repositoriesRow()}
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
          <p className="permissions-means">{ACTOR_SCOPE_LINE}</p>
        </li>
      </ul>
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
      <p className="permissions-means">{ACTOR_CLOSING_LINE}</p>
    </div>
  );
}
