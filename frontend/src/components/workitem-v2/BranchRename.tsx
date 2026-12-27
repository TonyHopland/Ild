import type { RunBranchRenameState } from "../../types";

/** The short reason a run's branch is locked, or null for one the edit form need not explain. */
export function branchLockLabel(state: RunBranchRenameState): string | null {
  switch (state.lockedReason) {
    case "pushed":
      return "it has already been pushed";
    case "pr-open":
      return "it has an open PR";
    case "existing-branch":
      return "it was already on the remote when the run started";
    case "origin-unreachable":
      return "the remote could not be reached";
    // A finished run or one without a worktree has no branch to rename; the field is for the next run.
    default:
      return null;
  }
}

/**
 * What the edit form says about renaming the current run's branch: a checkbox when it can be, otherwise why not.
 * Nothing at all when the item has no live run with a branch.
 */
export function BranchRenameOffer({
  state,
  checked,
  onChange,
}: {
  state: RunBranchRenameState | null;
  checked: boolean;
  onChange: (checked: boolean) => void;
}) {
  if (!state) return null;
  if (state.eligible) {
    return (
      <label htmlFor="wiv2-rename-run-branch">
        <input
          id="wiv2-rename-run-branch"
          type="checkbox"
          checked={checked}
          onChange={(e) => onChange(e.target.checked)}
          aria-describedby="wiv2-rename-run-branch-hint"
        />{" "}
        Also rename the current run's branch
        <small id="wiv2-rename-run-branch-hint" className="form-hint">
          Until the branch is pushed. It is renamed between the run's nodes, or at once while the
          run waits for you.
        </small>
      </label>
    );
  }
  const label = branchLockLabel(state);
  return label ? (
    <small
      className="form-hint"
      title={state.lockedMessage ?? undefined}
      data-testid="branch-locked"
    >
      The current run's branch can't be renamed: {label}.
    </small>
  ) : null;
}

/** A rename of the run's branch waiting for the engine, and how the last one ended (applied, or dropped and why). */
export function BranchRenameStatus({
  pendingBranchName,
  note,
  dropped = false,
}: {
  pendingBranchName?: string | null;
  note?: string | null;
  /** The server says the last request was dropped; the note's wording is for a person and is not read here. */
  dropped?: boolean | null;
}) {
  if (!pendingBranchName && !note) return null;
  return (
    <div className="wiv2-branch-rename">
      {pendingBranchName && (
        <span className="form-hint" data-testid="branch-rename-pending">
          Rename pending: <code>{pendingBranchName}</code> — applied before the run's next node.
        </span>
      )}
      {note && (
        <span
          className={dropped ? "form-hint is-problem" : "form-hint"}
          role={dropped ? "alert" : undefined}
          data-testid="branch-rename-note"
        >
          {note}
        </span>
      )}
    </div>
  );
}
