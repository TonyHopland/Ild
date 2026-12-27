import type { ApiError } from "../../types";

export interface SaveProblem {
  /** The request's name for the input the refusal is about; null when it is about none. */
  field: string | null;
  message: string;
}

export function saveProblem(error: unknown, fallback: string): SaveProblem {
  const failed = error as ApiError | undefined;
  const details = failed?.details as
    | { field?: string | null; errors?: Record<string, string[]> }
    | undefined;
  // What the framework's own model validation answers, keyed by property name.
  const [key, messages] = Object.entries(details?.errors ?? {})[0] ?? [];
  if (key && messages?.length) {
    return { field: key.charAt(0).toLowerCase() + key.slice(1), message: messages[0] };
  }
  return { field: details?.field ?? null, message: failed?.message || fallback };
}

export function FieldError({ message }: { message: string | null | undefined }) {
  return message ? (
    <div role="alert" className="ap-form-error">
      {message}
    </div>
  ) : null;
}

/** Entries of the settings JSON that no launch is given. They are saved as typed. */
export function NotUsed({ entries }: { entries: string[] | undefined }) {
  return entries?.length ? (
    <div className="ap-unconverted">
      <p>Not used, as ILD sets these itself for every launch: {entries.join(", ")}</p>
    </div>
  ) : null;
}

/** A stored setting that is not used, kept for the user to redo or dismiss. */
export function Unconverted({
  value,
  onDismiss,
}: {
  value: string | null | undefined;
  onDismiss: () => void;
}) {
  return value ? (
    <div className="ap-unconverted">
      <p>
        This could not be converted or read, and is not used. Add what you need to the settings and
        save.
      </p>
      <pre>{value}</pre>
      <button type="button" className="btn btn-secondary btn-small" onClick={onDismiss}>
        Dismiss
      </button>{" "}
      <small>Saving then discards it.</small>
    </div>
  ) : null;
}
