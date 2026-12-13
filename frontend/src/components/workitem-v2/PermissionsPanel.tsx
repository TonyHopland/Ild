import { useId } from "react";
import type { WorkItemPermissionState, WorkItemPermissions } from "../../types";
import {
  PERMISSIONS,
  differingPermissions,
  permissionStateLabel,
  type PermissionInfo,
} from "../../utils/permissions";
import "./PermissionsPanel.css";

const STATES: readonly WorkItemPermissionState[] = ["ask", "allow"];

interface PermissionsPanelProps {
  value: WorkItemPermissions;
  /** The repository's defaults. When given, a value that differs is marked and can be reset. */
  defaults?: WorkItemPermissions;
  onChange: (value: WorkItemPermissions) => void;
  disabled?: boolean;
}

/**
 * What an AI may do with a work item, or what a repository's new items start
 * with: one Ask/Allow choice per permission and a line saying what the chosen
 * state means (ADR-0047).
 */
export default function PermissionsPanel({
  value,
  defaults,
  onChange,
  disabled = false,
}: PermissionsPanelProps) {
  const id = useId();
  const differing = defaults ? differingPermissions(value, defaults) : [];

  const row = (permission: PermissionInfo) => {
    const state = value[permission.key];
    const labelId = `${id}-${permission.key}-label`;
    const meansId = `${id}-${permission.key}-means`;
    const defaultState = defaults?.[permission.key];
    const differs = defaultState !== undefined && defaultState !== state;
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
                  onChange={() => onChange({ ...value, [permission.key]: option })}
                />
                {permissionStateLabel(option)}
              </label>
            ))}
          </div>
        </div>
        <p id={meansId} className="permissions-means">
          {permission.means[state]}
        </p>
        {differs && (
          <p className="permissions-differs">
            <span>differs from repository default ({permissionStateLabel(defaultState)})</span>
            <button
              type="button"
              className="btn btn-sm btn-secondary"
              disabled={disabled}
              aria-label={`Reset ${permission.label} to ${permissionStateLabel(defaultState)}`}
              onClick={() => onChange({ ...value, [permission.key]: defaultState })}
            >
              Reset
            </button>
          </p>
        )}
      </li>
    );
  };

  return (
    <div className="permissions-panel">
      <ul className="permissions-list">{PERMISSIONS.map(row)}</ul>
      {defaults && differing.length > 0 && (
        <button
          type="button"
          className="btn btn-sm btn-secondary permissions-reset-all"
          disabled={disabled}
          onClick={() => onChange({ ...defaults })}
        >
          Reset all
        </button>
      )}
    </div>
  );
}
